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
using System.Collections.Generic;
using System.Dynamic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Scripting.Utils;
using Microsoft.Scripting;
using Microsoft.Scripting.Interpreter;
using Microsoft.Scripting.Runtime;
using IronRuby.Compiler;
using IronRuby.Runtime.Conversions;

namespace IronRuby.Runtime.Calls {
	using AstUtils = Microsoft.Scripting.Ast.Utils;
    using Ast = Expression;

    public abstract class RubyMetaBinder : DynamicMetaObjectBinder, ILightCallSiteBinder, IExpressionSerializable {
        /// <summary>
        /// Cross-runtime checks are emitted if the action is not bound to the context.
        /// </summary>
        private RubyContext _context;

        protected RubyMetaBinder(RubyContext context) {
            _context = context;
        }
        
        internal RubyContext Context { 
            get { return _context; }
            set {
                Debug.Assert(_context == null);
                _context = value; 
            }
        }

        bool ILightCallSiteBinder.AcceptsArgumentArray {
            get { return true; }
        }

        public abstract RubyCallSignature Signature { get; }

        protected abstract bool Build(MetaObjectBuilder/*!*/ metaBuilder, CallArguments/*!*/ args, bool defaultFallback);
        public abstract Expression CreateExpression();

        public sealed override T BindDelegate<T>(CallSite<T> site, object[] args) {
            bool timed = PhaseTimer.Enter(PhaseTimer.Bind);
            long start = PhaseTimer.BindTrace ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            if (timed) PhaseTimer.EnterBindInclusive();
            try {
                return BindDelegateNoTiming(site, args);
            } finally {
                if (timed) PhaseTimer.ExitBindInclusive();
                PhaseTimer.Exit(timed);
                if (PhaseTimer.BindTrace) {
                    PhaseTimer.TraceBind(this, args, start);
                }
            }
        }

        private T BindDelegateNoTiming<T>(CallSite<T> site, object[] args) where T : class {
            object firstArg = args[0];
            ArgumentArray argArray = firstArg as ArgumentArray;
            Type delegateType = typeof(T);
            T result;
            bool sharedProbed = false;

            if (argArray != null) {
                firstArg = argArray.GetArgument(0);
            } else {
                // A site with a light scope has a precompiled dispatcher for a Ruby method (RubyCallAction.BindPrecompiled), one class
                // at a time; a method that receivers of many classes resolve the call to - singleton classes of objects of one class,
                // say - is better served by the one rule that holds them all, as it was before light sites had dispatchers.
                // So is a call on an object with a singleton class of its own at any site: a dispatcher serves that one object, while the
                // shared rule's test takes in the next object's singleton class without a bind (RuleVersionSet.IsValidFor).
                // This probe gives no new table entry to a method of the receiver's own singleton class, which no other receiver
                // resolves to: one-off `def o.m`s would fill the table that calls needing a rule share. Such a call records its entry
                // below if no dispatcher serves it; any other answer of this probe is the one below would give, so that is skipped.
                if ((Signature.HasLightScope || IsObjectWithSingleton(args)) && _context != null && !_context.Options.NoAdaptiveCompilation) {
                    bool deferred;
                    if ((result = BindShared<T>(args, true, out deferred)) != null) {
                        if (PhaseTimer.BindTrace) PhaseTimer.BindKind = PhaseTimer.BindKind == "rule" ? "shared-new" : PhaseTimer.BindKind ?? "shared-hit";
                        return result;
                    }
                    sharedProbed = !deferred;
                }
                object precompiled = BindPrecompiled(delegateType, args);
                if (precompiled != null) {
                    result = ChainDispatcher(site, (T)precompiled);
                    if (PhaseTimer.BindTrace) PhaseTimer.BindKind = "pre";
                    CacheTarget(result);
                    return result;
                }
            }

            RubyContext context = _context ?? ((Signature.HasScope) ? ((RubyScope)firstArg).RubyContext : (RubyContext)firstArg);

            if (context.Options.NoAdaptiveCompilation) {
                return null;
            }

#if DEBUG
            if (RubyOptions.ShowRules) {
	            var sb = new StringBuilder();
	            for (int i = 1; i < args.Length; i++) {
	                sb.Append(RubyUtils.ObjectToMutableString(context, args[i]));
	                sb.Append(", ");
	            }

                Utils.Log(String.Format(
                    "{0}: {1}; {2} <: {3}",
                    this,
                    sb,
                    args.Length > 1 ? context.GetImmediateClassOf(args[1]).DebugName : null,
                    args.Length > 1 ? context.GetImmediateClassOf(args[1]).SuperClass.DebugName : null
                ), "BIND");
            }
#endif
            if (argArray == null && !sharedProbed && (result = BindShared<T>(args, false, out _)) != null) {
                if (PhaseTimer.BindTrace) PhaseTimer.BindKind = PhaseTimer.BindKind == "rule" ? "shared-new" : PhaseTimer.BindKind ?? "shared-hit";
                return result;
            }

            if (argArray == null && (result = BindWhileCompiling<T>(args)) != null) {
                result = ChainDispatcher(site, result);
                if (PhaseTimer.BindTrace) PhaseTimer.BindKind = "rule-bg";
                CacheTarget(result);
                return result;
            }

            int threshold = (argArray == null) ? GetRuleCompilationThreshold(args, context) : context.CompilationThreshold;
            result = this.LightBind<T>(args, threshold);
            if (PhaseTimer.BindTrace && threshold != context.CompilationThreshold && PhaseTimer.BindKind == "rule") PhaseTimer.BindKind = "rule-hot";
            CacheTarget(result);
            return result;
        }

        /// <summary>
        /// For a call that is hot already (see <see cref="GetRuleCompilationThreshold"/>): a dispatcher that answers the call while the
        /// rule, built now, is compiled in the background, or null.
        /// </summary>
        internal virtual T BindWhileCompiling<T>(object[]/*!*/ args) where T : class {
            return null;
        }

        /// <summary>
        /// The site's rule for the arguments, as the lambda <see cref="DynamicUtils.LightBind"/> makes of it: the binding's test, its
        /// expression if the test holds, the site's update otherwise. Compiled, it is the delegate an interpreted rule is replaced by.
        /// </summary>
        internal Expression<T>/*!*/ BindRuleLambda<T>(object[]/*!*/ args) where T : class {
            var prms = RuleLambda<T>.Parameters;
            var target = DynamicMetaObject.Create(args[0], prms[1]); // 1 is skipping CallSite
            var rest = new DynamicMetaObject[args.Length - 1];
            for (int i = 0; i < rest.Length; i++) {
                rest[i] = DynamicMetaObject.Create(args[i + 1], prms[i + 2]);
            }
            var binding = Bind(target, rest);
            return Expression.Lambda<T>(
                Expression.Condition(binding.Restrictions.ToExpression(), AstUtils.Convert(binding.Expression, RuleLambda<T>.Update.Type), RuleLambda<T>.Update),
                "CallSite.Target",
                true,
                prms
            );
        }

        /// <summary>
        /// Adds a compiled rule to the binder's cache, where a site that misses its own rules finds it (CallSiteBinder's cache is locked).
        /// </summary>
        internal void CacheCompiledRule<T>(T/*!*/ rule) where T : class {
            CacheTarget(rule);
        }

        private static class RuleLambda<T> where T : class {
            internal static readonly System.Collections.ObjectModel.ReadOnlyCollection<ParameterExpression>/*!*/ Parameters;
            internal static readonly Expression/*!*/ Update;

            static RuleLambda() {
                var methodParams = typeof(T).GetMethod("Invoke").GetParameters();
                var prms = new ParameterExpression[methodParams.Length];
                var invokeArgs = new Expression[methodParams.Length];
                for (int i = 0; i < prms.Length; i++) {
                    prms[i] = Expression.Parameter(methodParams[i].ParameterType);
                    invokeArgs[i] = (i == 0) ? (Expression)Expression.Convert(prms[i], typeof(CallSite<T>)) : prms[i];
                }
                Parameters = new System.Collections.ObjectModel.ReadOnlyCollection<ParameterExpression>(prms);
                Update = Expression.Block(
                    Expression.Label(CallSiteBinder.UpdateLabel),
                    Expression.Invoke(Expression.Property(invokeArgs[0], typeof(CallSite<T>).GetProperty("Update")), invokeArgs)
                );
            }
        }

        // Links a precompiled dispatcher to the one the site holds now, if that serves receivers this one does not (see MemberDispatcher.Next),
        // and answers what the site is to hold: the dispatcher, or the entry of the site's table once the chain is full (MegamorphicSite).
        // The dispatcher is not published yet, so its fields need no synchronization: the DLR publishes the delegate as the site's target.
        private T/*!*/ ChainDispatcher<T>(CallSite<T>/*!*/ site, T/*!*/ result) where T : class {
            var dispatcher = ((Delegate)(object)result).Target as MemberDispatcher;
            var current = site.Target as Delegate;
            if (dispatcher == null || current == null || current.GetType() != typeof(T)) {
                return result;
            }
            if (current.Target is MegamorphicSite<T> table) {
                return table.Add(dispatcher, result);
            }
            var previous = current.Target as MemberDispatcher;
            if (previous != null && previous != dispatcher && previous.Version != dispatcher.Version) {
                if (previous.ChainDepth < MemberDispatcher.MaxChainDepth) {
                    dispatcher.Next = current;
                    dispatcher.ChainDepth = previous.ChainDepth + 1;
                } else if (MegamorphicSite.Enabled && this is RubyCallAction && dispatcher.IsKeyedByClassVersion) {
                    // the receiver follows the CallSite, and the scope if the site passes one
                    return MegamorphicSite<T>.Create(this, (T)(object)current, Signature.HasScope ? 2 : 1).Add(dispatcher, result);
                }
            }
            return result;
        }

        // The receiver is a Ruby object (not a module) whose class is its singleton class.
        private bool IsObjectWithSingleton(object[]/*!*/ args) {
            int i = Signature.HasScope ? 1 : 0;
            return i < args.Length && args[i] is IronRuby.Builtins.RubyObject obj && obj.ImmediateClass.IsSingletonClass;
        }

        /// <summary>
        /// The precompiled dispatcher of a call, and its delegate <paramref name="target"/>, or null if the binder has none for it
        /// (see MegamorphicSite.Learn).
        /// </summary>
        internal MemberDispatcher GetPrecompiledDispatcher(Type/*!*/ delegateType, object[]/*!*/ args, out object target) {
            target = (args.Length > 0 && !(args[0] is ArgumentArray)) ? BindPrecompiled(delegateType, args) : null;
            return (target as Delegate)?.Target as MemberDispatcher;
        }

        /// <summary>
        /// Returns a precompiled rule delegate or null, if not available for the given delegate type and arguments.
        /// </summary>
        protected virtual object BindPrecompiled(Type/*!*/ delegateType, object[]/*!*/ args) {
            return null;
        } 

        /// <summary>
        /// The compilation threshold of the rule bound for the arguments: lower than the context's for a call that is hot already
        /// (see <see cref="LibraryDispatcher.GetRuleCompilationThreshold"/>).
        /// </summary>
        internal virtual int GetRuleCompilationThreshold(object[]/*!*/ args, RubyContext/*!*/ context) {
            return context.CompilationThreshold;
        }

        /// <summary>
        /// Returns a rule that is shared with receivers of other classes the call resolves the same for, or null (see <see cref="RuleVersionSet"/>).
        /// Before a precompiled dispatcher is tried (beforeDispatcher), a call that resolves to a method of its receiver's own singleton
        /// class and has no entry yet gets none: deferred is then true, and the call is to be asked again if no dispatcher serves it.
        /// </summary>
        internal virtual T BindShared<T>(object[]/*!*/ args, bool beforeDispatcher, out bool deferred) where T : class {
            deferred = false;
            return null;
        }

        public override DynamicMetaObject/*!*/ Bind(DynamicMetaObject/*!*/ scopeOrContextOrTargetOrArgArray, DynamicMetaObject/*!*/[]/*!*/ args) {
            bool timed = PhaseTimer.Enter(PhaseTimer.BindRule);
            try {
                return BindNoTiming(scopeOrContextOrTargetOrArgArray, args);
            } finally {
                PhaseTimer.Exit(timed);
            }
        }

        // Set by every Bind: tells a LightBind that built a rule from one that handed out a compiled target (see RubyCallAction.BindShared).
        [ThreadStatic]
        internal static bool RuleBuilt;

        private DynamicMetaObject/*!*/ BindNoTiming(DynamicMetaObject/*!*/ scopeOrContextOrTargetOrArgArray, DynamicMetaObject/*!*/[]/*!*/ args) {
            RuleBuilt = true;
            if (PhaseTimer.BindTrace) PhaseTimer.BindKind = "rule";
            PerfTrack.NoteEvent(PerfTrack.Categories.Binding, "Ruby: " + GetType().Name + Signature.ToString() + ": Bind");

            var callArgs = new CallArguments(_context, scopeOrContextOrTargetOrArgArray, args, Signature);
            var metaBuilder = new MetaObjectBuilder(this, args);

            DynamicMetaObject interopBinding;
            if (IsForeignMetaObject(callArgs.MetaTarget) && (interopBinding = InteropBind(metaBuilder, callArgs)) != null) {
                if (!callArgs.ScopeRead) {
                    return interopBinding;
                }
            } else {
                Build(metaBuilder, callArgs, true);
                if (!callArgs.ScopeRead) {
                    var result = metaBuilder.CreateMetaObject(this);
                    if (this is RubyConversionAction { CalleeLabel: not null } conversion) {
                        result = new DynamicMetaObject(
                            new CalleeFrameRewriter(conversion.CalleeLabel).Visit(result.Expression), result.Restrictions
                        );
                    }
                    return result;
                }
            }

            // A site with a light scope whose rule would read the scope gets one that hands the call back to the method, which
            // makes its scope and calls through an ordinary site (MethodDefinition.LightFrameRewriter). It holds for any
            // receiver, so it has no test.
            return new DynamicMetaObject(AstUtils.Constant(RubyOps.LightScopeRequired, ReturnType), BindingRestrictions.Empty);
        }

        /// <summary>
        /// A conversion of a library method's argument raises its error in that method's frame, as MRI's C method does (`can't
        /// convert Odd into Integer' starts at `Array#first'): every error the rule throws gets the frame. The rule's other paths
        /// - the conversions that succeed - are left as they are. An error with a frame of its own already - a wrong number of
        /// arguments to the conversion method, `def o.to_int(x)' - keeps it, and the library method's goes after it
        /// (RubyExceptionData.SetCalleeFrame).
        /// </summary>
        private sealed class CalleeFrameRewriter : ExpressionVisitor {
            private readonly string/*!*/ _label;

            internal CalleeFrameRewriter(string/*!*/ label) {
                _label = label;
            }

            protected override Expression/*!*/ VisitUnary(UnaryExpression/*!*/ node) {
                node = (UnaryExpression)base.VisitUnary(node);
                if (node.NodeType == ExpressionType.Throw && node.Operand != null && typeof(Exception).IsAssignableFrom(node.Operand.Type)) {
                    return Expression.Throw(
                        Methods.SetCalleeFrame.OpCall(
                            AstUtils.Convert(node.Operand, typeof(Exception)), AstUtils.Constant(null, typeof(string)), AstUtils.Constant(0), AstUtils.Constant(_label)
                        ),
                        node.Type
                    );
                }
                return node;
            }

            // a nested site's rules are its own binder's
            protected override Expression/*!*/ VisitDynamic(DynamicExpression/*!*/ node) {
                return node;
            }

            protected override Expression/*!*/ VisitLambda<T>(Expression<T>/*!*/ node) {
                return node;
            }
        }

        protected virtual DynamicMetaObjectBinder GetInteropBinder(RubyContext/*!*/ context, IList<DynamicMetaObject/*!*/>/*!*/ args,
            out MethodInfo postProcessor) {

            postProcessor = null;
            return null;
        }

        private DynamicMetaObject InteropBind(MetaObjectBuilder/*!*/ metaBuilder, CallArguments/*!*/ args) {
            // TODO: argument count limit depends on the binder!

            // TODO: pass block as the last (before RHS arg?) parameter/ignore block if args not accepting block:
            var normalizedArgs = RubyOverloadResolver.NormalizeArguments(metaBuilder, args, 0, Int32.MaxValue);
            if (!metaBuilder.Error) {
                MethodInfo postConverter;
                var interopBinder = GetInteropBinder(args.RubyContext, normalizedArgs, out postConverter);
                if (interopBinder != null) {
                    Type resultType;
                    var result = interopBinder.Bind(args.MetaTarget, ArrayUtils.MakeArray(normalizedArgs));

                    metaBuilder.SetMetaResult(result, args);
                    if (postConverter != null) {
                        // TODO: do better?
                        var paramType = postConverter.GetParameters()[0].ParameterType;

                        metaBuilder.Result = Ast.Call(null, postConverter, AstUtils.Convert(metaBuilder.Result, paramType));
                        resultType = postConverter.ReturnType;
                    } else {
                        resultType = interopBinder.ReturnType;
                    }

                    return metaBuilder.CreateMetaObject(interopBinder, resultType);
                } else {
                    // interop protocol not supported for this binder -> ignore IDO and treat it as a CLR object:
                    return null;
                }
            }
            return metaBuilder.CreateMetaObject(this);
        }

        internal static bool IsForeignMetaObject(DynamicMetaObject/*!*/ metaObject) {
            return metaObject.Value is IDynamicMetaObjectProvider && !(metaObject is RubyMetaObject) || TypeUtils.IsComObjectType(metaObject.LimitType);
        }
    }
}
