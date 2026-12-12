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
using System.Collections.Generic;
using System.Threading;
using System.Reflection;
using Microsoft.Scripting.Utils;
using IronRuby.Builtins;
using IronRuby.Compiler;
using AstUtils = Microsoft.Scripting.Ast.Utils;
using Ast = System.Linq.Expressions.Expression;

namespace IronRuby.Runtime.Calls {

    public class RubyLambdaMethodInfo : RubyMemberInfo {
        private static int _Id = 1;

        // _id names this entry for super call sites (RubyOps.GetSuperCallTarget), so every copy
        // gets its own; _bodyId is shared by the copies `alias' and visibility changes make, which
        // are the same method to Method#==.
        private readonly int _id;
        private readonly int _bodyId;
        private readonly Proc/*!*/ _lambda;
        private readonly string/*!*/ _definitionName;

        // The block the method was defined with, and the Ractor that defined it (null: the main
        // Ractor): only a shareable block may run in another Ractor - unless the block is the core
        // library's (RubyStackTraceBuilder.IsInternalFile), which stands in for CRuby's C methods.
        private readonly Proc/*!*/ _block;
        private readonly RactorLocals _definedRactor;
        private readonly bool _isCoreLibrary;

        internal RubyLambdaMethodInfo(Proc/*!*/ block, string/*!*/ definitionName, RubyMemberFlags flags, RubyModule/*!*/ declaringModule)
            : this(block, definitionName, flags, declaringModule, 0, CurrentRactor(declaringModule.Context)) {
        }

        private RubyLambdaMethodInfo(Proc/*!*/ block, string/*!*/ definitionName, RubyMemberFlags flags, RubyModule/*!*/ declaringModule, int bodyId,
            RactorLocals definedRactor)
            : base(flags, declaringModule) {
            Assert.NotNull(block, definitionName, declaringModule);
            _lambda = block.ToLambda(this);
            _block = block;
            _definedRactor = definedRactor;
            _isCoreLibrary = block.Dispatcher.IsCoreLibrary;
            _definitionName = definitionName;
            _id = Interlocked.Increment(ref _Id);
            _bodyId = bodyId != 0 ? bodyId : _id;
        }

        private static RactorLocals CurrentRactor(RubyContext/*!*/ context) {
            return context.RactorsStarted ? RactorIsolation.GetNonMain(context) : null;
        }

        /// <summary>
        /// A call of the method in a runtime that has started Ractors: one defined with a block
        /// that is not shareable runs only in the Ractor that defined it (CRuby's bmethod check).
        /// </summary>
        public static void CheckRactor(RubyLambdaMethodInfo/*!*/ method) {
            var context = method.DeclaringModule.Context;
            if (!method._isCoreLibrary && RactorIsolation.GetNonMain(context) != method._definedRactor &&
                !RactorIsolation.IsShareable(context, method._block)) {
                throw new RuntimeError("defined with an un-shareable Proc in a different Ractor");
            }
        }

        public override RubyParameterSignature GetParameterSignature() {
            return _lambda.Dispatcher.ParameterSignature;
        }

        /// <summary>
        /// Module#ruby2_keywords on a method made by define_method. The flag goes on the block's
        /// dispatcher, which is what fills the rest parameter when the method runs.
        /// </summary>
        public bool TrySetRuby2Keywords() {
            var signature = _lambda.Dispatcher.ParameterSignature;
            if (signature == null || !signature.AcceptsRuby2Keywords) {
                return false;
            }

            _lambda.Dispatcher.Ruby2Keywords = true;
            return true;
        }

        public override int GetArity() {
            var signature = _lambda.Dispatcher.ParameterSignature;
            // define_method turns the block into a method, and a method's parameters bind the
            // way a lambda's do, so the block reports itself as a lambda here
            return signature != null ? signature.GetArity(true) : _lambda.Dispatcher.Arity;
        }

        public override RubyArray/*!*/ GetRubyParameterArray() {
            var signature = _lambda.Dispatcher.ParameterSignature;
            return signature != null ? signature.GetParameterArray(Context, true) : base.GetRubyParameterArray();
        }

        public Proc/*!*/ Lambda {
            get { return _lambda; }
        }

        // The copies of the lambda for calls by other names (GetLambdaFor), made at the first rule built for each.
        private Dictionary<string, Proc> _aliasLambdas;

        /// <summary>
        /// The lambda a call of this method by <paramref name="name"/> runs: a copy of <see cref="Lambda"/> whose
        /// CalleeName is the name, so that __callee__ answers it; the same method, for super and __method__.
        /// </summary>
        internal Proc/*!*/ GetLambdaFor(string/*!*/ name) {
            var lambdas = Volatile.Read(ref _aliasLambdas);
            if (lambdas == null) {
                lambdas = Interlocked.CompareExchange(ref _aliasLambdas, new Dictionary<string, Proc>(), null) ?? _aliasLambdas;
            }
            lock (lambdas) {
                Proc result;
                if (!lambdas.TryGetValue(name, out result)) {
                    result = _lambda.ToLambda(this);
                    result.CalleeName = name;
                    lambdas[name] = result;
                }
                return result;
            }
        }

        // -X:JIT: what the method JIT made of the block (JitBlockMethod), at the first call a rule was built for;
        // NoJit when it took nothing. Each copy (alias, visibility) has its own, as each def copy shares its body's.
        private sealed class JitHolder {
            internal Delegate Trampoline;
            internal IronRuby.Compiler.Ast.MethodDefinition Ast;
        }
        private static readonly JitHolder NoJit = new JitHolder();
        private JitHolder _jit;

        private JitHolder/*!*/ GetJit() {
            var jit = Volatile.Read(ref _jit);
            if (jit == null) {
                IronRuby.Compiler.Ast.MethodDefinition ast = null;
                var trampoline = IronRuby.Runtime.Jit.JitBlockMethod.Enabled ? IronRuby.Runtime.Jit.JitBlockMethod.TryWrap(this, out ast) : null;
                jit = (trampoline != null) ? new JitHolder { Trampoline = trampoline, Ast = ast } : NoJit;
                jit = Interlocked.CompareExchange(ref _jit, jit, null) ?? jit;
            }
            return jit;
        }

        /// <summary>The def the method JIT took the block as, once a call made it (JitStub.SelfCallResolvesHere).</summary>
        internal IronRuby.Compiler.Ast.MethodDefinition JitAst {
            get { var jit = Volatile.Read(ref _jit); return jit != null ? jit.Ast : null; }
        }

        internal int Id {
            get { return _id; }
        }

        /// <summary>
        /// The same method entry, or a copy of it made by alias or a visibility change: what a TracePoint enabled for
        /// the method traces (MRI hooks the method's definition). Another method defined with the same Proc is not.
        /// </summary>
        internal bool HasSameBody(RubyLambdaMethodInfo/*!*/ other) {
            return other._bodyId == _bodyId;
        }

        public override bool IsEquivalentTo(RubyMemberInfo/*!*/ other) {
            if (ReferenceEquals(this, other)) {
                return true;
            }
            var info = other as RubyLambdaMethodInfo;
            return info != null && (info._bodyId == _bodyId || SameProc(info._block, _block));
        }

        // Two methods made by define_method from the same Proc - or a copy of it, or its lambda - are the same method
        // in MRI (rb_method_definition_eq compares the procs with Proc#==): the same block literal over the same scope
        // (ProcOps.Equal). One literal run in two scopes (`[1, 2].each { |i| define_method(:"m#{i}") { } }') makes two.
        private static bool SameProc(Proc/*!*/ a, Proc/*!*/ b) {
            if (a.SymbolName != null || b.SymbolName != null) {
                return a.SymbolName == b.SymbolName;
            }
            return a.Dispatcher == b.Dispatcher && a.LocalScope == b.LocalScope;
        }

        public override int GetEquivalenceHashCode() {
            // as ProcOps.GetHash: what SameProc compares
            return (_block.SymbolName != null) ? _block.SymbolName.GetHashCode() : _block.Dispatcher.GetHashCode() ^ _block.LocalScope.GetHashCode();
        }

        public string/*!*/ DefinitionName {
            get { return _definitionName; }
        }

        public override MemberInfo/*!*/[]/*!*/ GetMembers() {
            return new MemberInfo[] { _lambda.Dispatcher.Method.GetMethodInfo() };
        }

        protected internal override RubyMemberInfo/*!*/ Copy(RubyMemberFlags flags, RubyModule/*!*/ module) {
            return new RubyLambdaMethodInfo(_block, _definitionName, flags, module, _bodyId, _definedRactor);
        }

        public override RubyMemberInfo TrySelectOverload(Type/*!*/[]/*!*/ parameterTypes) {
            return parameterTypes.Length == _lambda.Dispatcher.ParameterCount 
                && CollectionUtils.TrueForAll(parameterTypes, (type) => type == typeof(object)) ? this : null;
        }

        internal override void BuildCallNoFlow(MetaObjectBuilder/*!*/ metaBuilder, CallArguments/*!*/ args, string/*!*/ name) {
            // A block turned into a method by define_method takes its arguments the way a
            // method does, not the way a block does: too few or too many is an error rather
            // than nil-padding or dropping.  (A splatted call cannot be counted here, so it
            // keeps the old lenient behaviour.) A block with keywords is counted by the yield
            // (RubyOps.RequireLambdaArity), against its declared signature: its dispatcher's arity
            // counts the hidden parameter its keywords were lowered onto (BlockDispatcherKeywords).
            if (!args.Signature.HasSplattedArgument && !_lambda.Dispatcher.ChecksKeywords) {
                // An assignment call carries its right-hand side in a slot of its own, which
                // ArgumentCount does not count: o.x = 1 arrives here looking like no arguments
                // at all, and o[1] = 2 like one.
                int actual = args.Signature.ArgumentCount + (args.Signature.HasRhsArgument ? 1 : 0);
                int arity = _lambda.Dispatcher.Arity;
                int mandatory = arity >= 0 ? arity : -arity - 1;
                int maximum = _lambda.Dispatcher.HasUnsplatParameter ? Int32.MaxValue : _lambda.Dispatcher.ParameterCount;

                // { |a,| } is compiled with a hidden unsplat parameter, yet as a method it takes exactly one argument:
                var signature = _lambda.Dispatcher.ParameterSignature;
                if (maximum == Int32.MaxValue && signature != null && signature.MaxArgumentCount >= 0) {
                    maximum = signature.MaxArgumentCount;
                }

                if (actual < mandatory || actual > maximum) {
                    if (mandatory == maximum) {
                        metaBuilder.SetWrongNumberOfArgumentsError(actual, mandatory);
                    } else {
                        metaBuilder.SetError(Methods.MakeWrongNumberOfArgumentsErrorN.OpCall(
                            AstUtils.Constant(actual),
                            AstUtils.Constant(maximum == Int32.MaxValue
                                ? mandatory.ToString(System.Globalization.CultureInfo.InvariantCulture) + "+"
                                : mandatory.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".." +
                                  maximum.ToString(System.Globalization.CultureInfo.InvariantCulture))
                        ));
                    }
                    return;
                }
            }

            // A call by another name than the method's own (an alias) runs a copy of the lambda that knows that name, for
            // __callee__ (CRuby: the alias's name, as for a def), and not through the method JIT's stub.
            bool aliasCall = name != _definitionName;

            // -X:JIT: plain arguments, as many as the block takes, go to the stub of the method JIT, whose generic body is
            // the call below (JitBlockMethod). An omitted optional argument is passed as the default sentinel, as to a def's.
            // The value of an assignment call (o.x = v, o[k] = v) is its last argument, as the rule passes it (Methods.Yield).
            if (!aliasCall && !args.Signature.HasBlock && !args.Signature.HasSplattedArgument) {
                var jit = GetJit();
                if (jit.Trampoline != null) {
                    var simple = args.GetSimpleArgumentExpressions();
                    var rhs = args.Signature.HasRhsArgument ? args.GetRhsArgumentExpression() : null;
                    int jitArity = jit.Ast.Parameters.Mandatory.Length + jit.Ast.Parameters.Optional.Length;
                    // (a block with keywords is not counted by the rule, above: a call short of its mandatory arguments goes to
                    // the yield, which raises)
                    int passed = simple.Count + (rhs != null ? 1 : 0);
                    if (passed <= jitArity && passed >= jit.Ast.Parameters.Mandatory.Length) {
                        var jitArgs = new Ast[2 + jitArity];
                        jitArgs[0] = AstUtils.Box(args.TargetExpression);
                        jitArgs[1] = IronRuby.Compiler.Ast.AstFactory.NullOfProc;
                        int k = 0;
                        foreach (var arg in simple) {
                            jitArgs[2 + k] = AstUtils.Box(arg);
                            k++;
                        }
                        // the block declares no keywords: a hash passed as keywords is a positional argument it may keep (as
                        // BlockDispatcher.Positional unmarks it); one that declares them takes it in ?kw?, the last slot, as a
                        // def does (BlockDispatcherKeywords, JitKeywords)
                        if (k > 0 && !_lambda.Dispatcher.ChecksKeywords) {
                            jitArgs[1 + k] = Methods.ClearKeywordArguments.OpCall(jitArgs[1 + k]);
                        }
                        if (rhs != null) {
                            jitArgs[2 + k] = AstUtils.Box(rhs);
                            k++;
                        }
                        for (; k < jitArity; k++) {
                            jitArgs[2 + k] = Ast.Field(null, typeof(RubyOps).GetField("DefaultArgument"));
                        }
                        metaBuilder.Result = IronRuby.Runtime.Jit.JitStub.CallCurrent(jit.Trampoline, jitArgs);
                        AddRactorCheck(metaBuilder, args);
                        return;
                    }
                }
            }

            if (args.Signature.HasBlock) {
                // The call is the flow-control frame of a literal block given to it, as a def method's is (its
                // RubyMethodScope): a break from the block, wherever the body passes it on to, ends this call.
                metaBuilder.ControlFlowBuilder = RubyMethodInfo.RuleControlFlowBuilder;
            }

            Proc.BuildCall(
                metaBuilder,
                AstUtils.Constant(aliasCall ? GetLambdaFor(name) : _lambda),  // proc object
                args.TargetExpression,                 // self
                args
            );

            AddRactorCheck(metaBuilder, args);
        }

        private void AddRactorCheck(MetaObjectBuilder/*!*/ metaBuilder, CallArguments/*!*/ args) {
            // once there are Ractors, a block that is not shareable runs only in the Ractor that defined the method
            metaBuilder.AddInitialization(Ast.IfThen(
                Ast.Property(AstUtils.Constant(args.RubyContext), typeof(RubyContext).GetProperty("RactorsStarted")),
                Ast.Call(typeof(RubyLambdaMethodInfo).GetMethod("CheckRactor"), AstUtils.Constant(this))
            ));
        }
    }
}
