/* ****************************************************************************
 *
 * The literal blocks of core iterators compiled inline in a typed body (IR_JIT_INLINE_BLOCKS=0 turns it off), the
 * runtime's half: which calls qualify, the points of a block's statements, and how a deopt inside the block goes on
 * in generic code (JitCompiler.Iter.cs has the typed half).
 *
 * `n1.downto(0) do |i| ... end' in a method's own statements, with a receiver and an argument that run no code (a
 * local, a literal, self, an instance variable), is run by the method's typed body as a counted loop with the block's
 * statements in it: no Proc, no BlockParam, no frame, no yield. A deopt inside the block hands the rest of the call to
 * the generic body as any deopt of a body that resumes does (JitResumeInterp), at the iterator's statement - with the
 * iteration it had reached as a continuation (JitIterState). The generic body's iterator call takes that continuation
 * (Take) instead of calling the iterator, and runs Continue on the block's Proc: Continue makes the BlockParam the
 * library method would, runs the rest of the interrupted iteration by calling the block with the continuation for it
 * (the block's generic body jumps to the statement the typed body had reached, with its locals put back:
 * BlockDefinition, TakeBlockResume), and then the remaining iterations as the library method runs them. So break,
 * next, return and exceptions in the rest of the work are the generic ones, and a backtrace taken there shows the
 * block's frame and the iterator's ('Integer#downto': Continue's frames are labelled so).
 *
 * The points of a block are the starts of its top-level statements and of the statements of the branches of its
 * conditionals (PointStatements); the generic block has a label at each, which only a continuation jumps to.
 *
 * ***************************************************************************/

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using IronRuby.Builtins;
using IronRuby.Compiler.Ast;
using Microsoft.Scripting.Runtime;
using MSA = System.Linq.Expressions;

namespace IronRuby.Runtime.Jit {

    public enum JitIterKind { Times, UpTo, DownTo, Each, EachIndex, RangeEach }

    /// <summary>A block literal of a call that qualifies (JitIterators.IsCandidate), as its generic body was compiled.</summary>
    internal sealed class JitIterBlock {
        internal readonly JitIterKind Kind;
        // the statements a continuation may start at, by point
        internal readonly List<Expression>/*!*/ Points;
        // the labels of the generic block's statements, by point (null where the transform made none)
        internal readonly MSA.LabelTarget[]/*!*/ Labels;
        // a statement was transformed twice: no point is one place to jump to
        internal bool Broken;
        // the frame name of the generic block (RubyStackTraceBuilder.EncodeMethodName), for a typed body's backtrace
        internal string FrameName;

        internal JitIterBlock(JitIterKind kind, List<Expression>/*!*/ points) {
            Kind = kind;
            Points = points;
            Labels = new MSA.LabelTarget[points.Count];
        }

        /// <summary>The point of <paramref name="statement"/> the generic block can jump to, or -1.</summary>
        internal int PointOf(Expression/*!*/ statement) {
            if (Broken) { return -1; }
            int i = Points.IndexOf(statement);
            return (i >= 0 && Labels[i] != null) ? i : -1;
        }
    }

    /// <summary>Where a typed body that ran a block inline gave up: the iteration, the statement in the block, the block's locals.</summary>
    public sealed class JitIterState {
        internal object Token;
        internal JitIterKind Kind;
        // the Integer or the Array iterated over
        internal object Receiver;
        // the interrupted iteration's counter (times, upto, downto) or index (each, each_index), and the bound (times: n)
        internal long Index, Limit;
        // the block's statement the iteration goes on at (JitIterBlock.Points)
        internal int Point;
        // the block's locals as the typed body had them (parameters included)
        internal string[] Names;
        internal object[] Values;
    }

    public static class JitIterators {
        /// <summary>On with resume in the interpreter; IR_JIT_INLINE_BLOCKS=0 turns it off.</summary>
        internal static readonly bool Enabled = Environment.GetEnvironmentVariable("IR_JIT_INLINE_BLOCKS") != "0";

        private static readonly ConditionalWeakTable<BlockDefinition, JitIterBlock>/*!*/ _blocks =
            new ConditionalWeakTable<BlockDefinition, JitIterBlock>();

        internal static JitIterBlock Find(BlockDefinition/*!*/ block) {
            JitIterBlock result;
            return _blocks.TryGetValue(block, out result) ? result : null;
        }

        internal static void Register(BlockDefinition/*!*/ block, JitIterBlock/*!*/ info) {
            _blocks.AddOrUpdate(block, info);
        }

        /// <summary>The iterator a call with a literal block is, if it is one that may run inline (see the top of the file).</summary>
        internal static bool TryGetKind(MethodCall/*!*/ call, out JitIterKind kind) {
            kind = JitIterKind.Times;
            var block = call.Block as BlockDefinition;
            if (block == null || call.Target == null) { return false; }
            var args = call.Arguments;
            int argc = (args == null) ? 0 : args.Expressions.Length;
            // `(a..b).each', `(a...b).each' (IR_JIT_YIELD: Vector#each's shape): the ends run no code but Integer#+ or #- of one
            // that runs none and an Integer literal, which the typed body runs as the built-in operator or deopts before the loop
            var range = call.Target as RangeExpression;
            if (range != null && call.MethodName == "each" && argc == 0 && JitYields.RangeEach) {
                if (range.GetType() != typeof(RangeExpression) || !IsRangeEnd(range.Begin) || !IsRangeEnd(range.End)) { return false; }
                kind = JitIterKind.RangeEach;
                LocalVariable rangeParameter;
                return IronRuby.Runtime.Osr.BlockLoopInfo.TryGetParameter(block, block.DefinedScope.Depth, out rangeParameter);
            }
            if (!MethodCall.IsSideEffectFree(call.Target)) { return false; }
            switch (call.MethodName) {
                case "times": kind = JitIterKind.Times; if (argc != 0) { return false; } break;
                case "each": kind = JitIterKind.Each; if (argc != 0) { return false; } break;
                case "each_index": kind = JitIterKind.EachIndex; if (argc != 0) { return false; } break;
                case "upto": kind = JitIterKind.UpTo; if (argc != 1) { return false; } break;
                case "downto": kind = JitIterKind.DownTo; if (argc != 1) { return false; } break;
                default: return false;
            }
            if (argc == 1 && (args.Expressions[0] is SplattedArgument || !MethodCall.IsSideEffectFree(args.Expressions[0]))) { return false; }
            LocalVariable parameter;
            return IronRuby.Runtime.Osr.BlockLoopInfo.TryGetParameter(block, block.DefinedScope.Depth, out parameter);
        }

        // an end of a Range literal run inline: what runs no code, or `x + 1' / `x - 1' of it
        internal static bool IsRangeEnd(Expression end) {
            if (end == null) { return false; }
            var literal = end as Literal;
            if (literal != null) { return literal.Value is int; }
            if (MethodCall.IsSideEffectFree(end)) { return true; }
            var call = end as MethodCall;
            if (call == null || call.Block != null || call.Target == null || (call.MethodName != "+" && call.MethodName != "-") ||
                call.Arguments == null || call.Arguments.Expressions.Length != 1) { return false; }
            var operand = call.Arguments.Expressions[0] as Literal;
            return operand != null && operand.Value is int && MethodCall.IsSideEffectFree(call.Target) && !(call.Target is Literal);
        }

        /// <summary>The statements of a block a continuation may start at: its own, and those of its conditionals' branches.</summary>
        internal static List<Expression>/*!*/ PointStatements(BlockDefinition/*!*/ block) {
            var result = new List<Expression>();
            foreach (var list in PointLists(block)) {
                foreach (var statement in list) { result.Add(statement); }
            }
            return result;
        }

        internal static List<Statements>/*!*/ PointLists(BlockDefinition/*!*/ block) {
            var lists = new List<Statements>();
            AddList(lists, block.Body);
            return lists;
        }

        private static void AddList(List<Statements>/*!*/ lists, Statements statements) {
            if (statements == null || statements.Count == 0) { return; }
            lists.Add(statements);
            foreach (var statement in statements) {
                var ifs = statement as IfExpression;
                if (ifs != null) {
                    AddList(lists, ifs.Body);
                    if (ifs.ElseIfClauses != null) {
                        foreach (var clause in ifs.ElseIfClauses) { AddList(lists, clause.Statements); }
                    }
                }
                var unless = statement as UnlessExpression;
                if (unless != null) {
                    AddList(lists, unless.Statements);
                    if (unless.ElseClause != null) { AddList(lists, unless.ElseClause.Statements); }
                }
            }
        }

        /// <summary>The receiver of each or each_index run inline: a plain Array, or a deopt (before the loop: the generic call runs).</summary>
        public static RubyArray/*!*/ GuardArray(object value) {
            var array = value as RubyArray;
            if (array != null && array.GetType() == typeof(RubyArray)) { return array; }
            throw JitRuntime.Deopt();
        }

        // ---- the continuation, from the typed body's handler to the generic iterator call -------------------------------

        /// <summary>
        /// The generic body's iterator call, for its block literal <paramref name="token"/>: <paramref name="continuation"/> if it
        /// is for this call, or null (the call is made as written). The continuation is the frame's own: the handler
        /// (JitResumeInterp.ResumeTyped) hands it to the resumed call's dispatch, which keeps it in a variable of that frame
        /// (ResumeTable.IterContinuation) until the iterator call takes it - so a call of the method that Ruby code makes in
        /// between (a TracePoint's) has none of its own and cannot take it, and none outlives the frame.
        /// </summary>
        public static object Take(object token, object continuation) {
            var state = continuation as JitIterState;
            return (state != null && state.Token == token) ? state : null;
        }

        internal static readonly System.Reflection.MethodInfo/*!*/ TakeMethod = typeof(JitIterators).GetMethod(nameof(Take));
        internal static readonly System.Reflection.MethodInfo/*!*/ ContinueMethod = typeof(JitIterators).GetMethod(nameof(Continue));
        internal static readonly System.Reflection.MethodInfo/*!*/ TakeBlockResumeMethod = typeof(JitIterators).GetMethod(nameof(TakeBlockResume));
        internal static readonly System.Reflection.MethodInfo/*!*/ PointMethod = typeof(JitIterators).GetMethod(nameof(Point));
        internal static readonly System.Reflection.MethodInfo/*!*/ HasLocalMethod = typeof(JitIterators).GetMethod(nameof(HasLocal));
        internal static readonly System.Reflection.MethodInfo/*!*/ LocalMethod = typeof(JitIterators).GetMethod(nameof(Local));

        /// <summary>The rest of an iterator call a typed body gave up in: what the library method would answer.</summary>
        public static object Continue(object state, Proc/*!*/ block) {
            var s = (JitIterState)state;
            switch (s.Kind) {
                case JitIterKind.Times: return ContinueTimes(s, block);
                case JitIterKind.UpTo: return ContinueUpTo(s, block);
                case JitIterKind.DownTo: return ContinueDownTo(s, block);
                case JitIterKind.Each: return ContinueEach(s, block);
                case JitIterKind.RangeEach: return ContinueRangeEach(s, block);
                default: return ContinueEachIndex(s, block);
            }
        }

        // The rest of the interrupted iteration: the block called with the continuation for it (TakeBlockResume).
        private static bool ResumeIteration(BlockParam/*!*/ bfc, JitIterState/*!*/ s, object argument, out object result) {
            _resumeBfc = bfc;
            _resumeState = s;
            Interlocked.Increment(ref _blockResumes);
            try {
                return bfc.Yield(argument, out result);
            } finally {
                // (taken by the block's entry; cleared here if the block never got there)
                _resumeBfc = null;
                _resumeState = null;
                Interlocked.Decrement(ref _blockResumes);
            }
        }

        [RubyStackTraceLabel("Integer#times")]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static object ContinueTimes(JitIterState/*!*/ s, Proc/*!*/ block) {
            var bfc = RubyOps.CreateBfcForBlockNotKept(block);
            try {
                int n = (int)s.Limit, i = (int)s.Index;
                object result;
                if (ResumeIteration(bfc, s, ScriptingRuntimeHelpers.Int32ToObject(i), out result)) { return result; }
                for (i++; i < n; i++) {
                    if (bfc.Yield(i, out result)) { return result; }
                }
                return s.Receiver;
            } catch (MethodUnwinder unwinder) when (RubyOps.IsProcConverterTarget(bfc, unwinder)) {
                return unwinder.ReturnValue;
            } finally {
                RubyOps.LeaveProcConverter(bfc);
            }
        }

        [RubyStackTraceLabel("Integer#upto")]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static object ContinueUpTo(JitIterState/*!*/ s, Proc/*!*/ block) {
            var bfc = RubyOps.CreateBfcForLibraryMethod(block);
            try {
                int other = (int)s.Limit, i = (int)s.Index;
                object result;
                if (ResumeIteration(bfc, s, ScriptingRuntimeHelpers.Int32ToObject(i), out result)) { return result; }
                while (i != other) {
                    i++;
                    if (bfc.Yield(i, out result)) { return result; }
                }
                return s.Receiver;
            } catch (MethodUnwinder unwinder) when (RubyOps.IsProcConverterTarget(bfc, unwinder)) {
                return unwinder.ReturnValue;
            } finally {
                RubyOps.LeaveProcConverter(bfc);
            }
        }

        [RubyStackTraceLabel("Integer#downto")]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static object ContinueDownTo(JitIterState/*!*/ s, Proc/*!*/ block) {
            var bfc = RubyOps.CreateBfcForBlockNotKept(block);
            try {
                int other = (int)s.Limit, i = (int)s.Index;
                object result;
                if (ResumeIteration(bfc, s, ScriptingRuntimeHelpers.Int32ToObject(i), out result)) { return result; }
                while (i != other) {
                    i--;
                    if (bfc.Yield(i, out result)) { return result; }
                }
                return s.Receiver;
            } catch (MethodUnwinder unwinder) when (RubyOps.IsProcConverterTarget(bfc, unwinder)) {
                return unwinder.ReturnValue;
            } finally {
                RubyOps.LeaveProcConverter(bfc);
            }
        }

        [RubyStackTraceLabel("Range#each")]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static object ContinueRangeEach(JitIterState/*!*/ s, Proc/*!*/ block) {
            var bfc = RubyOps.CreateBfcForBlockNotKept(block);
            try {
                long last = s.Limit, i = s.Index;
                object result;
                if (ResumeIteration(bfc, s, ScriptingRuntimeHelpers.Int32ToObject((int)i), out result)) { return result; }
                for (i++; i <= last; i++) {
                    if (bfc.Yield(ScriptingRuntimeHelpers.Int32ToObject((int)i), out result)) { return result; }
                }
                return s.Receiver;
            } catch (MethodUnwinder unwinder) when (RubyOps.IsProcConverterTarget(bfc, unwinder)) {
                return unwinder.ReturnValue;
            } finally {
                RubyOps.LeaveProcConverter(bfc);
            }
        }

        /// <summary>The Range a literal `(a..b)' run inline makes (JitCompiler.Iter.cs): the iterator's receiver, and its value.</summary>
        public static IronRuby.Builtins.Range/*!*/ MakeRange(long begin, long end, bool exclusive) {
            return new IronRuby.Builtins.Range((int)begin, (int)end, exclusive);
        }

        [RubyStackTraceLabel("Array#each")]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static object ContinueEach(JitIterState/*!*/ s, Proc/*!*/ block) {
            var bfc = RubyOps.CreateBfcForBlockNotKept(block);
            try {
                var array = (RubyArray)s.Receiver;
                int i = (int)s.Index;
                object result;
                // the element the iteration was called with (the parameter's value, put back by the block's entry anyway)
                if (ResumeIteration(bfc, s, i < array.Count ? array[i] : null, out result)) { return result; }
                for (i++; i < array.Count; i++) {
                    if (bfc.Yield(array[i], out result)) { return result; }
                }
                return array;
            } catch (MethodUnwinder unwinder) when (RubyOps.IsProcConverterTarget(bfc, unwinder)) {
                return unwinder.ReturnValue;
            } finally {
                RubyOps.LeaveProcConverter(bfc);
            }
        }

        [RubyStackTraceLabel("Array#each_index")]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static object ContinueEachIndex(JitIterState/*!*/ s, Proc/*!*/ block) {
            var bfc = RubyOps.CreateBfcForBlockNotKept(block);
            try {
                var array = (RubyArray)s.Receiver;
                int i = (int)s.Index;
                object result;
                if (ResumeIteration(bfc, s, ScriptingRuntimeHelpers.Int32ToObject(i), out result)) { return result; }
                for (i++; i < array.Count; i++) {
                    if (bfc.Yield(ScriptingRuntimeHelpers.Int32ToObject(i), out result)) { return result; }
                }
                return array;
            } catch (MethodUnwinder unwinder) when (RubyOps.IsProcConverterTarget(bfc, unwinder)) {
                return unwinder.ReturnValue;
            } finally {
                RubyOps.LeaveProcConverter(bfc);
            }
        }

        // ---- the block's entry -------------------------------------------------------------------------------------------

        // how many continuations are being handed to a block now, on any thread: the entry's test of the thread's own is skipped at 0
        private static int _blockResumes;
        [ThreadStatic] private static BlockParam _resumeBfc;
        [ThreadStatic] private static JitIterState _resumeState;

        /// <summary>
        /// First in a candidate block's generic body: the continuation Continue is calling it with, taken, or null. Only the call
        /// Continue makes through <paramref name="bfc"/> takes it.
        /// </summary>
        public static object TakeBlockResume(BlockParam bfc) {
            if (Volatile.Read(ref _blockResumes) == 0) { return null; }
            var state = _resumeState;
            if (state == null || _resumeBfc != bfc) { return null; }
            _resumeState = null;
            _resumeBfc = null;
            return state;
        }

        /// <summary>Whether <paramref name="bfc"/> is calling a block for the rest of an iteration a typed body began (TracePoint).</summary>
        internal static bool IsResumingCall(BlockParam bfc) {
            return Volatile.Read(ref _blockResumes) != 0 && _resumeState != null && _resumeBfc == bfc;
        }

        public static int Point(object state) {
            return ((JitIterState)state).Point;
        }

        public static bool HasLocal(object state, string/*!*/ name) {
            var names = ((JitIterState)state).Names;
            return names != null && Array.IndexOf(names, name) >= 0;
        }

        public static object Local(object state, string/*!*/ name) {
            var s = (JitIterState)state;
            return s.Values[Array.IndexOf(s.Names, name)];
        }
    }
}
