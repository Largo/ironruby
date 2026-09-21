/* ****************************************************************************
 *
 * BBJit - a lazy basic-block-versioning (YJIT-style) JIT prototype for IronRuby.
 * Enabled with -X:BBJIT; off by default (when off nothing here is reached and the
 * emitted expression tree is byte-identical to the one built without the flag).
 *
 * Tier 0 is the IR interpreter below: it runs the loop generically through DLR
 * call sites and records, for every local slot, whether it currently holds a
 * Fixnum, a Float or something else.  That vector is the "type context".
 * Tier 1 is BBCompiler: a DynamicMethod per (block, type context), compiled the
 * first time a block is reached hot with that context, with side exits that spill
 * the frame back into tier 0 at the exact instruction that failed.
 *
 * Block edges are lazily stitched: a compiled block returns an *edge id*, and the
 * type context on each edge is statically known, so the successor version is
 * looked up once and then cached in the predecessor.  After warm-up an edge costs
 * one array load plus one delegate call - which is the number this whole
 * experiment is about.
 *
 * ***************************************************************************/

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using IronRuby.Runtime.Calls;
using Microsoft.Scripting.Runtime;
using MSA = System.Linq.Expressions;

namespace IronRuby.Runtime.BBJit {

    /// <summary>
    /// The materialized state of a JIT-ed loop; one per loop entry.  Compiled block
    /// versions read and write it directly, and a side exit leaves it in a state the
    /// tier-0 interpreter can resume from.
    /// </summary>
    public sealed class BBFrame {
        public object[] O;         // slot value when Tag == 0
        public int[] I;            // slot value when Tag == 1 (Fixnum)
        public double[] D;         // slot value when Tag == 2 (Float)
        public byte[] Tag;

        public object[] Stack;     // expression stack spilled at a side exit
        public int StackDepth;

        public RubyScope Scope;
        public object Self;

        internal BBFrame(int locals, int stack) {
            O = new object[locals];
            I = new int[locals];
            D = new double[locals];
            Tag = new byte[locals];
            Stack = new object[stack + 8];
        }

        internal static readonly FieldInfo OField = typeof(BBFrame).GetField("O");
        internal static readonly FieldInfo IField = typeof(BBFrame).GetField("I");
        internal static readonly FieldInfo DField = typeof(BBFrame).GetField("D");
        internal static readonly FieldInfo TagField = typeof(BBFrame).GetField("Tag");
        internal static readonly FieldInfo StackField = typeof(BBFrame).GetField("Stack");
        internal static readonly FieldInfo StackDepthField = typeof(BBFrame).GetField("StackDepth");
        internal static readonly FieldInfo SelfField = typeof(BBFrame).GetField("Self");
    }

    public static class BBJit {
        /// <summary>A compiled block version: returns an edge id, -1 for "loop finished",
        /// or a negative encoded (block, pc) pair for a side exit.</summary>
        public delegate int BlockFn(BBFrame frame);

        public const int ExitLoop = -1;
        internal const int PcScale = 4096;

        internal static int EncodeSideExit(int block, int pc) { return -(2 + block * PcScale + pc); }
        internal static void DecodeSideExit(int code, out int block, out int pc) {
            int v = -code - 2; block = v / PcScale; pc = v % PcScale;
        }

        // Tuning knobs, overridable from the environment so the experiment can sweep them.
        internal static readonly int HotThreshold = EnvInt("IR_BBJIT_HOT", 8);
        internal static readonly int MaxVersions = EnvInt("IR_BBJIT_MAXVER", 4);
        internal static readonly bool MergeMode = Environment.GetEnvironmentVariable("IR_BBJIT_MERGE") == "1";
        internal static readonly bool Stats = Environment.GetEnvironmentVariable("IR_BBJIT_STATS") == "1";
        // Promote the loop's locals to IL locals inside a merged region. Only meaningful
        // with IR_BBJIT_MERGE=1: a per-block version cannot keep state out of memory,
        // because its successor is a different method.
        internal static readonly bool RegAlloc = Environment.GetEnvironmentVariable("IR_BBJIT_REGALLOC") == "1";
        internal static readonly bool NoCompile = Environment.GetEnvironmentVariable("IR_BBJIT_NOCOMPILE") == "1";

        private static int EnvInt(string name, int dflt) {
            int v; var s = Environment.GetEnvironmentVariable(name);
            return (s != null && Int32.TryParse(s, out v)) ? v : dflt;
        }

        internal static int TotalCompiles, TotalSideExits, TotalEntries, TotalEdges, TotalTier0Blocks;
        internal static long TotalCompileTicks;

        static BBJit() {
            if (Stats) {
                AppDomain.CurrentDomain.ProcessExit += delegate { DumpStats(); };
            }
        }

        public static void DumpStats() {
            if (!Stats) return;
            Console.Error.WriteLine(
                "[BBJIT] mode={0} entries={1} edges={2} versions={3} tier0blocks={4} sideExits={5} compile={6:F2}ms",
                MergeMode ? "merge" : "lbbv", TotalEntries, TotalEdges, TotalCompiles, TotalTier0Blocks,
                TotalSideExits, TotalCompileTicks * 1000.0 / Stopwatch.Frequency);
        }

        // ---------------- entry points reached from the expression tree ----------------

        public static bool BBJitEnabled(object plan) {
            return !((LoopPlan)plan).Disabled;
        }

        public static object BBJitRunLoop(object planObj, object[] tuples, RubyScope scope, object self) {
            var plan = (LoopPlan)planObj;
            var frame = new BBFrame(plan.LocalCount, plan.MaxStack);
            frame.Scope = scope;
            frame.Self = self;

            if (plan.Context == null) plan.Context = scope.RubyContext;
            EnsureAccessors(plan, tuples);
            ValidateAssumptions(plan);

            // Read the loop's live-in locals out of the DLR locals tuples, recording each
            // one's runtime type: this is the profiling that produces the type context.
            var get = plan.TupleGet;
            var slotTuple = plan.SlotTuple;
            for (int k = 0; k < plan.LocalCount; k++) {
                if (get[k] != null) StoreProfiled(frame, k, get[k](tuples[slotTuple[k]]));
            }
            if (Stats) TotalEntries++;

            try {
                Run(plan, frame);
            } finally {
                var set = plan.TupleSet;
                for (int k = 0; k < plan.LocalCount; k++) {
                    if (set[k] != null) set[k](tuples[slotTuple[k]], LoadBoxed(frame, k));
                }
            }
            return null;
        }

        // ---------------- the trampoline ----------------

        private static void Run(LoopPlan/*!*/ plan, BBFrame/*!*/ frame) {
            int b = plan.EntryBlock;
            BlockVersion v = null;

            while (true) {
                if (v == null) {
                    if (!NoCompile) v = GetVersion(plan, b, CtxKey(frame, plan.LocalCount), frame.Tag);
                    if (v == null) {
                        if (Stats) TotalTier0Blocks++;
                        int nb = Interp(plan, frame, b, 0);
                        if (nb == ExitLoop) return;
                        b = nb;
                        continue;
                    }
                }

                if (Stats) TotalEdges++;
                int r = v.Fn(frame);

                if (r >= 0) {
                    var next = v.EdgeVersion[r];
                    if (next != null) { v = next; continue; }
                    int target = v.EdgeTarget[r];
                    next = NoCompile ? null : GetVersion(plan, target, v.EdgeCtx[r], TagsOf(v.EdgeCtx[r], plan.LocalCount));
                    if (next != null) { v.EdgeVersion[r] = next; v = next; continue; }
                    b = target; v = null;
                    continue;
                }

                if (r == ExitLoop) return;

                int eb, pc;
                DecodeSideExit(r, out eb, out pc);
                if (Stats) TotalSideExits++;
                plan.SideExits++;
                int nb2 = Interp(plan, frame, eb, pc);
                if (nb2 == ExitLoop) return;
                b = nb2; v = null;
            }
        }

        internal static long CtxKey(BBFrame/*!*/ frame, int n) {
            long k = 0;
            var t = frame.Tag;
            for (int i = 0; i < n; i++) k |= ((long)t[i]) << (i * 2);
            return k;
        }

        internal static byte[] TagsOf(long key, int n) {
            var t = new byte[n];
            for (int i = 0; i < n; i++) t[i] = (byte)((key >> (i * 2)) & 3);
            return t;
        }

        private static BlockVersion GetVersion(LoopPlan/*!*/ plan, int blockIndex, long ctx, byte[] tags) {
            var blk = plan.Blocks[blockIndex];
            var versions = blk.Versions;
            if (versions != null) {
                for (int i = 0; i < blk.VersionCount; i++) {
                    if (versions[i].CtxKey == ctx) return versions[i];
                }
            }
            if (blk.Counter++ < HotThreshold) return null;
            if (blk.VersionCount >= MaxVersions) return null;

            long t0 = Stopwatch.GetTimestamp();
            CompiledBlock cb = null;
            try {
                // A merged region needs one type context per block that every predecessor
                // agrees on; when a join is polymorphic it is rejected and we fall back to
                // per-block versions, which can specialize each path separately.
                if (MergeMode) cb = BBCompiler.CompileRegion(plan, blockIndex, tags);
                if (cb == null) cb = BBCompiler.CompileBlock(plan, blockIndex, tags);
            } catch (Exception) {
                cb = null;
            }
            if (cb == null) {
                // Tier 0 is much slower than the DLR interpreter this loop came from, so a
                // loop we cannot compile is handed back to the ordinary interpreted tree.
                blk.Counter = Int32.MinValue / 2;
                plan.Disabled = true;
                return null;
            }

            var v = new BlockVersion {
                Block = blockIndex, CtxKey = ctx, Fn = cb.Fn,
                EdgeTarget = cb.EdgeTarget, EdgeCtx = cb.EdgeCtx,
                EdgeVersion = new BlockVersion[cb.EdgeTarget.Length],
            };
            if (versions == null) blk.Versions = versions = new BlockVersion[MaxVersions];
            versions[blk.VersionCount++] = v;
            plan.CompiledVersions++;
            TotalCompiles++;
            TotalCompileTicks += Stopwatch.GetTimestamp() - t0;
            return v;
        }

        // ---------------- tier 0: the IR interpreter ----------------

        internal static int Interp(LoopPlan/*!*/ plan, BBFrame/*!*/ frame, int block, int pc) {
            var code = plan.Blocks[block].Code;
            var stack = frame.Stack;
            int sp = frame.StackDepth;
            frame.StackDepth = 0;

            while (true) {
                var ins = code[pc];
                switch (ins.Op) {
                    case Op.LoadLocal: stack[sp++] = LoadBoxed(frame, ins.A); break;
                    case Op.StoreLocal: StoreProfiled(frame, ins.A, stack[--sp]); break;
                    case Op.LoadInt: stack[sp++] = ScriptingRuntimeHelpers.Int32ToObject(ins.A); break;
                    case Op.LoadFloat: stack[sp++] = ins.Dval; break;
                    case Op.LoadConstObj: stack[sp++] = plan.Objects[ins.A]; break;
                    case Op.LoadSelf: stack[sp++] = frame.Self; break;
                    case Op.Pop: sp--; break;

                    case Op.Add: case Op.Sub: case Op.Mul: case Op.Div: case Op.Mod:
                    case Op.Lt: case Op.Gt: case Op.Le: case Op.Ge: case Op.Eq: case Op.Ne: {
                        object r = stack[--sp];
                        stack[sp - 1] = CallBinOp(plan, frame, (int)ins.Op, stack[sp - 1], r);
                        break;
                    }

                    case Op.Send: {
                        var si = plan.Sites[ins.A];
                        int n = si.ArgCount;
                        int b0 = sp - n - 1;
                        object res;
                        switch (n) {
                            case 0: res = CallSend0(plan, frame, ins.A, stack[b0]); break;
                            case 1: res = CallSend1(plan, frame, ins.A, stack[b0], stack[b0 + 1]); break;
                            case 2: res = CallSend2(plan, frame, ins.A, stack[b0], stack[b0 + 1], stack[b0 + 2]); break;
                            default: res = CallSend3(plan, frame, ins.A, stack[b0], stack[b0 + 1], stack[b0 + 2], stack[b0 + 3]); break;
                        }
                        sp = b0 + 1;
                        stack[sp - 1] = res;
                        break;
                    }

                    case Op.Jump: return ins.A;
                    case Op.BranchUnless: if (!RubyOps.IsTrue(stack[--sp])) return ins.A; break;
                    case Op.BranchIf: if (RubyOps.IsTrue(stack[--sp])) return ins.A; break;
                    case Op.Ret: return ExitLoop;
                }
                pc++;
            }
        }

        internal static object LoadBoxed(BBFrame/*!*/ f, int k) {
            switch (f.Tag[k]) {
                case 1: return ScriptingRuntimeHelpers.Int32ToObject(f.I[k]);
                case 2: return f.D[k];
                default: return f.O[k];
            }
        }

        internal static void StoreProfiled(BBFrame/*!*/ f, int k, object v) {
            if (v is int) { f.Tag[k] = 1; f.I[k] = (int)v; f.O[k] = null; }
            else if (v is double) { f.Tag[k] = 2; f.D[k] = (double)v; f.O[k] = null; }
            else { f.Tag[k] = 0; f.O[k] = v; }
        }

        // ---------------- generic call sites (tier 0 and the compiled generic path) ----------------

        private static readonly string[] OpNames = MakeOpNames();
        private static string[] MakeOpNames() {
            var a = new string[32];
            a[(int)Op.Add] = "+"; a[(int)Op.Sub] = "-"; a[(int)Op.Mul] = "*"; a[(int)Op.Div] = "/";
            a[(int)Op.Mod] = "%"; a[(int)Op.Lt] = "<"; a[(int)Op.Gt] = ">"; a[(int)Op.Le] = "<=";
            a[(int)Op.Ge] = ">="; a[(int)Op.Eq] = "=="; a[(int)Op.Ne] = "!=";
            return a;
        }

        // Indexed by Op; no lock on the hot path - a benign race just creates the site twice.
        private static readonly CallSite<Func<CallSite, RubyScope, object, object, object>>[] _binSites =
            new CallSite<Func<CallSite, RubyScope, object, object, object>>[32];

        public static object CallBinOp(object planObj, BBFrame frame, int op, object l, object r) {
            var site = _binSites[op];
            if (site == null) {
                site = CallSite<Func<CallSite, RubyScope, object, object, object>>.Create(
                    RubyCallAction.Make(((LoopPlan)planObj).Context, OpNames[op],
                                        new RubyCallSignature(1, RubyCallFlags.HasScope)));
                _binSites[op] = site;
            }
            return site.Target(site, frame.Scope, l, r);
        }

        public static object CallSend0(object planObj, BBFrame frame, int siteIndex, object recv) {
            var plan = (LoopPlan)planObj;
            var s = (CallSite<Func<CallSite, RubyScope, object, object>>)GetSite(plan, plan.Sites[siteIndex], 0);
            return s.Target(s, frame.Scope, recv);
        }

        public static object CallSend1(object planObj, BBFrame frame, int siteIndex, object recv, object a0) {
            var plan = (LoopPlan)planObj;
            var s = (CallSite<Func<CallSite, RubyScope, object, object, object>>)GetSite(plan, plan.Sites[siteIndex], 1);
            return s.Target(s, frame.Scope, recv, a0);
        }

        public static object CallSend2(object planObj, BBFrame frame, int siteIndex, object recv, object a0, object a1) {
            var plan = (LoopPlan)planObj;
            var s = (CallSite<Func<CallSite, RubyScope, object, object, object, object>>)GetSite(plan, plan.Sites[siteIndex], 2);
            return s.Target(s, frame.Scope, recv, a0, a1);
        }

        public static object CallSend3(object planObj, BBFrame frame, int siteIndex, object recv, object a0, object a1, object a2) {
            var plan = (LoopPlan)planObj;
            var s = (CallSite<Func<CallSite, RubyScope, object, object, object, object, object>>)GetSite(plan, plan.Sites[siteIndex], 3);
            return s.Target(s, frame.Scope, recv, a0, a1, a2);
        }

        private static object GetSite(LoopPlan/*!*/ plan, SiteInfo/*!*/ si, int argc) {
            if (si.Site != null) return si.Site;
            lock (si) {
                if (si.Site == null) {
                    var flags = RubyCallFlags.HasScope;
                    if (si.ImplicitSelf) flags |= RubyCallFlags.HasImplicitSelf;
                    var binder = RubyCallAction.Make(plan.Context, si.Name, new RubyCallSignature(argc, flags));
                    switch (argc) {
                        case 0: si.Site = CallSite<Func<CallSite, RubyScope, object, object>>.Create(binder); break;
                        case 1: si.Site = CallSite<Func<CallSite, RubyScope, object, object, object>>.Create(binder); break;
                        case 2: si.Site = CallSite<Func<CallSite, RubyScope, object, object, object, object>>.Create(binder); break;
                        default: si.Site = CallSite<Func<CallSite, RubyScope, object, object, object, object, object>>.Create(binder); break;
                    }
                }
            }
            return si.Site;
        }

        // ---------------- soundness guards ----------------

        /// <summary>
        /// The compiled Fixnum/Float fast paths assume Integer#+ and friends are still the
        /// built-ins.  Re-defining any method on Integer or Float bumps that class's method
        /// version, and any active refinement disables the fast paths entirely (a `using`
        /// re-targets the operator per lexical scope, which the fast paths do not model).
        /// </summary>
        private static void ValidateAssumptions(LoopPlan/*!*/ plan) {
            var ctx = plan.Context;
            int iv, fv;
            if (ctx.HasRefinements) {
                iv = fv = -2;
            } else {
                iv = ctx.GetClassOf(1).Version.Method;
                fv = ctx.GetClassOf(1.0).Version.Method;
            }
            if (iv != plan.IntegerVersion || fv != plan.FloatVersion) {
                foreach (var b in plan.Blocks) { b.Versions = null; b.VersionCount = 0; b.Counter = 0; }
                plan.IntegerVersion = iv;
                plan.FloatVersion = fv;
                plan.NumericFastPathsValid = (iv != -2);
            }
        }

        // ---------------- locals-tuple accessors ----------------

        private static void EnsureAccessors(LoopPlan/*!*/ plan, object[] tuples) {
            if (plan.TupleGet != null) return;
            lock (plan) {
                if (plan.TupleGet != null) return;
                int n = plan.LocalCount;
                var get = new Func<object, object>[n];
                var set = new Action<object, object>[n];
                {
                    for (int k = 0; k < n; k++) {
                        int ci = plan.ClosureIndices[k];
                        if (ci < 0) continue;                       // JIT-only temporary
                        object tuple = tuples[plan.SlotTuple[k]];
                        if (tuple == null) continue;
                        Type tupleType = tuple.GetType();
                        System.Collections.Generic.IEnumerable<PropertyInfo> path;
                        try {
                            path = Microsoft.Scripting.MutableTuple.GetAccessPath(tupleType, ci);
                        } catch (Exception) { path = null; }
                        if (path == null) continue;

                        var p = MSA.Expression.Parameter(typeof(object), "t");
                        MSA.Expression acc = MSA.Expression.Convert(p, tupleType);
                        foreach (var prop in path) acc = MSA.Expression.Property(acc, prop);
                        get[k] = MSA.Expression.Lambda<Func<object, object>>(
                            MSA.Expression.Convert(acc, typeof(object)), p).Compile();

                        var v = MSA.Expression.Parameter(typeof(object), "v");
                        MSA.Expression lhs = MSA.Expression.Convert(p, tupleType);
                        foreach (var prop in path) lhs = MSA.Expression.Property(lhs, prop);
                        set[k] = MSA.Expression.Lambda<Action<object, object>>(
                            MSA.Expression.Assign(lhs, MSA.Expression.Convert(v, lhs.Type)), p, v).Compile();
                    }
                }
                plan.TupleSet = set;
                plan.TupleGet = get;     // published last: TupleGet != null means both are ready
            }
        }
    }
}
