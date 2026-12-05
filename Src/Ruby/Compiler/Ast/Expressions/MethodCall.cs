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

using MSA = System.Linq.Expressions;

using System.Diagnostics;
using Microsoft.Scripting;
using Microsoft.Scripting.Utils;
using IronRuby.Builtins;
using IronRuby.Runtime.Calls;
using IronRuby.Runtime;

namespace IronRuby.Compiler.Ast {
    using Ast = MSA.Expression;
    using AstUtils = Microsoft.Scripting.Ast.Utils;
    using AstBlock = Microsoft.Scripting.Ast.BlockBuilder;
    
    /// <summary>
    /// target.method_id(args)
    /// </summary>
    public partial class MethodCall : CallExpression {
        /// <summary>
        /// IR_SPLAT_BY_REFERENCE=0: a call with a block argument copies its trailing splat before the block argument is evaluated,
        /// as it used to (see TransformRead). CRuby 4.0 passes the list itself when the block argument is a variable, a constant
        /// or a literal (IsSideEffectFree).
        /// </summary>
        internal static readonly bool SplatByReference = System.Environment.GetEnvironmentVariable("IR_SPLAT_BY_REFERENCE") != "0";

        private string/*!*/ _methodName;
        private readonly Expression _target;

        public string/*!*/ MethodName {
            get { return _methodName; }
        }

        public Expression Target {
            get { return _target; }
        }

        /// <summary>
        /// A bare identifier - no receiver, arguments or parentheses - that is not a local variable.
        /// </summary>
        public bool IsVariableCall { get; set; }

        public MethodCall(Expression target, string/*!*/ methodName, Arguments args, SourceSpan location)
            : this(target, methodName, args, null, location) {
        }
    
        public MethodCall(Expression target, string/*!*/ methodName, Arguments args, Block block, SourceSpan location)
            : base(args, block, location) {
            Assert.NotEmpty(methodName);

            _methodName = methodName;
            _target = target;
        }

        internal override MSA.Expression/*!*/ TransformReadCore(AstGenerator/*!*/ gen) {
            // MRI reports a call at its own line (that of its name): one on a line the frame is not at - a later line
            // of a statement that spans lines - marks its line, and the frame's back after it (AstGenerator.AddCallLine).
            // A line the frame may or may not be at (-1, after a nested statement) is left as it is.
            int outer = gen.CurrentLine;
            int line = CallLine;
            if (!AstGenerator.CallLines || outer <= 0 || line == outer || !Location.IsValid) {
                return TransformReadCall(gen);
            }
            gen.CurrentLine = line;
            var call = TransformReadCall(gen);
            gen.CurrentLine = outer;
            return gen.AddCallLine(call, line, outer);
        }

        private MSA.Expression/*!*/ TransformReadCall(AstGenerator/*!*/ gen) {
            var literal = _target as StringLiteral;
            if (literal != null && _methodName == "freeze" && (Arguments == null || Arguments.IsEmpty) && Block == null) {
                return literal.TransformReadFrozen(gen);
            }

            var array = _target as ArrayConstructor;
            if (array != null && (_methodName == "min" || _methodName == "max") && (Arguments == null || Arguments.IsEmpty) && Block == null) {
                int splattedCount;
                if (array.Arguments.Expressions.Length == 2 && array.Arguments.IndexOfSplatted(out splattedCount) < 0 &&
                    !(IsStaticLiteral(array.Arguments.Expressions[0]) && IsStaticLiteral(array.Arguments.Expressions[1]))) {
                    return TransformArrayLiteralExtreme(gen, array.Arguments.Expressions[0], array.Arguments.Expressions[1]);
                }
            }

            MSA.Expression transformedTarget;
            bool hasImplicitSelf;
            if (_target != null) {
                transformedTarget = _target.TransformRead(gen);
                // `b.call(args)' of a method that only passes its block b on or calls it: the call keeps the Proc reusable only if
                // it is the built-in Proc#call (RubyOps.CheckCalledBlock, JitStub.BlockParameterOnlyPassedByFrame)
                if (Block == null && IronRuby.Runtime.Jit.JitStub.IsBlockCallName(_methodName) && IsPassedBlock(gen, _target)) {
                    transformedTarget = Ast.Call(_CheckCalledBlock, AstUtils.Box(transformedTarget));
                }
                // `self.foo` may call a private method, just like a receiverless call does
                hasImplicitSelf = _target is SelfReference;
            } else {
                transformedTarget = gen.CurrentSelfVariable;
                hasImplicitSelf = true;
            }
            return TransformRead(this, gen, hasImplicitSelf, _methodName, transformedTarget, Arguments, Block, null, null);
        }

        // CRuby makes an array of numbers, symbols, nil, true and false once (duparray) and calls #min (#max)
        // on it - a call a :c_call TracePoint sees - and answers only the other arrays without the call.
        private static bool IsStaticLiteral(Expression/*!*/ expression) {
            return expression is Literal || expression is SymbolLiteral;
        }

        // `[a, b].min' and `[a, b].max', the commonest way Ruby spells the smaller (larger) of two
        // values: answered without building the array while Array#min (#max) is the library's own
        // method (ArrayExtremeSite), made as written otherwise. The elements are evaluated first
        // either way, as the array literal would.
        private MSA.Expression/*!*/ TransformArrayLiteralExtreme(AstGenerator/*!*/ gen, Expression/*!*/ first, Expression/*!*/ second) {
            var item1 = gen.CurrentScope.DefineHiddenVariable("#item1", typeof(object));
            var item2 = gen.CurrentScope.DefineHiddenVariable("#item2", typeof(object));
            var result = gen.CurrentScope.DefineHiddenVariable("#extreme", typeof(object));

            var call = TransformRead(this, gen, false, _methodName, Methods.MakeArray2.OpCall(item1, item2), null, null, null, null);
            var site = new ArrayExtremeSite(_methodName == "max");

            return Ast.Block(
                Ast.Assign(item1, AstUtils.Box(first.TransformRead(gen))),
                Ast.Assign(item2, AstUtils.Box(second.TransformRead(gen))),
                Ast.Assign(result, Methods.ArrayLiteralExtreme.OpCall(gen.CurrentScopeVariable, item1, item2, AstUtils.Constant(site))),
                Ast.Condition(Methods.IsArrayExtremeNotHandled.OpCall(result), AstUtils.Box(call), result, typeof(object))
            );
        }

        // arguments: complex arguments (expressions, maplets, splat, block) 
        // singleArgument: siple argument (complex are not used)
        // assignmentRhsArgument: rhs of the assignment: target.method=(rhs)
        internal static MSA.Expression/*!*/ TransformRead(Expression/*!*/ node, AstGenerator/*!*/ gen, bool hasImplicitSelf, 
            string/*!*/ methodName, MSA.Expression/*!*/ transformedTarget,
            Arguments arguments, Block block, MSA.Expression singleArgument, MSA.Expression assignmentRhsArgument) {

            Debug.Assert(assignmentRhsArgument == null || block == null, "Block not allowed in assignment");
            Debug.Assert(singleArgument == null || arguments == null && assignmentRhsArgument == null);
            Assert.NotNull(gen, transformedTarget);
            Assert.NotEmpty(methodName);

            // -X:JIT: `m(x, k: v)' and `r.m(x, k: v)' may go straight into m's specialized body (Runtime/Jit/JitKeywordCall.cs)
            if (block == null && singleArgument == null && assignmentRhsArgument == null && node is MethodCall) {
                var direct = IronRuby.Runtime.Jit.JitKeywordCall.TryTransform(gen, methodName, transformedTarget, arguments, hasImplicitSelf);
                if (direct != null) {
                    return direct;
                }
            }

            // Pass args in this order:
            // 1. instance
            // 2. block (if present)
            // 3. passed args: normal args, maplets, array
            // 4. RHS of assignment (if present)

            MSA.Expression blockArgVariable;
            MSA.Expression transformedBlock;
            bool iterCandidate = false;

            if (block != null) {
                blockArgVariable = gen.CurrentScope.DefineHiddenVariable("#block-def", typeof(Proc));
                // A literal given to a core iterator that keeps or converts its block, or is written in Ruby without being a light
                // frame, never has a reusable Proc: its method gets no parking slot (MethodDefinition.ParkedScopesEnabled), which would
                // only cost it the bookkeeping until the slot gives up.
                if (gen.CurrentBlock == null && block.IsDefinition && gen.CurrentMethod.ParkSlot != null &&
                    MethodDefinition.IsNeverParkedIterator(methodName)) {
                    gen.CurrentMethod.HasUnreusableBlock = true;
                }
                // IR_JIT_INLINE_BLOCKS: a core iterator's literal block in the method's own code, which a typed body of the method may
                // run inline (Runtime/Jit/JitIterators.cs): its generic body gets the labels a continuation jumps to
                IronRuby.Runtime.Jit.JitIterKind iterKind;
                var iterCall = node as MethodCall;
                if (iterCall != null && block.IsDefinition && gen.CurrentBlock == null && gen.CurrentResumeTable != null &&
                    IronRuby.Runtime.Jit.JitIterators.Enabled && IronRuby.Runtime.Jit.JitIterators.TryGetKind(iterCall, out iterKind)) {
                    gen.IterCandidate = (BlockDefinition)block;
                    gen.IterCandidateKind = iterKind;
                    iterCandidate = true;
                }
                transformedBlock = block.Transform(gen);
                gen.IterCandidate = null;
            } else {
                blockArgVariable = transformedBlock = null;
            }

            // `&b' of a method that only passes its block b on: held for the call (RubyOps.HoldPassedBlock, Proc.PassHeldFlag)
            bool passesBlock = block != null && !block.IsDefinition && IsPassedBlock(gen, ((BlockReference)block).Expression);
            if (passesBlock) {
                transformedBlock = Ast.Call(_HoldPassedBlock, AstUtils.Convert(transformedBlock, typeof(Proc)));
            }

            var siteBuilder = new CallSiteBuilder(gen, transformedTarget, blockArgVariable);

            // `recv.m(args, &blk)': MRI evaluates the receiver and the arguments - expanding a
            // splat into a fresh array - before the block argument, which is computed first below
            // for a literal block's sake (retry). So they are evaluated into temporaries up front.
            MSA.Expression hoisted = null;
            if (block != null && !block.IsDefinition && singleArgument == null && assignmentRhsArgument == null) {
                var scratch = new CallSiteBuilder(gen, transformedTarget, blockArgVariable);
                if (arguments != null) {
                    arguments.TransformToCall(gen, scratch);
                }

                var assignments = new AstBlock();
                var targetTemp = gen.CurrentScope.DefineHiddenVariable("#target", typeof(object));
                assignments.Add(Ast.Assign(targetTemp, AstUtils.Box(transformedTarget)));

                var ordered = new CallSiteBuilder(gen, targetTemp, blockArgVariable);
                ordered.HasExplicitKeywords = scratch.HasExplicitKeywords;
                int index = 0;
                foreach (var argument in scratch) {
                    // skip the scope, the instance and the block
                    if (index++ < 3) {
                        continue;
                    }
                    var temp = gen.CurrentScope.DefineHiddenVariable("#arg", argument.Type);
                    assignments.Add(Ast.Assign(temp, argument));
                    ordered.Add(temp);
                }
                if (scratch.SplattedArgument != null && !scratch.SplattedArgumentIsFresh && SplatByReference &&
                    IsSideEffectFree(((BlockReference)block).Expression)) {
                    // A trailing splat of a list the arguments did not make (`f(*a, &b)', `f(x, *a, &b)', and `...'), with a block
                    // argument that cannot run code before its #to_proc (a variable, a constant, a literal: IsSideEffectFree): CRuby 4.0
                    // passes the list itself there (`splatarray false', prism_compile.c's pm_setup_args_dup_rest_p), which the call
                    // expands once the block argument has been converted - a #to_proc that changes `a' shows in the arguments
                    // (`f(*a, &o)' with `o.to_proc' appending to `a': the callee gets the item). Any other block argument
                    // (`f(*a, &G.new(a))', `&method(:m)') gets the copy below, as in CRuby, where neither it nor its #to_proc sees `a' change.
                    // So the list (after its #to_a, which comes before the block argument's #to_proc) is kept here, not copied, and
                    // is not fresh: a rest parameter of the callee copies it as for any splat. IR_SPLAT_BY_REFERENCE=0 copies it.
                    var temp = gen.CurrentScope.DefineHiddenVariable("#splat", typeof(System.Collections.IList));
                    assignments.Add(Ast.Assign(temp, AstUtils.Convert(scratch.SplattedArgument, typeof(System.Collections.IList))));
                    ordered.SplattedArgument = temp;
                    ordered.SplattedArgumentIsFresh = false;
                } else if (scratch.SplattedArgument != null) {
                    // The splat is expanded into an array here, before the block argument is evaluated: a copy, which nothing else
                    // refers to, and so fresh for the call (RubyCallFlags.HasFreshSplat): a rest parameter of the callee takes it
                    // rather than copying it again. A splat that is fresh already - an array the arguments made, or a rest parameter
                    // passed on where nothing can see it again (ForwardedRest) - is that array, not copied: the block argument cannot
                    // name it either.
                    var temp = gen.CurrentScope.DefineHiddenVariable("#splat", typeof(RubyArray));
                    var list = AstUtils.Convert(scratch.SplattedArgument, typeof(System.Collections.IList));
                    assignments.Add(Ast.Assign(temp, scratch.SplattedArgumentIsFresh ?
                        (MSA.Expression)Methods.TakeFreshSplat.OpCall(list) :
                        Ast.New(typeof(RubyArray).GetConstructor(new[] { typeof(System.Collections.IList) }), list)
                    ));
                    ordered.SplattedArgument = temp;
                    ordered.SplattedArgumentIsFresh = true;
                }
                hoisted = assignments;
                arguments = null;
                siteBuilder = ordered;
            }

            if (arguments != null) {
                arguments.TransformToCall(gen, siteBuilder);
            } else if (singleArgument != null) {
                siteBuilder.Add(singleArgument);
            }

            MSA.Expression rhsVariable = null;
            if (assignmentRhsArgument != null) {
                rhsVariable = gen.CurrentScope.DefineHiddenVariable("#rhs", assignmentRhsArgument.Type);
                siteBuilder.RhsArgument = Ast.Assign(rhsVariable, assignmentRhsArgument);
            }

            var call = node as MethodCall;
            siteBuilder.IsVariableCall = call != null && call.IsVariableCall;
            var dynamicSite = siteBuilder.MakeCallAction(methodName, hasImplicitSelf);
            MSA.Expression result = gen.DebugMark(dynamicSite, methodName);

            // IR_JIT_INLINE_BLOCKS: the call takes the continuation a typed body that ran its block inline left its frame, if any, and
            // runs the rest of the iteration (JitIterators.Continue) instead of calling the iterator
            var iterBlock = iterCandidate ? (BlockDefinition)block : null;
            if (iterBlock != null && IronRuby.Runtime.Jit.JitIterators.Find(iterBlock) != null) {
                var iterState = gen.CurrentScope.DefineHiddenVariable("#iter-state", typeof(object));
                var continuation = gen.IterContinuation();
                result = Ast.Condition(
                    Ast.NotEqual(Ast.Assign(iterState, Ast.Call(IronRuby.Runtime.Jit.JitIterators.TakeMethod, AstUtils.Constant(iterBlock, typeof(object)),
                        continuation)), AstUtils.Constant(null)),
                    Ast.Block(
                        Ast.Assign(continuation, AstUtils.Constant(null)),
                        Ast.Call(IronRuby.Runtime.Jit.JitIterators.ContinueMethod, iterState, AstUtils.Convert(blockArgVariable, typeof(Proc)))
                    ),
                    AstUtils.Convert(result, typeof(object))
                );
            }

            if (block != null) {
                result = gen.DebugMark(MakeCallWithBlockRetryable(gen, result, blockArgVariable, transformedBlock, block.IsDefinition, hoisted),
                    "#RB: method call with a block ('" + methodName + "')");
            }

            if (passesBlock) {
                // the receiver took the block and the call returned: unless the receiver confirmed it, the block is not reusable
                var passResult = gen.CurrentScope.DefineHiddenVariable("#pass-result", typeof(object));
                result = Ast.Block(
                    Ast.Assign(passResult, AstUtils.Convert(result, typeof(object))),
                    Ast.Call(_EndPassedBlock, AstUtils.Convert(blockArgVariable, typeof(Proc))),
                    passResult
                );
            }

            if (assignmentRhsArgument != null) {
                result = Ast.Block(result, rhsVariable);
            }

            return result;
        }

        private static readonly System.Reflection.MethodInfo/*!*/ _HoldPassedBlock = typeof(RubyOps).GetMethod("HoldPassedBlock");
        private static readonly System.Reflection.MethodInfo/*!*/ _CheckCalledBlock = typeof(RubyOps).GetMethod("CheckCalledBlock");
        private static readonly System.Reflection.MethodInfo/*!*/ _EndPassedBlock = typeof(RubyOps).GetMethod("EndPassedBlock");

        // `&b' where b is the block parameter of a method that only passes it on (AstGenerator.MethodScope.PassedBlock)
        private static bool IsPassedBlock(AstGenerator/*!*/ gen, Expression/*!*/ expression) {
            var passed = gen.CurrentMethod.PassedBlock;
            var local = expression as LocalVariable;
            return passed != null && local != null && local.Name == passed.Name && local.DefinitionLexicalDepth == passed.DefinitionLexicalDepth;
        }

        /// <summary>
        /// A block argument whose evaluation runs no Ruby code, so that a splatted list cannot change before its #to_proc:
        /// CRuby 4.0 passes such a call's trailing splat uncopied (prism_compile.c, pm_setup_args_dup_rest_p, which also counts
        /// a few more shapes, such as `[]', that no #to_proc could tell apart).
        /// </summary>
        internal static bool IsSideEffectFree(Expression/*!*/ expression) {
            switch (expression) {
                case LocalVariable _:
                case InstanceVariable _:
                case GlobalVariable _:
                case ClassVariable _:
                case SelfReference _:
                case Literal _:
                case SymbolLiteral _:
                    return true;
                case ConstantVariable constant:
                    return constant.Qualifier == null || IsSideEffectFree(constant.Qualifier);
                default:
                    return false;
            }
        }

        internal static MSA.Expression/*!*/ MakeCallWithBlockRetryable(AstGenerator/*!*/ gen, MSA.Expression/*!*/ invoke,
            MSA.Expression blockArgVariable, MSA.Expression transformedBlock, bool isBlockDefinition) {
            return MakeCallWithBlockRetryable(gen, invoke, blockArgVariable, transformedBlock, isBlockDefinition, null);
        }

        internal static MSA.Expression/*!*/ MakeCallWithBlockRetryable(AstGenerator/*!*/ gen, MSA.Expression/*!*/ invoke,
            MSA.Expression blockArgVariable, MSA.Expression transformedBlock, bool isBlockDefinition, MSA.Expression argumentEvaluation) {
            Assert.NotNull(invoke);
            Debug.Assert((blockArgVariable == null) == (transformedBlock == null));

            // A call with a block: a retry in the block runs the call again, and a return in the block
            // propagates out of the frame that made the call (BlockReturnResult)
            MSA.Expression resultVariable = gen.CurrentScope.DefineHiddenVariable("#method-result", typeof(object));
            MSA.ParameterExpression evalUnwinder;

            MSA.LabelTarget retryLabel = Ast.Label("retry");

            var result = new AstBlock {
                argumentEvaluation,
                Ast.Assign(blockArgVariable, Ast.Convert(transformedBlock, blockArgVariable.Type)),

                Ast.Label(retryLabel),

                (isBlockDefinition) ? Methods.InitializeBlock.OpCall(blockArgVariable) : null,

                AstUtils.Try(
                    Ast.Assign(resultVariable, invoke)
                ).Catch(evalUnwinder = Ast.Parameter(typeof(EvalUnwinder), "#u"),
                    Ast.Assign(
                        resultVariable, 
                        Ast.Field(evalUnwinder, EvalUnwinder.ReturnValueField)
                    )
                ),

                Ast.IfThen(Ast.TypeEqual(resultVariable, typeof(BlockReturnResult)),
                    Ast.IfThenElse(Methods.IsRetrySingleton.OpCall(resultVariable),
                        // retry:
                        AstUtils.IfThenElse(Ast.Equal(gen.MakeMethodBlockParameterRead(), blockArgVariable),
                            RetryStatement.TransformRetry(gen),
                            Ast.Goto(retryLabel)
                        ),
                        // return:
                        gen.Return(ReturnStatement.Propagate(gen, resultVariable))
                    )
                ),

                resultVariable
            };

            return result;
        }

        internal override MSA.Expression TransformDefinedCondition(AstGenerator/*!*/ gen) {
            // MRI doesn't evaluate the arguments 
            MSA.Expression result = AstUtils.LightDynamic(
                RubyCallAction.Make(gen.Context, _methodName, RubyCallSignature.IsDefined(_target == null)), 
                typeof(bool),
                gen.CurrentScopeVariable,
                (_target != null) ? AstUtils.Box(_target.TransformRead(gen)) : gen.CurrentSelfVariable
            );

            return (_target != null) ? gen.TryCatchAny(result, AstFactory.False) : result;
        }

        internal override string/*!*/ GetNodeName(AstGenerator/*!*/ gen) {
            return "method";
        }
    }
}
