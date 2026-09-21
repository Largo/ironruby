/* ****************************************************************************
 *
 * The one place BBJit touches the normal compilation pipeline.  Called only when
 * -X:BBJIT is set; otherwise WhileLoopExpression emits exactly what it always did.
 *
 * ***************************************************************************/

using System;
using System.Reflection;
using IronRuby.Compiler;
using IronRuby.Compiler.Ast;
using Microsoft.Scripting.Utils;
using MSA = System.Linq.Expressions;
using AstUtils = Microsoft.Scripting.Ast.Utils;

namespace IronRuby.Runtime.BBJit {
    using Ast = MSA.Expression;

    internal static class BBJitHook {
        private static readonly MethodInfo EnabledMethod =
            typeof(BBJit).GetMethod("BBJitEnabled", new[] { typeof(object) });
        private static readonly MethodInfo RunLoopMethod =
            typeof(BBJit).GetMethod("BBJitRunLoop", new[] { typeof(object), typeof(object[]), typeof(RubyScope), typeof(object) });

        /// <summary>
        /// Returns a replacement expression for the loop, or null if the loop is outside the
        /// JIT's subset (in which case the caller uses the ordinary interpreted tree).
        /// </summary>
        internal static MSA.Expression TryTransform(WhileLoopExpression/*!*/ node, AstGenerator/*!*/ gen,
            MSA.Expression/*!*/ interpreted) {

            ScopeBuilder scope = gen.CurrentScope;
            int depth = scope.LexicalScope.Depth;

            LoopPlan plan = LoopLowering.TryBuild(node, depth);
            if (plan == null || plan.Depths.Length == 0) return null;

            // One MutableTuple per lexical depth the loop's locals live in; the same
            // #closureN variables the ordinary local-variable access path would use.
            var tuples = new MSA.Expression[plan.Depths.Length];
            try {
                for (int i = 0; i < plan.Depths.Length; i++) {
                    MSA.Expression t = scope.GetClosure(plan.Depths[i]);
                    if (t == null) return null;
                    tuples[i] = AstUtils.Convert(t, typeof(object));
                }
            } catch (Exception) {
                return null;
            }

            plan.Context = gen.Context;
            plan.Description = "while@" + node.Location.Start.Line;

            var planConst = Ast.Constant(plan, typeof(object));

            // if (BBJitEnabled(plan)) BBJitRunLoop(plan, tuples, scope, self) else <interpreted loop>
            return Ast.Condition(
                Ast.Call(EnabledMethod, planConst),
                Ast.Call(RunLoopMethod,
                    planConst,
                    Ast.NewArrayInit(typeof(object), tuples),
                    AstUtils.Convert(gen.CurrentScopeVariable, typeof(RubyScope)),
                    AstUtils.Convert(gen.CurrentSelfVariable, typeof(object))),
                interpreted,
                typeof(object));
        }
    }
}
