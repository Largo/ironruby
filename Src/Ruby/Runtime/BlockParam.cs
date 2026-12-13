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

using MSA = System.Linq.Expressions;

using System;
using System.Diagnostics;
using System.Reflection;
using Microsoft.Scripting.Runtime;
using Microsoft.Scripting.Utils;
using IronRuby.Builtins;
using IronRuby.Runtime.Calls;
using AstFactory = IronRuby.Compiler.Ast.AstFactory;
using AstUtils = Microsoft.Scripting.Ast.Utils;
using IronRuby.Compiler.Generation;
using System.Dynamic;

namespace IronRuby.Runtime {
    using Ast = MSA.Expression;
    using System.Collections;
    
    public enum BlockReturnReason {
        Undefined = 0,
        Retry = 1,
        Return = 2,
        Break = 3,
    }

    public sealed class BlockReturnResult {
        internal static BlockReturnResult Retry = new BlockReturnResult();

        internal readonly object ReturnValue;
        internal readonly RuntimeFlowControl TargetFrame; // non-null for return, null for retry

        private BlockReturnResult() {
        }

        internal BlockReturnResult(RuntimeFlowControl/*!*/ targetFrame, object returnValue) {
            Assert.NotNull(targetFrame);
            TargetFrame = targetFrame;
            ReturnValue = returnValue;
        }

        public MethodUnwinder/*!*/ ToUnwinder() {
            return new MethodUnwinder(TargetFrame, ReturnValue);
        }
    }

    public enum BlockCallerKind {
        Yield,
        Call
    }

    internal sealed class MissingBlockParam {
        /// <remarks>
        /// LimitType must be MissingBlockParam (overload resolution, <see cref="RubyParameterBinder.PrepareParametersBinding"/>).
        /// Restriction should be empty: used only for !HasBlock call-sites => the site will never be reused for a call with a block.
        /// </remarks>
        internal sealed class Meta : DynamicMetaObject, IRestrictedMetaObject {
            internal static readonly DynamicMetaObject Instance = new Meta();

            private Meta()
                : base(AstUtils.Constant(null, typeof(MissingBlockParam)), BindingRestrictions.Empty) {
                Debug.Assert(LimitType == typeof(MissingBlockParam));
            }

            public DynamicMetaObject Restrict(Type/*!*/ type) {
                Debug.Assert(type == typeof(BlockParam) || type == typeof(MissingBlockParam));
                return this;
            }
        }

    }

    public sealed partial class BlockParam {
        // -- in --
        private readonly Proc/*!*/ _proc;
        // The small state is packed into bytes, which keeps a BlockParam at 48 bytes: one is allocated for every
        // call of a library method with a block, and for every yield and Proc#call.
        // bit 0: BlockCallerKind.Call; bit 1: the library method call taking this BlockParam is a proc converter;
        // bit 2: instance_eval/instance_exec - definitions go to self's singleton class, made when one needs it.
        internal byte _callerFlags;
        internal const int CallFlag = 1;
        internal const int LibProcConverterFlag = 2;
        private const int LazySingletonFlag = 4;
        // bit 3: a scope the block ran in through this BlockParam was captured (RubyScope.MarkCaptured): it is reachable from
        // there and is not handed to another call (RubyOps.ReturnBfcForProcCall).
        internal const int KeptFlag = 8;

        internal void MarkKept() {
            _callerFlags |= KeptFlag;
        }

        // filled by module_eval: if not null than method definition uses the module
        private RubyModule _methodLookupModule;
        
        // the thread the call taking the block runs on; a break cannot reach that call from another.
        // 0 for a yield or a Proc#call, which run the block on the thread that made the BlockParam.
        private readonly int _threadId;

        // the block is the body of a Thread (see RubyBlockScope.IsClosureScope)
        public bool IsThreadRoot { get; set; }
        
        // -- out --
        // bits 0-1: BlockReturnReason; bits 2-3: the ProcKind of the block that set it;
        // bit 4: a call of the block through this BlockParam has finished (see ParkScope)
        private byte _flow;
        private const int CalledFlag = 16;

        // The break target while ReturnReason is Break. While it is Undefined: null, or the scope of the last
        // call of the block that nothing captured, for the next call through this BlockParam to reuse (see
        // ReusableScope) - no field of its own, a BlockParam is allocated for every call with a block.
        private RuntimeFlowControl _targetFrame;

        internal BlockCallerKind CallerKind { get { return (_callerFlags & CallFlag) != 0 ? BlockCallerKind.Call : BlockCallerKind.Yield; } }

        /// <summary>
        /// The scope ParkScope kept, or null.
        /// </summary>
        internal RubyBlockScope ReusableScope {
            get { return ((_flow & 3) == (int)BlockReturnReason.Undefined) ? (RubyBlockScope)_targetFrame : null; }
        }

        // False if there is no ReusableScope; a quick test for the common case.
        internal bool MayHaveReusableScope {
            get { return _targetFrame != null; }
        }

        // The Proc is parked with its method scope (Proc.ClearForPark): the scope kept for the next call, or the target of a
        // break, belong to the call that ended, and the next call through this BlockParam starts as a first one.
        internal void ClearForPark() {
            _targetFrame = null;
            _flow = 0;
            _methodLookupModule = null;
        }

        // The scope is taken for a call of the block (it was the ReusableScope).
        internal void TakeReusableScope() {
            _targetFrame = null;
        }

        /// <summary>
        /// Keeps the scope of a call of the block that finished normally, for the next call to reuse; not on the
        /// first call through this BlockParam, which most often is the only one (a library method calling its
        /// block once), nor after a break/return/retry, which use the target frame, nor if something captured it.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal bool ParkScope(RubyBlockScope/*!*/ scope) {
            int flow = _flow;
            if (flow == CalledFlag) {
                if (scope.IsCaptured) {
                    return false;
                }
                _targetFrame = scope;
                return true;
            }
            if (flow == 0) {
                _flow = CalledFlag;
            }
            return false;
        }

        // True while a lambda called through Proc#call (or as a define_method body) is running, so
        // a return in a block nested in it can unwind to that call.
        internal bool IsActiveLambdaCall;
        internal ProcKind SourceProcKind { get { return (ProcKind)((_flow >> 2) & 3); } }
        internal BlockReturnReason ReturnReason { get { return (BlockReturnReason)(_flow & 3); } set { _flow = (byte)((_flow & ~3) | (int)value); } }
        internal RuntimeFlowControl TargetFrame { get { return _targetFrame; } }
        internal RubyModule MethodLookupModule { get { return _methodLookupModule; } set { _methodLookupModule = value; } }

        /// <summary>
        /// The block runs as a module body would (module_eval, instance_eval, instance_exec): a `def', `alias' or
        /// `undef' in it goes to <see cref="GetMethodLookupModule"/>.
        /// </summary>
        internal bool IsModuleEval {
            get { return _methodLookupModule != null || (_callerFlags & LazySingletonFlag) != 0; }
        }

        /// <summary>
        /// instance_eval/instance_exec of an object that has no singleton class yet: as in MRI (a singleton cref), the
        /// class is made only when the block defines something into it. Making it up front gave every receiver - each
        /// relation an ActiveRecord scope is evaluated on, each controller a callback runs on - a class of its own,
        /// which every call site the object then reached had to bind afresh, and which #clone copied.
        /// </summary>
        internal void SetLazySingletonMethodLookup() {
            _methodLookupModule = null;
            _callerFlags |= LazySingletonFlag;
        }

        /// <summary>
        /// The module a definition in the block goes to; <paramref name="self"/> is the block's self, whose singleton
        /// class it is when the block was instance_eval'd.
        /// </summary>
        internal RubyModule GetMethodLookupModule(object self) {
            var module = _methodLookupModule;
            if (module == null && (_callerFlags & LazySingletonFlag) != 0) {
                _methodLookupModule = module = RubyContext.GetOrCreateSingletonClass(self);
            }
            return module;
        }
        // Is the library method call taking this BlockParam a proc converter?
        // Used only for BlockParams that are passed to library method calls.
        internal bool IsLibProcConverter { get { return (_callerFlags & LibProcConverterFlag) != 0; } }

        /// <summary>
        /// True if the library method got a literal block rather than a Proc object passed with &amp;:
        /// the block was not a Proc until this call made it one - or until a library method that is
        /// still running and handed it on did (send), which is how MRI passes a block handler through.
        /// A block a Ruby method received has that method's scope as its converter, so a block that
        /// travels through a Ruby method (&amp;b, super) is a Proc object here, as it is in MRI.
        /// </summary>
        public bool IsLiteralBlock {
            get {
                if (IsLibProcConverter) {
                    return true;
                }
                // a call that converted a literal block stands for its frame by that Proc (see CreateRfcForMethod); so does a
                // light-frame Ruby method that names its block, whose block is a Proc object when handed on (Proc.IsMethodConverted).
                // The converter is asked, not this Proc: a copy (dup, clone) has the original as its converter.
                var converter = _proc.Converter as Proc;
                return converter != null && converter.IsActiveMethod && !converter.IsMethodConverted;
            }
        }
        
        public Proc/*!*/ Proc { get { return _proc; } }

        [Emitted]
        public object Self { get { return _proc.Self; } }

        public RubyContext RubyContext {
            get { return _proc.LocalScope.RubyContext; }
        }

        public bool IsMethod {
            get { return _proc.Method != null; }
        }

        internal static PropertyInfo/*!*/ SelfProperty { get { return typeof(BlockParam).GetDeclaredProperty("Self"); } }

        // friend: RubyOps
        internal BlockParam(Proc/*!*/ proc, BlockCallerKind callerKind, bool isLibProcConverter) {
            _threadId = Environment.CurrentManagedThreadId;
            _callerFlags = (byte)((callerKind == BlockCallerKind.Call ? CallFlag : 0) | (isLibProcConverter ? LibProcConverterFlag : 0));
            _proc = proc;
        }

        // A BlockParam that is only ever used on the thread creating it, for the duration of a call:
        // a yield or a Proc#call. There the thread check in Break always passes, so skip it.
        internal BlockParam(Proc/*!*/ proc, BlockCallerKind callerKind) {
            _callerFlags = (byte)(callerKind == BlockCallerKind.Call ? CallFlag : 0);
            _proc = proc;
        }

        // ReuseBfcForYield: the flow-control state is cleared, but the scope the last call kept (see ParkScope) stays.
        /// <summary>
        /// ResetForNextYield for a BlockParam that a [BlockNotKept] library method's next call takes over: the module the
        /// last call evaluated the block in (instance_exec, class_exec) is forgotten too, since the next call may be to a
        /// method that only yields - a literal block at a call site whose receivers differ.
        /// </summary>
        internal void ResetForNextCall() {
            _methodLookupModule = null;
            _callerFlags = (byte)(_callerFlags & ~LazySingletonFlag);
            ResetForNextYield();
        }

        internal void ResetForNextYield() {
            if ((_flow & ~CalledFlag) != 0) {
                _targetFrame = null;
            }
            _flow = CalledFlag;
        }

        internal void SetFlowControl(BlockReturnReason reason, RuntimeFlowControl targetFrame, ProcKind sourceProcKind) {
            Debug.Assert((reason == BlockReturnReason.Break) == (targetFrame != null));

            _flow = (byte)((int)reason | ((int)sourceProcKind << 2));
            _targetFrame = targetFrame;
        }

        internal object GetUnwinderResult(EvalUnwinder/*!*/ unwinder) {
            Debug.Assert(unwinder != null);
            SetFlowControl(unwinder.Reason, unwinder.TargetFrame, unwinder.SourceProcKind);
            return unwinder.ReturnValue;
        }

        #region Library Block Yield Helpers

        /// <summary>
        /// Must be called on the result of RubyOps.Yield. Implements post-yield control flow operation.
        /// </summary>
        /// <remarks>
        /// Used by library methods that take a block. The binder creates an instance of BlockParam holding on RFC if necessary.
        /// A library method that creates a block yet doesn't take one needs to manage RFC on its own.
        /// </remarks>
        internal bool BlockJumped(object returnValue) {
            // the block finished normally (no break/return/retry), which is what nearly every yield does:
            if ((_flow & 3) == (int)BlockReturnReason.Undefined) {
                return false;
            }

            // if this method is a proc converter then the current frame is Proc.Converter, otherwise it is not available:
            return RubyOps.MethodYieldRfc(IsLibProcConverter ? _proc.Converter : null, this, returnValue);
        }

        public bool Returning(object returnValue, out object result) {
            if (ReturnReason == BlockReturnReason.Return) {
                result = ((BlockReturnResult)returnValue).ReturnValue;
                return true;
            }
            result = null;
            return false;
        }

        /// <summary>
        /// Propagates control flow (break/return) from the yielded block to the enclosing block.
        /// </summary>
        public object PropagateFlow(BlockParam/*!*/ yieldedBlock, object returnValue) {
            if (yieldedBlock.ReturnReason == BlockReturnReason.Break) {
                return Break(returnValue);
            } else {
                ReturnReason = yieldedBlock.ReturnReason;
                return returnValue;
            }
        }

        /// <summary>
        /// Breaks from the current block.
        /// </summary>
        public object Break(object returnValue) {
            // break in a lambda returns from the lambda, like return does (see RubyOps.BlockReturn),
            // also when the lambda was passed as a block and yielded to:
            if (_proc.Kind == ProcKind.Lambda) {
                return returnValue;
            }

            // proc whose home frame is gone (e.g. Proc#call on an orphaned block), or one running
            // on another thread than the call it would break out of (Thread.new { break }):
            if (_proc.Converter == null || (_threadId != 0 && _threadId != Environment.CurrentManagedThreadId)
                || (_proc.LocalScope.IsEmpty && !_proc.Converter.IsActiveMethod)) {
                // A block a library method wrote in C# is MRI's C block, which breaks with rb_iter_break: called after
                // that method has returned (Enumerable#first's, kept by an #each that stores its block), it has no
                // frame to break to, and MRI says so as for a break anywhere else outside of one ([ruby-dev:45041]).
                throw new LocalJumpError(_proc.LocalScope.IsEmpty ? "unexpected break" : "break from proc-closure", "break", returnValue);
            }

            // unwind to proc converter:
            SetFlowControl(BlockReturnReason.Break, _proc.Converter, _proc.Kind);
            return returnValue;
        }

        public bool Yield(out object blockResult) {
            return BlockJumped(blockResult = RubyOps.Yield0(null, Self, this));
        }

        public bool Yield(object arg1, out object blockResult) {
            return BlockJumped(blockResult = RubyOps.Yield1(arg1, null, Self, this));
        }

        // An int argument - the counter of times, upto, step, each_index, a Fixnum range - goes
        // through the DLR's cache of boxed small integers rather than a fresh box per iteration:
        // (0...320).each { |x| } would otherwise allocate 320 boxes each time it runs.
        public bool Yield(int arg1, out object blockResult) {
            return BlockJumped(blockResult = RubyOps.Yield1(ScriptingRuntimeHelpers.Int32ToObject(arg1), null, Self, this));
        }

        /// <summary>
        /// Whether the block never sees the arguments it is given: one without parameters (BlockDispatcher0 drops every
        /// argument) that is not a lambda and checks no keywords. An iterator asks once, before its loop, and then yields its
        /// counter unboxed: `n.times { work }' past the small-integer cache made a box per iteration that nothing read
        /// (NBody's harness, 24 bytes per `advance'). IR_UNSEEN_COUNTERS=0 says false.
        /// </summary>
        public bool IgnoresArguments {
            get {
                var proc = _proc;
                return UnseenCountersEnabled && proc.Dispatcher is BlockDispatcher0 && proc.Kind != ProcKind.Lambda &&
                    !proc.Dispatcher.ChecksKeywords;
            }
        }

        internal static readonly bool UnseenCountersEnabled = Environment.GetEnvironmentVariable("IR_UNSEEN_COUNTERS") != "0";

        public bool Yield(object arg1, object arg2, out object blockResult) {
            return BlockJumped(blockResult = RubyOps.Yield2(arg1, arg2, null, Self, this));
        }

        public bool Yield(object arg1, int arg2, out object blockResult) {
            return BlockJumped(blockResult = RubyOps.Yield2(arg1, ScriptingRuntimeHelpers.Int32ToObject(arg2), null, Self, this));
        }

        public bool Yield(object arg1, object arg2, object arg3, out object blockResult) {
            return BlockJumped(blockResult = RubyOps.Yield3(arg1, arg2, arg3, null, Self, this));
        }

        public bool Yield(object arg1, object arg2, object arg3, object arg4, out object blockResult) {
            return BlockJumped(blockResult = RubyOps.Yield4(arg1, arg2, arg3, arg4, null, Self, this));
        }

        public bool Yield(object[]/*!*/ args, out object blockResult) {
            return BlockJumped(blockResult = RubyOps.Yield(args, null, Self, this));
        }

        /// <summary>
        /// MRI's enum_yield (and enum_yield_array), which most of Enumerable yields an element with:
        /// <paramref name="values"/> are the values one yield of #each passed. Several are packed
        /// into an Array and yielded with <see cref="YieldForceBlockArg"/>, so a lambda takes them
        /// apart (each_with_index.select(&amp;->(x, i) { })). A single value is yielded as it is, an
        /// Array included: a lambda that wants two parameters refuses [[1, 2]].find(&amp;->(a, b) { })
        /// with "given 1", as in MRI.
        /// </summary>
        public bool YieldEnumValues(IList/*!*/ values, out object blockResult) {
            switch (values.Count) {
                case 0: return Yield(out blockResult);
                case 1: return Yield(values[0], out blockResult);
                default: return YieldForceBlockArg(values as RubyArray ?? new RubyArray(values), out blockResult);
            }
        }

        /// <summary>
        /// MRI's rb_yield_force_blockarg: the one argument is bound the way a plain block binds it,
        /// a lambda's parameters included - an Array is taken apart, a missing value is nil and an
        /// extra one is dropped, where the lambda would raise ArgumentError. A Symbol's proc
        /// (group_by(&amp;:itself)) takes the argument whole, and a Method's proc is still the method
        /// called with one argument (in MRI both are not blocks the flag can apply to).
        /// </summary>
        public bool YieldForceBlockArg(object arg, out object blockResult) {
            if (_proc.Kind == ProcKind.Lambda && _proc.SymbolName == null && !_proc.Dispatcher.WrapsMethod) {
                return BlockJumped(blockResult = RubyOps.YieldForceBlockArg(arg, null, Self, this));
            }
            return Yield(arg, out blockResult);
        }

        public bool YieldSplat(IList/*!*/ args, out object blockResult) {
            // One value is passed as `yield x` passes it: a lambda takes an Array whole rather than
            // having it auto-splatted into its parameters ({1 => 2}.map(&->(a = nil, *t) { }) gets
            // a = [1, 2], as in MRI).
            if (args.Count == 1) {
                return Yield(args[0], out blockResult);
            }
            return BlockJumped(blockResult = RubyOps.YieldSplat0(args, null, Self, this));
        }

        #endregion

        #region Dynamic Operations

        /// <summary>
        /// "yields" to the proc.
        /// </summary>
        internal void BuildInvoke(MetaObjectBuilder/*!*/ metaBuilder, CallArguments/*!*/ args) {
            Assert.NotNull(metaBuilder, args);
            Debug.Assert(!args.Signature.HasBlock);

            var convertedTarget = AstUtils.Convert(args.TargetExpression, typeof(BlockParam));

            // test for target type:
            metaBuilder.AddTypeRestriction(args.Target.GetType(), args.TargetExpression);

            metaBuilder.Result = AstFactory.YieldExpression(
                args.RubyContext,
                args.GetSimpleArgumentExpressions(),
                args.GetSplattedArgumentExpression(),
                args.GetRhsArgumentExpression(),
                args.GetBlockExpression(),                    
                convertedTarget,                              // block param
                Ast.Property(convertedTarget, SelfProperty)   // self
            );
        }

        #endregion

    }

    #region RubyOps

    public static partial class RubyOps {

        /// <summary>
        /// Yield1 without the lambda's arity check and with a plain block's binding (see
        /// BlockParam.YieldForceBlockArg): the dispatcher takes an Array argument apart for a
        /// block with several parameters, and pads or drops the rest, for a lambda as well.
        /// </summary>
        internal static object YieldForceBlockArg(object arg1, Proc procArg, object self, BlockParam/*!*/ blockParam) {
            object result;
            try {
                result = blockParam.Proc.Dispatcher.Invoke(blockParam, self, procArg, arg1);
            } catch (EvalUnwinder evalUnwinder) {
                result = blockParam.GetUnwinderResult(evalUnwinder);
            }
            return result;
        }

        [Emitted]
        public static bool IsProcConverterTarget(BlockParam/*!*/ bfc, MethodUnwinder/*!*/ unwinder) {
            Debug.Assert(unwinder != null);
            return bfc.IsLibProcConverter && unwinder.TargetFrame == bfc.Proc.Converter;
        }
        
        [Emitted]
        public static BlockParam/*!*/ CreateBfcForYield(Proc proc) {
            if (proc != null) {
                return new BlockParam(proc, BlockCallerKind.Yield);
            } else {
                throw RubyExceptions.NoBlockGiven();
            }
        }

        /// <summary>
        /// A yield site that runs again in the same frame - a loop around `yield` - yields to the same
        /// proc every time, and its BlockParam is only looked at right after each yield returns
        /// (MethodYield/BlockYield), so the site hands the previous one back with its flow-control
        /// state cleared instead of allocating another.
        /// </summary>
        [Emitted]
        public static BlockParam/*!*/ ReuseBfcForYield(BlockParam previous, Proc proc) {
            if (previous != null && previous.Proc == proc) {
                previous.ResetForNextYield();
                return previous;
            }
            // A Proc made again for the next call (Proc.TryReuse) yields through the BlockParam of the last call as well:
            // only the scopes of its calls held that, and none of them was captured, or the Proc would not be reusable.
            if (proc != null && proc.IsReusable) {
                var reused = proc.YieldBlockParam;
                // (one a library method yielded through last time is a proc converter's: not this one's kind)
                if (reused != null && !reused.IsLibProcConverter) {
                    reused.ResetForNextYield();
                    return reused;
                }
                return proc.YieldBlockParam = CreateBfcForYield(proc);
            }
            return CreateBfcForYield(proc);
        }

        /// <summary>
        /// CreateBfcForLibraryMethod for a method that only yields to its block ([BlockNotKept]): a literal block is marked
        /// reusable as for a light-frame method (Proc.ConvertAsLightFrame), and a Proc made again for this call (Proc.TryReuse)
        /// takes the BlockParam of its last call too, with the scope that call parked on it (BlockParam.ParkScope).
        /// </summary>
        [Emitted]
        public static BlockParam/*!*/ CreateBfcForBlockNotKept(Proc/*!*/ proc) {
            Assert.NotNull(proc);
            if (proc.Kind != ProcKind.Block) {
                // a block another method passes on is not kept here either (Proc.PassHeldFlag)
                proc.ConfirmPass();
                return new BlockParam(proc, BlockCallerKind.Yield, false);
            }

            proc.ConvertAsLightFrame();
            if (!proc.IsReusable) {
                return new BlockParam(proc, BlockCallerKind.Yield, true);
            }

            // Only the scopes of the last call held its BlockParam, and none of them was captured, or the Proc would not be
            // reusable; the frame that made the Proc runs on this thread, as that call did.
            var reused = proc.YieldBlockParam;
            if (reused != null && reused.IsLibProcConverter) {
                reused.ResetForNextCall();
                return reused;
            }
            return proc.YieldBlockParam = new BlockParam(proc, BlockCallerKind.Yield, true);
        }

        /// <summary>
        /// CreateBfcForProcCall for Proc#call, which takes the BlockParam of the proc's last call if that finished normally and
        /// nothing captured a scope it ran in (see ReturnBfcForProcCall): its flow-control state is looked at only by the call
        /// that runs through it, so nothing can tell it from a new one - and the scope that call parked on it (ParkScope) is
        /// reused too. The take is atomic: a recursive call, or one on another thread, finds none and makes its own.
        /// Not for a lambda, whose BlockParam a return in a block nested in it unwinds to (IsLambdaUnwinderTarget).
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public static BlockParam/*!*/ TakeBfcForProcCall(Proc/*!*/ proc) {
            if (proc.Kind == ProcKind.Proc && proc.CallBlockParam != null) {
                var reused = System.Threading.Interlocked.Exchange(ref proc.CallBlockParam, null);
                // (one a yield left is of the other kind: dropped)
                if (reused != null && reused.CallerKind == BlockCallerKind.Call) {
                    reused.ResetForNextYield();
                    return reused;
                }
            }
            return CreateBfcForProcCall(proc);
        }

        /// <summary>
        /// A Proc#call that returned normally hands its BlockParam back for the next call to take (TakeBfcForProcCall).
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public static void ReturnBfcForProcCall(BlockParam/*!*/ bfc) {
            var proc = bfc.Proc;
            if ((bfc._callerFlags & BlockParam.KeptFlag) == 0 && proc.Kind == ProcKind.Proc && bfc.ReturnReason == BlockReturnReason.Undefined) {
                proc.CallBlockParam = bfc;
            }
        }

        /// <summary>
        /// The BlockParam of a yield in a block: a block runs once per element of whatever calls it, and its yield made a new
        /// BlockParam every time (`(a..b).each { |i| yield @s[i] }'), as the BlockParam of the last run of the yield is out of
        /// reach. It takes the one the last yield to the proc from a block handed back (ReturnBfcForBlockYield), as Proc#call
        /// does (TakeBfcForProcCall), with the same conditions.
        /// </summary>
        [Emitted]
        public static BlockParam/*!*/ TakeBfcForBlockYield(Proc proc) {
            if (proc != null && proc.CallBlockParam != null && proc.Kind != ProcKind.Lambda) {
                var reused = System.Threading.Interlocked.Exchange(ref proc.CallBlockParam, null);
                // (one a Proc#call left is of the other kind: dropped)
                if (reused != null && reused.CallerKind == BlockCallerKind.Yield) {
                    reused.ResetForNextYield();
                    return reused;
                }
            }
            return CreateBfcForYield(proc);
        }

        /// <summary>
        /// A yield in a block whose block returned normally hands its BlockParam back (TakeBfcForBlockYield); the variable that
        /// held it is cleared with the result, so the block does not use it again once another yield may have taken it.
        /// </summary>
        [Emitted]
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public static BlockParam ReturnBfcForBlockYield(BlockParam/*!*/ bfc) {
            var proc = bfc.Proc;
            if ((bfc._callerFlags & (BlockParam.KeptFlag | BlockParam.CallFlag | BlockParam.LibProcConverterFlag)) == 0 &&
                proc.Kind != ProcKind.Lambda && bfc.ReturnReason == BlockReturnReason.Undefined) {
                proc.CallBlockParam = bfc;
            }
            return null;
        }

        [Emitted]
        public static BlockParam/*!*/ CreateBfcForProcCall(Proc/*!*/ proc) {
            Assert.NotNull(proc);
            return new BlockParam(proc, BlockCallerKind.Call) { IsActiveLambdaCall = proc.Kind == ProcKind.Lambda };
        }
        
        [Emitted]
        public static BlockParam/*!*/ CreateBfcForLibraryMethod(Proc/*!*/ proc) {
            Assert.NotNull(proc);
            bool isProcConverter;

            if (proc.Kind == ProcKind.Block) {
                // the literal block is new for this call: it is the call's flow-control frame (see CreateRfcForMethod)
                proc.ConvertAsFrame();
                isProcConverter = true;
            } else {
                isProcConverter = false;
            }

            return new BlockParam(proc, BlockCallerKind.Yield, isProcConverter);
        }

        [Emitted] 
        public static void LeaveProcConverter(BlockParam/*!*/ bfc) {
            Debug.Assert(bfc.Proc != null);
            if (bfc.IsLibProcConverter) {
                Debug.Assert(bfc.Proc.Converter != null);
                bfc.Proc.Converter.LeaveMethod();
            }
        }
    }

    #endregion
}
