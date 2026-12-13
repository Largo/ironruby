/* ****************************************************************************
 *
 * Copyright (c) Microsoft Corporation. 
 *
 * This source code is subject to terms and conditions of the Apache License, Version 2.0. A 
 * copy of the license can be found in the License.html file at the root of this distribution. If 
 * you cannot locate the  Apache License, Version 2.0, please send an email to 
 * ironruby@microsoft.com. By using this source code in any fashion, you are agreeing to be bound 
 * by the terms of the Apache License, Version 2.0.
 *
 * You must not remove this notice, or any other, from this software.
 *
 *
 * ***************************************************************************/

using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace IronRuby.Runtime {
    /// <summary>
    /// The frame of Method#call, #[] and #===, which MRI's backtrace shows between the caller and the method it calls
    /// (`m.call` raising in Object#boom: Object#boom, Method#call, the caller). The rule of such a call (RubyMethod.BuildInvoke)
    /// is the call of the method itself, which left no frame: so the rule's body is compiled as a lambda of its own, once,
    /// over what it reads of the rule (the receiver, the arguments...), and called through one of these, which a backtrace
    /// labels (RubyStackTraceLabelAttribute). The frame also keeps a String#&lt;&lt; it calls from passing for the operator
    /// (RubyStackTraceOperatorAttribute): "s".freeze.method(:&lt;&lt;).call("x") raises in String#&lt;&lt; under Method#call.
    /// The cost is a call and a delegate's call, nothing allocated (Util/perf/ab.rb: method_call).
    /// Each is marked RubyStackTraceDispatch: the method below it is the one the Method calls, not one it calls in C#, even
    /// when the lifted body's own frame went to a tail call.
    /// </summary>
    public static class MethodCallFrames {
        private const int MaxArity = 8;
        [RubyStackTraceLabel("Method#call"), MethodImpl(MethodImplOptions.NoInlining), RubyStackTraceDispatch]
        public static TR Call1<T1, TR>(Func<T1, TR> body, T1 a1) {
            TR result = body(a1);
            GC.KeepAlive(body);
            return result;
        }
        [RubyStackTraceLabel("Method#call"), MethodImpl(MethodImplOptions.NoInlining), RubyStackTraceDispatch]
        public static TR Call2<T1, T2, TR>(Func<T1, T2, TR> body, T1 a1, T2 a2) {
            TR result = body(a1, a2);
            GC.KeepAlive(body);
            return result;
        }
        [RubyStackTraceLabel("Method#call"), MethodImpl(MethodImplOptions.NoInlining), RubyStackTraceDispatch]
        public static TR Call3<T1, T2, T3, TR>(Func<T1, T2, T3, TR> body, T1 a1, T2 a2, T3 a3) {
            TR result = body(a1, a2, a3);
            GC.KeepAlive(body);
            return result;
        }
        [RubyStackTraceLabel("Method#call"), MethodImpl(MethodImplOptions.NoInlining), RubyStackTraceDispatch]
        public static TR Call4<T1, T2, T3, T4, TR>(Func<T1, T2, T3, T4, TR> body, T1 a1, T2 a2, T3 a3, T4 a4) {
            TR result = body(a1, a2, a3, a4);
            GC.KeepAlive(body);
            return result;
        }
        [RubyStackTraceLabel("Method#call"), MethodImpl(MethodImplOptions.NoInlining), RubyStackTraceDispatch]
        public static TR Call5<T1, T2, T3, T4, T5, TR>(Func<T1, T2, T3, T4, T5, TR> body, T1 a1, T2 a2, T3 a3, T4 a4, T5 a5) {
            TR result = body(a1, a2, a3, a4, a5);
            GC.KeepAlive(body);
            return result;
        }
        [RubyStackTraceLabel("Method#call"), MethodImpl(MethodImplOptions.NoInlining), RubyStackTraceDispatch]
        public static TR Call6<T1, T2, T3, T4, T5, T6, TR>(Func<T1, T2, T3, T4, T5, T6, TR> body, T1 a1, T2 a2, T3 a3, T4 a4, T5 a5, T6 a6) {
            TR result = body(a1, a2, a3, a4, a5, a6);
            GC.KeepAlive(body);
            return result;
        }
        [RubyStackTraceLabel("Method#call"), MethodImpl(MethodImplOptions.NoInlining), RubyStackTraceDispatch]
        public static TR Call7<T1, T2, T3, T4, T5, T6, T7, TR>(Func<T1, T2, T3, T4, T5, T6, T7, TR> body, T1 a1, T2 a2, T3 a3, T4 a4, T5 a5, T6 a6, T7 a7) {
            TR result = body(a1, a2, a3, a4, a5, a6, a7);
            GC.KeepAlive(body);
            return result;
        }
        [RubyStackTraceLabel("Method#call"), MethodImpl(MethodImplOptions.NoInlining), RubyStackTraceDispatch]
        public static TR Call8<T1, T2, T3, T4, T5, T6, T7, T8, TR>(Func<T1, T2, T3, T4, T5, T6, T7, T8, TR> body, T1 a1, T2 a2, T3 a3, T4 a4, T5 a5, T6 a6, T7 a7, T8 a8) {
            TR result = body(a1, a2, a3, a4, a5, a6, a7, a8);
            GC.KeepAlive(body);
            return result;
        }
        [RubyStackTraceLabel("Method#[]"), MethodImpl(MethodImplOptions.NoInlining), RubyStackTraceDispatch]
        public static TR Aref1<T1, TR>(Func<T1, TR> body, T1 a1) {
            TR result = body(a1);
            GC.KeepAlive(body);
            return result;
        }
        [RubyStackTraceLabel("Method#[]"), MethodImpl(MethodImplOptions.NoInlining), RubyStackTraceDispatch]
        public static TR Aref2<T1, T2, TR>(Func<T1, T2, TR> body, T1 a1, T2 a2) {
            TR result = body(a1, a2);
            GC.KeepAlive(body);
            return result;
        }
        [RubyStackTraceLabel("Method#[]"), MethodImpl(MethodImplOptions.NoInlining), RubyStackTraceDispatch]
        public static TR Aref3<T1, T2, T3, TR>(Func<T1, T2, T3, TR> body, T1 a1, T2 a2, T3 a3) {
            TR result = body(a1, a2, a3);
            GC.KeepAlive(body);
            return result;
        }
        [RubyStackTraceLabel("Method#[]"), MethodImpl(MethodImplOptions.NoInlining), RubyStackTraceDispatch]
        public static TR Aref4<T1, T2, T3, T4, TR>(Func<T1, T2, T3, T4, TR> body, T1 a1, T2 a2, T3 a3, T4 a4) {
            TR result = body(a1, a2, a3, a4);
            GC.KeepAlive(body);
            return result;
        }
        [RubyStackTraceLabel("Method#[]"), MethodImpl(MethodImplOptions.NoInlining), RubyStackTraceDispatch]
        public static TR Aref5<T1, T2, T3, T4, T5, TR>(Func<T1, T2, T3, T4, T5, TR> body, T1 a1, T2 a2, T3 a3, T4 a4, T5 a5) {
            TR result = body(a1, a2, a3, a4, a5);
            GC.KeepAlive(body);
            return result;
        }
        [RubyStackTraceLabel("Method#[]"), MethodImpl(MethodImplOptions.NoInlining), RubyStackTraceDispatch]
        public static TR Aref6<T1, T2, T3, T4, T5, T6, TR>(Func<T1, T2, T3, T4, T5, T6, TR> body, T1 a1, T2 a2, T3 a3, T4 a4, T5 a5, T6 a6) {
            TR result = body(a1, a2, a3, a4, a5, a6);
            GC.KeepAlive(body);
            return result;
        }
        [RubyStackTraceLabel("Method#[]"), MethodImpl(MethodImplOptions.NoInlining), RubyStackTraceDispatch]
        public static TR Aref7<T1, T2, T3, T4, T5, T6, T7, TR>(Func<T1, T2, T3, T4, T5, T6, T7, TR> body, T1 a1, T2 a2, T3 a3, T4 a4, T5 a5, T6 a6, T7 a7) {
            TR result = body(a1, a2, a3, a4, a5, a6, a7);
            GC.KeepAlive(body);
            return result;
        }
        [RubyStackTraceLabel("Method#[]"), MethodImpl(MethodImplOptions.NoInlining), RubyStackTraceDispatch]
        public static TR Aref8<T1, T2, T3, T4, T5, T6, T7, T8, TR>(Func<T1, T2, T3, T4, T5, T6, T7, T8, TR> body, T1 a1, T2 a2, T3 a3, T4 a4, T5 a5, T6 a6, T7 a7, T8 a8) {
            TR result = body(a1, a2, a3, a4, a5, a6, a7, a8);
            GC.KeepAlive(body);
            return result;
        }
        [RubyStackTraceLabel("Method#==="), MethodImpl(MethodImplOptions.NoInlining), RubyStackTraceDispatch]
        public static TR Eqq1<T1, TR>(Func<T1, TR> body, T1 a1) {
            TR result = body(a1);
            GC.KeepAlive(body);
            return result;
        }
        [RubyStackTraceLabel("Method#==="), MethodImpl(MethodImplOptions.NoInlining), RubyStackTraceDispatch]
        public static TR Eqq2<T1, T2, TR>(Func<T1, T2, TR> body, T1 a1, T2 a2) {
            TR result = body(a1, a2);
            GC.KeepAlive(body);
            return result;
        }
        [RubyStackTraceLabel("Method#==="), MethodImpl(MethodImplOptions.NoInlining), RubyStackTraceDispatch]
        public static TR Eqq3<T1, T2, T3, TR>(Func<T1, T2, T3, TR> body, T1 a1, T2 a2, T3 a3) {
            TR result = body(a1, a2, a3);
            GC.KeepAlive(body);
            return result;
        }
        [RubyStackTraceLabel("Method#==="), MethodImpl(MethodImplOptions.NoInlining), RubyStackTraceDispatch]
        public static TR Eqq4<T1, T2, T3, T4, TR>(Func<T1, T2, T3, T4, TR> body, T1 a1, T2 a2, T3 a3, T4 a4) {
            TR result = body(a1, a2, a3, a4);
            GC.KeepAlive(body);
            return result;
        }
        [RubyStackTraceLabel("Method#==="), MethodImpl(MethodImplOptions.NoInlining), RubyStackTraceDispatch]
        public static TR Eqq5<T1, T2, T3, T4, T5, TR>(Func<T1, T2, T3, T4, T5, TR> body, T1 a1, T2 a2, T3 a3, T4 a4, T5 a5) {
            TR result = body(a1, a2, a3, a4, a5);
            GC.KeepAlive(body);
            return result;
        }
        [RubyStackTraceLabel("Method#==="), MethodImpl(MethodImplOptions.NoInlining), RubyStackTraceDispatch]
        public static TR Eqq6<T1, T2, T3, T4, T5, T6, TR>(Func<T1, T2, T3, T4, T5, T6, TR> body, T1 a1, T2 a2, T3 a3, T4 a4, T5 a5, T6 a6) {
            TR result = body(a1, a2, a3, a4, a5, a6);
            GC.KeepAlive(body);
            return result;
        }
        [RubyStackTraceLabel("Method#==="), MethodImpl(MethodImplOptions.NoInlining), RubyStackTraceDispatch]
        public static TR Eqq7<T1, T2, T3, T4, T5, T6, T7, TR>(Func<T1, T2, T3, T4, T5, T6, T7, TR> body, T1 a1, T2 a2, T3 a3, T4 a4, T5 a5, T6 a6, T7 a7) {
            TR result = body(a1, a2, a3, a4, a5, a6, a7);
            GC.KeepAlive(body);
            return result;
        }
        [RubyStackTraceLabel("Method#==="), MethodImpl(MethodImplOptions.NoInlining), RubyStackTraceDispatch]
        public static TR Eqq8<T1, T2, T3, T4, T5, T6, T7, T8, TR>(Func<T1, T2, T3, T4, T5, T6, T7, T8, TR> body, T1 a1, T2 a2, T3 a3, T4 a4, T5 a5, T6 a6, T7 a7, T8 a8) {
            TR result = body(a1, a2, a3, a4, a5, a6, a7, a8);
            GC.KeepAlive(body);
            return result;
        }
        // A body that reads nothing of the rule (a throw of the rule's own error: a wrong number of arguments) and one that
        // reads more than MaxArity values, which go in an array and come out in locals of the lambda
        [RubyStackTraceLabel("Method#call"), MethodImpl(MethodImplOptions.NoInlining), RubyStackTraceDispatch]
        public static TR Call0<TR>(Func<TR> body) {
            TR result = body();
            GC.KeepAlive(body);
            return result;
        }
        [RubyStackTraceLabel("Method#call"), MethodImpl(MethodImplOptions.NoInlining), RubyStackTraceDispatch]
        public static TR CallN<TR>(Func<object[], TR> body, object[] values) {
            TR result = body(values);
            GC.KeepAlive(body);
            return result;
        }
        [RubyStackTraceLabel("Method#[]"), MethodImpl(MethodImplOptions.NoInlining), RubyStackTraceDispatch]
        public static TR Aref0<TR>(Func<TR> body) {
            TR result = body();
            GC.KeepAlive(body);
            return result;
        }
        [RubyStackTraceLabel("Method#[]"), MethodImpl(MethodImplOptions.NoInlining), RubyStackTraceDispatch]
        public static TR ArefN<TR>(Func<object[], TR> body, object[] values) {
            TR result = body(values);
            GC.KeepAlive(body);
            return result;
        }
        [RubyStackTraceLabel("Method#==="), MethodImpl(MethodImplOptions.NoInlining), RubyStackTraceDispatch]
        public static TR Eqq0<TR>(Func<TR> body) {
            TR result = body();
            GC.KeepAlive(body);
            return result;
        }
        [RubyStackTraceLabel("Method#==="), MethodImpl(MethodImplOptions.NoInlining), RubyStackTraceDispatch]
        public static TR EqqN<TR>(Func<object[], TR> body, object[] values) {
            TR result = body(values);
            GC.KeepAlive(body);
            return result;
        }
        /// <summary>
        /// The rule's <paramref name="body"/> called through the frame of Method#<paramref name="name"/>; the body itself where
        /// it cannot be lifted: a jump out of it, or no value.
        /// </summary>
        internal static Expression/*!*/ Wrap(Expression/*!*/ body, string/*!*/ name) {
            string prefix = name == "call" ? "Call" : name == "[]" ? "Aref" : name == "===" ? "Eqq" : null;
            if (prefix == null || body.Type == typeof(void)) {
                return body;
            }
            // A method that has a frame only when it is not called as an operator keeps it (String#<< under Method#call), which
            // inlined into the lifted body - a lambda compiled optimized - it would not: it is called through a delegate
            // (RubyMethodGroupBase.SentOperatorCallRewriter). Not every library method: a delegate in place of a call the JIT
            // inlines cost a hot `m.call` of a small one (Array#size) 15% (Util/perf/ab.rb), and such a one that raises, inlined,
            // loses its frame once the rule is compiled (`[].method(:fetch).call(9)` after warm-up).
            body = Calls.RubyMethodGroupBase.SentOperatorCallRewriter.Instance.Visit(body);
            var free = new FreeVariables();
            free.Visit(body);
            free.Finish();
            if (free.Escapes) {
                return body;
            }
            if (free.Variables.Count > MaxArity) {
                return WrapPacked(body, prefix, free.Variables);
            }

            var parameters = new List<ParameterExpression>();
            var map = new Dictionary<ParameterExpression, ParameterExpression>();
            var types = new List<Type>();
            foreach (var variable in free.Variables) {
                var parameter = Expression.Parameter(variable.Type, variable.Name);
                parameters.Add(parameter);
                map[variable] = parameter;
                types.Add(variable.Type);
            }
            types.Add(body.Type);
            Type delegateType = Expression.GetFuncType(types.ToArray());
            // named as a call site's rule is, which a backtrace takes for one (CallSiteHelpers.IsInternalFrame)
            Delegate compiled = Expression.Lambda(delegateType, new Substitution(map).Visit(body), "CallSite.Target", parameters).Compile();

            MethodInfo frame = typeof(MethodCallFrames).GetMethod(prefix + free.Variables.Count).MakeGenericMethod(types.ToArray());
            var arguments = new List<Expression> { Expression.Constant(compiled, delegateType) };
            arguments.AddRange(free.Variables);
            return Expression.Call(frame, arguments);
        }

        // More values than the trampolines take: boxed into an array the lambda reads them back from into locals (which the
        // body may assign, as it may its parameters). Only a call of a Method with many arguments comes here.
        private static Expression/*!*/ WrapPacked(Expression/*!*/ body, string/*!*/ prefix, List<ParameterExpression>/*!*/ variables) {
            var values = Expression.Parameter(typeof(object[]), "values");
            var locals = new List<ParameterExpression>();
            var map = new Dictionary<ParameterExpression, ParameterExpression>();
            var statements = new List<Expression>();
            for (int i = 0; i < variables.Count; i++) {
                var local = Expression.Variable(variables[i].Type, variables[i].Name);
                locals.Add(local);
                map[variables[i]] = local;
                statements.Add(Expression.Assign(local, Expression.Convert(Expression.ArrayIndex(values, Expression.Constant(i)), local.Type)));
            }
            statements.Add(new Substitution(map).Visit(body));
            Type delegateType = typeof(Func<,>).MakeGenericType(typeof(object[]), body.Type);
            Delegate compiled = Expression.Lambda(delegateType, Expression.Block(body.Type, locals, statements), "CallSite.Target", new[] { values }).Compile();

            var boxed = new List<Expression>();
            foreach (var variable in variables) {
                boxed.Add(Expression.Convert(variable, typeof(object)));
            }
            MethodInfo frame = typeof(MethodCallFrames).GetMethod(prefix + "N").MakeGenericMethod(body.Type);
            return Expression.Call(frame, Expression.Constant(compiled, delegateType), Expression.NewArrayInit(typeof(object), boxed));
        }

        // The variables an expression reads that it does not declare, in the order it first reads them; and whether it jumps to
        // a label it does not define (a return out of the rule), which a lambda of its own could not.
        private sealed class FreeVariables : ExpressionVisitor {
            internal readonly List<ParameterExpression>/*!*/ Variables = new List<ParameterExpression>();
            internal bool Escapes;
            private readonly HashSet<ParameterExpression>/*!*/ _declared = new HashSet<ParameterExpression>();
            private readonly HashSet<LabelTarget>/*!*/ _labels = new HashSet<LabelTarget>();
            private readonly List<LabelTarget>/*!*/ _jumps = new List<LabelTarget>();

            protected override Expression VisitParameter(ParameterExpression node) {
                if (!_declared.Contains(node) && !Variables.Contains(node)) {
                    Variables.Add(node);
                }
                return node;
            }

            protected override Expression VisitBlock(BlockExpression node) {
                foreach (var variable in node.Variables) {
                    _declared.Add(variable);
                }
                return base.VisitBlock(node);
            }

            protected override Expression VisitLambda<T>(Expression<T> node) {
                foreach (var parameter in node.Parameters) {
                    _declared.Add(parameter);
                }
                return base.VisitLambda(node);
            }

            protected override CatchBlock VisitCatchBlock(CatchBlock node) {
                if (node.Variable != null) {
                    _declared.Add(node.Variable);
                }
                return base.VisitCatchBlock(node);
            }

            protected override LabelTarget VisitLabelTarget(LabelTarget node) {
                return node;
            }

            protected override Expression VisitLabel(LabelExpression node) {
                _labels.Add(node.Target);
                return base.VisitLabel(node);
            }

            protected override Expression VisitLoop(LoopExpression node) {
                if (node.BreakLabel != null) { _labels.Add(node.BreakLabel); }
                if (node.ContinueLabel != null) { _labels.Add(node.ContinueLabel); }
                return base.VisitLoop(node);
            }

            // (a goto may come before its label: whether it leaves the body is known at the end, Finish)
            protected override Expression VisitGoto(GotoExpression node) {
                _jumps.Add(node.Target);
                return base.VisitGoto(node);
            }

            protected override Expression VisitExtension(Expression node) {
                // a node the DLR reduces (a dynamic site, a light lambda...): what it reduces to
                return node.CanReduce ? Visit(node.ReduceAndCheck()) : node;
            }

            internal void Finish() {
                foreach (var target in _jumps) {
                    if (!_labels.Contains(target)) {
                        Escapes = true;
                    }
                }
            }
        }

        private sealed class Substitution : ExpressionVisitor {
            private readonly Dictionary<ParameterExpression, ParameterExpression>/*!*/ _map;

            internal Substitution(Dictionary<ParameterExpression, ParameterExpression>/*!*/ map) {
                _map = map;
            }

            protected override Expression VisitParameter(ParameterExpression node) {
                ParameterExpression replacement;
                return _map.TryGetValue(node, out replacement) ? replacement : node;
            }

            // as FreeVariables reads it
            protected override Expression VisitExtension(Expression node) {
                return node.CanReduce ? Visit(node.ReduceAndCheck()) : node;
            }
        }
    }
}
