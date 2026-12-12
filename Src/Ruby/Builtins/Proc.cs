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
using Microsoft.Scripting.Utils;
using IronRuby.Compiler;
using IronRuby.Runtime;
using IronRuby.Runtime.Calls;

namespace IronRuby.Builtins {
    using Ast = Expression;
    using AstFactory = IronRuby.Compiler.Ast.AstFactory;
    using AstUtils = Microsoft.Scripting.Ast.Utils;

    using BlockCallTarget1 = Func<BlockParam, object, object, object>;
    using BlockCallTarget2 = Func<BlockParam, object, object, object, object>;
    using BlockCallTarget3 = Func<BlockParam, object, object, object, object, object>;
    using BlockCallTargetUnsplatN = Func<BlockParam, object, object[], RubyArray, object>;
    using BlockCallTargetUnsplatProcN = Func<BlockParam, object, object[], RubyArray, Proc, object>;

    public enum ProcKind {
        Block,
        Proc,
        Lambda
    }

    /// <remarks>
    /// A Proc is also a <see cref="RuntimeFlowControl"/>: a literal block passed to a call is a new Proc
    /// that only that call converts, so the Proc itself stands for the converting frame (see
    /// <see cref="RubyOps.CreateRfcForMethod"/> and <see cref="RubyOps.CreateBfcForLibraryMethod"/>)
    /// instead of a separate RuntimeFlowControl object allocated for every such call.
    /// </remarks>
    public partial class Proc : RuntimeFlowControl, IDuplicable, IRubyObjectState {
        // Self object captured by the block definition, if any.
        // Although we could load self from scope in Ruby defined blocks, we cannot do so when we don't have a scope.
        // (not readonly: a Proc parked with its method scope is made again for the next call's self, RubyOps.InstantiateReusableBlock)
        private object _self;

        // The scope that defines this block.
        private readonly RubyScope/*!*/ _scope;

        private readonly BlockDispatcher/*!*/ _dispatcher;

        // Frozen (Kernel#freeze) and shareable (Ractor.make_shareable, Ractor.shareable_proc) - kept here, as a String or an Array
        // keeps its frozen flag (IRubyObjectState): a Proc is not an IRubyObject, and both went to weak tables keyed by the object,
        // RubyContext's instance data and Shareability's, a dependent GC handle each. OpenStruct makes its readers and writers with
        // Ractor.shareable_proc: twelve of them for an OpenStruct of three members. A Ruby subclass's instances (Proc.Subclass)
        // keep the frozen flag in their own instance data, as every IRubyObject does.
        private int _stateFlags;
        private const int FrozenStateFlag = 1, ShareableStateFlag = 2;

        public bool IsFrozen {
            get { return (System.Threading.Volatile.Read(ref _stateFlags) & FrozenStateFlag) != 0; }
        }

        public void Freeze() {
            System.Threading.Interlocked.Or(ref _stateFlags, FrozenStateFlag);
        }

        public bool IsMarkedShareable {
            get { return (System.Threading.Volatile.Read(ref _stateFlags) & ShareableStateFlag) != 0; }
        }

        public void MarkShareable() {
            System.Threading.Interlocked.Or(ref _stateFlags, ShareableStateFlag);
        }

        // TODO: can we remove _kind and use _method and Converter fields intead?
        // The ProcKind in the low bits, and SelfConverterFlag.
        private int _kind;
        private const int KindMask = 3;

        // The proc is its own converter: a call it was the literal block of converted it (see Converter).
        private const int SelfConverterFlag = 4;

        // The proc is a literal block given to a light-frame method (RubyOps.EnterLightMethod), which can only yield to it, and
        // nothing has captured a scope it was called in since: once that call has returned, nothing but the frame that made the
        // proc holds it, and that frame may make it again from it for its next call with the same literal (see TryReuse).
        private const int ReusableFlag = 8;

        // The proc is a literal block that a light-frame Ruby method with a block parameter converted (RubyOps.EnterLightMethodNamingBlock):
        // it stands for that method's frame as a library call's literal block stands for the call's, but a Ruby method that received
        // a block hands a Proc object on, as one whose scope converted it does (see BlockParam.IsLiteralBlock).
        private const int MethodConverterFlag = 16;

        // The light-frame method the proc was given to made its scope, which holds the proc (RubyOps.CreateMethodScopeLazy): while
        // it is set the proc is not reusable, as if ReusableFlag were clear. Unlike a clear ReusableFlag it is lifted again - by
        // that scope's parking (RubyOps.EndPark), which proves that nothing kept the scope - so that the caller's literal stays
        // reusable when its callee's scope is parked (`c.each { }' where `def each; (a..b).each { |i| yield @s[i] }; end').
        // A call that does not park, an exception, any other clear of ReusableFlag leave the proc not reusable, as they did.
        private const int HeldFlag = 32;

        // A method that only passes its named block on (`def each(&b) = @items.each(&b)', JitStub.BlockParameterOnlyPassed) is
        // handing it to a call (RubyOps.HoldPassedBlock): not reusable while set. A receiver known to keep nothing - a light frame
        // that only yields, a [BlockNotKept] library method, another method that only passes it on - lifts it as it takes the
        // block (ConfirmPass); any other receiver leaves it, and the passing method then clears ReusableFlag for good once the
        // call returns (RubyOps.EndPassedBlock). An exception out of the call leaves it set: not reusable.
        private const int PassHeldFlag = 64;
        private const int ReusableMask = ReusableFlag | HeldFlag | PassHeldFlag;

        /// <summary>IR_PASSED_BLOCKS=0: a method's named block is converted for good, as it was, even if the method only passes it on.</summary>
        internal static readonly bool PassedBlocksEnabled = Environment.GetEnvironmentVariable("IR_PASSED_BLOCKS") != "0";

        /// <summary>IR_SCOPE_HELD_BLOCKS=0: a light-frame method's scope clears its block's ReusableFlag for good, as it did.</summary>
        internal static readonly bool ScopeHeldBlocksEnabled = Environment.GetEnvironmentVariable("IR_SCOPE_HELD_BLOCKS") != "0";

        /// <summary>
        /// The state few procs have, out of line: a Proc is allocated for every call with a literal block.
        /// </summary>
        private sealed class RareState {
            public RubyLambdaMethodInfo Method;
            public RefinementActivation RefinementOverride;
            public string SymbolName;
            public bool IsIsolated;
            public string CalleeName;
            // the literals of the eval whose text this Proc's block is written in (IronRuby.Runtime.EvalLiterals)
            public EvalLiterals EvalLiterals;
        }

        private RareState _rare;

        private RareState/*!*/ Rare {
            get { return _rare ?? (_rare = new RareState()); }
        }

        /// <summary>
        /// The frame that converted this block to a proc. No field of its own: a proc is only ever active as a
        /// frame (RuntimeFlowControl) while it is its own converter, so the base class's field holds any other
        /// converter, and SelfConverterFlag says the converter is this proc - active or not.
        /// </summary>
        internal RuntimeFlowControl Converter {
            get {
                var converter = _activeFlowControlScope;
                return (converter != null) ? converter : ((_kind & SelfConverterFlag) != 0) ? this : null;
            }
            set {
                if (value == this) {
                    _kind |= SelfConverterFlag;
                } else {
                    _kind &= ~SelfConverterFlag;
                    _activeFlowControlScope = value;
                }
            }
        }

        /// <summary>
        /// The call this literal block is passed to converts it: the proc becomes that call's active frame.
        /// </summary>
        internal void ConvertAsFrame() {
            _kind = (int)ProcKind.Proc | SelfConverterFlag;
            _activeFlowControlScope = this;
        }

        /// <summary>
        /// ConvertAsFrame of a literal block for a light-frame method, which marks it reusable (see ReusableFlag) if its
        /// literal allows that (BlockDispatcher.ReusesProc) and no TracePoint listens, which could hand out a scope it runs in.
        /// </summary>
        internal void ConvertAsLightFrame() {
            _kind = ((_dispatcher.ReusesProc && TracePoint.ActiveEvents == 0)
                ? (int)ProcKind.Proc | SelfConverterFlag | ReusableFlag
                : (int)ProcKind.Proc | SelfConverterFlag) | (_kind & HeldFlag);
            _activeFlowControlScope = this;
        }

        /// <summary>
        /// A literal block given to a method whose typed body ignored it and has returned (JitRuntime.IgnoredBlock): what
        /// ConvertAsLightFrame and the light frame's exit (LeaveMethodFrame) leave, without the frame - nothing ran it, so no scope
        /// it ran in was captured, and nothing holds it but the frame that made it.
        /// </summary>
        internal void MarkIgnored() {
            if (IgnoredBlocksEnabled) {
                _kind = ((_dispatcher.ReusesProc && TracePoint.ActiveEvents == 0)
                    ? (int)ProcKind.Proc | SelfConverterFlag | ReusableFlag
                    : (int)ProcKind.Proc | SelfConverterFlag) | (_kind & HeldFlag);
            }
        }

        /// <summary>IR_IGNORED_BLOCKS=0: a literal block a typed body ignored stays unconverted, not reusable, as it was.</summary>
        internal static readonly bool IgnoredBlocksEnabled = Environment.GetEnvironmentVariable("IR_IGNORED_BLOCKS") != "0";

        /// <summary>
        /// ConvertAsFrame of a literal block for a light-frame method that names it (`def m(&amp;b)'): see MethodConverterFlag.
        /// </summary>
        internal void ConvertAsMethodFrame() {
            _kind = (int)ProcKind.Proc | SelfConverterFlag | MethodConverterFlag;
            _activeFlowControlScope = this;
        }

        /// <summary>
        /// ConvertAsMethodFrame of a literal block for a light-frame method that only passes it on (RubyOps.EnterLightMethodPassingBlock):
        /// reusable as a light frame's literal is (ConvertAsLightFrame) unless a call it is passed to may keep it (PassHeldFlag).
        /// </summary>
        internal void ConvertAsPassingMethodFrame() {
            _kind = ((_dispatcher.ReusesProc && TracePoint.ActiveEvents == 0)
                ? (int)ProcKind.Proc | SelfConverterFlag | MethodConverterFlag | ReusableFlag
                : (int)ProcKind.Proc | SelfConverterFlag | MethodConverterFlag) | (_kind & HeldFlag);
            _activeFlowControlScope = this;
        }

        /// <summary>The block is being passed to a call by a method that only passes it on (see PassHeldFlag).</summary>
        internal void HoldForPass() {
            _kind |= PassHeldFlag;
        }

        /// <summary>The receiver of a passed block keeps nothing (see PassHeldFlag).</summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal void ConfirmPass() {
            _kind &= ~PassHeldFlag;
        }

        /// <summary>The call a passed block was given to returned: if its receiver did not confirm the pass, it may keep the block.</summary>
        internal void EndPass() {
            if ((_kind & PassHeldFlag) != 0) {
                _kind &= ~(PassHeldFlag | ReusableFlag);
            }
        }

        /// <summary>
        /// True if a Ruby method's light frame converted this proc (ConvertAsMethodFrame), rather than a library method's call.
        /// </summary>
        internal bool IsMethodConverted {
            get { return (_kind & MethodConverterFlag) != 0; }
        }

        /// <summary>
        /// A scope the proc was called in was captured (RubyScope.MarkCaptured), or a light-frame method made its scope: the proc
        /// may be reachable from there, and is not made again.
        /// </summary>
        internal void ClearReusable() {
            _kind &= ~ReusableFlag;
        }

        // RubyModule.GlobalMethodVersion + 1 when RubyOps.CheckCalledBlock last found this Proc's #call the built-in one; 0 never
        internal int CalledCheckVersion;

        /// <summary>
        /// The scope of the light-frame method this proc was given to was made, and holds it (see HeldFlag): ClearReusable until
        /// <see cref="ReleaseHold"/>.
        /// </summary>
        internal void HoldForScope() {
            if (ScopeHeldBlocksEnabled) {
                _kind |= HeldFlag;
            } else {
                _kind &= ~ReusableFlag;
            }
        }

        /// <summary>The scope that held this proc is being parked: nothing kept it (see HeldFlag).</summary>
        internal void ReleaseHold() {
            _kind &= ~HeldFlag;
        }

        /// <summary>
        /// A literal block a method's scope converted (RubyMethodScope.InitializeMethodRfc, the scope its frame): reusable if its
        /// literal allows it, and held by the scope (see HeldFlag).
        /// </summary>
        internal void HoldForMethodScope() {
            if (ScopeHeldBlocksEnabled && _dispatcher.ReusesProc && TracePoint.ActiveEvents == 0) {
                _kind |= ReusableFlag | HeldFlag;
            }
        }

        /// <summary>
        /// ReleaseHold by the method scope that is being parked, which may be the proc's frame (HoldForMethodScope): that call has
        /// returned, and the proc is inactive again.
        /// </summary>
        internal void ReleaseHold(RubyScope/*!*/ scope) {
            _kind &= ~HeldFlag;
            if (_activeFlowControlScope == scope) {
                _activeFlowControlScope = null;
            }
        }

        internal bool IsReusable {
            get { return (_kind & ReusableMask) == ReusableFlag; }
        }

        /// <summary>
        /// TryReuse would succeed: nothing but the frame that made the proc holds it (see RubyOps.ParkMethodScope).
        /// </summary>
        internal bool IsReusableAndInactive {
            get { return (_kind & ReusableMask) == ReusableFlag && _activeFlowControlScope == null; }
        }

        /// <summary>
        /// A Proc parked with its method scope (RubyOps.ParkMethodScope), made again for another call of the method: the self
        /// of that call, and no BlockParam of the last one if that ran on another thread (a BlockParam carries its thread).
        /// </summary>
        internal void ReuseParked(object self, bool otherThread) {
            _self = self;
            if (otherThread) {
                YieldBlockParam = null;
            }
        }

        /// <summary>
        /// The end of the call a parked Proc belonged to: nothing it keeps for the next call may hold that call's objects -
        /// its self, and the block scope (with self and locals) or break target a BlockParam of it keeps.
        /// </summary>
        internal void ClearForPark() {
            _self = null;
            YieldBlockParam?.ClearForPark();
            CallBlockParam = null;
        }

        // The BlockParam the light-frame method yields to a reusable proc through (RubyOps.ReuseBfcForYield), or the one a
        // [BlockNotKept] library method was given it with (RubyOps.CreateBfcForBlockNotKept).
        internal BlockParam YieldBlockParam;

        // The BlockParam of the last Proc#call of this proc, or of the last yield to it from a block, that finished normally and
        // whose scope nothing captured, for the next such call to take (RubyOps.TakeBfcForProcCall, TakeBfcForBlockYield); null
        // while a call has it, so a recursive call or one on another thread makes its own.
        internal BlockParam CallBlockParam;

        /// <summary>
        /// The proc made again as a fresh literal block, if the light-frame call it was given to has returned and nothing else
        /// got hold of it (see ReusableFlag): it is the block of the next call the frame makes with the same literal, which
        /// saves an allocation per call - nothing can tell the two procs apart, as nothing kept the first one.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal bool TryReuse() {
            if ((_kind & ReusableMask) == ReusableFlag && _activeFlowControlScope == null) {
                _kind = (int)ProcKind.Block;
                return true;
            }
            return false;
        }

        public ProcKind Kind {
            get { return (ProcKind)(_kind & KindMask); }
            // friend: RuntimeFlowControl
            internal set { _kind = (_kind & ~KindMask) | (int)value; }
        }

        internal RubyLambdaMethodInfo Method {
            get { var r = _rare; return (r != null) ? r.Method : null; }
        }

        public BlockDispatcher/*!*/ Dispatcher {
            get { return _dispatcher; }
        }

        public object Self {
            get { return _self; }
        }

        public RubyScope/*!*/ LocalScope {
            get { return _scope; }
        }

        /// <summary>
        /// Set while Module#refine runs this block: the refinements the block body sees, instead of the
        /// ones its defining scope sees.  A refine block implicitly activates the refinements of the module
        /// it is being defined in, and only for the duration of the block - which is a lexical extent that
        /// exists only at runtime, so it rides on the Proc rather than on a scope object.
        /// </summary>
        internal RefinementActivation RefinementOverride {
            get { var r = _rare; return (r != null) ? r.RefinementOverride : null; }
            set { if (value != null || _rare != null) { Rare.RefinementOverride = value; } }
        }

        /// <summary>
        /// The symbol this proc came from, for a proc Symbol#to_proc built; null otherwise.
        /// Proc#to_s prints it as "(&amp;:name)".
        /// </summary>
        public string SymbolName {
            get { var r = _rare; return (r != null) ? r.SymbolName : null; }
            internal set { if (value != null || _rare != null) { Rare.SymbolName = value; } }
        }

        /// <summary>
        /// The name a method define_method made is called by when it is not the method's own (an alias), for
        /// __callee__; null otherwise. Only on the copy of the method's lambda that such a call runs
        /// (RubyLambdaMethodInfo.GetLambdaFor).
        /// </summary>
        internal string CalleeName {
            get { var r = _rare; return (r != null) ? r.CalleeName : null; }
            set { if (value != null || _rare != null) { Rare.CalleeName = value; } }
        }

        /// <summary>
        /// The proc is isolated from the scopes around it, as CRuby isolates the block of Ractor.new
        /// and a shareable proc: code it evals cannot reach their locals, and it has no binding.
        /// </summary>
        public bool IsIsolated {
            get { var r = _rare; return r != null && r.IsIsolated; }
            set { if (value || _rare != null) { Rare.IsIsolated = value; } }
        }

        /// <summary>
        /// The literals of the eval whose text this Proc's block is written in, which its block's code reads its regexp and
        /// range literals from (RubyOps.GetBlockEvalLiterals); null for any other block. A copy of the Proc keeps them.
        /// </summary>
        internal EvalLiterals EvalLiterals {
            get { var r = _rare; return (r != null) ? r.EvalLiterals : null; }
            set { if (value != null || _rare != null) { Rare.EvalLiterals = value; } }
        }

        public string SourcePath {
            get { return _dispatcher.SourcePath; }
        }

        public int SourceLine {
            get { return _dispatcher.SourceLine; }
        }

        #region Construction, Conversion

        internal Proc(ProcKind kind, object self, RubyScope/*!*/ scope, BlockDispatcher/*!*/ dispatcher) {
            Assert.NotNull(scope, dispatcher);
            Debug.Assert(dispatcher.Method != null);
            _kind = (int)kind;
            _self = self;
            _scope = scope;
            _dispatcher = dispatcher;
            // (no RubyScope.MarkCaptured here: a literal block makes a Proc over its enclosing scope on every
            // call, and a block with a nested block literal never reuses its scope - see BlockDefinition; the
            // nested literal's Proc keeps the enclosing Procs from being made again: RubyOps.KeepEnclosingProcs)
        }

        protected Proc(Proc/*!*/ proc)
            : this(proc.Kind, proc.Self, proc.LocalScope, proc.Dispatcher) {
            Converter = proc.Converter;
            IsIsolated = proc.IsIsolated;
            SymbolName = proc.SymbolName;
            EvalLiterals = proc.EvalLiterals;
        }

        /// <summary>
        /// A copy of the proc whose body runs with <paramref name="self"/> as self (Ractor.shareable_proc,
        /// Ractor.shareable_lambda); a lambda if <paramref name="lambda"/> is set.
        /// </summary>
        public Proc/*!*/ CopyWithSelf(object self, bool lambda) {
            var result = new Proc(lambda ? ProcKind.Lambda : Kind, self, _scope, _dispatcher);
            result.Converter = Converter;
            result.SymbolName = SymbolName;
            result.IsIsolated = true;
            result.EvalLiterals = EvalLiterals;
            return result;
        }

        /// <summary>
        /// Creates a copy of the proc that has the same target, context and self object as this block.
        /// </summary>
        public Proc/*!*/ Create(Proc/*!*/ proc) {
            return new Proc(proc);
        }

        /// <summary>
        /// Creates a lambda Proc that has the same target, context and self object as this block.
        /// Doesn't preserve the class of the Proc.
        /// </summary>
        public Proc/*!*/ ToLambda(RubyLambdaMethodInfo method) {
            Proc result = new Proc(this);
            result.Kind = ProcKind.Lambda;
            if (method != null) {
                result.Rare.Method = method;
            }
            return result;
        }

        /// <summary>
        /// Creates a copy of the proc that has the same target, context, self object as this instance.
        /// Doesn't copy instance data.
        /// Preserves the class of the Proc.
        /// </summary>
        public virtual Proc/*!*/ Copy() {
            return new Proc(this);
        }

        // Proc doesn't have "initialize_copy", it's entirely initialized in dup:
        object IDuplicable.Duplicate(RubyContext/*!*/ context, bool copySingletonMembers) {
            var result = Copy();
            context.CopyInstanceData(this, result, copySingletonMembers);
            return result;
        }

        public static RubyLambdaMethodInfo/*!*/ ToLambdaMethodInfo(Proc/*!*/ block, string/*!*/ definitionName, RubyMethodVisibility visibility,
            RubyModule/*!*/ owner) {
            return new RubyLambdaMethodInfo(block, definitionName, (RubyMemberFlags)visibility, owner);
        }

        #endregion

        #region Dynamic Operations: Invoke

        internal void BuildInvoke(MetaObjectBuilder/*!*/ metaBuilder, CallArguments/*!*/ args) {
            Assert.NotNull(metaBuilder, args);

            var convertedTarget = AstUtils.Convert(args.TargetExpression, typeof(Proc));

            // test for target type:
            metaBuilder.AddTypeRestriction(args.Target.GetType(), args.TargetExpression);

            BuildCall(
                metaBuilder,
                convertedTarget,                       // proc object  
                Methods.GetProcSelf.OpCall(convertedTarget),  // self captured by the block closure
                args
            );
        }

        /// <summary>
        /// From control flow perspective it "calls" the proc.
        /// </summary>
        internal static void BuildCall(
            MetaObjectBuilder/*!*/ metaBuilder,
            Expression/*!*/ procExpression,     // proc object
            Expression/*!*/ selfExpression,     // self passed to the proc
            CallArguments/*!*/ args             // user arguments passed to the proc
        ) {
            var bfcVariable = metaBuilder.GetTemporary(typeof(BlockParam), "#bfc");
            var resultVariable = metaBuilder.GetTemporary(typeof(object), "#result");
            ParameterExpression unwinder;

            // A splat from a ruby2_keywords method (or a symbol proc) ends with its keywords as a marked Hash, which are
            // keywords again for the method a define_method block makes, as for a def (RubyCallFlags.HasRuby2KeywordsSplat).
            var splatted = args.GetSplattedArgumentExpression();
            if (splatted != null && args.Signature.HasRuby2KeywordsSplat) {
                splatted = Methods.SplatRuby2Keywords.OpCall(AstUtils.Convert(splatted, typeof(System.Collections.IList)));
            }

            metaBuilder.Result = Ast.Block(
                Ast.Assign(bfcVariable, Methods.CreateBfcForProcCall.OpCall(AstUtils.Convert(procExpression, typeof(Proc)))),
                AstUtils.Try(
                    Ast.Assign(resultVariable, Methods.MethodProcCall.OpCall(bfcVariable, 
                        AstFactory.YieldExpression(
                            args.RubyContext,
                            args.GetSimpleArgumentExpressions(),
                            splatted,
                            args.GetRhsArgumentExpression(),
                            args.GetBlockExpression(),
                            bfcVariable,
                            selfExpression
                        )
                    ))
                // only a LambdaUnwinder can be the one (IsLambdaUnwinderTarget): every other exception goes by without
                // being caught - a lowered filter is a catch, and catching each exception at every lambda call it passed
                // cost a deep recursion's SystemStackError time in proportion to the square of its depth (#128)
                ).Filter(unwinder = Ast.Parameter(typeof(LambdaUnwinder), "#u"), Methods.IsLambdaUnwinderTarget.OpCall(bfcVariable, unwinder),
                    // a return in a block nested in the lambda:
                    Ast.Assign(resultVariable, Methods.GetLambdaUnwinderReturnValue.OpCall(unwinder))
                ).Finally(
                    Methods.LeaveProcCall.OpCall(bfcVariable)
                ),
                resultVariable
            );
        }

        #endregion

        #region Call // TODO: generate

        // Call overloads don't check parameter count, this is done by Proc#call.

        public object Call(Proc procArg) {
            var blockParam = RubyOps.TakeBfcForProcCall(this);
            object result;
            try {
                result = RubyOps.MethodProcCall(blockParam, RubyOps.Yield0(procArg, _self, blockParam));
            } catch (LambdaUnwinder unwinder) when (unwinder.Target == blockParam) {
                return unwinder.ReturnValue;
            } finally {
                blockParam.IsActiveLambdaCall = false;
            }
            RubyOps.ReturnBfcForProcCall(blockParam);
            return result;
        }

        public object Call(Proc procArg, object arg1) {
            var blockParam = RubyOps.TakeBfcForProcCall(this);
            object result;
            try {
                // lambda calls are weird:
                var r = (Kind == ProcKind.Lambda) ?
                    RubyOps.YieldNoAutoSplat1(arg1, procArg, _self, blockParam) :
                    RubyOps.Yield1(arg1, procArg, _self, blockParam);

                result = RubyOps.MethodProcCall(blockParam, r);
            } catch (LambdaUnwinder unwinder) when (unwinder.Target == blockParam) {
                return unwinder.ReturnValue;
            } finally {
                blockParam.IsActiveLambdaCall = false;
            }
            RubyOps.ReturnBfcForProcCall(blockParam);
            return result;
        }

        public object Call(Proc procArg, object arg1, object arg2) {
            var blockParam = RubyOps.TakeBfcForProcCall(this);
            object result;
            try {
                result = RubyOps.MethodProcCall(blockParam, RubyOps.Yield2(arg1, arg2, procArg, _self, blockParam));
            } catch (LambdaUnwinder unwinder) when (unwinder.Target == blockParam) {
                return unwinder.ReturnValue;
            } finally {
                blockParam.IsActiveLambdaCall = false;
            }
            RubyOps.ReturnBfcForProcCall(blockParam);
            return result;
        }

        public object Call(Proc procArg, object arg1, object arg2, object arg3) {
            var blockParam = RubyOps.TakeBfcForProcCall(this);
            object result;
            try {
                result = RubyOps.MethodProcCall(blockParam, RubyOps.Yield3(arg1, arg2, arg3, procArg, _self, blockParam));
            } catch (LambdaUnwinder unwinder) when (unwinder.Target == blockParam) {
                return unwinder.ReturnValue;
            } finally {
                blockParam.IsActiveLambdaCall = false;
            }
            RubyOps.ReturnBfcForProcCall(blockParam);
            return result;
        }

        public object Call(Proc procArg, object arg1, object arg2, object arg3, object arg4) {
            var blockParam = RubyOps.TakeBfcForProcCall(this);
            object result;
            try {
                result = RubyOps.MethodProcCall(blockParam, RubyOps.Yield4(arg1, arg2, arg3, arg4, procArg, _self, blockParam));
            } catch (LambdaUnwinder unwinder) when (unwinder.Target == blockParam) {
                return unwinder.ReturnValue;
            } finally {
                blockParam.IsActiveLambdaCall = false;
            }
            RubyOps.ReturnBfcForProcCall(blockParam);
            return result;
        }

        public object Call(Proc procArg, params object[]/*!*/ args) {
            switch (args.Length) {
                case 0: return Call(procArg);
                case 1: return Call(procArg, args[0]);
                case 2: return Call(procArg, args[0], args[1]);
                case 3: return Call(procArg, args[0], args[1], args[2]);
                case 4: return Call(procArg, args[0], args[1], args[2], args[3]);
            }

            var blockParam = RubyOps.TakeBfcForProcCall(this);
            object result;
            try {
                result = RubyOps.MethodProcCall(blockParam, RubyOps.YieldN(args, procArg, _self, blockParam));
            } catch (LambdaUnwinder unwinder) when (unwinder.Target == blockParam) {
                return unwinder.ReturnValue;
            } finally {
                blockParam.IsActiveLambdaCall = false;
            }
            RubyOps.ReturnBfcForProcCall(blockParam);
            return result;
        }

        /// <summary>
        /// Calls the proc as the root of a fiber: like #call, but the block's frame keeps its own $~ and $_ (the fiber's
        /// root svar in MRI), as a thread's block does, instead of sharing the frame it was written in.
        /// </summary>
        public object CallAsRoot(object[]/*!*/ args) {
            var blockParam = RubyOps.CreateBfcForProcCall(this);
            blockParam.IsThreadRoot = true;
            try {
                object result;
                switch (args.Length) {
                    case 0: result = RubyOps.Yield0(null, _self, blockParam); break;
                    // as #call: a lambda does not splat its one argument
                    case 1: result = (Kind == ProcKind.Lambda) ? RubyOps.YieldNoAutoSplat1(args[0], null, _self, blockParam) :
                        RubyOps.Yield1(args[0], null, _self, blockParam); break;
                    case 2: result = RubyOps.Yield2(args[0], args[1], null, _self, blockParam); break;
                    case 3: result = RubyOps.Yield3(args[0], args[1], args[2], null, _self, blockParam); break;
                    case 4: result = RubyOps.Yield4(args[0], args[1], args[2], args[3], null, _self, blockParam); break;
                    default: result = RubyOps.YieldN(args, null, _self, blockParam); break;
                }
                return RubyOps.MethodProcCall(blockParam, result);
            } catch (LambdaUnwinder unwinder) when (unwinder.Target == blockParam) {
                return unwinder.ReturnValue;
            } finally {
                blockParam.IsActiveLambdaCall = false;
            }
        }

        public object CallN(Proc procArg, object[]/*!*/ args) {
            Debug.Assert(args.Length > 4);
            var blockParam = RubyOps.TakeBfcForProcCall(this);
            object result;
            try {
                result = RubyOps.MethodProcCall(blockParam, RubyOps.YieldN(args, procArg, _self, blockParam));
            } catch (LambdaUnwinder unwinder) when (unwinder.Target == blockParam) {
                return unwinder.ReturnValue;
            } finally {
                blockParam.IsActiveLambdaCall = false;
            }
            RubyOps.ReturnBfcForProcCall(blockParam);
            return result;
        }

        #endregion

        #region Block helper methods

        public static Proc/*!*/ Create(RubyContext/*!*/ context, BlockCallTarget1/*!*/ clrMethod) {
            return Create(context, 1, BlockDispatcher.MakeAttributes(BlockSignatureAttributes.None, -1), clrMethod);
        }

        public static Proc/*!*/ Create(RubyContext/*!*/ context, BlockCallTarget2/*!*/ clrMethod) {
            return Create(context, 2, BlockSignatureAttributes.None, clrMethod);
        }

        public static Proc/*!*/ Create(RubyContext/*!*/ context, BlockCallTarget3/*!*/ clrMethod) {
            return Create(context, 3, BlockSignatureAttributes.None, clrMethod);
        }

        public static Proc/*!*/ Create(RubyContext/*!*/ context, int parameterCount, BlockCallTargetUnsplatN/*!*/ clrMethod) {
            return Create(context, parameterCount, BlockSignatureAttributes.HasUnsplatParameter, clrMethod);
        }

        public static Proc/*!*/ Create(RubyContext/*!*/ context, int parameterCount, BlockSignatureAttributes signatureAttributes, Delegate/*!*/ clrMethod) {
            // scope is used to get to the execution context:
            return new Proc(ProcKind.Block, null, context.EmptyScope,
                BlockDispatcher.Create(parameterCount, signatureAttributes, null, 0).SetMethod(clrMethod)
            );
        }

        /// <summary>
        /// Creates a proc that invokes a method of given name.
        /// <code>
        /// Proc.new do |*args| 
        ///   raise ArgumentException if args.size == 0
        ///   obj.methodName(args.delete_at(0), args) 
        /// end
        /// </code>
        /// </summary>
        // IR_SYMBOL_PROC_SITES=0: a Proc made by Symbol#to_proc calls the method through a splat for any number of arguments, as before
        private static readonly bool SymbolProcSitesEnabled = Environment.GetEnvironmentVariable("IR_SYMBOL_PROC_SITES") != "0";

        public static Proc/*!*/ CreateMethodInvoker(RubyScope/*!*/ scope, string/*!*/ methodName) {
            ContractUtils.RequiresNotNull(scope, "scope");

            // TODO: 
            // This should pass a proc parameter (use BlockDispatcherUnsplatProcN).
            // MRI 1.9.2 doesn't do so though (see http://redmine.ruby-lang.org/issues/show/3792).

            // the block a symbol proc is called with goes on to the method it invokes:
            // [1, 2].map(&:foo) { ... } passes the block through to #foo. Keywords too: the proc keeps them in its rest list as a
            // marked hash (Ruby2Keywords, below), which this site makes keywords again, as a Ruby splat site does - the one site
            // a library method makes that does (RubyCallFlags.HasRuby2KeywordsSplat).
            var site = CallSite<Func<CallSite, object, object, Proc, object, object>>.Create(
                RubyCallAction.Make(
                    scope.RubyContext, methodName,
                    new RubyCallSignature(0, RubyCallFlags.HasScope | RubyCallFlags.HasSplattedArgument | RubyCallFlags.HasBlock |
                        RubyCallFlags.HasRuby2KeywordsSplat)
                )
            );

            var block = new BlockCallTargetUnsplatProcN((blockParam, self, args, unsplat, procArg) => {
                Debug.Assert(args.Length == 0);
                if (unsplat.Count == 0) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("no receiver given"));
                }
                object target = unsplat[0];
                if (unsplat.Count == 1 && !unsplat.IsLastItemPositional && target is Hash keywords && keywords.IsRuby2KeywordsHash) {
                    // the keywords the proc was called with, and no other argument: the receiver, which takes them as a plain
                    // Hash, as MRI's symbol proc hands its keyword hash on (BlockDispatcherSymbol does the same). The rest list
                    // holds a marked copy of its own (RubyOps.NormalizePassedOnRestArgument); a ruby2_keywords hash given as a
                    // positional argument is the caller's (IsLastItemPositional), and stays marked.
                    keywords.IsRuby2KeywordsHash = false;
                }
                unsplat.RemoveAt(0);
                return site.Target(site, scope, target, procArg, unsplat);
            });

            var attributes = BlockDispatcher.MakeAttributes(
                BlockSignatureAttributes.HasUnsplatParameter | BlockSignatureAttributes.HasProcParameter, -1);
            BlockDispatcher procDispatcher = new BlockDispatcherUnsplatProcN(0, attributes, null, 0);
            procDispatcher.SetMethod(block);
            procDispatcher.ParameterSignature = SymbolProcSignature;
            // keywords given to the proc are the method's: the rest list keeps them marked, and the splat passes them on
            procDispatcher.Ruby2Keywords = true;
            // and a ruby2_keywords hash given as a positional argument stays one, as MRI's C function passes it
            procDispatcher.PassesArgumentsOn = true;
            // calls with one to three arguments go to sites of their own, with no argument array (BlockDispatcherSymbol); the
            // others to the dispatcher above, which keeps its own settings
            if (SymbolProcSitesEnabled) {
                procDispatcher = new BlockDispatcherSymbol(procDispatcher, methodName, scope, attributes);
                procDispatcher.ParameterSignature = SymbolProcSignature;
                procDispatcher.Ruby2Keywords = true;
                procDispatcher.PassesArgumentsOn = true;
            }

            // MRI's symbol proc is a lambda: it reports #lambda? true, arity -2 and
            // [[:req], [:rest]] for #parameters
            scope.MarkCaptured();
            return new Proc(ProcKind.Lambda, scope.SelfObject, scope, procDispatcher) { SymbolName = methodName };
        }

        /// <summary>
        /// A proc with no Ruby source behind it. MRI's Proc#curry, Proc#>> and Proc#<< all answer
        /// with one of these: it takes *args, so it reports [[:rest]] and arity -1, it has no
        /// #source_location, and there is no scope for it to hand out as a #binding.
        /// </summary>
        public static Proc/*!*/ CreateNative(RubyContext/*!*/ context, ProcKind kind,
            Func<BlockParam, object, object[], RubyArray, Proc, object>/*!*/ body) {

            // the proc parameter matters: without one, a block passed to the composed or curried
            // proc cannot be handed on to the proc underneath it
            var result = Create(context, 0, BlockDispatcher.MakeAttributes(
                BlockSignatureAttributes.HasUnsplatParameter | BlockSignatureAttributes.HasProcParameter, -1), body);
            result.Kind = kind;
            result.Dispatcher.ParameterSignature = NativeProcSignature;
            // Keywords the proc is called with reach the body as a marked Hash, which the body can
            // pass on as keywords (RubyOps.RestoreRuby2Keywords), as MRI's C procs pass the
            // keywords they were called with on (RB_PASS_CALLED_KEYWORDS).
            result.Dispatcher.Ruby2Keywords = true;
            return result;
        }

        /// <summary>
        /// Whether a Ruby block is behind the proc, as behind MRI's block_type_iseq: not for a symbol proc, a proc made in C#
        /// (curry, composition) or one made by Method#to_proc. Every compiled block has a parameter signature.
        /// </summary>
        public bool IsDefinedInRuby {
            get {
                var signature = Dispatcher.ParameterSignature;
                return signature != null && !Dispatcher.WrapsMethod && SymbolName == null &&
                    !ReferenceEquals(signature, NativeProcSignature) && !ReferenceEquals(signature, SymbolProcSignature);
            }
        }

        private static readonly RubyParameterSignature/*!*/ NativeProcSignature = new RubyParameterSignature(
            new[] { new RubyParameterSignature.Parameter("rest", null) },
            0, 0, 0, true, 0, false, false
        );

        private static readonly RubyParameterSignature/*!*/ SymbolProcSignature = new RubyParameterSignature(
            new[] {
                new RubyParameterSignature.Parameter("req", null),
                new RubyParameterSignature.Parameter("rest", null)
            },
            1, 0, 0, true, 0, false, false
        );

        #endregion

        public override string/*!*/ ToString() {
            return String.Format("{0}: {1}:{2}", Kind, SourcePath ?? "(unknown)", SourceLine);
        }
    }
}
