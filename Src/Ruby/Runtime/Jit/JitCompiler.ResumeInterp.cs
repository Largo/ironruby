/* ****************************************************************************
 *
 * SPIKE (IR_JIT_RESUME_INTERP=1, throwaway): the typed body's half of a resume in the interpreter
 * (JitResumeInterp.cs). The statements of the method body, of the bodies of its while loops and of
 * its begin blocks are resume points: each one starts with nothing observable done in it, so the rule
 * that nothing that can deopt may follow an effect holds per statement, and the undo log goes. A
 * statement that cannot be a resume point (a branch-local typed variable is live: its value is not
 * in the handler's reach) restarts the body as before (#stmt = -1), which is allowed only before the
 * body's first effect.
 *
 * ***************************************************************************/

using System;
using System.Collections.Generic;
using IronRuby.Compiler.Ast;

namespace IronRuby.Runtime.Jit {
    using MSA = System.Linq.Expressions;
    using Ast = System.Linq.Expressions.Expression;
    using MethodDeclaration = IronRuby.Compiler.Ast.MethodDefinition;

    internal sealed partial class JitCompiler {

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

        // The generic body has a marker before each statement of the list (AstGenerator.TransformStatements): not every list of
        // the AST is transformed through there (a modifier's single statement is not).
        private static bool HasResumeMarkers(Statements/*!*/ statements) {
            foreach (var statement in statements) {
                if (JitResumeInterp.Find(statement) == null) { return false; }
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
                bool resumable = true;
                int point = -1;
                if (resumable) {
                    point = _interpPoints.Count;
                    _interpPoints.Add(statement);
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
                } else {
                    // a deopt here restarts the body: only before the body's first effect
                    _interpRestarts = true;
                    _pure = enteringPure && !_effectSeen;
                    _stmtLocalWrite = true;
                }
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

        /// <summary>
        /// The body in the handler that resumes it: a deopt at a resume point runs the rest of the method in the interpreter
        /// (JitResumeInterp.Resume) with the function-scope locals; one before any (#stmt = -1) leaves for the entry, which
        /// restarts the call in the generic body.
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
            for (int i = 0; i < _paramExprs.Length; i++) {
                if (!variables.Contains(_paramExprs[i])) {
                    variables.Add(_paramExprs[i]);
                    names.Add(_paramNames[i]);
                    values.Add(Coerce(_paramExprs[i], _resolvedTypes[i], JT.Obj));
                }
            }
            var info = new JitInterpResumeInfo {
                Name = ast.Name, Generic = _interpGeneric, Points = _interpPoints.ToArray(), Live = live, Names = names.ToArray(),
                ParameterNames = _paramNames,
            };
            _interpInfo = info;
            if (JitRuntime.Verbose) {
                Console.Error.WriteLine("[jit] {0}: resumes in the interpreter at {1} statements, locals {2}", ast.Name, _interpPoints.Count,
                    String.Join(",", names));
            }
            if (JitResumeInterp.Verbose) {
                var view = typeof(MSA.Expression).GetProperty("DebugView", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                Console.Error.WriteLine("[resume] typed body of {0}:{1}{2}", ast.Name, Environment.NewLine, view.GetValue(body));
            }
            var deopt = Ast.Variable(typeof(JitDeoptException), "#deopt");
            // a deopt before the first statement - an entry-level load, a guard on a parameter - resumes at the first
            // statement, which is the generic body run from the top with the arguments the call passed
            bool first = _interpPoints.Count > 0 && ast.Body.Statements != null && ast.Body.Statements.Count > 0 &&
                _interpPoints[0] == ast.Body.Statements[0];
            if (!first) { _interpRestarts = true; }
            if (Environment.GetEnvironmentVariable("IR_RIG_BRANCH") == "1" && _interpRestarts == false) {
                // RIG: SpeculateLong inline, its failure a branch to the resume (no exception)
                var deoptLabel = Ast.Label("#deopt");
                var endLabel = Ast.Label("#end");
                var result = Ast.Variable(body.Type, "#result");
                var inlined = new InlineSpeculate(deoptLabel).Visit(body);
                return Ast.Block(body.Type, new[] { result },
                    Ast.Assign(_stmtVar, Ast.Constant(first ? 0 : -1)),
                    Ast.TryCatch(Ast.Block(Ast.Assign(result, inlined), Ast.Goto(endLabel), Ast.Empty()),
                        Ast.Catch(deopt, Ast.Block(
                            Ast.Assign(result, Ast.Convert(Ast.Call(typeof(JitResumeInterp).GetMethod("Resume"), Ast.Constant(info), _stmtVar, _self,
                                Ast.NewArrayInit(typeof(object), values), deopt), body.Type)), Ast.Goto(endLabel), Ast.Empty()))),
                    Ast.Label(deoptLabel),
                    Ast.Assign(result, Ast.Convert(Ast.Call(typeof(JitResumeInterp).GetMethod("Resume"), Ast.Constant(info), _stmtVar, _self,
                        Ast.NewArrayInit(typeof(object), values), Ast.Constant(null, typeof(Exception))), body.Type)),
                    Ast.Label(endLabel),
                    result);
            }
            return Ast.Block(body.Type,
                Ast.Assign(_stmtVar, Ast.Constant(first ? 0 : -1)),
                Ast.TryCatch(body,
                    Ast.Catch(deopt,
                        Ast.Condition(Ast.LessThan(_stmtVar, Ast.Constant(0)),
                            Ast.Rethrow(body.Type),
                            Ast.Convert(Ast.Call(typeof(JitResumeInterp).GetMethod("Resume"), Ast.Constant(info), _stmtVar, _self,
                                Ast.NewArrayInit(typeof(object), values), deopt), body.Type),
                            body.Type
                        )
                    )
                )
            );
        }

        private sealed class InlineSpeculate : MSA.ExpressionVisitor {
            private readonly MSA.LabelTarget _deopt;
            internal InlineSpeculate(MSA.LabelTarget deopt) { _deopt = deopt; }
            protected override MSA.Expression VisitMethodCall(MSA.MethodCallExpression node) {
                if (node.Method.Name == "SpeculateLong" && node.Method.DeclaringType == typeof(JitRuntime)) {
                    var v = Ast.Variable(typeof(object), "#v");
                    return Ast.Block(typeof(long), new[] { v }, Ast.Assign(v, Visit(node.Arguments[0])),
                        Ast.Condition(Ast.TypeIs(v, typeof(int)), Ast.Convert(Ast.Unbox(v, typeof(int)), typeof(long)),
                            Ast.Condition(Ast.TypeIs(v, typeof(long)), Ast.Unbox(v, typeof(long)),
                                Ast.Block(Ast.Goto(_deopt), Ast.Default(typeof(long))))));
                }
                return base.VisitMethodCall(node);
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
