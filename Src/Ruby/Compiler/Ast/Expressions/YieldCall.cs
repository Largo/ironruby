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

using Microsoft.Scripting;
using IronRuby.Runtime;
using AstUtils = Microsoft.Scripting.Ast.Utils;

namespace IronRuby.Compiler.Ast {
    using Ast = MSA.Expression;
    using AstBlock = Microsoft.Scripting.Ast.BlockBuilder;
    
    /// <summary>
    /// yield(args)
    /// </summary>
    public partial class YieldCall : CallExpression {

        public YieldCall(Arguments args, SourceSpan location)
            : base(args, null, location) {
        }

        // After the yield, a break in the block ends the frame that yielded, with the break's value: the
        // Eval/Block/MethodYield helpers in RubyOps.FlowControl.cs say whether it does
        internal override MSA.Expression/*!*/ TransformReadCore(AstGenerator/*!*/ gen) {
            MSA.Expression bfcVariable = gen.CurrentScope.DefineHiddenVariable("#yielded-bfc", typeof(BlockParam));
            MSA.Expression resultVariable = gen.CurrentScope.DefineHiddenVariable("#result", typeof(object));
            
            MSA.Expression postYield;
            bool inBlock = false;

            if (gen.CompilerOptions.IsEval) {
                // eval:
                postYield = Methods.EvalYield.OpCall(gen.CurrentScopeVariable, bfcVariable, resultVariable);
            } else if (gen.CurrentBlock != null) {
                // block:
                postYield = Methods.BlockYield.OpCall(gen.CurrentScopeVariable, gen.CurrentBlock.BfcVariable, bfcVariable, resultVariable);
                inBlock = true;
            } else {
                // method:
                postYield = Methods.MethodYield.OpCall(gen.CurrentScopeVariable, bfcVariable, resultVariable);
            }

            // a block runs once per call of it: the BlockParam of its yield is the proc's, handed on from one run to the next
            MSA.Expression takeBfc = inBlock ?
                Ast.Assign(bfcVariable, Methods.TakeBfcForBlockYield.OpCall(gen.MakeMethodBlockParameterRead())) :
                Ast.Assign(bfcVariable, Methods.ReuseBfcForYield.OpCall(bfcVariable, gen.MakeMethodBlockParameterRead()));

            return new AstBlock {
                gen.DebugMarker("#RB: yield begin"),

                // The BlockParam, which raises LocalJumpError without a block, is made after the arguments, as CRuby evaluates
                // them before it finds there is no block (vm_invoke_block): `yield(a + 1)' with a nil raises NoMethodError and
                // `yield(puts "x")' prints. The Yield helper takes the yielded values first and then the block's self, so the
                // BlockParam is made as part of that, just before the self is read - which needs the block.
                Ast.Assign(
                    resultVariable, 
                    (Arguments ?? Arguments.Empty).TransformToYield(gen, bfcVariable,
                        Ast.Block(takeBfc, gen.MakeMethodBlockParameterSelfRead()))
                ),

                AstUtils.IfThen(postYield, gen.Return(resultVariable)),
                inBlock ? Ast.Assign(bfcVariable, Methods.ReturnBfcForBlockYield.OpCall(bfcVariable)) : AstUtils.Empty(),

                gen.DebugMarker("#RB: yield end"),

                resultVariable
            };
        }

        internal override string/*!*/ GetNodeName(AstGenerator/*!*/ gen) {
            return "yield";
        }

        internal override MSA.Expression TransformDefinedCondition(AstGenerator/*!*/ gen) {
            // block_given semantics:
            return Ast.NotEqual(gen.MakeMethodBlockParameterRead(), AstUtils.Constant(null));
        }

    }
}
