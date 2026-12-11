/* ****************************************************************************
 *
 * Copyright (c) Microsoft Corporation. 
 *
 * This source code is subject to terms and conditions of the Apache License, Version 2.0. A 
 * copy of the license can be found in the License.html file at the root of this distribution. If 
 * you cannot locate the  Apache License, Version 2.0, please send an email to 
 * ironruby@microsoft.com. By using this source code in any fashion, you are agreeing to be bound 
 * by the terms of the Apache License, Version 2.0.
 *
 * You must not remove this notice, or any other, from this software.
 *
 *
 * ***************************************************************************/

using System.Linq.Expressions;

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using IronRuby.Runtime;
using IronRuby.Runtime.Calls;
using IronRuby.Compiler;
using Microsoft.Scripting.Utils;
using Microsoft.Scripting.Generation;
using AstUtils = Microsoft.Scripting.Ast.Utils;

namespace IronRuby.Builtins {
    using Ast = Expression;
    using BlockCallTargetUnsplatProcN = Func<BlockParam, object, object[], RubyArray, Proc, object>;

    [DebuggerDisplay("{GetDebugView(), nq}")]
    public partial class RubyMethod : IDuplicable {
        private readonly object _target;
        private readonly string/*!*/ _name;
        private readonly RubyMemberInfo/*!*/ _info;
        private BlockDispatcher _procDispatcher;

        /// <summary>
        /// Set for a method that stands in for one the object only answers through
        /// #method_missing: it reports the name that was asked for, and calls #method_missing
        /// with that name pushed in front of the arguments. This used to be a subclass, which
        /// gave it a Ruby class of its own - MRI hands back a plain Method, and ruby/spec checks
        /// it with #instance_of?.
        /// </summary>
        private readonly string _methodMissingName;

        // The #owner of such a method: the receiver's class (its singleton class if it had one) when the
        // Method was made, which mnew_missing stores rather than works out again later.
        private readonly RubyModule _methodMissingOwner;

        /// <summary>
        /// The module the method reads as looked up on, when that is not the receiver's class:
        /// UnboundMethod#bind of a method a module owns makes a Method of that module, which
        /// #inspect then shows as Mod#name rather than Cls(Mod)#name (Bug #22321).
        /// </summary>
        public RubyModule LookupModule { get; set; }

        public bool IsMethodMissing {
            get { return _methodMissingName != null; }
        }

        /// <summary>The #owner of a method made by <see cref="CreateMethodMissing"/>, null for any other.</summary>
        public RubyModule MethodMissingOwner {
            get { return _methodMissingOwner; }
        }

        public object Target {
            get { return _target; }
        }

        public RubyMemberInfo/*!*/ Info {
            get { return _info; }
        }

        public string/*!*/ Name {
            get { return _name; } 
        }

        public RubyMethod(object target, RubyMemberInfo/*!*/ info, string/*!*/ name) {
            ContractUtils.RequiresNotNull(info, "info");
            ContractUtils.RequiresNotNull(name, "name");
                        
            _target = target;
            _info = info;
            _name = name;
        }

        private RubyMethod(object target, RubyMemberInfo/*!*/ info, string/*!*/ name, string methodMissingName, RubyModule methodMissingOwner)
            : this(target, info, name) {
            _methodMissingName = methodMissingName;
            _methodMissingOwner = methodMissingOwner;
        }

        /// <summary>
        /// A Method standing in for a name the object only answers through #method_missing, owned by
        /// <paramref name="owner"/> (an UnboundMethod's owner, bound again) or else by the receiver's class.
        /// </summary>
        public static RubyMethod/*!*/ CreateMethodMissing(object target, RubyMemberInfo/*!*/ info, string/*!*/ name, RubyModule owner = null) {
            return new RubyMethod(target, info, name, name, owner ?? info.Context.GetImmediateClassOf(target));
        }

        object IDuplicable.Duplicate(RubyContext/*!*/ context, bool copySingletonMembers) {
            var result = new RubyMethod(_target, _info, _name, _methodMissingName, _methodMissingOwner);
            result.LookupModule = LookupModule;
            context.CopyInstanceData(this, result, copySingletonMembers);
            return result;
        }

        public RubyClass/*!*/ GetTargetClass() {
            return _info.Context.GetClassOf(_target);
        }

        // IR_METHOD_PROC_SITES=0: a Proc made by Method#to_proc calls the method through a splat for any number of arguments, as before
        private static readonly bool MethodProcSitesEnabled = Environment.GetEnvironmentVariable("IR_METHOD_PROC_SITES") != "0";

        public virtual Proc/*!*/ ToProc(RubyScope/*!*/ scope) {
            ContractUtils.RequiresNotNull(scope, "scope");

            if (_procDispatcher == null) {
                // the block the proc is called with goes on to the method it wraps, so that
                // `x.method(:foo).to_proc.call { ... }` reaches a `yield` inside #foo
                // HasScope, and the scope taken from the proc being called: a method that reads
                // the caller's scope - attr_reader and the other definers read the visibility
                // from it - would otherwise see a default one and define private methods, so
                // `%i(a b).each(&method(:attr_reader))` produced private readers where MRI's
                // are public.  Reading it off the proc rather than closing over the scope this
                // #to_proc ran under keeps the dispatcher below cacheable.
                var site = CallSite<Func<CallSite, RubyScope, object, Proc, object, object>>.Create(
                    // TODO: use InvokeBinder
                    RubyCallAction.Make(
                        scope.RubyContext, "call",
                        new RubyCallSignature(1, RubyCallFlags.HasScope | RubyCallFlags.HasImplicitSelf |
                            RubyCallFlags.HasSplattedArgument | RubyCallFlags.HasBlock |
                            // the Method#call rule leaves out the frame of Method#call, which MRI's proc of a method has none of
                            // (MethodCallFrames)
                            RubyCallFlags.IsInteropCall | RubyCallFlags.HidesMethodCallFrame)
                    )
                );

                var block = new BlockCallTargetUnsplatProcN((blockParam, self, args, unsplat, procArg) => {
                    // block takes no parameters but unsplat => all actual arguments are added to unsplat:
                    Debug.Assert(args.Length == 0);

                    return site.Target(site, blockParam.Proc.LocalScope, this, procArg, unsplat);
                });

                // MRI's proc reports the location of the method it wraps, not of the to_proc call
                string sourcePath = null;
                int sourceLine = 0;
                var rubyInfo = _info as RubyMethodInfo;
                if (rubyInfo != null) {
                    sourcePath = rubyInfo.Document.FileName;
                    sourceLine = rubyInfo.SourceSpan.Start.Line;
                } else {
                    var lambdaInfo = _info as RubyLambdaMethodInfo;
                    if (lambdaInfo != null) {
                        sourcePath = lambdaInfo.Lambda.Dispatcher.SourcePath;
                        sourceLine = lambdaInfo.Lambda.Dispatcher.SourceLine;
                    }
                }

                var attributes = BlockDispatcher.MakeAttributes(
                    BlockSignatureAttributes.HasUnsplatParameter | BlockSignatureAttributes.HasProcParameter,
                    _info.GetArity()
                );
                BlockDispatcher dispatcher = new BlockDispatcherUnsplatProcN(0, attributes, sourcePath, sourceLine);
                dispatcher.SetMethod(block);
                dispatcher.ParameterSignature = _info.GetParameterSignature();
                // calls with up to three arguments go to sites of their own, with no argument array (BlockDispatcherMethod);
                // the others to the dispatcher above, which keeps its own settings
                if (MethodProcSitesEnabled) {
                    dispatcher = new BlockDispatcherMethod(dispatcher, this, scope.RubyContext, attributes, sourcePath, sourceLine);
                    dispatcher.ParameterSignature = _info.GetParameterSignature();
                }
                dispatcher.WrapsMethod = true;
                dispatcher.WrappedMethod = this;
                _procDispatcher = dispatcher;
            }

            // A method binds its arguments strictly and `return` from it returns from the
            // method, both of which are lambda behaviour, so MRI's Method#to_proc answers
            // #lambda? with true. Its self is the method's receiver rather than whatever self
            // the to_proc call happened under, which is what #binding hands back.
            scope.MarkCaptured();
            return new Proc(ProcKind.Lambda, _target, scope, _procDispatcher);
        }

        #region Dynamic Operations

        internal void BuildInvoke(MetaObjectBuilder/*!*/ metaBuilder, CallArguments/*!*/ args) {
            Assert.NotNull(metaBuilder, args);
            Debug.Assert(args.Target == this);

            if (_methodMissingName == null && RequiresRubyCaller(_info)) {
                // MRI: a method object's call is not a Ruby caller, and Kernel#binding has nothing to bind
                metaBuilder.AddRestriction(Ast.AndAlso(
                    Ast.TypeIs(args.TargetExpression, typeof(RubyMethod)),
                    Ast.Equal(Ast.Property(Ast.Convert(args.TargetExpression, typeof(RubyMethod)), InfoProperty), AstUtils.Constant(_info, typeof(RubyMemberInfo)))
                ));
                metaBuilder.SetError(Ast.New(
                    typeof(RuntimeError).GetConstructor(new[] { typeof(string) }),
                    AstUtils.Constant("Cannot create Binding object for non-Ruby caller")
                ));
                return;
            }

            // A call to these methods depends on the method, the name it is called by and the arguments (self included), not on
            // which Method object holds them. Each `instance_method(:m).bind(obj).call` makes a new Method, so a rule that took 
            // the Method and its receiver as constants was bound and compiled anew for every call of such a site.
            if (_methodMissingName == null && IsReceiverIndependent(_info)) {
                var method = Ast.Convert(args.TargetExpression, typeof(RubyMethod));
                var receiver = Ast.Property(method, TargetProperty);

                // The receiver's CLR type is restricted here: the overload resolver takes self for granted.
                metaBuilder.AddRestriction(Ast.AndAlso(
                    Ast.TypeIs(args.TargetExpression, typeof(RubyMethod)),
                    Ast.AndAlso(
                        Ast.AndAlso(
                            Ast.Equal(Ast.Property(method, InfoProperty), AstUtils.Constant(_info, typeof(RubyMemberInfo))),
                            Ast.Equal(Ast.Property(method, NameProperty), AstUtils.Constant(_name))
                        ),
                        Ast.AndAlso(
                            Ast.Not(Ast.Property(method, IsMethodMissingProperty)),
                            (_target == null) ? (Expression)Ast.Equal(receiver, AstUtils.Constant(null)) : Ast.TypeEqual(receiver, _target.GetType())
                        )
                    )
                ));

                args.SetTarget(receiver, _target);
                _info.BuildCall(metaBuilder, args, _name);
                return;
            }

            // first argument must be this method:
            metaBuilder.AddRestriction(Ast.Equal(args.TargetExpression, AstUtils.Constant(this)));

            // set the target (becomes self in the called method):
            args.SetTarget(AstUtils.Constant(_target, CompilerHelpers.GetVisibleType(_target)), _target);

            if (_methodMissingName != null) {
                // MRI looks method_missing up on the receiver when the Method is called, not when
                // it was made, so one defined (or stubbed) in the meantime is the one that runs
                RubyMemberInfo methodMissing;
                var targetClass = args.TargetClass;
                using (targetClass.Context.ClassHierarchyLocker()) {
                    metaBuilder.AddTargetTypeTest(args.Target, targetClass, args.TargetExpression, args.MetaContext,
                        new[] { Symbols.MethodMissing }
                    );
                    methodMissing = targetClass.ResolveMethodForSiteNoLock(Symbols.MethodMissing, VisibilityContext.AllVisible).Info ?? _info;
                }

                args.InsertMethodName(_methodMissingName);
                methodMissing.BuildCall(metaBuilder, args, Symbols.MethodMissing);
            } else {
                _info.BuildCall(metaBuilder, args, _name);
            }
        }

        internal static bool RequiresRubyCaller(RubyMemberInfo/*!*/ info) {
            var library = info as RubyLibraryMethodInfo;
            if (library == null) {
                return false;
            }
            foreach (var overload in library.MethodBases) {
                var method = overload.ReflectionInfo;
                if (method != null && method.IsDefined(typeof(RequiresRubyCallerAttribute), false)) {
                    return true;
                }
            }
            return false;
        }

        private static bool IsReceiverIndependent(RubyMemberInfo/*!*/ info) {
            Type type = info.GetType();
            return type == typeof(RubyLibraryMethodInfo) || type == typeof(RubyMethodInfo) || type == typeof(RubyLambdaMethodInfo);
        }

        private static readonly System.Reflection.PropertyInfo/*!*/ InfoProperty = typeof(RubyMethod).GetProperty("Info");
        private static readonly System.Reflection.PropertyInfo/*!*/ NameProperty = typeof(RubyMethod).GetProperty("Name");
        private static readonly System.Reflection.PropertyInfo/*!*/ TargetProperty = typeof(RubyMethod).GetProperty("Target");
        private static readonly System.Reflection.PropertyInfo/*!*/ IsMethodMissingProperty = typeof(RubyMethod).GetProperty("IsMethodMissing");

        #endregion

        #region Debug View

        private string/*!*/ GetDebugView() {
            var result = new StringBuilder();
            result.Append(_info.Visibility.ToString().ToLowerInvariant());
            result.Append(' ');

            result.Append(GetTargetClass().Name);
            result.Append('#');
            result.Append(_name);

            // TODO: parameter names?
            result.Append((_methodMissingName != null) ? "(?) via method_missing" : "()");
            return result.ToString();            
        }

        #endregion
    }
}
