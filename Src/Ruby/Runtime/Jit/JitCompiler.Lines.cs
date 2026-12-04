/* ****************************************************************************
 *
 * The lines of a typed body's calls that may run Ruby code, for its frame in a backtrace (JitFrames.cs).
 *
 * Each such call calls a method no call of the body on another line calls, so that the frame above the body's says
 * which line the body is at: a direct call of another body calls a copy of that body's typed delegate for each line
 * past its first (JitStub.TypedCopy), a self-call goes through a cell of its own for each line past its first (each
 * holding a copy of this body, JitCode.ExtraSelfCells), and a helper (a construction, the fallback of a direct call)
 * is called through a trampoline of its own for each line past its first. A copy or a trampoline is made only for a
 * body that calls the same method from two lines; the code that runs is the same either way.
 *
 * ***************************************************************************/

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using IronRuby.Compiler.Ast;

namespace IronRuby.Runtime.Jit {
    using MSA = System.Linq.Expressions;
    using Ast = System.Linq.Expressions.Expression;

    internal sealed partial class JitCompiler {
        private List<JitLinePoint> _linePoints;
        // the self-call cells for the lines past the first one a self-call is on, by line
        private Dictionary<int, StrongBox<Delegate>> _extraSelfCells;
        // the lines each callee called directly is called from (CalleeFor)
        private Dictionary<JitStub.Specialization, List<int>> _calleeLines;

        // The line CRuby reports a frame at while it runs the call.
        private static int LineOf(Node/*!*/ node) {
            return node.Location.Start.Line;
        }

        /// <summary>The line <paramref name="method"/> is already called from that may run Ruby code, or 0.</summary>
        private int PointLine(object/*!*/ key) {
            if (_linePoints != null) {
                foreach (var point in _linePoints) {
                    if (ReferenceEquals(point.Key, key) || point.Key is MethodBase && point.Key.Equals(key)) { return point.Line; }
                }
            }
            return 0;
        }

        private void AddPoint(object/*!*/ key, int line) {
            if (PointLine(key) == line) { return; }
            if (_linePoints == null) { _linePoints = new List<JitLinePoint>(); }
            _linePoints.Add(new JitLinePoint(key, line));
        }

        /// <summary>The cell a self-call on the line of <paramref name="node"/> goes through.</summary>
        private StrongBox<Delegate>/*!*/ SelfCellFor(Node/*!*/ node) {
            int line = LineOf(node);
            int first = PointLine(_selfCell);
            if (first == 0 || first == line) {
                AddPoint(_selfCell, line);
                return _selfCell;
            }
            if (_extraSelfCells == null) { _extraSelfCells = new Dictionary<int, StrongBox<Delegate>>(); }
            StrongBox<Delegate> cell;
            if (!_extraSelfCells.TryGetValue(line, out cell)) {
                _extraSelfCells.Add(line, cell = new StrongBox<Delegate>());
                AddPoint(cell, line);
            }
            return cell;
        }

        /// <summary>
        /// The callee a direct call on the line of <paramref name="node"/> calls: <paramref name="callee"/>, or a copy of its
        /// typed body if this body calls that body from another line too.
        /// </summary>
        private JitCallee/*!*/ CalleeFor(Node/*!*/ node, JitCallee/*!*/ callee) {
            var constant = callee.Target as MSA.ConstantExpression;
            var typed = (constant != null) ? constant.Value as Delegate : null;
            if (typed == null || callee.Spec == null) { return callee; }
            // the lines this body calls the callee from, in order: the first calls its typed body, the k-th past it its k-th copy
            if (_calleeLines == null) { _calleeLines = new Dictionary<JitStub.Specialization, List<int>>(); }
            List<int> lines;
            if (!_calleeLines.TryGetValue(callee.Spec, out lines)) { _calleeLines.Add(callee.Spec, lines = new List<int>()); }
            int line = LineOf(node);
            int index = lines.IndexOf(line);
            if (index < 0) { lines.Add(line); index = lines.Count - 1; }
            var target = (index == 0) ? typed : callee.Spec.Stub.TypedCopy(callee.Spec, index - 1);
            AddPoint(target, line);
            return (target == typed) ? callee : new JitCallee { Code = callee.Code, Target = Ast.Constant(target, typed.GetType()), Spec = callee.Spec };
        }

        /// <summary>
        /// A call of <paramref name="method"/>, a helper that may run Ruby code, on the line of <paramref name="node"/>: through
        /// a trampoline of its own if this body calls the helper from another line too.
        /// </summary>
        private MSA.Expression/*!*/ HelperCall(Node/*!*/ node, MethodInfo/*!*/ method, params MSA.Expression[]/*!*/ arguments) {
            int line = LineOf(node);
            int first = PointLine(method);
            if (first == 0 || first == line) {
                AddPoint(method, line);
                return Ast.Call(method, arguments);
            }
            var parameters = method.GetParameters();
            var ps = new MSA.ParameterExpression[parameters.Length];
            var types = new Type[parameters.Length + 1];
            for (int i = 0; i < ps.Length; i++) {
                ps[i] = Ast.Parameter(parameters[i].ParameterType, parameters[i].Name);
                types[i] = parameters[i].ParameterType;
            }
            types[ps.Length] = method.ReturnType;
            var trampoline = Ast.Lambda(MSA.Expression.GetFuncType(types), Ast.Call(method, ps), JitStub.LineTrampolinePrefix + line, ps).Compile();
            AddPoint(trampoline, line);
            return Ast.Invoke(Ast.Constant(trampoline, trampoline.GetType()), arguments);
        }

        private JitLinePoint[] LinePointsArray() {
            return (_linePoints != null) ? _linePoints.ToArray() : null;
        }

        private StrongBox<Delegate>[] ExtraSelfCellsArray() {
            if (_extraSelfCells == null) { return null; }
            var result = new StrongBox<Delegate>[_extraSelfCells.Count];
            _extraSelfCells.Values.CopyTo(result, 0);
            return result;
        }
    }
}
