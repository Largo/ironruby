/* ****************************************************************************
 *
 * Resume in the interpreter (IR_JIT_RESUME_INTERP=0 turns it off): the typed body's half of a resume in the interpreter (JitResumeInterp.cs has the generic
 * body's). A body that the old rule declines - something that can deopt comes after something observable - or that
 * logs its element writes so that a restart can undo them, is compiled again to resume instead (TryCompile):
 *
 *   - The statements of the method body, of its while loops' bodies, of its begin blocks' bodies and of its
 *     conditionals' branches are resume points: each starts with nothing observable done in it, so the rule that
 *     nothing that can deopt follows an effect holds per statement (EmitResumeList), and a local the statement has
 *     written counts as an effect (a resume runs the statement again with the locals as they are). #stmt holds the
 *     current point.
 *   - A deopt runs the handler around the body (WrapInterpResume): it boxes the typed locals live at #stmt and hands
 *     the rest of the call to the generic body in the interpreter (JitResumeInterp.ResumeTyped), whose value is the
 *     call's - kept in the body's type when it fits (FitInt...), handed to the entry otherwise (JitResumeResult). A
 *     deopt before the first point (#stmt < 0) leaves for the entry, which restarts the call: nothing is done yet.
 *   - The type guards the body makes most (GuardInt, GuardLong, GuardDouble, SpeculateLong, SpeculateDouble) branch to
 *     the handler instead of throwing (BranchingGuards): a CLR exception is half of what a resume costs.
 *   - Element and instance variable writes are made in place, with no undo log: a deopt after one resumes after its
 *     statement. Locals of a branch live in the function's scope, so that the handler reaches them.
 *   - A body called directly resumes its own deopts; a caller that drops its value, or returns it, takes a value
 *     that does not fit as the body's (ResumeCallSite).
 *
 * ***************************************************************************/

using System;
using System.Collections.Generic;
using System.Reflection;
using IronRuby.Compiler.Ast;

namespace IronRuby.Runtime.Jit {
    using MSA = System.Linq.Expressions;
    using Ast = System.Linq.Expressions.Expression;
    using RExpr = IronRuby.Compiler.Ast.Expression;
    using MethodDeclaration = IronRuby.Compiler.Ast.MethodDefinition;

    internal sealed partial class JitCompiler {
        // ---- the resume points -------------------------------------------------------------

        /// <summary>The statement lists whose statements are resume points (see the top of the file).</summary>
        internal static HashSet<Statements>/*!*/ ResumeLists(MethodDeclaration/*!*/ ast) {
            var result = new HashSet<Statements>();
            AddResumeList(result, ast.Body.Statements);
            return result;
        }

        private static void AddResumeList(HashSet<Statements>/*!*/ lists, Statements statements) {
            if (statements == null || statements.Count == 0) { return; }
            lists.Add(statements);
            foreach (var statement in statements) {
                // the statements of a core iterator's block a typed body may run inline (JitCompiler.Iter.cs)
                var iterator = InlineIteratorOf(statement);
                if (iterator != null) {
                    foreach (var list in JitIterators.PointLists((BlockDefinition)iterator.Block)) { lists.Add(list); }
                }
                var loop = statement as WhileLoopExpression;
                if (loop != null && !loop.IsPostTest) { AddResumeList(lists, loop.Statements); }
                var begin = statement as Body;
                if (begin != null) { AddResumeList(lists, begin.Statements); }
                // the branches of a conditional in statement position: a jump into one enters no region
                var ifs = statement as IfExpression;
                if (ifs != null) {
                    AddResumeList(lists, ifs.Body);
                    if (ifs.ElseIfClauses != null) {
                        foreach (var clause in ifs.ElseIfClauses) { AddResumeList(lists, clause.Statements); }
                    }
                }
                var unless = statement as UnlessExpression;
                if (unless != null) {
                    AddResumeList(lists, unless.Statements);
                    if (unless.ElseClause != null) { AddResumeList(lists, unless.ElseClause.Statements); }
                }
            }
        }

        /// <summary>The iterator call with a literal block a statement is, or whose value it assigns to a local, if it may run inline.</summary>
        private static MethodCall InlineIteratorOf(RExpr/*!*/ statement) {
            if (!JitIterators.Enabled) { return null; }
            var assign = statement as SimpleAssignmentExpression;
            var call = (assign != null && assign.Operation == null && assign.Left is LocalVariable) ? assign.Right as MethodCall : statement as MethodCall;
            JitIterKind kind;
            return (call != null && JitIterators.TryGetKind(call, out kind)) ? call : null;
        }

        // Every statement of the list has a point the generic body can jump to (a statement it has transformed twice, or one
        // of a list it does not mark, has none).
        private bool HasResumePoints(Statements/*!*/ statements) {
            foreach (var statement in statements) {
                var point = _interpTable.Find(statement);
                if (point == null || !JitResumeInterp.CanResume(point)) { return false; }
            }
            return true;
        }

        private MSA.Expression/*!*/ EmitResumeList(Statements/*!*/ statements, out JT type) {
            bool enteringPure = _pure, enteringLocal = _stmtLocalWrite;
            bool listImpure = false, listLocal = false;
            int outer = _currentPoint;
            bool outerDropped = _stmtValueDropped;
            var parts = new List<MSA.Expression>(statements.Count);
            type = JT.Obj;
            for (int i = 0; i < statements.Count; i++) {
                var statement = statements[i];
                // every typed local is a CLR variable of the function's scope in this mode (EmitRegion), so the handler
                // reaches all of them: the ones in scope here are the live ones
                int point = _interpPoints.Count;
                _interpPoints.Add(_interpTable.Find(statement));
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
                _stmtValueDropped = i < statements.Count - 1;
                // after a call that may have run Ruby code: nothing of this statement is done yet, so a resume here is exact
                var check = _worldCheck ? CallReturnCheck() : null;
                // A body that takes its block enters its light frame (WrapYieldFrame) with a safe point, after the entry's guards:
                // a signal handler waiting there runs Ruby code, which may redefine an operator the body has inlined. So its first
                // statement checks too, and resumes there, in the frame it is in - not a deopt out of the frame to the entry, which
                // a body that resumes lets none of out to its callers (JitCode.Deopts), and which would leave the frame first.
                if (check == null && i == 0 && _takesBlock && statements == MethodStatements) {
                    check = CallReturnCheck();
                    _entryWorldCheck = true;
                }
                JT t;
                var e = Emit(statement, out t);
                if (!_pure) { listImpure = true; _effectSeen = true; }
                if (_stmtLocalWrite) { listLocal = true; }
                parts.Add((check != null)
                    ? Ast.Block(e.Type, Ast.Assign(_stmtVar, Ast.Constant(point)), check, e)
                    : Ast.Block(e.Type, Ast.Assign(_stmtVar, Ast.Constant(point)), e));
                type = t;
            }
            _currentPoint = outer;
            _stmtValueDropped = outerDropped;
            _pure = enteringPure && !listImpure;
            _stmtLocalWrite = enteringLocal || listLocal;
            var result = (parts.Count == 1) ? parts[0] : Ast.Block(ClrType(type), parts);
            if (outer < 0) { return result; }
            // back in the enclosing statement: a deopt from here on resumes at its start
            if (result.Type == typeof(void)) {
                return Ast.Block(result, Ast.Assign(_stmtVar, Ast.Constant(outer)), Ast.Empty());
            }
            var value = Ast.Variable(result.Type, "#list");
            return Ast.Block(result.Type, new[] { value }, Ast.Assign(value, result), Ast.Assign(_stmtVar, Ast.Constant(outer)), value);
        }

        // ---- the handler -------------------------------------------------------------------

        /// <summary>
        /// The body in the handler that resumes it: a deopt at a resume point - thrown, or a branching guard's jump to
        /// #deopt - runs the rest of the method in the interpreter with the function-scope locals; one before any (#stmt < 0)
        /// leaves for the entry, which restarts the call in the generic body.
        /// </summary>
        private MSA.Expression/*!*/ WrapInterpResume(MSA.Expression/*!*/ body, MethodDeclaration/*!*/ ast) {
            // every variable live at some point, once
            var names = new List<string>();
            var variables = new List<MSA.ParameterExpression>();
            var values = new List<MSA.Expression>();
            var live = new int[_interpLive.Count][];
            for (int k = 0; k < live.Length; k++) {
                var indexes = new List<int>();
                for (int i = 0; i < _interpLive[k].Count; i++) {
                    var entry = _interpLive[k][i];
                    int j = variables.IndexOf(entry.Value);
                    if (j < 0) {
                        j = variables.Count;
                        variables.Add(entry.Value);
                        names.Add(entry.Key);
                        values.Add(Coerce(entry.Value, _interpLiveTypes[k][i], JT.Obj));
                    }
                    indexes.Add(j);
                }
                live[k] = indexes.ToArray();
            }
            // the parameters, which the generic body is called with
            var parameters = new int[_paramExprs.Length];
            for (int i = 0; i < _paramExprs.Length; i++) {
                int j = variables.IndexOf(_paramExprs[i]);
                if (j < 0) {
                    j = variables.Count;
                    variables.Add(_paramExprs[i]);
                    names.Add(_paramNames[i]);
                    values.Add(Coerce(_paramExprs[i], _resolvedTypes[i], JT.Obj));
                }
                parameters[i] = j;
            }
            // the continuations of the points inside blocks run inline (JitCompiler.Iter.cs), whose variables may come in here
            var iterInfos = MakeIterResumeInfos(variables, names, values, live);
            var slotNames = _interpTable.SlotNames;
            var slots = new int[names.Count];
            for (int i = 0; i < slots.Length; i++) {
                slots[i] = Array.IndexOf(slotNames, names[i]);
            }
            var info = new JitInterpResumeInfo {
                Name = ast.Name, Points = _interpPoints.ToArray(), Live = live, Slots = slots, SlotCount = slotNames.Length, SlotNames = slotNames,
                Parameters = parameters, Iter = iterInfos,
            };
            _interpInfo = info;
            if (_siteObjects != null) {
                foreach (var site in _siteObjects) { site.Info = info; }
            }
            if (_keptSlots != null) {
                foreach (var kept in _keptSlots) { kept.Key.Index = variables.IndexOf(kept.Value); }
            }
            if (JitRuntime.Verbose || JitResumeInterp.Verbose) {
                Console.Error.WriteLine("[jit] {0}: resumes in the interpreter at {1} statements, locals {2}", ast.Name, _interpPoints.Count,
                    String.Join(",", names));
            }

            // a deopt before the first statement - an entry-level load, a guard on a parameter - restarts the call (the
            // entry's handler), which is the generic body run from the top with the arguments the call passed
            bool first = _interpPoints.Count > 0 && ast.Body.Statements != null && ast.Body.Statements.Count > 0 &&
                _pointOf.ContainsKey(ast.Body.Statements[0]);
            if (!first) { _interpRestarts = true; }

            var deoptLabel = Ast.Label("#deopt");
            _interpUnguardedBody = body;
            body = new BranchingGuards(deoptLabel, _selfCalls).Visit(body);
            var resultType = body.Type;
            var result = Ast.Variable(resultType, "#result");
            var deopt = Ast.Variable(typeof(JitDeoptException), "#deopt");
            var end = Ast.Label("#end");

            // a body that takes its block hands it to the generic body (JitCompiler.Yield.cs)
            MSA.Expression resumed = Ast.Call(typeof(JitResumeInterp).GetMethod("ResumeTyped"), Ast.Constant(info), _stmtVar, _self,
                Ast.NewArrayInit(typeof(object), values), (MSA.Expression)_madeScope ?? Ast.Constant(null, typeof(JitCallScope)),
                _takesBlock ? (MSA.Expression)BlockParameter : Ast.Constant(null, typeof(IronRuby.Builtins.Proc)));
            var fit = JitResumeInterp.FitMethod(resultType);
            var resume = (fit != null) ? Ast.Call(fit, resumed) : (MSA.Expression)Ast.Convert(resumed, resultType);

            // The body as its entry calls it (JitCode.EntryLambda): its value boxed, as the entry would box it, so that a resumed
            // value its type cannot hold is simply the call's value - no JitResumeResult, which is a CLR exception more.
            if (resultType != typeof(object)) {
                var boxed = Ast.Variable(typeof(object), "#boxed");
                var boxedEnd = Ast.Label("#boxed-end");
                var boxedDeopt = Ast.Label("#boxed-deopt");
                var entryBody = new BranchingGuards(boxedDeopt, _selfCalls).Visit(_interpUnguardedBody);
                var handlers = new List<MSA.CatchBlock> {
                    Ast.Catch(deopt, Ast.Block(
                        Ast.IfThen(Ast.LessThan(_stmtVar, Ast.Constant(0)), Ast.Rethrow()),
                        Ast.Assign(boxed, resumed),
                        Ast.Empty()
                    ))
                };
                if (_passesResumeResult) {
                    // the resumed value of a body this one called directly and returns, which this one's type could not hold
                    var passed = Ast.Variable(typeof(JitResumeResult), "#passed");
                    handlers.Add(Ast.Catch(passed, Ast.Block(Ast.Assign(boxed, Ast.Field(passed, nameof(JitResumeResult.Value))), Ast.Empty())));
                }
                _interpEntryBody = Ast.Block(typeof(object), new[] { boxed },
                    Ast.Assign(_stmtVar, Ast.Constant(first ? 0 : -1)),
                    Ast.TryCatch(
                        Ast.Block(Ast.Assign(boxed, (resultType == typeof(long)) ? Ast.Call(JitRuntime.M("NarrowLong"), entryBody) : JitRuntime.BoxResult(entryBody)), Ast.Empty()),
                        handlers.ToArray()
                    ),
                    Ast.Goto(boxedEnd),
                    Ast.Label(boxedDeopt),
                    Ast.IfThen(Ast.LessThan(_stmtVar, Ast.Constant(0)), Ast.Call(JitRuntime.M("RaiseDeopt"))),
                    Ast.Assign(boxed, resumed),
                    Ast.Label(boxedEnd),
                    boxed
                );
            }

            return Ast.Block(resultType, new[] { result },
                Ast.Assign(_stmtVar, Ast.Constant(first ? 0 : -1)),
                Ast.TryCatch(
                    Ast.Block(Ast.Assign(result, body), Ast.Empty()),
                    Ast.Catch(deopt, Ast.Block(
                        Ast.IfThen(Ast.LessThan(_stmtVar, Ast.Constant(0)), Ast.Rethrow()),
                        Ast.Assign(result, resume),
                        Ast.Empty()
                    ))
                ),
                Ast.Goto(end),
                // a branching guard failed (BranchingGuards)
                Ast.Label(deoptLabel),
                Ast.IfThen(Ast.LessThan(_stmtVar, Ast.Constant(0)), Ast.Call(JitRuntime.M("RaiseDeopt"))),
                Ast.Assign(result, resume),
                Ast.Label(end),
                result
            );
        }

        /// <summary>
        /// The type guards and the helpers the body calls most as tests that branch to the handler when they fail
        /// (JitRuntime.TryGuardInt, AddIntBranch and the others): the same test the helper makes, and the jump the handler is
        /// at instead of a CLR exception, which is most of what a deopt costs. A helper's branching form answers false where
        /// it would throw, with its value, if it has one, in a last out parameter; its fast path is inlined and answers true,
        /// which the CLR JIT folds into the test. Not into the
        /// lambdas nested in the body (a bound callee's own body), whose deopts are their own.
        /// </summary>
        private sealed class BranchingGuards : MSA.ExpressionVisitor {
            private enum Form { Out, Done }

            private static readonly Dictionary<MethodInfo, KeyValuePair<MethodInfo, Form>>/*!*/ _tests = MakeTests();

            private static Dictionary<MethodInfo, KeyValuePair<MethodInfo, Form>>/*!*/ MakeTests() {
                var result = new Dictionary<MethodInfo, KeyValuePair<MethodInfo, Form>>();
                Action<string, string> add = (name, branch) => {
                    MethodInfo helper = JitRuntime.M(name), test = JitRuntime.M(branch);
                    Form form = (helper.ReturnType == typeof(void)) ? Form.Done : Form.Out;
                    result.Add(helper, new KeyValuePair<MethodInfo, Form>(test, form));
                };
                add("GuardInt", "TryGuardInt");
                add("GuardLong", "TryGuardLong");
                add("SpeculateLong", "TryGuardLong");
                add("GuardDouble", "TryGuardDouble");
                add("SpeculateDouble", "TrySpeculateDouble");
                foreach (var name in new[] { "AddInt", "SubInt", "MulInt", "AddLong", "SubLong", "MulLong", "ReadSelfAttr", "WriteAttr",
                    "ReadStructMember", "WriteStructMember", "IndexInt", "IndexLong", "IndexObj", "IndexStoreInt", "IndexStoreLong",
                    "SizeOf", "IsNil", "IsIdentical" }) {
                    add(name, name + "Branch");
                }
                return result;
            }

            private static readonly MethodInfo/*!*/ _callReturnDeopt = JitRuntime.M("CallReturnDeopt");

            private readonly MSA.LabelTarget/*!*/ _deopt;
            private readonly HashSet<MSA.Expression>/*!*/ _selfCalls;

            // selfCalls: the self-calls, which StackCheckPlacer finds by identity; one rebuilt here (a guard in its arguments) is
            // added, so that the check is still placed before it
            internal BranchingGuards(MSA.LabelTarget/*!*/ deopt, HashSet<MSA.Expression>/*!*/ selfCalls) {
                _deopt = deopt;
                _selfCalls = selfCalls;
            }

            protected override MSA.Expression/*!*/ VisitLambda<T>(MSA.Expression<T>/*!*/ node) {
                return node;
            }

            protected override MSA.Expression/*!*/ VisitInvocation(MSA.InvocationExpression/*!*/ node) {
                var result = base.VisitInvocation(node);
                if (result != node && _selfCalls.Contains(node)) { _selfCalls.Add(result); }
                return result;
            }

            protected override MSA.Expression/*!*/ VisitMethodCall(MSA.MethodCallExpression/*!*/ node) {
                KeyValuePair<MethodInfo, Form> test;
                if (node.Method == _callReturnDeopt) { return Ast.Goto(_deopt); }
                if (node.Object == null && _tests.TryGetValue(node.Method, out test)) {
                    var arguments = new List<MSA.Expression>(node.Arguments.Count + 1);
                    foreach (var argument in node.Arguments) { arguments.Add(Visit(argument)); }
                    switch (test.Value) {
                        case Form.Done:
                            return Ast.IfThen(Ast.Not(Ast.Call(test.Key, arguments)), Ast.Goto(_deopt));
                        default: {
                            var value = Ast.Variable(node.Type, "#guarded");
                            arguments.Add(value);
                            return Ast.Block(node.Type, new[] { value },
                                Ast.IfThen(Ast.Not(Ast.Call(test.Key, arguments)), Ast.Goto(_deopt)),
                                value
                            );
                        }
                    }
                }
                return base.VisitMethodCall(node);
            }
        }

        // the body before its guards branch (each wrapping has labels of its own), and the wrapping the entry calls
        private MSA.Expression _interpUnguardedBody, _interpEntryBody;

        // The locals the method's rescue, else and ensure clauses read, anywhere in it (EmitRaise); computed once.
        private HashSet<string> _clauseReads;

        private HashSet<string>/*!*/ ClauseReads {
            get {
                if (_clauseReads == null) {
                    var walker = new ClauseWalker();
                    if (_ast != null) { _ast.Body.Walk(walker); }
                    _clauseReads = walker.Reads.Names;
                }
                return _clauseReads;
            }
        }

        private sealed class ClauseWalker : Walker {
            internal readonly LocalReads/*!*/ Reads = new LocalReads();

            public override bool Enter(Body/*!*/ node) {
                WalkStatements(node.ElseStatements);
                WalkStatements(node.EnsureStatements);
                return true;
            }

            // the clause's statements, not its target (`=> e' is written, not read)
            public override bool Enter(RescueClause/*!*/ node) {
                WalkStatements(node.Statements);
                return false;
            }

            public override bool Enter(BlockDefinition/*!*/ node) { return false; }
            public override bool Enter(MethodDefinition/*!*/ node) { return false; }

            private void WalkStatements(Statements statements) {
                if (statements == null) { return; }
                foreach (var statement in statements) { statement.Walk(Reads); }
            }
        }

        // The local variables a node reads (EmitRaise).
        private sealed class LocalReads : Walker {
            internal readonly HashSet<string>/*!*/ Names = new HashSet<string>();
            internal readonly List<LocalVariable>/*!*/ Locals = new List<LocalVariable>();

            public override bool Enter(LocalVariable/*!*/ node) {
                Names.Add(node.Name);
                Locals.Add(node);
                return false;
            }

            // the right side too, which Walker.Walk(ParallelAssignmentExpression) leaves out: `raise((a, b = [x, 1]).inspect)' reads x
            public override bool Enter(ParallelAssignmentExpression/*!*/ node) {
                foreach (var value in node.Right) {
                    value.Walk(this);
                }
                return true;
            }
        }

        // ---- calls that may run Ruby code ----------------------------------------------------
        // A body called directly that resumes in the interpreter runs the rest of its call as generic code, which may redefine a
        // method, reassign a constant or enable a TracePoint; so may a body that calls one, and a self-call of a body that
        // resumes (JitCode.RunsRuby). The caller was compiled under what its entry checked: what it inlined, folded or bound
        // may be stale once such a call returns. So the call must end its statement - the statement itself, or the value of
        // `x = call' - or be the body's value; and every statement after it (in emission order, and the head of a loop whose
        // body makes one) starts by checking that nothing the body was compiled under changed and that nothing is traced
        // (CallReturnCheck), and resumes there in the interpreter if not. A body that does not resume takes such a call only
        // as its value: it is tried again in resume mode.

        // the body calls a body that may run Ruby code (JitCode.RunsRuby); how many such calls it has emitted (EmitWhile)
        private bool _runsRuby;
        private int _rubyCalls;
        // one has been emitted: every resume point from here on starts with CallReturnCheck
        private bool _worldCheck;
        // the first statement of a body that takes its block checks the world (EmitResumeList)
        private bool _entryWorldCheck;
        // the calls that end a statement of a resume list (RubyCall)
        private HashSet<Node> _statementEnds;

        /// <summary>A call of a body that may run Ruby code (see above) at <paramref name="node"/>: bails out where it may not be made.</summary>
        private void RubyCall(MethodCall/*!*/ node) {
            RubyCall(node, node.MethodName);
        }

        // (a yield is such a call too: JitCompiler.Yield.cs)
        private void RubyCall(RExpr/*!*/ node, string/*!*/ name) {
            _runsRuby = true;
            _rubyCalls++;
            // an argument of a direct call that ends its statement (EmitDirectCall, FallbackAfterRubyArgument)
            if (node == _rubyArgumentAllowed) {
                if (_interp) { _worldCheck = true; }
                return;
            }
            if (_valueReturned == null) { ClassifyResultUses(); }
            if (_valueReturned.Contains(node)) { return; }
            bool ends = _ast != null && StatementEnds.Contains(node);
            if (ends && _interp) {
                _worldCheck = true;
                return;
            }
            if (ends) { _bailWouldResume = true; }
            throw Bail("a call of " + name + ", which may run Ruby code, " +
                (ends ? "followed by more of a body that does not resume" : "with more of its statement after it"));
        }

        // the calls of StatementEnds that are the condition of a conditional statement: only their truth is used
        private readonly HashSet<Node>/*!*/ _conditionEnds = new HashSet<Node>();

        /// <summary>
        /// A self-call typed Bool that is the condition of a conditional statement (StatementEnds): a resumed call whose value is
        /// no Boolean (JitResumeInterp.FitBool) is taken for its truth, which is all the condition looks at.
        /// </summary>
        private MSA.Expression ConditionCallSite(MethodCall/*!*/ node, MSA.Expression/*!*/ call) {
            if (call.Type != typeof(bool) || !StatementEnds.Contains(node) || !_conditionEnds.Contains(node)) { return null; }
            var value = Ast.Variable(typeof(bool), "#cond");
            var resumed = Ast.Variable(typeof(JitResumeResult), "#resumed");
            return Ast.Block(typeof(bool), new[] { value },
                Ast.TryCatch(Ast.Block(Ast.Assign(value, call), Ast.Empty()),
                    Ast.Catch(resumed, Ast.Block(Ast.Assign(value, Ast.Call(typeof(RubyOps).GetMethod("IsTrue", new[] { typeof(object) }),
                        Ast.Field(resumed, nameof(JitResumeResult.Value)))), Ast.Empty()))),
                value
            );
        }

        private HashSet<Node>/*!*/ StatementEnds {
            get {
                if (_statementEnds == null) {
                    _statementEnds = new HashSet<Node>();
                    AddStatementEnds(_resumeLists ?? ResumeLists(_ast), _statementEnds, _conditionEnds);
                }
                return _statementEnds;
            }
        }

        /// <summary>
        /// The calls that end a statement of the resume lists <paramref name="lists"/> (RubyCall), and of them the conditions of
        /// an if or unless (<paramref name="conditionEnds"/>); also what JitScreen takes as where a body that resumes may call
        /// Ruby code.
        /// </summary>
        internal static void AddStatementEnds(HashSet<Statements>/*!*/ lists, HashSet<Node>/*!*/ ends, HashSet<Node>/*!*/ conditionEnds) {
            foreach (var list in lists) {
                foreach (var statement in list) {
                    // (a yield runs Ruby code too: JitCompiler.Yield.cs)
                    if (statement is MethodCall || statement is YieldCall) { ends.Add(statement); }
                    // `return x if m(...)': the call ends what is evaluated before a branch's first statement, a point
                    // of its own, or the next statement - each starting with the check
                    var ifs = statement as IfExpression;
                    if (ifs != null && (ifs.Condition is MethodCall || ifs.Condition is YieldCall) && (ifs.ElseIfClauses == null || ifs.ElseIfClauses.Count == 0)) {
                        ends.Add(ifs.Condition);
                        conditionEnds.Add(ifs.Condition);
                    }
                    var unless = statement as UnlessExpression;
                    if (unless != null && (unless.Condition is MethodCall || unless.Condition is YieldCall)) {
                        ends.Add(unless.Condition);
                        conditionEnds.Add(unless.Condition);
                    }
                    var assign = statement as SimpleAssignmentExpression;
                    if (assign != null && assign.Operation == null && assign.Left is LocalVariable && (assign.Right is MethodCall || assign.Right is YieldCall)) {
                        ends.Add(assign.Right);
                    }
                    // `@x = m(...)': the store after the call does not deopt (JitRuntime.SetIVarAfterCall)
                    if (assign != null && assign.Operation == null && assign.Left is InstanceVariable && assign.Right is MethodCall) {
                        ends.Add(assign.Right);
                    }
                }
            }
        }

        // the argument of the direct call being emitted that may be a call that may run Ruby code (EmitDirectCall)
        private RExpr _rubyArgumentAllowed;

        // The scope a call through a site made of the typed locals (JitSelfCallSite.Invoke), for the resume at the next
        // statement; null until one has. A variable of the function's scope; null if the body makes no such call.
        private MSA.ParameterExpression _madeScope;
        // a call is made that sets it (an unset one is replaced with null when the body is done); one through a site with an
        // explicit receiver, after which the world checks test it (CallReturnCheck, UnusedMadeScope)
        private bool _madeScopeSet, _receiverSiteScope;

        // `x = m(...)': x, for the call m; null for a call whose value is no local's
        private string AssignedLocal(MethodCall/*!*/ node) {
            foreach (var list in _resumeLists ?? ResumeLists(_ast)) {
                foreach (var statement in list) {
                    var assign = statement as SimpleAssignmentExpression;
                    var local = (assign != null && assign.Operation == null && assign.Right == node) ? assign.Left as LocalVariable : null;
                    if (local != null) { return local.Name; }
                }
            }
            return null;
        }

        /// <summary>
        /// Whether `x = o.m(...)' at <paramref name="node"/> assigns a parameter of the block of an iterator the typed body runs
        /// inline (`3.times { |j| j = o.m(j) }'): a value kept for the resume at the next statement (KeepInLocal) would outlive
        /// the iterator binding the parameter for the next iteration, which the resume would then undo.
        /// </summary>
        private bool AssignsIteratorParameter(MethodCall/*!*/ node) {
            LocalVariable local = null;
            var lists = _resumeLists ?? ResumeLists(_ast);
            foreach (var list in lists) {
                foreach (var statement in list) {
                    var assign = statement as SimpleAssignmentExpression;
                    if (assign != null && assign.Operation == null && assign.Right == node) { local = assign.Left as LocalVariable; }
                }
            }
            if (local == null) { return false; }
            foreach (var list in lists) {
                foreach (var statement in list) {
                    var iterator = InlineIteratorOf(statement);
                    var ps = (iterator != null) ? ((BlockDefinition)iterator.Block).Parameters : null;
                    if (ps == null) { continue; }
                    foreach (var p in ps.Mandatory) {
                        if (SameLocal(p as LocalVariable, local)) { return true; }
                    }
                    foreach (var o in ps.Optional) {
                        if (SameLocal(o.Left as LocalVariable, local)) { return true; }
                    }
                    if (SameLocal(ps.Unsplat as LocalVariable, local) || SameLocal(ps.Block, local)) { return true; }
                }
            }
            return false;
        }

        private static bool SameLocal(LocalVariable a, LocalVariable/*!*/ b) {
            return a != null && a.Name == b.Name && a.DefinitionLexicalDepth == b.DefinitionLexicalDepth;
        }

        // What evaluating the arguments from <paramref name="start"/> on assumes of the world: nothing, for a local, a literal, self.
        private static bool AssumesNothing(RExpr[]/*!*/ arguments, int start) {
            for (int i = start; i < arguments.Length; i++) {
                var a = arguments[i];
                if (!(a is LocalVariable || a is SelfReference || a is Literal)) { return false; }
            }
            return true;
        }

        /// <summary>
        /// A direct call `m(..., c(...), x, ...)' whose argument c may have run Ruby code (RubyCall): if what the body was compiled
        /// under moved, the body bound for m may not be m's, so the call is made through its site, on the arguments evaluated
        /// (JitSelfCallSite), and the body resumes at its next statement (CallReturnCheck finds the same move there). Only where
        /// nothing of the body comes after the call in its statement: the statement itself, the value of `x = m(...)', or the
        /// body's value.
        /// </summary>
        private MSA.Expression/*!*/ FallbackAfterRubyArgument(MethodCall/*!*/ node, JitCallee/*!*/ callee, MSA.Expression[]/*!*/ callArgs) {
            var code = callee.Code;
            int argc = callArgs.Length - 1;
            if (_valueReturned == null) { ClassifyResultUses(); }
            bool returned = _valueReturned.Contains(node);
            bool ends = _ast != null && StatementEnds.Contains(node);
            if (!returned && !(ends && _interp)) {
                if (ends) { _bailWouldResume = true; }
                throw Bail("a call of " + node.MethodName + " after an argument that may run Ruby code, with more of the body after it");
            }
            if (node.Target != null || argc > JitSelfCallSite.MaxArity || _constantScope == null) {
                throw Bail("a call of " + node.MethodName + " after an argument that may run Ruby code, which it cannot make through a site");
            }
            if (code.ReturnType != JT.Obj && !_valueDropped.Contains(node)) {
                throw Bail("a call of " + node.MethodName + " typed " + code.ReturnType + " after an argument that may run Ruby code");
            }
            var temps = new MSA.ParameterExpression[argc];
            var body = new List<MSA.Expression>();
            var typedArgs = new MSA.Expression[argc + 1];
            var boxed = new MSA.Expression[argc];
            typedArgs[0] = callArgs[0];
            for (int i = 0; i < argc; i++) {
                temps[i] = Ast.Variable(callArgs[i + 1].Type, "#arg" + i);
                body.Add(Ast.Assign(temps[i], callArgs[i + 1]));
                typedArgs[i + 1] = temps[i];
                boxed[i] = Coerce(temps[i], code.ParameterTypes[i], JT.Obj);
            }
            MSA.Expression invoke = Ast.Invoke(callee.Target, typedArgs);
            if (code.InterpResumes && callee.Spec != null) {
                invoke = Ast.Block(invoke.Type, JitStub.CountEntry(callee.Spec), invoke);
            }
            MSA.Expression[] liveValues;
            var site = NewCallSite(node, argc, false, out liveValues);
            if (_madeScope == null) { _madeScope = Ast.Variable(typeof(JitCallScope), "#madeScope"); }
            _madeScopeSet = true;
            MSA.Expression generic = Ast.Block(
                Ast.Assign(_madeScope, Ast.New(typeof(JitCallScope))),
                HelperCall(node, typeof(JitSelfCallSite).GetMethod("Invoke"), Ast.Constant(site), Ast.Constant(_constantScope, typeof(RubyScope)), _self,
                    Ast.NewArrayInit(typeof(object), boxed), Ast.NewArrayInit(typeof(object), liveValues), _madeScope)
            );
            if (invoke.Type != typeof(object)) {
                generic = Ast.Block(invoke.Type, generic, Ast.Default(invoke.Type));
            }
            body.Add(Ast.Condition(WorldMoved(), generic, invoke));
            return Ast.Block(invoke.Type, temps, body);
        }

        /// <summary>
        /// The site of the call <paramref name="node"/> as the generic body makes it (JitSelfCallSite), and the typed locals boxed
        /// (<paramref name="liveValues"/>), for the scope a call that asks for it is made with (JitSelfCallSite.MakeScope).
        /// </summary>
        private JitSelfCallSite/*!*/ NewCallSite(MethodCall/*!*/ node, int argc, bool explicitReceiver, out MSA.Expression[]/*!*/ liveValues) {
            // the scope the site may call with has no block (JitSelfCallSite.MakeScope): a string eval in it (`yield',
            // block_given?) would not see the caller's, so the body is entered only for calls without one (JitCode.AssumesNoBlock)
            _siteScopeWithoutBlock = true;
            var slotNames = (_interpTable != null) ? _interpTable.SlotNames : null;
            var liveNames = new List<string>();
            for (int v = 0; v < _vars.Count; v++) {
                foreach (var entry in _vars[v]) { liveNames.Add(entry.Key); }
            }
            if (slotNames == null) { slotNames = liveNames.ToArray(); }
            var liveSlots = new int[liveNames.Count];
            for (int i = 0; i < liveSlots.Length; i++) { liveSlots[i] = Array.IndexOf(slotNames, liveNames[i]); }
            string assigned = AssignedLocal(node);
            liveValues = LiveValues();
            var site = new JitSelfCallSite(_context, node, node.MethodName, argc,
                new MethodFrameShape(slotNames, _ast.Parameters.Mandatory.Length << 2, _ast.Name), _constantScope.GetMethodDefinitionOwner(),
                liveSlots, (assigned != null) ? Array.IndexOf(slotNames, assigned) : -1, explicitReceiver ? _constantScope : null);
            if (explicitReceiver) { (_siteObjects ?? (_siteObjects = new List<JitSelfCallSite>())).Add(site); }
            return site;
        }

        // the sites with an explicit receiver the body calls through, which are told its resume info (JitSelfCallSite.ScopeRequired)
        private List<JitSelfCallSite> _siteObjects;
        // the locals a value they could not hold is kept for (KeepInLocal), each with the slot WrapInterpResume finds it at
        private List<KeyValuePair<JitKeptSlot, MSA.ParameterExpression>> _keptSlots;

        // the typed locals in scope, boxed, in the order NewCallSite gives the site their slots
        private MSA.Expression[]/*!*/ LiveValues() {
            var values = new List<MSA.Expression>();
            for (int v = 0; v < _vars.Count; v++) {
                foreach (var entry in _vars[v]) { values.Add(Coerce(entry.Value, _types[v][entry.Key], JT.Obj)); }
            }
            return values.ToArray();
        }

        /// <summary>
        /// Whether what the body was compiled under moved, or a TracePoint is on (CallReturnStale): the fast test is the safe-point
        /// word against the epoch the body was compiled at, an immediate, and the tracing flag.
        /// </summary>
        private MSA.Expression/*!*/ WorldMoved() {
            var word = Ast.Property(null, typeof(RubyUtils).GetProperty("SafePointWord"));
            var guard = Ast.Constant(_loopGuard);
            var moved = Ast.OrElse(
                Ast.AndAlso(Ast.NotEqual(word, Ast.Constant(_compileEpoch)), Ast.NotEqual(word, Ast.Field(guard, JitLoopGuard.EpochField))),
                Ast.NotEqual(Ast.Field(null, typeof(IronRuby.Builtins.TracePoint).GetField("ActiveEvents")), Ast.Constant(0))
            );
            return Ast.AndAlso(moved, Ast.Call(JitRuntime.M("CallReturnStale"), guard));
        }

        /// <summary>
        /// At the start of a statement after a call that may have run Ruby code: if what the body was compiled under moved, or a
        /// TracePoint is on, a deopt there, which resumes at the statement (BranchingGuards makes it a jump). The fast test is the
        /// safe-point word against the epoch the body was compiled at, an immediate, and the tracing flag.
        /// </summary>
        /// (Not a deopt the body's callers see, nor one after an effect: it is at a resume point, always taken as a jump.)
        private MSA.Expression/*!*/ CallReturnCheck() {
            MSA.Expression moved = WorldMoved();
            // a call through a site with an explicit receiver (JitCompiler.Calls.cs) whose value the body's local could not
            // hold (JitCallScope.Keep): the rest is resumed with it
            if (_madeScope != null && _receiverCallees != null) {
                moved = Ast.OrElse(Ast.Call(typeof(JitCallScope).GetMethod(nameof(JitCallScope.Made)), _madeScope), moved);
            }
            return Ast.IfThen(moved, Ast.Call(JitRuntime.M("CallReturnDeopt")));
        }

        // ---- calls of bodies that resume -----------------------------------------------------

        // The statements whose value nothing takes, and those whose value is the method's (see ResumeCallSite).
        private HashSet<Node> _valueDropped, _valueReturned;
        // a call whose JitResumeResult leaves this body as its own value (ResumeCallSite)
        private bool _passesResumeResult;

        private void ClassifyResultUses() {
            _valueDropped = new HashSet<Node>();
            _valueReturned = new HashSet<Node>();
            if (_ast != null) { ClassifyResultUses(_ast, _valueDropped, _valueReturned); }
        }

        /// <summary>
        /// The statements of <paramref name="ast"/> whose value nothing takes, and those whose value is the method's; also what
        /// JitScreen takes as the value a body that does not resume may end with.
        /// </summary>
        internal static void ClassifyResultUses(MethodDeclaration/*!*/ ast, HashSet<Node>/*!*/ dropped, HashSet<Node>/*!*/ returned) {
            var body = ast.Body;
            if (body.Statements == null) { return; }
            // a rescue, else or ensure clause comes after the statements: their last one's value is not simply returned
            bool plain = body.RescueClauses == null && body.ElseStatements == null && body.EnsureStatements == null;
            ClassifyResultUses(body.Statements, true, plain, dropped, returned);
        }

        private static void ClassifyResultUses(Statements/*!*/ statements, bool used, bool returned, HashSet<Node>/*!*/ droppedSet,
            HashSet<Node>/*!*/ returnedSet) {
            for (int i = 0; i < statements.Count; i++) {
                bool last = i == statements.Count - 1;
                ClassifyResultUse(statements[i], used && last, returned && last, droppedSet, returnedSet);
            }
        }

        private static void ClassifyResultUse(RExpr/*!*/ node, bool used, bool returned, HashSet<Node>/*!*/ droppedSet,
            HashSet<Node>/*!*/ returnedSet) {
            if (!used) { droppedSet.Add(node); }
            if (returned) { returnedSet.Add(node); }
            // `return m(...)' (or `return C.new(...)'), wherever the statement is: the call's value is the method's
            var jump = node as ReturnStatement;
            if (jump != null && jump.Arguments != null && jump.Arguments.Expressions.Length == 1 && jump.Arguments.Expressions[0] is MethodCall) {
                returnedSet.Add(jump.Arguments.Expressions[0]);
                return;
            }
            // the value of a block an iterator runs is dropped (JitCompiler.Iter.cs)
            var iterator = InlineIteratorOf(node);
            if (iterator != null) { ClassifyResultUses(((BlockDefinition)iterator.Block).Body, false, false, droppedSet, returnedSet); }
            var ifs = node as IfExpression;
            if (ifs != null) {
                ClassifyResultUses(ifs.Body, used, returned, droppedSet, returnedSet);
                if (ifs.ElseIfClauses != null) {
                    foreach (var clause in ifs.ElseIfClauses) { ClassifyResultUses(clause.Statements, used, returned, droppedSet, returnedSet); }
                }
                return;
            }
            var unless = node as UnlessExpression;
            if (unless != null) {
                ClassifyResultUses(unless.Statements, used, returned, droppedSet, returnedSet);
                if (unless.ElseClause != null) { ClassifyResultUses(unless.ElseClause.Statements, used, returned, droppedSet, returnedSet); }
                return;
            }
            var begin = node as Body;
            if (begin != null && begin.RescueClauses == null && begin.ElseStatements == null && begin.EnsureStatements == null) {
                ClassifyResultUses(begin.Statements, used, returned, droppedSet, returnedSet);
                return;
            }
            var loop = node as WhileLoopExpression;
            if (loop != null) {
                ClassifyResultUses(loop.Statements, false, false, droppedSet, returnedSet);
            }
        }

        /// <summary>
        /// A call of a typed body that resumes in the interpreter and is typed other than Obj: a resumed call whose value does
        /// not fit leaves it as a JitResumeResult (JitResumeInterp.FitInt). Where the call's value is dropped, the call is done
        /// and the caller goes on; where it is the caller's own value, it goes on to the caller's entry as the caller's. Null
        /// (the call is not made this way) where the value is used otherwise: the caller cannot go on with an object there.
        /// </summary>
        private MSA.Expression ResumeCallSite(MethodCall/*!*/ node, MSA.Expression/*!*/ call) {
            if (!TakesResumeResult(node)) { return null; }
            if (_valueDropped.Contains(node)) {
                var dropped = Ast.Variable(typeof(JitResumeResult), "#dropped");
                if (call.Type == typeof(void)) {
                    return Ast.TryCatch(call, Ast.Catch(dropped, Ast.Empty()));
                }
                var value = Ast.Variable(call.Type, "#value");
                return Ast.Block(call.Type, new[] { value },
                    Ast.TryCatch(Ast.Block(Ast.Assign(value, call), Ast.Empty()), Ast.Catch(dropped, Ast.Empty())),
                    value
                );
            }
            // this body's value: its entry, or a caller that called it directly, takes the JitResumeResult (JitCode.PassesResumeResult)
            _passesResumeResult = true;
            return call;
        }

        /// <summary>Whether the call's value is dropped or is the method's (see ResumeCallSite).</summary>
        private bool TakesResumeResult(MethodCall/*!*/ node) {
            if (_valueDropped == null) { ClassifyResultUses(); }
            return _valueDropped.Contains(node) || _valueReturned.Contains(node);
        }

        // The world checks' test of a made scope (CallReturnCheck) where no call through a site with an explicit receiver may
        // leave one: false; and the variable null where no call sets it at all.
        private sealed class UnusedMadeScope : MSA.ExpressionVisitor {
            private readonly MSA.ParameterExpression/*!*/ _variable;
            private readonly bool _unset;

            internal UnusedMadeScope(MSA.ParameterExpression/*!*/ variable, bool unset) {
                _variable = variable;
                _unset = unset;
            }

            protected override MSA.Expression/*!*/ VisitMethodCall(MSA.MethodCallExpression/*!*/ node) {
                if (node.Method.DeclaringType == typeof(JitCallScope) && node.Method.Name == nameof(JitCallScope.Made) && node.Arguments[0] == _variable) {
                    return Ast.Constant(false);
                }
                return base.VisitMethodCall(node);
            }

            protected override MSA.Expression/*!*/ VisitParameter(MSA.ParameterExpression/*!*/ node) {
                return (_unset && node == _variable) ? (MSA.Expression)Ast.Constant(null, typeof(JitCallScope)) : node;
            }
        }

        private sealed class ReplaceVariable : MSA.ExpressionVisitor {
            private readonly MSA.ParameterExpression/*!*/ _variable;
            private readonly MSA.Expression/*!*/ _with;

            internal ReplaceVariable(MSA.ParameterExpression/*!*/ variable, MSA.Expression/*!*/ with) {
                _variable = variable;
                _with = with;
            }

            protected override MSA.Expression/*!*/ VisitParameter(MSA.ParameterExpression/*!*/ node) {
                return (node == _variable) ? _with : node;
            }
        }
    }
}
