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

using System;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using IronRuby.Builtins;
using IronRuby.Compiler;
using Microsoft.Scripting.Utils;
using AstUtils = Microsoft.Scripting.Ast.Utils;

namespace IronRuby.Runtime.Calls {

    public abstract class RubyAttributeAccessorInfo : RubyMemberInfo {
        private readonly string/*!*/ _instanceVariableName;

        protected internal string/*!*/ InstanceVariableName { get { return _instanceVariableName; } }

        protected RubyAttributeAccessorInfo(RubyMemberFlags flags, RubyModule/*!*/ declaringModule, string/*!*/ variableName)
            : base(flags, declaringModule) {
            Assert.NotEmpty(variableName);
            // an attr_accessor's @name, or the hidden variable a Data member's reader reads (KernelOps.DefineData)
            Debug.Assert(variableName.StartsWith("@") || variableName.StartsWith(RubyUtils.GetHiddenInstanceVariableName("")));
            _instanceVariableName = variableName;
        }

        internal override bool IsDataMember {
            get { return true; }
        }

        /// <summary>
        /// Where the attr_reader, attr_writer or attr_accessor that made it was called, which is its Method#source_location
        /// in MRI; null for one made otherwise (a Data or Struct member's reader).
        /// </summary>
        public string SourcePath { get; set; }
        public int SourceLine { get; set; }

        protected RubyAttributeAccessorInfo/*!*/ WithLocationOf(RubyAttributeAccessorInfo/*!*/ original) {
            SourcePath = original.SourcePath;
            SourceLine = original.SourceLine;
            return this;
        }

        /// <summary>
        /// `alias` copies the info, so an aliased attribute accessor is a different object
        /// reading or writing the same instance variable - and Method#== has to see the two
        /// as the one method, which is what `Complex.instance_method(:imag) ==
        /// Complex.instance_method(:imaginary)` asks. Accessors of two different modules stay
        /// apart, as they do in MRI.
        /// </summary>
        public override bool IsEquivalentTo(RubyMemberInfo/*!*/ other) {
            if (ReferenceEquals(this, other)) {
                return true;
            }

            var accessor = other as RubyAttributeAccessorInfo;
            return accessor != null
                && accessor.GetType() == GetType()
                && accessor._instanceVariableName == _instanceVariableName
                && ReferenceEquals(accessor.DeclaringModule, DeclaringModule);
        }

        public override int GetEquivalenceHashCode() {
            return _instanceVariableName.GetHashCode() ^ GetType().GetHashCode();
        }

        public override MemberInfo/*!*/[]/*!*/ GetMembers() {
            return Array.Empty<MemberInfo>();
        }

        // The DLR compiles a rule with tail calls (CallSiteBinder.Stitch), and the JIT does not inline the
        // callee of an explicit tail call: the rule then jumps to the accessor helper and its cached
        // read or store, written to be inlined, runs as a call. Through a local the call is not in
        // tail position, and the helper's fast path is inlined into the rule.
        internal static Expression/*!*/ NotInTailPosition(Expression/*!*/ call) {
            var result = Expression.Variable(call.Type, "#result");
            return Expression.Block(call.Type, new[] { result }, Expression.Assign(result, call), result);
        }
    }

    public sealed class RubyAttributeReaderInfo : RubyAttributeAccessorInfo {
        public RubyAttributeReaderInfo(RubyMemberFlags flags, RubyModule/*!*/ declaringModule, string/*!*/ variableName)
            : base(flags, declaringModule, variableName) {
        }

        internal override MemberDispatcher GetDispatcher(Type/*!*/ delegateType, RubyCallSignature signature, object target, int version) {
            // CRuby's attr methods are C methods, reported as :c_call/:c_return; the dispatcher reports nothing,
            // so a site bound while c_call is traced takes the rule (switching tracing rebinds every site)
            if (!(target is IRubyObject) || TracePoint.CCallTracing) {
                return null;
            } 
            
            if (signature.ArgumentCount != 0 || signature.HasRhsArgument || signature.HasBlock || !signature.HasScope) {
                return null;
            }

            var dispatcher = new RubyObjectAttributeReaderDispatcherWithScope();
            dispatcher.Initialize(InstanceVariableName, version);
            return dispatcher;
        }

        internal override void BuildCallNoFlow(MetaObjectBuilder/*!*/ metaBuilder, CallArguments/*!*/ args, string/*!*/ name) {
            RubyOverloadResolver.NormalizeArguments(metaBuilder, args, 0, 0);
            if (!metaBuilder.Error) {
                metaBuilder.Result = NotInTailPosition(Methods.GetInstanceVariable.OpCall(
                    AstUtils.Convert(args.ContextScopeExpression, typeof(RubyScope)),
                    AstUtils.Box(args.TargetExpression),
                    AstUtils.Constant(new InstanceVariableSite(InstanceVariableName))
                ));
                if (TracePoint.CCallTracing) {
                    metaBuilder.Result = RubyLibraryMethodInfo.AddCallTracing(this, metaBuilder.Result, args, name);
                }
            }
        }

        protected internal override RubyMemberInfo/*!*/ Copy(RubyMemberFlags flags, RubyModule/*!*/ module) {
            return new RubyAttributeReaderInfo(flags, module, InstanceVariableName).WithLocationOf(this);
        }

        public override RubyMemberInfo TrySelectOverload(Type/*!*/[]/*!*/ parameterTypes) {
            return parameterTypes.Length == 0 ? this : null;
        }
    }

    public sealed class RubyAttributeWriterInfo : RubyAttributeAccessorInfo {
        public RubyAttributeWriterInfo(RubyMemberFlags flags, RubyModule/*!*/ declaringModule, string/*!*/ name)
            : base(flags, declaringModule, name) {
        }

        internal override MemberDispatcher GetDispatcher(Type/*!*/ delegateType, RubyCallSignature signature, object target, int version) {
            // CRuby's attr methods are C methods, reported as :c_call/:c_return; the dispatcher reports nothing,
            // so a site bound while c_call is traced takes the rule (switching tracing rebinds every site)
            if (!(target is IRubyObject) || TracePoint.CCallTracing) {
                return null;
            } 
            
            if (signature.ArgumentCount + (signature.HasRhsArgument ? 1 : 0) != 1 || signature.HasBlock) {
                return null;
            }

            return AttributeDispatcher.CreateRubyObjectWriterDispatcher(delegateType, InstanceVariableName, version);
        }

        internal override void BuildCallNoFlow(MetaObjectBuilder/*!*/ metaBuilder, CallArguments/*!*/ args, string/*!*/ name) {
            var actualArgs = RubyOverloadResolver.NormalizeArguments(metaBuilder, args, 1, 1);
            if (!metaBuilder.Error) {
                // the value is a positional argument, even a Hash passed as keywords (a.send(:x=, k: 1)): kept, it stops saying so
                metaBuilder.Result = NotInTailPosition(Methods.SetAttribute.OpCall(
                    AstUtils.Box(args.TargetExpression),
                    AstUtils.Box(actualArgs[0].Expression),
                    AstUtils.Convert(args.ContextScopeExpression, typeof(RubyScope)),
                    AstUtils.Constant(new InstanceVariableSite(InstanceVariableName))
                ));
                if (TracePoint.CCallTracing) {
                    metaBuilder.Result = RubyLibraryMethodInfo.AddCallTracing(this, metaBuilder.Result, args, name);
                }
            }
        }

        protected internal override RubyMemberInfo/*!*/ Copy(RubyMemberFlags flags, RubyModule/*!*/ module) {
            return new RubyAttributeWriterInfo(flags, module, InstanceVariableName).WithLocationOf(this);
        }

        // the value to assign: Method#arity 1, #parameters [[:req]]
        public override int GetArity() {
            return 1;
        }

        public override RubyMemberInfo TrySelectOverload(Type/*!*/[]/*!*/ parameterTypes) {
            return parameterTypes.Length == 1 && parameterTypes[0] == typeof(object) ? this : null;
        }
    }
}
