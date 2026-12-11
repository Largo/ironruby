/* ****************************************************************************
 *
 * IR_JIT_INLINE_BLOCKS (on with resume in the interpreter): a core iterator's literal block run inline in a typed body.
 * JitIterators.cs has the runtime's half and says which calls qualify.
 *
 * `n1.downto(0) do |i| swap(n1, i); permute(n1); swap(n1, i) end', a statement of the method's own, is emitted as the
 * loop the library method runs, with the block's statements in it: the bounds (or the Array) evaluated once, the block's
 * parameter and locals CLR locals of the body, `next' a jump to the loop's next turn, `break v' a jump out with v as the
 * call's value, `return' the method's return. The receiver must be what the library method runs on - an Integer (an
 * Integer that fits in an Int32 for the bounds), a plain Array - or the body deopts before the loop starts, at the
 * statement, which the generic body then runs as written.
 *
 * Inside the block the rule of a body that resumes holds per statement of the block (its own, and those of its
 * conditionals' branches): each is a point, at which the handler hands the generic body the rest of the call with a
 * continuation of the iteration (JitIterState: the iteration, the block's statement, its locals); the generic body's
 * iterator call takes it and finishes the iteration and the rest through the block's Proc (JitIterators.Continue). The
 * loop's safe point and, after a call in the block that may have run Ruby code, the check that nothing the body was
 * compiled under moved, are at the head of each iteration, where the continuation starts the iteration from its first
 * statement.
 *
 * A call in the block that may run Ruby code is made through a callee of the line's own, which a backtrace taken under it
 * finds the body's frame by (JitFrames): its point carries the block's frame and the iterator's, which CRuby shows between
 * the callee's and the method's.
 *
 * Declined: a nested iterator inline in the block, a block local whose first mention is not a statement assigning it (a
 * block local is fresh on each iteration), an empty block, a block with parameters other than one plain one.
 *
 * ***************************************************************************/

using System;
using System.Collections.Generic;
using IronRuby.Builtins;
using IronRuby.Compiler.Ast;

namespace IronRuby.Runtime.Jit {
    using MSA = System.Linq.Expressions;
    using Ast = System.Linq.Expressions.Expression;
    using RExpr = IronRuby.Compiler.Ast.Expression;
    using MethodDeclaration = IronRuby.Compiler.Ast.MethodDefinition;

    /// <summary>An iterator call run inline, while its block is emitted.</summary>
    internal sealed class JitIterSite {
        internal JitIterKind Kind;
        internal BlockDefinition Block;
        internal JitIterBlock Info;
        // the method's point of the iterator's statement
        internal int MethodPoint;
        // the block's lexical depth: its locals are keyed name@depth
        internal int Depth;
        internal MSA.ParameterExpression Receiver, Counter, Limit;
        // the body's point of the block's first statement, set when emitted
        internal int FirstPoint = -1;
        // the line of the iterator call, and the frames a backtrace shows between a callee's and the method's (JitFrames)
        internal int CallLine;
        internal int LineOffset;
        internal JitInlineFrames Frames;
    }

    /// <summary>A point inside a block run inline (JitCompiler.Iter.cs).</summary>
    internal sealed class JitIterPoint {
        internal JitIterSite Site;
        // the block's point (JitIterBlock.Points)
        internal int BlockPoint;
    }

    /// <summary>The continuation a handler builds at a point inside a block run inline (JitResumeInterp.ResumeTyped).</summary>
    internal sealed class JitIterResumeInfo {
        internal object Token;
        internal JitIterKind Kind;
        // indexes into the handler's values
        internal int Receiver, Counter, Limit;
        internal int BlockPoint;
        internal string[] Names;
        internal int[] Values;

        internal JitIterState/*!*/ MakeState(object[]/*!*/ values) {
            var locals = new object[Values.Length];
            for (int i = 0; i < locals.Length; i++) { locals[i] = values[Values[i]]; }
            return new JitIterState {
                Token = Token, Kind = Kind, Receiver = values[Receiver], Index = Convert.ToInt64(values[Counter]),
                Limit = Convert.ToInt64(values[Limit]), Point = BlockPoint, Names = Names, Values = locals,
            };
        }
    }

    internal sealed partial class JitCompiler {
        // the iterator whose block is being emitted inline, or null
        private JitIterSite _iter;
        // the deepest lexical depth whose locals are CLR locals of a block run inline (0: none)
        private int _inlineDepth;
        // the statement lists of the blocks run inline, which are lists of points of their own (EmitIterResumeList)
        private Dictionary<Statements, JitIterSite> _iterLists;
        // point -> its place in a block run inline, null for a point of the method's own (parallel to _interpPoints)
        private readonly List<JitIterPoint> _iterPoints = new List<JitIterPoint>();
        // the innermost loop being emitted is a block run inline: `next v' is its next turn, v evaluated and dropped
        private bool _jumpsAreIter;
        private int _iterCount;

        /// <summary>A local of a block run inline: a CLR local of the body, keyed name@depth (Key).</summary>
        private bool IsInlineLocal(LocalVariable/*!*/ local) {
            int depth = local.DefinitionLexicalDepth;
            return _loop == null && _inlineDepth > _scopeDepth && depth > _scopeDepth && depth <= _inlineDepth;
        }

        /// <summary>Whether a call with a block is one this body may run inline (see the top of the file).</summary>
        private bool IsInlineIterator(MethodCall/*!*/ node) {
            JitIterKind kind;
            return _loop == null && JitIterators.Enabled && JitIterators.TryGetKind(node, out kind);
        }

        // an end RangeExpression makes the literal Range of (an Integer literal that fits an Int32)
        private static bool IsIntegerLiteral(RExpr/*!*/ node) {
            var literal = node as Literal;
            return literal != null && literal.Value is int;
        }

        private MSA.Expression/*!*/ EmitInlineIterator(MethodCall/*!*/ node, out JT type) {
            JitIterKind kind;
            JitIterators.TryGetKind(node, out kind);
            // the continuation is the handler's: only a body that resumes has one
            if (!_interp) {
                _bailWouldResume = true;
                throw Bail("an iterator's block, which runs inline only in a body that resumes: " + node.MethodName);
            }
            if (_iter != null) { throw Bail("an iterator inline in the block of another"); }
            var block = (BlockDefinition)node.Block;
            var info = JitIterators.Find(block);
            if (info == null || info.Broken || info.Kind != kind) { throw Bail("an iterator's block with no labels in its generic body: " + node.MethodName); }
            if (block.Body == null || block.Body.Count == 0) { throw Bail("an iterator's empty block"); }
            // the call is the statement, or the value of `x = call': nothing of the statement before it can be done twice
            if (_currentPoint < 0 || _iterPoints.Count > _currentPoint && _iterPoints[_currentPoint] != null) { throw Bail("an iterator not at a statement"); }
            var statement = _interpPoints[_currentPoint].Statement;
            var assign = statement as SimpleAssignmentExpression;
            if (statement != node && !(assign != null && assign.Operation == null && assign.Right == node && assign.Left is LocalVariable)) {
                throw Bail("an iterator inside an expression: " + node.MethodName);
            }
            // the library's iterator, which runs its loop over what it was given without calling anything
            bool onArray = kind == JitIterKind.Each || kind == JitIterKind.EachIndex;
            bool onRange = kind == JitIterKind.RangeEach;
            RubyClass cls = onArray ? _context.GetClass(typeof(RubyArray)) : onRange ? _context.GetClass(typeof(IronRuby.Builtins.Range)) : ClassOfType(JT.Int, false);
            if (!IsPublicBuiltin(cls, node.MethodName)) { throw Bail(node.MethodName + " is not the built-in one"); }
            // an Array with a singleton class has RubyArray's CLR type too, so GuardArray cannot tell it from a plain one:
            // once some Array has a singleton `each' (or method_missing), or was extended, the call stays a call
            if (onArray && !HasPlainInstances(cls, node.MethodName)) { throw Bail(node.MethodName + " on an Array with a singleton class"); }
            if (kind == JitIterKind.Times && !(IsPublicBuiltin(cls, "<") && IsPublicBuiltin(cls, "succ"))) {
                throw Bail("times with Integer#< or #succ redefined");
            }
            LocalVariable parameter;
            if (!IronRuby.Runtime.Osr.BlockLoopInfo.TryGetParameter(block, block.DefinedScope.Depth, out parameter)) {
                throw Bail("an iterator's block with other parameters");
            }

            var site = new JitIterSite {
                Kind = kind, Block = block, Info = info, MethodPoint = _currentPoint, Depth = block.DefinedScope.Depth,
                CallLine = node.CallLine, LineOffset = (++_iterCount) * LineOffsetUnit,
            };
            site.Frames = new JitInlineFrames(info.FrameName, IteratorLabel(kind), site.CallLine);
            int id = _iterCount;

            PushScope();
            // the receiver, then the bound, in source order; a receiver of another class deopts here, before anything is done
            site.Receiver = Declare("#iter-recv@" + id, JT.Obj);
            site.Counter = Declare("#iter-i@" + id, JT.Lng);
            site.Limit = Declare("#iter-limit@" + id, JT.Lng);
            var init = new List<MSA.Expression>();
            if (onRange) {
                // the ends in source order, each an Integer that fits an Int32 or a deopt before the loop; then the Range the
                // literal makes, which is the call's value. With two Integer literals for ends the generic body's literal is one
                // object, made when it was compiled (RangeExpression), which a new one here could be told from: such a call
                // whose value is used stays a call (a statement of its own, the common case, drops it).
                var range = (RangeExpression)node.Target;
                if (IsIntegerLiteral(range.Begin) && IsIntegerLiteral(range.End) && (assign != null || !_stmtValueDropped)) {
                    throw Bail("the value of a literal Range's each");
                }
                var fromVar = Ast.Variable(typeof(long), "#from");
                var toVar = Ast.Variable(typeof(long), "#to");
                init.Add(Ast.Block(new[] { fromVar, toVar },
                    Ast.Assign(fromVar, EmitIntegerBound(range.Begin)),
                    Ast.Assign(toVar, EmitIntegerBound(range.End)),
                    Ast.Assign(site.Receiver, Ast.Call(typeof(JitIterators).GetMethod(nameof(JitIterators.MakeRange)), fromVar, toVar,
                        Ast.Constant(range.IsExclusive))),
                    Ast.Assign(site.Counter, fromVar),
                    Ast.Assign(site.Limit, range.IsExclusive ? (MSA.Expression)Ast.Subtract(toVar, Ast.Constant(1L)) : toVar)
                ));
            } else if (onArray) {
                JT rt;
                var recv = Coerce(Emit(node.Target, out rt), rt, JT.Obj);
                _canDeopt = true;
                init.Add(Ast.Assign(site.Receiver, Ast.Call(typeof(JitIterators).GetMethod(nameof(JitIterators.GuardArray)), recv)));
                init.Add(Ast.Assign(site.Counter, Ast.Constant(0L)));
                init.Add(Ast.Assign(site.Limit, Ast.Constant(0L)));
            } else {
                var from = EmitIntegerBound(node.Target);
                var fromVar = Ast.Variable(typeof(long), "#from");
                init.Add(Ast.Assign(fromVar, from));
                init.Add(Ast.Assign(site.Receiver, Ast.Convert(Ast.Convert(fromVar, typeof(int)), typeof(object))));
                if (kind == JitIterKind.Times) {
                    init.Add(Ast.Assign(site.Counter, Ast.Constant(0L)));
                    init.Add(Ast.Assign(site.Limit, fromVar));
                } else {
                    init.Add(Ast.Assign(site.Limit, EmitIntegerBound(node.Arguments.Expressions[0])));
                    init.Add(Ast.Assign(site.Counter, fromVar));
                }
                init = new List<MSA.Expression> { Ast.Block(new[] { fromVar }, init) };
            }

            // the block: its parameter and locals are this body's, keyed by their depth
            int savedInline = _inlineDepth;
            var savedBreak = _breakLabel;
            var savedContinue = _continueLabel;
            var savedValue = _breakValue;
            bool savedJumps = _jumpsAreIter;
            var exit = Ast.Label("#iter-exit");
            var cont = Ast.Label("#iter-next");
            _inlineDepth = site.Depth;
            _breakLabel = exit;
            _continueLabel = cont;
            _breakValue = null;
            _jumpsAreIter = true;
            _iter = site;
            if (_iterLists == null) { _iterLists = new Dictionary<Statements, JitIterSite>(); }
            foreach (var list in JitIterators.PointLists(block)) { _iterLists[list] = site; }
            int rubyCalls = _rubyCalls;
            MSA.ParameterExpression param = null;
            MSA.Expression body;
            MSA.ParameterExpression breakValue;
            try {
                if (parameter != null) {
                    param = Declare(Key(parameter), (kind == JitIterKind.Each) ? JT.Obj : JT.Int);
                }
                JT ignored;
                body = EmitStatements(block.Body, out ignored);
            } finally {
                breakValue = _breakValue;
                _inlineDepth = savedInline;
                _breakLabel = savedBreak;
                _continueLabel = savedContinue;
                _breakValue = savedValue;
                _jumpsAreIter = savedJumps;
                _iter = null;
            }
            if (site.FirstPoint < 0) { throw Bail("an iterator's block whose first statement is no point"); }
            bool calls = _rubyCalls != rubyCalls;

            // the loop
            MSA.Expression test, element, step;
            var counter = site.Counter;
            var array = Ast.Convert(site.Receiver, typeof(RubyArray));
            switch (kind) {
                case JitIterKind.Times:
                    test = Ast.LessThan(counter, site.Limit);
                    step = Ast.AddAssign(counter, Ast.Constant(1L));
                    element = Ast.Convert(counter, typeof(int));
                    break;
                case JitIterKind.UpTo:
                case JitIterKind.RangeEach:
                    test = Ast.LessThanOrEqual(counter, site.Limit);
                    step = Ast.AddAssign(counter, Ast.Constant(1L));
                    element = Ast.Convert(counter, typeof(int));
                    break;
                case JitIterKind.DownTo:
                    test = Ast.GreaterThanOrEqual(counter, site.Limit);
                    step = Ast.SubtractAssign(counter, Ast.Constant(1L));
                    element = Ast.Convert(counter, typeof(int));
                    break;
                case JitIterKind.Each:
                    // the length read on every turn, as the library method does (rb_ary_each)
                    test = Ast.LessThan(counter, Ast.Convert(Ast.Property(array, "Count"), typeof(long)));
                    step = Ast.AddAssign(counter, Ast.Constant(1L));
                    element = Ast.Property(array, "Item", Ast.Convert(counter, typeof(int)));
                    break;
                default:
                    test = Ast.LessThan(counter, Ast.Convert(Ast.Property(array, "Count"), typeof(long)));
                    step = Ast.AddAssign(counter, Ast.Constant(1L));
                    element = Ast.Convert(counter, typeof(int));
                    break;
            }
            var epoch = NewLoopEpoch();
            var iteration = new List<MSA.Expression>();
            iteration.Add(Ast.IfThen(Ast.Not(test), Ast.Break(exit)));
            if (param != null) { iteration.Add(Ast.Assign(param, element)); }
            // the head of the iteration is its first statement's point: a deopt at the safe point, or after a call in the
            // block that may have run Ruby code, runs the whole iteration in the generic block
            iteration.Add(Ast.Assign(_stmtVar, Ast.Constant(site.FirstPoint)));
            if (calls) { iteration.Add(CallReturnCheck()); }
            iteration.Add(EmitLoopSafePoint(epoch));
            iteration.Add(body);
            _hasLoop = true;

            var declared = PopScope();
            _declared[0].AddRange(declared);
            if (epoch != null) { _declared[0].Add(epoch); }

            var result = Ast.Variable(typeof(object), "#iter-result");
            _declared[0].Add(result);
            var code = new List<MSA.Expression>(init);
            code.Add(StartLoopEpoch(epoch));
            if (breakValue != null) { code.Add(Ast.Assign(breakValue, Ast.Constant(_noBreak))); _declared[0].Add(breakValue); }
            code.Add(Ast.Assign(result, site.Receiver));
            // `next' jumps to the step; `break' out of the loop, with the value it carries the call's
            iteration.Add(Ast.Label(cont));
            iteration.Add(step);
            code.Add(Ast.Loop(Ast.Block(typeof(void), iteration), exit));
            code.Add((breakValue != null)
                ? (MSA.Expression)Ast.Condition(Ast.Equal(breakValue, Ast.Constant(_noBreak)), result, breakValue)
                : result);
            type = JT.Obj;
            return Ast.Block(typeof(object), code);
        }

        // what the break value of a loop run inline holds until a `break' sets it (nil is a value `break' may carry)
        private static readonly object _noBreak = new object();

        private static string/*!*/ IteratorLabel(JitIterKind kind) {
            switch (kind) {
                case JitIterKind.Times: return "Integer#times";
                case JitIterKind.UpTo: return "Integer#upto";
                case JitIterKind.DownTo: return "Integer#downto";
                case JitIterKind.Each: return "Array#each";
                case JitIterKind.RangeEach: return "Range#each";
                default: return "Array#each_index";
            }
        }

        // a call's line inside a block run inline is offset by a multiple of this per block (LineOf), so that the call has a
        // callee of its own and its point the frames of the block (JitFrames)
        internal const int LineOffsetUnit = 1 << 20;

        /// <summary>
        /// The statements of a block run inline (or of a conditional's branch in it): as EmitResumeList, each a point - the
        /// method's point of the iterator's statement, with the block's point and the iteration for the handler's continuation.
        /// </summary>
        private MSA.Expression/*!*/ EmitIterResumeList(Statements/*!*/ statements, JitIterSite/*!*/ site, out JT type) {
            bool enteringPure = _pure, enteringLocal = _stmtLocalWrite;
            bool listImpure = false, listLocal = false;
            int outer = _currentPoint;
            bool outerDropped = _stmtValueDropped;
            var parts = new List<MSA.Expression>(statements.Count);
            type = JT.Obj;
            for (int i = 0; i < statements.Count; i++) {
                var statement = statements[i];
                int blockPoint = site.Info.PointOf(statement);
                if (blockPoint < 0) { throw Bail("a statement of an iterator's block with no label in its generic body"); }
                int point = _interpPoints.Count;
                _interpPoints.Add(_interpPoints[site.MethodPoint]);
                while (_iterPoints.Count < point) { _iterPoints.Add(null); }
                _iterPoints.Add(new JitIterPoint { Site = site, BlockPoint = blockPoint });
                if (site.FirstPoint < 0) { site.FirstPoint = point; }
                var live = new List<KeyValuePair<string, MSA.ParameterExpression>>();
                var liveTypes = new List<JT>();
                for (int v = 0; v < _vars.Count; v++) {
                    foreach (var entry in _vars[v]) { live.Add(entry); liveTypes.Add(_types[v][entry.Key]); }
                }
                _interpLive.Add(live);
                _interpLiveTypes.Add(liveTypes);
                _pointOf[statement] = point;
                _pure = true;
                _stmtLocalWrite = false;
                _currentPoint = point;
                _stmtValueDropped = true;
                var check = _worldCheck ? CallReturnCheck() : null;
                JT t;
                var e = Emit(statement, out t);
                if (!_pure) { listImpure = true; _effectSeen = true; }
                if (_stmtLocalWrite) { listLocal = true; }
                parts.Add((check != null)
                    ? Ast.Block(typeof(void), Ast.Assign(_stmtVar, Ast.Constant(point)), check, e)
                    : Ast.Block(typeof(void), Ast.Assign(_stmtVar, Ast.Constant(point)), e));
                type = t;
            }
            _currentPoint = outer;
            _stmtValueDropped = outerDropped;
            _pure = enteringPure && !listImpure;
            _stmtLocalWrite = enteringLocal || listLocal;
            parts.Add(Ast.Empty());
            // the value of a block's statement list is the block's, which these iterators drop
            type = JT.Obj;
            var result = Ast.Block(typeof(void), parts);
            if (outer < 0) { return Ast.Block(typeof(object), result, Ast.Constant(null, typeof(object))); }
            // back in the enclosing statement: a deopt from here on resumes at its start
            return Ast.Block(typeof(object), result, Ast.Assign(_stmtVar, Ast.Constant(outer)), Ast.Constant(null, typeof(object)));
        }

        /// <summary>The continuations of the points inside blocks run inline, by point (WrapInterpResume); null if there are none.</summary>
        private JitIterResumeInfo[] MakeIterResumeInfos(List<MSA.ParameterExpression>/*!*/ variables, List<string>/*!*/ names,
            List<MSA.Expression>/*!*/ values, int[][]/*!*/ live) {
            JitIterResumeInfo[] result = null;
            for (int k = 0; k < _iterPoints.Count && k < live.Length; k++) {
                var p = _iterPoints[k];
                if (p == null) { continue; }
                if (result == null) { result = new JitIterResumeInfo[live.Length]; }
                var site = p.Site;
                string suffix = "@" + site.Depth;
                var localNames = new List<string>();
                var localValues = new List<int>();
                for (int i = 0; i < _interpLive[k].Count; i++) {
                    string key = _interpLive[k][i].Key;
                    if (key.EndsWith(suffix, StringComparison.Ordinal) && !key.StartsWith("#", StringComparison.Ordinal)) {
                        localNames.Add(key.Substring(0, key.Length - suffix.Length));
                        localValues.Add(live[k][i]);
                    }
                }
                result[k] = new JitIterResumeInfo {
                    Token = site.Block, Kind = site.Kind, BlockPoint = p.BlockPoint,
                    Receiver = ValueIndex(variables, names, values, site.Receiver, JT.Obj),
                    Counter = ValueIndex(variables, names, values, site.Counter, JT.Lng),
                    Limit = ValueIndex(variables, names, values, site.Limit, JT.Lng),
                    Names = localNames.ToArray(), Values = localValues.ToArray(),
                };
            }
            return result;
        }

        private int ValueIndex(List<MSA.ParameterExpression>/*!*/ variables, List<string>/*!*/ names, List<MSA.Expression>/*!*/ values,
            MSA.ParameterExpression/*!*/ variable, JT type) {
            int j = variables.IndexOf(variable);
            if (j < 0) {
                j = variables.Count;
                variables.Add(variable);
                names.Add(variable.Name);
                values.Add(Coerce(variable, type, JT.Obj));
            }
            return j;
        }
    }
}
