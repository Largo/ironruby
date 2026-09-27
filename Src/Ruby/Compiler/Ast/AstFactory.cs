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

#if FEATURE_CORE_DLR
using MSA = System.Linq.Expressions;
#else
using MSA = Microsoft.Scripting.Ast;
#endif

using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Scripting.Ast;
using Microsoft.Scripting.Runtime;
using Microsoft.Scripting.Utils;
using IronRuby.Builtins;
using IronRuby.Runtime;
using IronRuby.Runtime.Conversions;

using AstUtils = Microsoft.Scripting.Ast.Utils;

namespace IronRuby.Compiler.Ast {
    using Ast = MSA.Expression;
    using AstExpressions = ReadOnlyCollectionBuilder<MSA.Expression>;
    using System.Reflection;

    public static class AstFactory {

        internal static readonly MSA.Expression[] EmptyExpressions = new MSA.Expression[0];
        internal static readonly MSA.ParameterExpression[] EmptyParameters = new MSA.ParameterExpression[0];
        internal static readonly MSA.Expression NullOfMutableString = Ast.Constant(null, typeof(MutableString));
        internal static readonly MSA.Expression NullOfProc = Ast.Constant(null, typeof(Proc));
        internal static readonly MSA.Expression True = Ast.Constant(ScriptingRuntimeHelpers.True);
        internal static readonly MSA.Expression False = Ast.Constant(ScriptingRuntimeHelpers.False);
        internal static readonly MSA.Expression BlockReturnReasonBreak = AstUtils.Constant(BlockReturnReason.Break);

        public static MSA.Expression/*!*/ Infinite(MSA.LabelTarget @break, MSA.LabelTarget @continue, params MSA.Expression[]/*!*/ body) {
            return AstUtils.Infinite(Ast.Block(body), @break, @continue);
        }

        public static MSA.Expression/*!*/ IsTrue(MSA.Expression/*!*/ expression) {
            if (expression.Type == typeof(bool)) {
                return expression;
            } else {
                return Methods.IsTrue.OpCall(AstUtils.Box(expression));
            }
        }

        public static MSA.Expression/*!*/ IsFalse(MSA.Expression/*!*/ expression) {
            if (expression.Type == typeof(bool)) {
                return Ast.Not(expression);
            } else {
                return Methods.IsFalse.OpCall(AstUtils.Box(expression));
            }
        }

        public static MSA.Expression/*!*/ Logical(MSA.Expression/*!*/ left, MSA.Expression/*!*/ right, bool isConjunction) {
            if (isConjunction) {
                return Ast.AndAlso(left, right);
            } else {
                return Ast.OrElse(left, right);
            }
        }

        internal static TryStatementBuilder/*!*/ FinallyIf(this TryStatementBuilder/*!*/ builder, bool ifdef, params MSA.Expression[]/*!*/ body) {
            return ifdef ? builder.Finally(body) : builder;
        }

        internal static TryStatementBuilder/*!*/ FilterIf(this TryStatementBuilder/*!*/ builder, bool ifdef,
            MSA.ParameterExpression/*!*/ holder, MSA.Expression/*!*/ condition, params MSA.Expression[]/*!*/ body) {
            return ifdef ? builder.Filter(holder, condition, body) : builder;
        }

        /// <summary>
        /// The filter a Ruby frame - a method, a block, a file's top level - puts around its body:
        /// it sees every exception passing through (to capture its backtrace, or to recognize the
        /// unwinder of a `return' or `break' that targets the frame) and lets almost all of them go on.
        /// Use it with <see cref="RethrowDeclined"/> around the whole try statement.
        ///
        /// The DLR emulates a filter as a catch that rethrows inside itself what it declines. A rethrow
        /// inside a catch is a dispatch nested in the one being handled: the CLR keeps every frame of
        /// the first dispatch, and the catch handler running on top of them, until the second is over.
        /// When every frame of a deep stack does that, nothing is released until the exception reaches
        /// its rescue: on .NET 8 an exception raised n frames down took O(n^2) to get there (minutes for
        /// a SystemStackError), and on .NET 10 the nested dispatches overflowed the stack, killing the
        /// process. So a declined exception is parked in <paramref name="declined"/>, the catch is left -
        /// which releases the stack down to this frame - and it is thrown again from there, after the
        /// finally clause. The exception's CLR stack trace restarts; its Ruby backtrace was captured by
        /// the first frame it passed (RubyExceptionData.CaptureExceptionTrace).
        /// </summary>
        internal static TryStatementBuilder/*!*/ FilterRethrowingOutside(this TryStatementBuilder/*!*/ builder, MSA.ParameterExpression/*!*/ declined,
            MSA.ParameterExpression/*!*/ holder, MSA.Expression/*!*/ condition, MSA.Expression/*!*/ body) {
            return builder.Catch(holder,
                Ast.Condition(condition, body, Ast.Block(Ast.Assign(declined, holder), Ast.Default(body.Type)), body.Type)
            );
        }

        /// <summary>
        /// Declares <paramref name="declined"/> for a try statement built with
        /// <see cref="FilterRethrowingOutside"/> and throws the exception parked in it, once the
        /// statement - its catch and its finally clause - is done.
        /// </summary>
        internal static MSA.Expression/*!*/ RethrowDeclined(MSA.ParameterExpression/*!*/ declined, MSA.Expression/*!*/ tryStatement) {
            var clear = Ast.Assign(declined, Ast.Constant(null, typeof(Exception)));
            var rethrow = Ast.IfThen(Ast.NotEqual(declined, Ast.Constant(null, typeof(Exception))), Ast.Throw(declined));
            if (tryStatement.Type == typeof(void)) {
                return Ast.Block(new[] { declined }, clear, tryStatement, rethrow);
            }
            var value = Ast.Variable(tryStatement.Type, "#value");
            return Ast.Block(new[] { declined, value }, clear, Ast.Assign(value, tryStatement), rethrow, value);
        }

        public static MSA.Expression/*!*/ Condition(MSA.Expression/*!*/ test, MSA.Expression/*!*/ ifTrue, MSA.Expression/*!*/ ifFalse) {
            Assert.NotNull(test, ifTrue, ifFalse);
            Debug.Assert(test.Type == typeof(bool));

            if (ifTrue.Type != ifFalse.Type) {
                if (ifTrue.Type.IsAssignableFrom(ifFalse.Type)) {
                    ifFalse = Ast.Convert(ifFalse, ifTrue.Type);
                } else if (ifFalse.Type.IsAssignableFrom(ifTrue.Type)) {
                    ifTrue = Ast.Convert(ifTrue, ifFalse.Type);
                } else {
                    ifTrue = AstUtils.Box(ifTrue);
                    ifFalse = AstUtils.Box(ifFalse);
                }
            }

            return Ast.Condition(test, ifTrue, ifFalse);
        }

        internal static MSA.Expression/*!*/ CallDelegate(Delegate/*!*/ method, MSA.Expression[]/*!*/ arguments) {
            MethodInfo methodInfo = method.GetMethodInfo();

            // We prefer to peek inside the delegate and call the target method directly. However, we need to
            // exclude DynamicMethods since Delegate.Method returns a dummy MethodInfo, and we cannot emit a call to it.
            if (methodInfo.DeclaringType == null || !methodInfo.DeclaringType.IsPublic() || !methodInfo.IsPublic) {
                // do not inline:
                return Ast.Call(AstUtils.Constant(method), method.GetType().GetMethod("Invoke"), arguments);
            } 
            
            if (method.Target != null) {
                // inline a closed static delegate:
                if (methodInfo.IsStatic) {
                    return Ast.Call(null, method.GetMethodInfo(), ArrayUtils.Insert(AstUtils.Constant(method.Target), arguments));
                } 

                // inline a closed instance delegate:
                return Ast.Call(AstUtils.Constant(method.Target), methodInfo, arguments);
            }

            // inline an open static delegate:
            if (methodInfo.IsStatic) {
                return Ast.Call(null, methodInfo, arguments);
            } 
         
            // inline an open instance delegate:
            return Ast.Call(arguments[0], methodInfo, ArrayUtils.RemoveFirst(arguments));
        }

        internal static MSA.Expression/*!*/ YieldExpression(
            RubyContext/*!*/ context,
            ICollection<MSA.Expression>/*!*/ arguments, 
            MSA.Expression splattedArgument,
            MSA.Expression rhsArgument,
            MSA.Expression blockArgument,
            MSA.Expression/*!*/ bfcVariable,
            MSA.Expression/*!*/ selfArgument) {

            Assert.NotNull(arguments, bfcVariable, selfArgument);

            bool hasArgumentArray;
            var opMethod = Methods.Yield(arguments.Count, splattedArgument != null, rhsArgument != null, out hasArgumentArray);

            var args = new AstExpressions();

            foreach (var arg in arguments) {
                args.Add(AstUtils.Box(arg));
            }

            if (hasArgumentArray) {
                args = new AstExpressions { Ast.NewArrayInit(typeof(object), args) };
            }

            if (splattedArgument != null) {
                args.Add(AstUtils.LightDynamic(ExplicitSplatAction.Make(context), typeof(IList), splattedArgument));
            }

            if (rhsArgument != null) {
                args.Add(AstUtils.Box(rhsArgument));
            }

            args.Add(blockArgument != null ? AstUtils.Convert(blockArgument, typeof(Proc)) : AstFactory.NullOfProc);

            args.Add(AstUtils.Box(selfArgument));
            args.Add(bfcVariable);

            return Ast.Call(opMethod, args);
        }
    }
}
