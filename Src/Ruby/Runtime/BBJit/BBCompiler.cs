/* ****************************************************************************
 *
 * BBJit tier 1: emits a DynamicMethod per (basic block, type context).
 *
 * The delegate is bound to the LoopPlan (arg0), so the emitted code can reach the
 * plan's literal table and call sites; arg1 is the BBFrame.  Values on the Ruby
 * expression stack are held in IL locals with a statically known representation
 * (unboxed int / double / bool, or object), so a side exit has to box them back
 * into the frame - which is the whole cost of "leaving the middle of a method"
 * on a runtime that cannot actually leave the middle of a method.
 *
 * ***************************************************************************/

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Microsoft.Scripting.Runtime;

namespace IronRuby.Runtime.BBJit {

    internal enum Ty : byte { Obj = 0, Int = 1, Dbl = 2, Bool = 3 }

    internal sealed class CompiledBlock {
        public BBJit.BlockFn Fn;
        public int[] EdgeTarget;
        public long[] EdgeCtx;
    }

    internal static class BBCompiler {

        private static readonly MethodInfo IsTrueMethod = typeof(RubyOps).GetMethod("IsTrue", new[] { typeof(object) });
        private static readonly MethodInfo Int32ToObject =
            typeof(ScriptingRuntimeHelpers).GetMethod("Int32ToObject", new[] { typeof(int) });
        private static readonly MethodInfo BooleanToObject =
            typeof(ScriptingRuntimeHelpers).GetMethod("BooleanToObject", new[] { typeof(bool) });
        private static readonly MethodInfo CallBinOpM =
            typeof(BBJit).GetMethod("CallBinOp", new[] { typeof(object), typeof(BBFrame), typeof(int), typeof(object), typeof(object) });
        private static readonly MethodInfo[] CallSendM = {
            typeof(BBJit).GetMethod("CallSend0"), typeof(BBJit).GetMethod("CallSend1"),
            typeof(BBJit).GetMethod("CallSend2"), typeof(BBJit).GetMethod("CallSend3"),
        };

        private sealed class Slot { public Ty Ty; public LocalBuilder Loc; }

        private sealed class Emitter {
            public LoopPlan Plan;
            public ILGenerator IL;
            public byte[] Tag;                 // current static type of every frame slot
            public List<Slot> Stack = new List<Slot>();
            public LocalBuilder LO, LI, LD, LT;
            public List<int> EdgeTarget = new List<int>();
            public List<long> EdgeCtx = new List<long>();
            private readonly Dictionary<long, LocalBuilder> _pool = new Dictionary<long, LocalBuilder>();
            private readonly List<KeyValuePair<Label, ExitState>> _exits = new List<KeyValuePair<Label, ExitState>>();

            public sealed class ExitState { public int Block, Pc; public Slot[] Snapshot; public byte[] Tags; }

            // ---- register allocation (merged regions only) ----
            // Promotes every frame slot to an IL local, so the .NET JIT can keep the loop's
            // Ruby locals in machine registers.  Only possible when the whole loop is one
            // method: with a method per block the frame has to be memory, because the
            // successor block is a different method.
            public bool RegAlloc;
            public LocalBuilder[,] Reg;       // [slot, ty]

            public LocalBuilder RegOf(int slot, Ty ty) {
                var l = Reg[slot, (int)ty];
                if (l == null) { l = IL.DeclareLocal(ClrType(ty)); Reg[slot, (int)ty] = l; }
                return l;
            }

            /// <summary>Loads every promoted slot from the frame at region entry.</summary>
            public void EmitRegLoad(int slots) {
                for (int k = 0; k < slots; k++) {
                    var ty = (Ty)Tag[k];
                    switch (ty) {
                        case Ty.Int: IL.Emit(OpCodes.Ldloc, LI); EmitI4(k); IL.Emit(OpCodes.Ldelem_I4); break;
                        case Ty.Dbl: IL.Emit(OpCodes.Ldloc, LD); EmitI4(k); IL.Emit(OpCodes.Ldelem_R8); break;
                        default: IL.Emit(OpCodes.Ldloc, LO); EmitI4(k); IL.Emit(OpCodes.Ldelem_Ref); ty = Ty.Obj; break;
                    }
                    IL.Emit(OpCodes.Stloc, RegOf(k, ty));
                }
            }

            /// <summary>Writes every promoted slot back into the frame, with its tag.</summary>
            public void EmitRegFlush(byte[] tags) {
                for (int k = 0; k < tags.Length; k++) {
                    var ty = (Ty)tags[k];
                    switch (ty) {
                        case Ty.Int:
                            IL.Emit(OpCodes.Ldloc, LI); EmitI4(k); IL.Emit(OpCodes.Ldloc, RegOf(k, Ty.Int)); IL.Emit(OpCodes.Stelem_I4);
                            break;
                        case Ty.Dbl:
                            IL.Emit(OpCodes.Ldloc, LD); EmitI4(k); IL.Emit(OpCodes.Ldloc, RegOf(k, Ty.Dbl)); IL.Emit(OpCodes.Stelem_R8);
                            break;
                        default:
                            IL.Emit(OpCodes.Ldloc, LO); EmitI4(k); IL.Emit(OpCodes.Ldloc, RegOf(k, Ty.Obj)); IL.Emit(OpCodes.Stelem_Ref);
                            ty = Ty.Obj;
                            break;
                    }
                    IL.Emit(OpCodes.Ldloc, LT); EmitI4(k); EmitI4((int)ty); IL.Emit(OpCodes.Stelem_I1);
                }
            }

            public LocalBuilder Temp(int depth, Ty ty) {
                long key = ((long)depth << 8) | (byte)ty;
                LocalBuilder l;
                if (!_pool.TryGetValue(key, out l)) {
                    l = IL.DeclareLocal(ClrType(ty));
                    _pool[key] = l;
                }
                return l;
            }

            public static Type ClrType(Ty t) {
                switch (t) {
                    case Ty.Int: return typeof(int);
                    case Ty.Dbl: return typeof(double);
                    case Ty.Bool: return typeof(bool);
                    default: return typeof(object);
                }
            }

            /// <summary>The value is on the IL evaluation stack; move it into a shadow local.</summary>
            public void Push(Ty ty) {
                var l = Temp(Stack.Count, ty);
                IL.Emit(OpCodes.Stloc, l);
                Stack.Add(new Slot { Ty = ty, Loc = l });
            }

            public Slot Peek(int back) { return Stack[Stack.Count - 1 - back]; }

            public Slot PopSlot() {
                var s = Stack[Stack.Count - 1];
                Stack.RemoveAt(Stack.Count - 1);
                return s;
            }

            public void Load(Slot s) { IL.Emit(OpCodes.Ldloc, s.Loc); }

            /// <summary>Loads a shadow slot as a boxed Ruby object.</summary>
            public void LoadBoxed(Slot s) {
                IL.Emit(OpCodes.Ldloc, s.Loc);
                switch (s.Ty) {
                    case Ty.Int: IL.Emit(OpCodes.Call, Int32ToObject); break;
                    case Ty.Dbl: IL.Emit(OpCodes.Box, typeof(double)); break;
                    case Ty.Bool: IL.Emit(OpCodes.Call, BooleanToObject); break;
                }
            }

            public void SetTag(int slot, Ty ty) {
                if (RegAlloc) { Tag[slot] = (byte)ty; return; }
                if (Tag[slot] == (byte)ty) return;
                IL.Emit(OpCodes.Ldloc, LT);
                EmitI4(slot);
                EmitI4((int)ty);
                IL.Emit(OpCodes.Stelem_I1);
                Tag[slot] = (byte)ty;
            }

            public void EmitI4(int v) {
                if (v >= -1 && v <= 8) {
                    IL.Emit(new[] { OpCodes.Ldc_I4_M1, OpCodes.Ldc_I4_0, OpCodes.Ldc_I4_1, OpCodes.Ldc_I4_2,
                                    OpCodes.Ldc_I4_3, OpCodes.Ldc_I4_4, OpCodes.Ldc_I4_5, OpCodes.Ldc_I4_6,
                                    OpCodes.Ldc_I4_7, OpCodes.Ldc_I4_8 }[v + 1]);
                } else if (v >= -128 && v <= 127) {
                    IL.Emit(OpCodes.Ldc_I4_S, (sbyte)v);
                } else {
                    IL.Emit(OpCodes.Ldc_I4, v);
                }
            }

            public long CtxKey() {
                long k = 0;
                for (int i = 0; i < Tag.Length; i++) k |= ((long)Tag[i]) << (i * 2);
                return k;
            }

            /// <summary>Emits `return edgeId` for a control-flow edge out of this block,
            /// recording the statically known type context on that edge so the trampoline
            /// can stitch the successor version once and never look it up again.</summary>
            public bool RegionMode;
            public Label[] BlockLabels;

            public void EmitEdge(int targetBlock) {
                if (RegionMode) {
                    // In a merged region a block edge is an ordinary IL branch: no call,
                    // no return value, nothing spilled.  This is the method-JIT arm of the
                    // experiment and differs from the LBBV arm only here.
                    IL.Emit(OpCodes.Br, BlockLabels[targetBlock]);
                    return;
                }
                int id = EdgeTarget.Count;
                EdgeTarget.Add(targetBlock);
                EdgeCtx.Add(CtxKey());
                EmitI4(id);
                IL.Emit(OpCodes.Ret);
            }

            public void EmitExitLoop() { EmitI4(BBJit.ExitLoop); IL.Emit(OpCodes.Ret); }

            /// <summary>A deferred side-exit stub: spills the shadow stack into the frame
            /// and returns an encoded (block, pc) so tier 0 can resume exactly here.</summary>
            public Label SideExit(int block, int pc) {
                var lbl = IL.DefineLabel();
                _exits.Add(new KeyValuePair<Label, ExitState>(lbl,
                    new ExitState { Block = block, Pc = pc, Snapshot = Stack.ToArray(), Tags = (byte[])Tag.Clone() }));
                return lbl;
            }

            public void EmitDeferredExits() {
                foreach (var kv in _exits) {
                    IL.MarkLabel(kv.Key);
                    var st = kv.Value;
                    if (RegAlloc) EmitRegFlush(st.Tags);
                    var stackField = IL.DeclareLocal(typeof(object[]));
                    IL.Emit(OpCodes.Ldarg_1);
                    IL.Emit(OpCodes.Ldfld, BBFrame.StackField);
                    IL.Emit(OpCodes.Stloc, stackField);
                    for (int i = 0; i < st.Snapshot.Length; i++) {
                        IL.Emit(OpCodes.Ldloc, stackField);
                        EmitI4(i);
                        LoadBoxed(st.Snapshot[i]);
                        IL.Emit(OpCodes.Stelem_Ref);
                    }
                    IL.Emit(OpCodes.Ldarg_1);
                    EmitI4(st.Snapshot.Length);
                    IL.Emit(OpCodes.Stfld, BBFrame.StackDepthField);
                    EmitI4(BBJit.EncodeSideExit(st.Block, st.Pc));
                    IL.Emit(OpCodes.Ret);
                }
            }
        }

        // ---------------- entry ----------------

        internal static CompiledBlock CompileBlock(LoopPlan/*!*/ plan, int blockIndex, byte[]/*!*/ entryTags) {
            var dm = new DynamicMethod(
                "bb" + blockIndex, typeof(int), new[] { typeof(object), typeof(BBFrame) },
                typeof(BBFrame).Module, true);

            var e = new Emitter { Plan = plan, IL = dm.GetILGenerator(), Tag = (byte[])entryTags.Clone() };
            EmitPrologue(e);
            if (!EmitBlock(e, blockIndex)) return null;
            e.EmitDeferredExits();

            return new CompiledBlock {
                Fn = (BBJit.BlockFn)dm.CreateDelegate(typeof(BBJit.BlockFn), plan),
                EdgeTarget = e.EdgeTarget.ToArray(),
                EdgeCtx = e.EdgeCtx.ToArray(),
            };
        }

        /// <summary>
        /// The "merge" back end: every block reachable from <paramref name="entryBlock"/> is
        /// emitted into a single DynamicMethod, so block edges become IL branches instead of
        /// delegate calls.  Requires one type context per block that all predecessors agree
        /// on; if the types conflict at a join the region is rejected and the caller falls
        /// back to per-block versions.
        /// </summary>
        internal static CompiledBlock CompileRegion(LoopPlan/*!*/ plan, int entryBlock, byte[]/*!*/ entryTags) {
            int n = plan.Blocks.Length;
            var entry = new byte[n][];
            entry[entryBlock] = (byte[])entryTags.Clone();

            var work = new Stack<int>();
            work.Push(entryBlock);
            while (work.Count > 0) {
                int b = work.Pop();
                byte[] exit;
                if (!Simulate(plan, b, entry[b], out exit)) return null;
                foreach (int s in Successors(plan, b)) {
                    if (entry[s] == null) { entry[s] = (byte[])exit.Clone(); work.Push(s); }
                    else if (!Same(entry[s], exit)) return null;      // polymorphic join
                }
            }

            var dm = new DynamicMethod(
                "region" + entryBlock, typeof(int), new[] { typeof(object), typeof(BBFrame) },
                typeof(BBFrame).Module, true);
            var e = new Emitter {
                Plan = plan, IL = dm.GetILGenerator(), RegionMode = true,
                Tag = (byte[])entry[entryBlock].Clone(), RegAlloc = BBJit.RegAlloc,
            };
            EmitPrologue(e);
            if (e.RegAlloc) {
                e.Reg = new LocalBuilder[plan.LocalCount, 4];
                e.EmitRegLoad(plan.LocalCount);
            }
            e.BlockLabels = new Label[n];
            for (int i = 0; i < n; i++) e.BlockLabels[i] = e.IL.DefineLabel();

            e.IL.Emit(OpCodes.Br, e.BlockLabels[entryBlock]);
            for (int b = 0; b < n; b++) {
                if (entry[b] == null) continue;
                e.IL.MarkLabel(e.BlockLabels[b]);
                e.Tag = (byte[])entry[b].Clone();
                e.Stack.Clear();
                if (!EmitBlock(e, b)) return null;
            }
            e.EmitDeferredExits();

            return new CompiledBlock {
                Fn = (BBJit.BlockFn)dm.CreateDelegate(typeof(BBJit.BlockFn), plan),
                EdgeTarget = new int[0],
                EdgeCtx = new long[0],
            };
        }

        private static bool Same(byte[] a, byte[] b) {
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        private static IEnumerable<int> Successors(LoopPlan/*!*/ plan, int b) {
            foreach (var ins in plan.Blocks[b].Code) {
                if (ins.Op == Op.Jump || ins.Op == Op.BranchUnless || ins.Op == Op.BranchIf) yield return ins.A;
            }
        }

        /// <summary>Abstract-interprets a block's type effects; mirrors the emitter exactly.</summary>
        private static bool Simulate(LoopPlan/*!*/ plan, int b, byte[]/*!*/ inTags, out byte[] outTags) {
            var tags = (byte[])inTags.Clone();
            var stack = new List<Ty>();
            outTags = tags;
            foreach (var ins in plan.Blocks[b].Code) {
                switch (ins.Op) {
                    case Op.LoadLocal: stack.Add((Ty)tags[ins.A]); break;
                    case Op.StoreLocal: {
                        var t = Pop(stack);
                        tags[ins.A] = (byte)(t == Ty.Bool ? Ty.Obj : t);
                        break;
                    }
                    case Op.LoadInt: stack.Add(Ty.Int); break;
                    case Op.LoadFloat: stack.Add(Ty.Dbl); break;
                    case Op.LoadConstObj: case Op.LoadSelf: stack.Add(Ty.Obj); break;
                    case Op.Pop: Pop(stack); break;
                    case Op.Send: {
                        int c = plan.Sites[ins.A].ArgCount + 1;
                        for (int i = 0; i < c; i++) Pop(stack);
                        stack.Add(Ty.Obj);
                        break;
                    }
                    case Op.Jump: case Op.Ret: return true;
                    case Op.BranchUnless: case Op.BranchIf: Pop(stack); break;
                    default: {
                        Ty r = Pop(stack), l = Pop(stack);
                        stack.Add(ResultTy(ins.Op, l, r, plan.NumericFastPathsValid));
                        break;
                    }
                }
            }
            return true;
        }

        private static Ty Pop(List<Ty> s) {
            if (s.Count == 0) return Ty.Obj;
            var t = s[s.Count - 1]; s.RemoveAt(s.Count - 1); return t;
        }

        private static Ty ResultTy(Op op, Ty l, Ty r, bool fastOk) {
            bool numeric = (l == Ty.Int || l == Ty.Dbl) && (r == Ty.Int || r == Ty.Dbl);
            if (!numeric || !fastOk) return Ty.Obj;
            switch (op) {
                case Op.Lt: case Op.Gt: case Op.Le: case Op.Ge: case Op.Eq: case Op.Ne: return Ty.Bool;
                default: return (l == Ty.Dbl || r == Ty.Dbl) ? Ty.Dbl : Ty.Int;
            }
        }

        private static void EmitPrologue(Emitter e) {
            var il = e.IL;
            e.LO = il.DeclareLocal(typeof(object[]));
            e.LI = il.DeclareLocal(typeof(int[]));
            e.LD = il.DeclareLocal(typeof(double[]));
            e.LT = il.DeclareLocal(typeof(byte[]));
            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldfld, BBFrame.OField); il.Emit(OpCodes.Stloc, e.LO);
            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldfld, BBFrame.IField); il.Emit(OpCodes.Stloc, e.LI);
            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldfld, BBFrame.DField); il.Emit(OpCodes.Stloc, e.LD);
            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldfld, BBFrame.TagField); il.Emit(OpCodes.Stloc, e.LT);
        }

        // ---------------- per-instruction emission ----------------

        private static bool EmitBlock(Emitter e, int blockIndex) {
            var code = e.Plan.Blocks[blockIndex].Code;
            var il = e.IL;

            for (int pc = 0; pc < code.Count; pc++) {
                var ins = code[pc];
                switch (ins.Op) {
                    case Op.LoadLocal: {
                        int k = ins.A;
                        if (e.RegAlloc) {
                            var ty = (Ty)e.Tag[k];
                            il.Emit(OpCodes.Ldloc, e.RegOf(k, ty));
                            e.Push(ty);
                            break;
                        }
                        switch ((Ty)e.Tag[k]) {
                            case Ty.Int: il.Emit(OpCodes.Ldloc, e.LI); e.EmitI4(k); il.Emit(OpCodes.Ldelem_I4); e.Push(Ty.Int); break;
                            case Ty.Dbl: il.Emit(OpCodes.Ldloc, e.LD); e.EmitI4(k); il.Emit(OpCodes.Ldelem_R8); e.Push(Ty.Dbl); break;
                            default: il.Emit(OpCodes.Ldloc, e.LO); e.EmitI4(k); il.Emit(OpCodes.Ldelem_Ref); e.Push(Ty.Obj); break;
                        }
                        break;
                    }
                    case Op.StoreLocal: {
                        int k = ins.A;
                        var s = e.PopSlot();
                        if (e.RegAlloc) {
                            var ty = s.Ty == Ty.Bool ? Ty.Obj : s.Ty;
                            if (s.Ty == Ty.Bool) e.LoadBoxed(s); else e.Load(s);
                            il.Emit(OpCodes.Stloc, e.RegOf(k, ty));
                            e.Tag[k] = (byte)ty;
                            break;
                        }
                        switch (s.Ty) {
                            case Ty.Int:
                                il.Emit(OpCodes.Ldloc, e.LI); e.EmitI4(k); e.Load(s); il.Emit(OpCodes.Stelem_I4);
                                e.SetTag(k, Ty.Int); break;
                            case Ty.Dbl:
                                il.Emit(OpCodes.Ldloc, e.LD); e.EmitI4(k); e.Load(s); il.Emit(OpCodes.Stelem_R8);
                                e.SetTag(k, Ty.Dbl); break;
                            default:
                                il.Emit(OpCodes.Ldloc, e.LO); e.EmitI4(k); e.LoadBoxed(s); il.Emit(OpCodes.Stelem_Ref);
                                e.SetTag(k, Ty.Obj); break;
                        }
                        break;
                    }
                    case Op.LoadInt: e.EmitI4(ins.A); e.Push(Ty.Int); break;
                    case Op.LoadFloat: il.Emit(OpCodes.Ldc_R8, ins.Dval); e.Push(Ty.Dbl); break;
                    case Op.LoadConstObj:
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Castclass, typeof(LoopPlan));
                        il.Emit(OpCodes.Ldfld, typeof(LoopPlan).GetField("Objects"));
                        e.EmitI4(ins.A);
                        il.Emit(OpCodes.Ldelem_Ref);
                        e.Push(Ty.Obj);
                        break;
                    case Op.LoadSelf:
                        il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldfld, BBFrame.SelfField); e.Push(Ty.Obj);
                        break;
                    case Op.Pop: e.PopSlot(); break;

                    case Op.Add: case Op.Sub: case Op.Mul: case Op.Div: case Op.Mod:
                    case Op.Lt: case Op.Gt: case Op.Le: case Op.Ge: case Op.Eq: case Op.Ne:
                        EmitBinOp(e, ins.Op, blockIndex, pc);
                        break;

                    case Op.Send: {
                        var si = e.Plan.Sites[ins.A];
                        int n = si.ArgCount;
                        var args = new Slot[n + 1];
                        for (int i = n; i >= 0; i--) args[i] = e.PopSlot();
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldarg_1);
                        e.EmitI4(ins.A);
                        for (int i = 0; i <= n; i++) e.LoadBoxed(args[i]);
                        il.Emit(OpCodes.Call, CallSendM[n]);
                        e.Push(Ty.Obj);
                        break;
                    }

                    case Op.Jump: e.EmitEdge(ins.A); return true;

                    case Op.BranchUnless:
                    case Op.BranchIf: {
                        var s = e.PopSlot();
                        bool unless = ins.Op == Op.BranchUnless;
                        if (s.Ty == Ty.Int || s.Ty == Ty.Dbl) {
                            // a Fixnum or Float is always truthy in Ruby
                            if (!unless) { e.EmitEdge(ins.A); return true; }
                            break;    // never taken; fall through to the following Jump
                        }
                        var cont = il.DefineLabel();
                        e.Load(s);
                        if (s.Ty == Ty.Obj) il.Emit(OpCodes.Call, IsTrueMethod);
                        il.Emit(unless ? OpCodes.Brtrue : OpCodes.Brfalse, cont);
                        // snapshot the stack state for the taken edge, then restore it
                        var saved = new List<Slot>(e.Stack);
                        var savedTags = (byte[])e.Tag.Clone();
                        e.EmitEdge(ins.A);
                        e.Stack = saved;
                        e.Tag = savedTags;
                        il.MarkLabel(cont);
                        break;
                    }

                    case Op.Ret:
                        if (e.RegAlloc) e.EmitRegFlush(e.Tag);
                        e.EmitExitLoop();
                        return true;
                }
            }
            return false;    // a block must end in a terminator
        }

        // ---------------- arithmetic ----------------

        private static void EmitBinOp(Emitter e, Op op, int block, int pc) {
            var il = e.IL;
            Ty lt = e.Peek(1).Ty, rt = e.Peek(0).Ty;

            bool bothNumeric = (lt == Ty.Int || lt == Ty.Dbl) && (rt == Ty.Int || rt == Ty.Dbl);
            if (!bothNumeric || !e.Plan.NumericFastPathsValid) {
                // generic: go through the shared Ruby call site, exactly as tier 0 does
                var r0 = e.PopSlot(); var l0 = e.PopSlot();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                e.EmitI4((int)op);
                e.LoadBoxed(l0);
                e.LoadBoxed(r0);
                il.Emit(OpCodes.Call, CallBinOpM);
                e.Push(Ty.Obj);
                return;
            }

            bool isFloat = lt == Ty.Dbl || rt == Ty.Dbl;
            if (isFloat) { EmitFloatOp(e, op, lt, rt); return; }
            EmitIntOp(e, op, block, pc);
        }

        private static void EmitFloatOp(Emitter e, Op op, Ty lt, Ty rt) {
            var il = e.IL;
            var r = e.PopSlot(); var l = e.PopSlot();
            e.Load(l); if (lt == Ty.Int) il.Emit(OpCodes.Conv_R8);
            e.Load(r); if (rt == Ty.Int) il.Emit(OpCodes.Conv_R8);

            switch (op) {
                case Op.Add: il.Emit(OpCodes.Add); e.Push(Ty.Dbl); return;
                case Op.Sub: il.Emit(OpCodes.Sub); e.Push(Ty.Dbl); return;
                case Op.Mul: il.Emit(OpCodes.Mul); e.Push(Ty.Dbl); return;
                case Op.Div: il.Emit(OpCodes.Div); e.Push(Ty.Dbl); return;
                case Op.Mod: {
                    // Ruby's Float#% is floored, C#'s rem is truncated
                    var a = il.DeclareLocal(typeof(double));
                    var b = il.DeclareLocal(typeof(double));
                    il.Emit(OpCodes.Stloc, b); il.Emit(OpCodes.Stloc, a);
                    var m = il.DeclareLocal(typeof(double));
                    il.Emit(OpCodes.Ldloc, a); il.Emit(OpCodes.Ldloc, b); il.Emit(OpCodes.Rem);
                    il.Emit(OpCodes.Stloc, m);
                    var done = il.DefineLabel();
                    il.Emit(OpCodes.Ldloc, m); il.Emit(OpCodes.Ldc_R8, 0.0); il.Emit(OpCodes.Beq, done);
                    il.Emit(OpCodes.Ldloc, m); il.Emit(OpCodes.Ldc_R8, 0.0); il.Emit(OpCodes.Clt);
                    il.Emit(OpCodes.Ldloc, b); il.Emit(OpCodes.Ldc_R8, 0.0); il.Emit(OpCodes.Clt);
                    il.Emit(OpCodes.Beq, done);
                    il.Emit(OpCodes.Ldloc, m); il.Emit(OpCodes.Ldloc, b); il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Stloc, m);
                    il.MarkLabel(done);
                    il.Emit(OpCodes.Ldloc, m);
                    e.Push(Ty.Dbl);
                    return;
                }
                case Op.Lt: il.Emit(OpCodes.Clt); e.Push(Ty.Bool); return;
                case Op.Gt: il.Emit(OpCodes.Cgt); e.Push(Ty.Bool); return;
                case Op.Le: il.Emit(OpCodes.Cgt); EmitNot(il); e.Push(Ty.Bool); return;
                case Op.Ge: il.Emit(OpCodes.Clt); EmitNot(il); e.Push(Ty.Bool); return;
                case Op.Eq: il.Emit(OpCodes.Ceq); e.Push(Ty.Bool); return;
                case Op.Ne: il.Emit(OpCodes.Ceq); EmitNot(il); e.Push(Ty.Bool); return;
            }
        }

        private static void EmitNot(ILGenerator il) {
            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq);
        }

        private static void EmitIntOp(Emitter e, Op op, int block, int pc) {
            var il = e.IL;

            switch (op) {
                case Op.Lt: case Op.Gt: case Op.Le: case Op.Ge: case Op.Eq: case Op.Ne: {
                    var r = e.PopSlot(); var l = e.PopSlot();
                    e.Load(l); e.Load(r);
                    switch (op) {
                        case Op.Lt: il.Emit(OpCodes.Clt); break;
                        case Op.Gt: il.Emit(OpCodes.Cgt); break;
                        case Op.Le: il.Emit(OpCodes.Cgt); EmitNot(il); break;
                        case Op.Ge: il.Emit(OpCodes.Clt); EmitNot(il); break;
                        case Op.Eq: il.Emit(OpCodes.Ceq); break;
                        case Op.Ne: il.Emit(OpCodes.Ceq); EmitNot(il); break;
                    }
                    e.Push(Ty.Bool);
                    return;
                }

                case Op.Add: case Op.Sub: case Op.Mul: {
                    // Compute in 64 bits and side-exit if the result leaves Fixnum range, so
                    // the generic path can promote it to a Bignum.
                    Label exit = e.SideExit(block, pc);
                    var wide = il.DeclareLocal(typeof(long));
                    e.Load(e.Peek(1)); il.Emit(OpCodes.Conv_I8);
                    e.Load(e.Peek(0)); il.Emit(OpCodes.Conv_I8);
                    il.Emit(op == Op.Add ? OpCodes.Add : op == Op.Sub ? OpCodes.Sub : OpCodes.Mul);
                    il.Emit(OpCodes.Stloc, wide);
                    il.Emit(OpCodes.Ldloc, wide); il.Emit(OpCodes.Ldc_I8, (long)Int32.MinValue); il.Emit(OpCodes.Blt, exit);
                    il.Emit(OpCodes.Ldloc, wide); il.Emit(OpCodes.Ldc_I8, (long)Int32.MaxValue); il.Emit(OpCodes.Bgt, exit);
                    e.PopSlot(); e.PopSlot();
                    il.Emit(OpCodes.Ldloc, wide); il.Emit(OpCodes.Conv_I4);
                    e.Push(Ty.Int);
                    return;
                }

                case Op.Div: case Op.Mod: {
                    Label exit = e.SideExit(block, pc);
                    // b == 0 raises ZeroDivisionError, and MinValue / -1 overflows Fixnum
                    e.Load(e.Peek(0)); il.Emit(OpCodes.Brfalse, exit);
                    e.Load(e.Peek(0)); il.Emit(OpCodes.Ldc_I4_M1);
                    var ok = il.DefineLabel();
                    il.Emit(OpCodes.Bne_Un, ok);
                    e.Load(e.Peek(1)); il.Emit(OpCodes.Ldc_I4, Int32.MinValue); il.Emit(OpCodes.Beq, exit);
                    il.MarkLabel(ok);

                    var r = e.PopSlot(); var l = e.PopSlot();
                    var a = il.DeclareLocal(typeof(int));
                    var b = il.DeclareLocal(typeof(int));
                    e.Load(l); il.Emit(OpCodes.Stloc, a);
                    e.Load(r); il.Emit(OpCodes.Stloc, b);
                    var m = il.DeclareLocal(typeof(int));
                    il.Emit(OpCodes.Ldloc, a); il.Emit(OpCodes.Ldloc, b); il.Emit(OpCodes.Rem);
                    il.Emit(OpCodes.Stloc, m);
                    // adjust = (m != 0 && (m < 0) != (b < 0))
                    var noAdjust = il.DefineLabel();
                    il.Emit(OpCodes.Ldloc, m); il.Emit(OpCodes.Brfalse, noAdjust);
                    il.Emit(OpCodes.Ldloc, m); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Clt);
                    il.Emit(OpCodes.Ldloc, b); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Clt);
                    il.Emit(OpCodes.Beq, noAdjust);
                    if (op == Op.Div) {
                        il.Emit(OpCodes.Ldloc, a); il.Emit(OpCodes.Ldloc, b); il.Emit(OpCodes.Div);
                        il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Sub);
                    } else {
                        il.Emit(OpCodes.Ldloc, m); il.Emit(OpCodes.Ldloc, b); il.Emit(OpCodes.Add);
                    }
                    var done = il.DefineLabel();
                    il.Emit(OpCodes.Br, done);
                    il.MarkLabel(noAdjust);
                    if (op == Op.Div) {
                        il.Emit(OpCodes.Ldloc, a); il.Emit(OpCodes.Ldloc, b); il.Emit(OpCodes.Div);
                    } else {
                        il.Emit(OpCodes.Ldloc, m);
                    }
                    il.MarkLabel(done);
                    e.Push(Ty.Int);
                    return;
                }
            }
        }
    }
}
