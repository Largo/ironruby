/* ****************************************************************************
 *
 * The lines of a typed body's calls that may run Ruby code, for its frame in a backtrace (JitFrames.cs).
 *
 * Each such call calls a method no call of the body on another line calls, so that the frame above the body's says
 * which line the body is at. The first line a body calls a method from calls it as it would anyway: the callee's typed
 * body, its own (through its self cell), a helper (a construction, the fallback of a direct call). Every other line
 * calls a trampoline of its own, a method named for the line (JitStub.LineTrampolinePrefix) that calls the same thing
 * and that a backtrace does not show: a few instructions on that line's call, and no copy of the body it calls.
 *
 * ***************************************************************************/

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using IronRuby.Compiler.Ast;

namespace IronRuby.Runtime.Jit {
    using MSA = System.Linq.Expressions;
    using Ast = System.Linq.Expressions.Expression;

    internal sealed partial class JitCompiler {
        private List<JitLinePoint> _linePoints;
        // the cells of the self-calls on lines past the first one a self-call is on, by line (SelfCallTarget)
        private Dictionary<int, StrongBox<Delegate>> _extraSelfCells;

        // The line CRuby reports a frame at while it runs the call: the line of the method's name (`a\n  .b' is at b's).
        private static int LineOf(MethodCall/*!*/ node) {
            return node.CallLine;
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

        /// <summary>
        /// What a self-call on the line of <paramref name="node"/> invokes: the body in the self cell, or for a line past the
        /// first one a self-call is on, the body in a cell of that line's, which holds a trampoline to it once the body is
        /// compiled (JitStub.CompileTyped).
        /// </summary>
        private MSA.Expression/*!*/ SelfCallTarget(MethodCall/*!*/ node) {
            int line = LineOf(node);
            int first = PointLine(_selfCell);
            var cell = _selfCell;
            if (first != 0 && first != line) {
                if (_extraSelfCells == null) { _extraSelfCells = new Dictionary<int, StrongBox<Delegate>>(); }
                if (!_extraSelfCells.TryGetValue(line, out cell)) { _extraSelfCells.Add(line, cell = new StrongBox<Delegate>()); }
            }
            AddPoint(cell, line);
            return Ast.Convert(Ast.Field(Ast.Constant(cell), "Value"), _selfDelegateType);
        }

        /// <summary>
        /// The callee a direct call on the line of <paramref name="node"/> calls: <paramref name="callee"/>, or a trampoline to
        /// its typed body if this body calls that body from another line first.
        /// </summary>
        private JitCallee/*!*/ CalleeFor(MethodCall/*!*/ node, JitCallee/*!*/ callee) {
            var constant = callee.Target as MSA.ConstantExpression;
            var typed = (constant != null) ? constant.Value as Delegate : null;
            if (typed == null || callee.Spec == null) { return callee; }
            int line = LineOf(node);
            int first = PointLine(typed);
            if (first == 0 || first == line) {
                AddPoint(typed, line);
                return callee;
            }
            var trampoline = callee.Spec.Stub.LineTrampoline(callee.Spec, typed, line);
            AddPoint(trampoline, line);
            return new JitCallee { Code = callee.Code, Target = Ast.Constant(trampoline, typed.GetType()), Spec = callee.Spec };
        }

        // the trampolines of helpers, by helper and line: they call the same static method, so any body can share them
        private static readonly Dictionary<KeyValuePair<MethodInfo, int>, Delegate>/*!*/ _helperTrampolines =
            new Dictionary<KeyValuePair<MethodInfo, int>, Delegate>();

        /// <summary>
        /// A call of <paramref name="method"/>, a helper that may run Ruby code, on the line of <paramref name="node"/>: through
        /// a trampoline of its own if this body calls the helper from another line first.
        /// </summary>
        private MSA.Expression/*!*/ HelperCall(MethodCall/*!*/ node, MethodInfo/*!*/ method, params MSA.Expression[]/*!*/ arguments) {
            int line = LineOf(node);
            int first = PointLine(method);
            if (first == 0 || first == line) {
                AddPoint(method, line);
                return Ast.Call(method, arguments);
            }
            Delegate trampoline;
            lock (_helperTrampolines) {
                var key = new KeyValuePair<MethodInfo, int>(method, line);
                if (!_helperTrampolines.TryGetValue(key, out trampoline)) {
                    var parameters = method.GetParameters();
                    var types = new Type[parameters.Length + 1];
                    for (int i = 0; i < parameters.Length; i++) { types[i] = parameters[i].ParameterType; }
                    types[parameters.Length] = method.ReturnType;
                    _helperTrampolines.Add(key, trampoline = LineTrampoline(MSA.Expression.GetFuncType(types), line, ps => Ast.Call(method, ps)));
                }
            }
            AddPoint(trampoline, line);
            return Ast.Invoke(Ast.Constant(trampoline, trampoline.GetType()), arguments);
        }

        /// <summary>
        /// A delegate of <paramref name="delegateType"/> whose method is named for <paramref name="line"/> and does
        /// <paramref name="body"/> on its parameters: what a call on that line calls instead of the method it calls (JitFrames).
        /// </summary>
        private static Delegate/*!*/ LineTrampoline(Type/*!*/ delegateType, int line, Func<MSA.ParameterExpression[], MSA.Expression>/*!*/ body) {
            var parameters = delegateType.GetMethod("Invoke").GetParameters();
            var ps = new MSA.ParameterExpression[parameters.Length];
            for (int i = 0; i < ps.Length; i++) {
                ps[i] = Ast.Parameter(parameters[i].ParameterType, parameters[i].Name);
            }
            // Not a call in tail position, which the CLR may make a tail call: the trampoline's frame would then not be on
            // the stack while the call runs.
            var call = body(ps);
            var result = Ast.Variable(call.Type, "#result");
            return Ast.Lambda(delegateType, Ast.Block(call.Type, new[] { result }, Ast.Assign(result, call), result),
                JitStub.LineTrampolinePrefix + line, ps).Compile();
        }

        // the methods of the trampolines to delegates, by the delegate's type and the line (LineTrampoline)
        private static readonly Dictionary<KeyValuePair<Type, int>, DynamicMethod>/*!*/ _trampolineMethods =
            new Dictionary<KeyValuePair<Type, int>, DynamicMethod>();

        /// <summary>
        /// A delegate of <paramref name="target"/>'s type whose method is named for <paramref name="line"/> and calls
        /// <paramref name="target"/>: what a call on that line calls instead of the target (JitFrames). Its method is one
        /// for every target of the type called from that line, and costs a call and a return.
        /// </summary>
        internal static Delegate/*!*/ LineTrampoline(Delegate/*!*/ target, int line) {
            var type = target.GetType();
            DynamicMethod method;
            lock (_trampolineMethods) {
                var key = new KeyValuePair<Type, int>(type, line);
                if (!_trampolineMethods.TryGetValue(key, out method)) {
                    var invoke = type.GetMethod("Invoke");
                    var parameters = invoke.GetParameters();
                    var types = new Type[parameters.Length + 1];
                    types[0] = type;
                    for (int i = 0; i < parameters.Length; i++) { types[i + 1] = parameters[i].ParameterType; }
                    method = new DynamicMethod(JitStub.LineTrampolinePrefix + line, invoke.ReturnType, types, true);
                    var il = method.GetILGenerator();
                    for (int i = 0; i < types.Length; i++) { il.Emit(OpCodes.Ldarg, (short)i); }
                    il.Emit(OpCodes.Callvirt, invoke);
                    // not a call in tail position, which the CLR may make a tail call: the trampoline's frame would then
                    // not be on the stack while the call runs
                    if (invoke.ReturnType != typeof(void)) {
                        var result = il.DeclareLocal(invoke.ReturnType);
                        il.Emit(OpCodes.Stloc, result);
                        il.Emit(OpCodes.Ldloc, result);
                    } else {
                        il.Emit(OpCodes.Nop);
                    }
                    il.Emit(OpCodes.Ret);
                    _trampolineMethods.Add(key, method);
                }
            }
            return method.CreateDelegate(type, target);
        }

        private JitLinePoint[] LinePointsArray() {
            return (_linePoints != null) ? _linePoints.ToArray() : null;
        }

        private KeyValuePair<int, StrongBox<Delegate>>[] ExtraSelfCellsArray() {
            if (_extraSelfCells == null) { return null; }
            var result = new KeyValuePair<int, StrongBox<Delegate>>[_extraSelfCells.Count];
            ((ICollection<KeyValuePair<int, StrongBox<Delegate>>>)_extraSelfCells).CopyTo(result, 0);
            return result;
        }
    }
}
