/* ****************************************************************************
 *
 * A YJIT-style lazy basic-block versioning (LBBV) prototype for IronRuby.
 * Enabled with -X:BBJIT; off by default.
 *
 * This file holds the IR and the lowering of a Ruby `while` loop's AST into a
 * control-flow graph of basic blocks.  Blocks always start and end with an empty
 * expression stack (anything pending is spilled to a hidden temporary before a
 * branch), so a block's type context is exactly the vector of local-variable
 * types - which is what block versions are keyed on.
 *
 * ***************************************************************************/

using System;
using System.Collections.Generic;
using IronRuby.Compiler.Ast;

namespace IronRuby.Runtime.BBJit {

    internal enum Op : byte {
        LoadLocal,      // A = slot
        StoreLocal,     // A = slot
        LoadInt,        // A = value
        LoadFloat,      // Dval
        LoadConstObj,   // A = index into Plan.Objects
        LoadSelf,
        Pop,

        Add, Sub, Mul, Div, Mod, Lt, Gt, Le, Ge, Eq, Ne,

        Send,           // A = index into Plan.Sites; pops argc args + receiver, pushes result

        Jump,           // A = target block
        BranchUnless,   // A = target block (pops); falls through to the following Jump
        BranchIf,       // A = target block (pops)
        Ret,            // leave the loop
    }

    internal struct Instr {
        public Op Op;
        public int A;
        public double Dval;
        public Instr(Op op, int a) { Op = op; A = a; Dval = 0; }
        public Instr(Op op, double d) { Op = op; A = 0; Dval = d; }
    }

    internal sealed class BBlock {
        public int Index;
        public readonly List<Instr> Code = new List<Instr>();
        public BlockVersion[] Versions;
        public int VersionCount;
        public int Counter;
    }

    internal sealed class BlockVersion {
        public int Block;
        public long CtxKey;
        public BBJit.BlockFn Fn;
        public int[] EdgeTarget;        // successor block per edge id
        public long[] EdgeCtx;          // statically known type context on that edge
        public BlockVersion[] EdgeVersion;   // lazily stitched successor versions
    }

    internal sealed class SiteInfo {
        public string Name;
        public int ArgCount;
        public bool ImplicitSelf;
        public object Site;          // CallSite<...>
        public Delegate Target;
    }

    /// <summary>
    /// One JIT-able Ruby `while` loop.  Built once, when the enclosing method body is
    /// transformed to expression trees, and baked into the tree as a constant.
    /// </summary>
    internal sealed class LoopPlan {
        public BBlock[] Blocks;
        public int EntryBlock;
        public int LocalCount;
        public int MaxStack;
        public object[] Objects;
        public SiteInfo[] Sites;
        public int[] ClosureIndices;     // >= 0: locals-tuple index; < 0: JIT-only temp
        public int[] SlotTuple;          // which entry of the tuples array each slot lives in
        public int[] Depths;             // lexical depths, in tuple-array order

        public Func<object, object>[] TupleGet;
        public Action<object, object>[] TupleSet;

        public RubyContext Context;
        public string Description;

        public int EntryCount;
        public volatile bool Disabled;

        public int IntegerVersion = -1;
        public int FloatVersion = -1;
        public bool NumericFastPathsValid = true;

        // statistics (-X:BBJIT=stats)
        public int CompiledVersions;
        public int SideExits;
        public long CompileTicks;
    }

    /// <summary>
    /// Lowers a restricted subset of the IronRuby AST into a <see cref="LoopPlan"/>.
    /// Anything outside the subset aborts the lowering and the loop runs as before.
    /// </summary>
    internal sealed class LoopLowering {
        private static readonly int[] NoSlots = new int[0];

        private readonly List<BBlock> _blocks = new List<BBlock>();
        private readonly Dictionary<int, int> _slotOf = new Dictionary<int, int>();
        private readonly List<int> _closureIndices = new List<int>();
        private readonly List<int> _slotTuple = new List<int>();
        private readonly List<int> _depths = new List<int>();
        private readonly List<object> _objects = new List<object>();
        private readonly List<SiteInfo> _sites = new List<SiteInfo>();
        private readonly int _scopeDepth;
        private BBlock _cur;
        private int _stack, _maxStack, _tempCount;
        private bool _ok = true;

        private const int MaxBlocks = 96;
        private const int MaxLocals = 24;

        private LoopLowering(int scopeDepth) { _scopeDepth = scopeDepth; }

        internal static LoopPlan TryBuild(WhileLoopExpression/*!*/ node, int scopeDepth) {
            try {
                return new LoopLowering(scopeDepth).Build(node);
            } catch (Exception) {
                return null;
            }
        }

        private LoopPlan Build(WhileLoopExpression/*!*/ node) {
            BBlock head = NewBlock(), body = NewBlock(), exit = NewBlock();

            _cur = head; _stack = 0;
            EmitExpr(node.Condition);
            if (!_ok) return null;
            Emit(node.IsWhileLoop ? Op.BranchUnless : Op.BranchIf, exit.Index);
            EmitJump(body.Index);

            _cur = body; _stack = 0;
            EmitStatements(node.Statements);
            if (!_ok) return null;
            EmitJump(head.Index);

            _cur = exit; _stack = 0;
            _cur.Code.Add(new Instr(Op.Ret, 0));

            if (!_ok || _blocks.Count > MaxBlocks || _closureIndices.Count > MaxLocals) return null;

            return new LoopPlan {
                Blocks = _blocks.ToArray(),
                EntryBlock = node.IsPostTest ? body.Index : head.Index,
                LocalCount = _closureIndices.Count,
                MaxStack = Math.Max(_maxStack, 4),
                Objects = _objects.ToArray(),
                Sites = _sites.ToArray(),
                ClosureIndices = _closureIndices.ToArray(),
                SlotTuple = _slotTuple.ToArray(),
                Depths = _depths.ToArray(),
            };
        }

        // ---------------- helpers ----------------

        private BBlock NewBlock() {
            var b = new BBlock { Index = _blocks.Count };
            _blocks.Add(b);
            return b;
        }

        private void Emit(Op op, int a) {
            _cur.Code.Add(new Instr(op, a));
            switch (op) {
                case Op.BranchUnless: case Op.BranchIf: case Op.Pop: case Op.StoreLocal:
                    _stack--; break;
                case Op.LoadLocal: case Op.LoadInt: case Op.LoadConstObj: case Op.LoadSelf:
                    Push(); break;
                case Op.Add: case Op.Sub: case Op.Mul: case Op.Div: case Op.Mod:
                case Op.Lt: case Op.Gt: case Op.Le: case Op.Ge: case Op.Eq: case Op.Ne:
                    _stack--; break;
            }
        }

        private void EmitJump(int target) { _cur.Code.Add(new Instr(Op.Jump, target)); }

        private void Push() { _stack++; if (_stack > _maxStack) _maxStack = _stack; }

        private void Fail() { _ok = false; }

        private int SlotFor(LocalVariable/*!*/ v) {
            // Locals of enclosing lexical scopes are supported too: each distinct depth
            // contributes one more MutableTuple that the loop entry reads and writes.
            int depth = v.DefinitionLexicalDepth;
            if (depth < 0 || depth > _scopeDepth || v.ClosureIndex < 0) { Fail(); return 0; }
            int tuple = _depths.IndexOf(depth);
            if (tuple < 0) {
                if (_depths.Count >= 4) { Fail(); return 0; }
                tuple = _depths.Count;
                _depths.Add(depth);
            }
            int key = (tuple << 20) | v.ClosureIndex;
            int slot;
            if (!_slotOf.TryGetValue(key, out slot)) {
                slot = _closureIndices.Count;
                _slotOf[key] = slot;
                _closureIndices.Add(v.ClosureIndex);
                _slotTuple.Add(tuple);
            }
            return slot;
        }

        private int TempSlot() {
            int slot = _closureIndices.Count;
            _closureIndices.Add(-1 - _tempCount++);
            _slotTuple.Add(-1);
            return slot;
        }

        private int ObjIndex(object o) {
            for (int i = 0; i < _objects.Count; i++) if (Equals(_objects[i], o)) return i;
            _objects.Add(o);
            return _objects.Count - 1;
        }

        private int SiteIndex(string name, int argc, bool implicitSelf) {
            _sites.Add(new SiteInfo { Name = name, ArgCount = argc, ImplicitSelf = implicitSelf });
            return _sites.Count - 1;
        }

        /// <summary>Spills anything on the expression stack to temporaries so a block can end.</summary>
        private int[] SpillStack() {
            if (_stack == 0) return NoSlots;
            var slots = new int[_stack];
            for (int i = _stack - 1; i >= 0; i--) {
                slots[i] = TempSlot();
                Emit(Op.StoreLocal, slots[i]);
            }
            return slots;
        }

        private void ReloadStack(int[] slots) {
            for (int i = 0; i < slots.Length; i++) Emit(Op.LoadLocal, slots[i]);
        }

        // ---------------- lowering ----------------

        private void EmitStatements(Statements stmts) {
            if (stmts == null) return;
            foreach (var s in stmts) {
                if (!_ok) return;
                EmitExpr(s);
                if (_ok) Emit(Op.Pop, 0);
            }
        }

        private static readonly Dictionary<string, Op> BinOps = new Dictionary<string, Op> {
            { "+", Op.Add }, { "-", Op.Sub }, { "*", Op.Mul }, { "/", Op.Div }, { "%", Op.Mod },
            { "<", Op.Lt }, { ">", Op.Gt }, { "<=", Op.Le }, { ">=", Op.Ge }, { "==", Op.Eq }, { "!=", Op.Ne },
        };

        private void EmitExpr(Expression node) {
            if (!_ok) return;

            var lit = node as Literal;
            if (lit != null) {
                object v = lit.Value;
                if (v is int) Emit(Op.LoadInt, (int)v);
                else if (v is double) { _cur.Code.Add(new Instr(Op.LoadFloat, (double)v)); Push(); }
                else if (v == null || v is bool) Emit(Op.LoadConstObj, ObjIndex(v));
                else Fail();
                return;
            }

            var lv = node as LocalVariable;
            if (lv != null) { Emit(Op.LoadLocal, SlotFor(lv)); return; }

            if (node is SelfReference) { Emit(Op.LoadSelf, 0); return; }

            var asg = node as SimpleAssignmentExpression;
            if (asg != null) { EmitAssignment(asg); return; }

            var call = node as MethodCall;
            if (call != null) { EmitCall(call); return; }

            var ife = node as IfExpression;
            if (ife != null) { EmitIf(ife); return; }

            var cond = node as ConditionalExpression;
            if (cond != null) { EmitTwoArm(cond.Condition, cond.TrueExpression, null, cond.FalseExpression, null); return; }

            var unless = node as UnlessExpression;
            if (unless != null) {
                EmitTwoArm(unless.Condition, null, unless.ElseClause != null ? unless.ElseClause.Statements : null,
                           null, unless.Statements);
                return;
            }

            var and = node as AndExpression;
            if (and != null) { EmitAndOr(and.Left, and.Right, true); return; }

            var or = node as OrExpression;
            if (or != null) { EmitAndOr(or.Left, or.Right, false); return; }

            var not = node as NotExpression;
            if (not != null) { EmitNot(not.Expression); return; }

            var inner = node as WhileLoopExpression;
            if (inner != null) { EmitInnerWhile(inner); return; }

            Fail();
        }

        private void EmitAssignment(SimpleAssignmentExpression/*!*/ asg) {
            var target = asg.Left as LocalVariable;
            if (target == null) { Fail(); return; }
            int slot = SlotFor(target);
            if (!_ok) return;

            if (asg.Operation == null) {
                EmitExpr(asg.Right);
            } else if (asg.Operation == "&&" || asg.Operation == "||") {
                Fail(); return;
            } else {
                Emit(Op.LoadLocal, slot);
                EmitExpr(asg.Right);
                if (!_ok) return;
                EmitOp(asg.Operation, 1, false);
            }
            if (!_ok) return;
            Emit(Op.StoreLocal, slot);
            Emit(Op.LoadLocal, slot);
        }

        private void EmitOp(string/*!*/ name, int argc, bool implicitSelf) {
            Op op;
            if (argc == 1 && !implicitSelf && BinOps.TryGetValue(name, out op)) {
                Emit(op, 0);
            } else {
                int si = SiteIndex(name, argc, implicitSelf);
                _cur.Code.Add(new Instr(Op.Send, si));
                _stack -= argc;      // receiver slot is reused for the result
            }
        }

        private void EmitCall(MethodCall/*!*/ call) {
            if (call.Block != null) { Fail(); return; }
            var args = call.Arguments;
            int argc = 0;
            if (args != null) {
                if (args.Expressions == null) { Fail(); return; }
                argc = args.Expressions.Length;
                if (argc > 3) { Fail(); return; }
            }
            bool implicitSelf = call.Target == null;
            if (implicitSelf) Emit(Op.LoadSelf, 0); else EmitExpr(call.Target);
            if (!_ok) return;
            for (int i = 0; i < argc; i++) { EmitExpr(args.Expressions[i]); if (!_ok) return; }
            EmitOp(call.MethodName, argc, implicitSelf);
        }

        private void EmitIf(IfExpression/*!*/ ife) {
            int[] spilled = SpillStack();
            int tmp = TempSlot();
            BBlock join = NewBlock();
            EmitIfChain(ife.Condition, ife.Body, ife.ElseIfClauses, 0, tmp, join);
            if (!_ok) return;
            _cur = join; _stack = 0;
            ReloadStack(spilled);
            Emit(Op.LoadLocal, tmp);
        }

        private void EmitIfChain(Expression cond, Statements body, List<ElseIfClause> clauses, int ci, int tmp, BBlock join) {
            BBlock t = NewBlock(), f = NewBlock();
            EmitExpr(cond);
            if (!_ok) return;
            Emit(Op.BranchUnless, f.Index);
            EmitJump(t.Index);

            _cur = t; _stack = 0;
            EmitStatementsValue(body);
            if (!_ok) return;
            Emit(Op.StoreLocal, tmp);
            EmitJump(join.Index);

            _cur = f; _stack = 0;
            if (clauses != null && ci < clauses.Count) {
                var c = clauses[ci];
                if (c.Condition != null) { EmitIfChain(c.Condition, c.Statements, clauses, ci + 1, tmp, join); return; }
                EmitStatementsValue(c.Statements);
            } else {
                Emit(Op.LoadConstObj, ObjIndex(null));
            }
            if (!_ok) return;
            Emit(Op.StoreLocal, tmp);
            EmitJump(join.Index);
        }

        private void EmitTwoArm(Expression cond, Expression tExpr, Statements tStmts, Expression fExpr, Statements fStmts) {
            int[] spilled = SpillStack();
            int tmp = TempSlot();
            BBlock t = NewBlock(), f = NewBlock(), join = NewBlock();
            EmitExpr(cond);
            if (!_ok) return;
            Emit(Op.BranchUnless, f.Index);
            EmitJump(t.Index);

            _cur = t; _stack = 0;
            if (tExpr != null) EmitExpr(tExpr); else EmitStatementsValue(tStmts);
            if (!_ok) return;
            Emit(Op.StoreLocal, tmp); EmitJump(join.Index);

            _cur = f; _stack = 0;
            if (fExpr != null) EmitExpr(fExpr); else EmitStatementsValue(fStmts);
            if (!_ok) return;
            Emit(Op.StoreLocal, tmp); EmitJump(join.Index);

            _cur = join; _stack = 0;
            ReloadStack(spilled);
            Emit(Op.LoadLocal, tmp);
        }

        private void EmitNot(Expression e) {
            int[] spilled = SpillStack();
            int tmp = TempSlot();
            BBlock t = NewBlock(), f = NewBlock(), join = NewBlock();
            EmitExpr(e);
            if (!_ok) return;
            Emit(Op.BranchUnless, f.Index);
            EmitJump(t.Index);
            _cur = t; _stack = 0; Emit(Op.LoadConstObj, ObjIndex(false)); Emit(Op.StoreLocal, tmp); EmitJump(join.Index);
            _cur = f; _stack = 0; Emit(Op.LoadConstObj, ObjIndex(true)); Emit(Op.StoreLocal, tmp); EmitJump(join.Index);
            _cur = join; _stack = 0; ReloadStack(spilled); Emit(Op.LoadLocal, tmp);
        }

        private void EmitAndOr(Expression left, Expression right, bool isAnd) {
            int[] spilled = SpillStack();
            int tmp = TempSlot();
            BBlock other = NewBlock(), join = NewBlock();
            EmitExpr(left);
            if (!_ok) return;
            Emit(Op.StoreLocal, tmp);
            Emit(Op.LoadLocal, tmp);
            Emit(isAnd ? Op.BranchUnless : Op.BranchIf, join.Index);
            EmitJump(other.Index);

            _cur = other; _stack = 0;
            EmitExpr(right);
            if (!_ok) return;
            Emit(Op.StoreLocal, tmp);
            EmitJump(join.Index);

            _cur = join; _stack = 0;
            ReloadStack(spilled);
            Emit(Op.LoadLocal, tmp);
        }

        private void EmitInnerWhile(WhileLoopExpression/*!*/ node) {
            int[] spilled = SpillStack();
            BBlock head = NewBlock(), body = NewBlock(), after = NewBlock();
            EmitJump(node.IsPostTest ? body.Index : head.Index);

            _cur = head; _stack = 0;
            EmitExpr(node.Condition);
            if (!_ok) return;
            Emit(node.IsWhileLoop ? Op.BranchUnless : Op.BranchIf, after.Index);
            EmitJump(body.Index);

            _cur = body; _stack = 0;
            EmitStatements(node.Statements);
            if (!_ok) return;
            EmitJump(head.Index);

            _cur = after; _stack = 0;
            ReloadStack(spilled);
            Emit(Op.LoadConstObj, ObjIndex(null));
        }

        private void EmitStatementsValue(Statements stmts) {
            if (stmts == null || stmts.Count == 0) { Emit(Op.LoadConstObj, ObjIndex(null)); return; }
            for (int i = 0; i < stmts.Count; i++) {
                EmitExpr(stmts[i]);
                if (!_ok) return;
                if (i < stmts.Count - 1) Emit(Op.Pop, 0);
            }
        }
    }
}
