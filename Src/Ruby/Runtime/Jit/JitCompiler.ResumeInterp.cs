/* ****************************************************************************
 *
 * IR_JIT_RESUME_INTERP=1: the typed body's half of a resume in the interpreter (JitResumeInterp.cs has the generic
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
        private static HashSet<Statements>/*!*/ ResumeLists(MethodDeclaration/*!*/ ast) {
            var result = new HashSet<Statements>();
            AddResumeList(result, ast.Body.Statements);
            return result;
        }

        private static void AddResumeList(HashSet<Statements>/*!*/ lists, Statements statements) {
            if (statements == null || statements.Count == 0) { return; }
            lists.Add(statements);
            foreach (var statement in statements) {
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
                JT t;
                var e = Emit(statement, out t);
                if (!_pure) { listImpure = true; _effectSeen = true; }
                if (_stmtLocalWrite) { listLocal = true; }
                parts.Add(Ast.Block(e.Type, Ast.Assign(_stmtVar, Ast.Constant(point)), e));
                type = t;
            }
            _currentPoint = outer;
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
            var slotNames = _interpTable.SlotNames;
            var slots = new int[names.Count];
            for (int i = 0; i < slots.Length; i++) {
                slots[i] = Array.IndexOf(slotNames, names[i]);
            }
            var info = new JitInterpResumeInfo {
                Name = ast.Name, Points = _interpPoints.ToArray(), Live = live, Slots = slots, SlotCount = slotNames.Length, Parameters = parameters,
            };
            _interpInfo = info;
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

            MSA.Expression resumed = Ast.Call(typeof(JitResumeInterp).GetMethod("ResumeTyped"), Ast.Constant(info), _stmtVar, _self,
                Ast.NewArrayInit(typeof(object), values));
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
        /// The type guards as tests that branch to the handler when they fail (JitRuntime.TryGuardInt and the others): the
        /// same test the helper makes, and the jump the handler is at instead of a CLR exception. Not into the lambdas nested
        /// in the body (a bound callee's own body), whose deopts are their own.
        /// </summary>
        private sealed class BranchingGuards : MSA.ExpressionVisitor {
            private static readonly Dictionary<MethodInfo, MethodInfo>/*!*/ _tests = new Dictionary<MethodInfo, MethodInfo> {
                { JitRuntime.M("GuardInt"), JitRuntime.M("TryGuardInt") },
                { JitRuntime.M("GuardLong"), JitRuntime.M("TryGuardLong") },
                { JitRuntime.M("SpeculateLong"), JitRuntime.M("TryGuardLong") },
                { JitRuntime.M("GuardDouble"), JitRuntime.M("TryGuardDouble") },
                { JitRuntime.M("SpeculateDouble"), JitRuntime.M("TrySpeculateDouble") },
            };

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
                MethodInfo test;
                if (node.Object == null && _tests.TryGetValue(node.Method, out test)) {
                    var value = Ast.Variable(node.Type, "#guarded");
                    return Ast.Block(node.Type, new[] { value },
                        Ast.IfThen(Ast.Not(Ast.Call(test, Visit(node.Arguments[0]), value)), Ast.Goto(_deopt)),
                        value
                    );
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

            public override bool Enter(LocalVariable/*!*/ node) {
                Names.Add(node.Name);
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

        // ---- calls of bodies that resume -----------------------------------------------------

        // The statements whose value nothing takes, and those whose value is the method's (see ResumeCallSite).
        private HashSet<Node> _valueDropped, _valueReturned;
        // a call whose JitResumeResult leaves this body as its own value (ResumeCallSite)
        private bool _passesResumeResult;

        private void ClassifyResultUses() {
            _valueDropped = new HashSet<Node>();
            _valueReturned = new HashSet<Node>();
            var statements = MethodStatements;
            if (statements != null) {
                ClassifyResultUses(statements, true, true);
            } else if (_ast != null && _ast.Body.Statements != null) {
                // a rescue, else or ensure clause comes after the statements: their last one's value is not simply returned
                ClassifyResultUses(_ast.Body.Statements, true, false);
            }
        }

        private void ClassifyResultUses(Statements/*!*/ statements, bool used, bool returned) {
            for (int i = 0; i < statements.Count; i++) {
                bool last = i == statements.Count - 1;
                ClassifyResultUse(statements[i], used && last, returned && last);
            }
        }

        private void ClassifyResultUse(RExpr/*!*/ node, bool used, bool returned) {
            if (!used) { _valueDropped.Add(node); }
            if (returned) { _valueReturned.Add(node); }
            var ifs = node as IfExpression;
            if (ifs != null) {
                ClassifyResultUses(ifs.Body, used, returned);
                if (ifs.ElseIfClauses != null) {
                    foreach (var clause in ifs.ElseIfClauses) { ClassifyResultUses(clause.Statements, used, returned); }
                }
                return;
            }
            var unless = node as UnlessExpression;
            if (unless != null) {
                ClassifyResultUses(unless.Statements, used, returned);
                if (unless.ElseClause != null) { ClassifyResultUses(unless.ElseClause.Statements, used, returned); }
                return;
            }
            var begin = node as Body;
            if (begin != null && begin.RescueClauses == null && begin.ElseStatements == null && begin.EnsureStatements == null) {
                ClassifyResultUses(begin.Statements, used, returned);
                return;
            }
            var loop = node as WhileLoopExpression;
            if (loop != null) {
                ClassifyResultUses(loop.Statements, false, false);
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
