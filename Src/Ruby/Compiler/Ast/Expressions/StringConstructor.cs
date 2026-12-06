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

using System;
using System.Collections.Generic;
using System.Text;
using IronRuby.Builtins;
using IronRuby.Runtime;
using IronRuby.Runtime.Calls;
using Microsoft.Scripting;
using Microsoft.Scripting.Utils;
using System.Diagnostics;
using IronRuby.Runtime.Conversions;

namespace IronRuby.Compiler.Ast {
    using Ast = MSA.Expression;
    using AstUtils = Microsoft.Scripting.Ast.Utils;
    using MSAst = Microsoft.Scripting.Ast;
    
    public enum StringKind {
        Mutable,
        Symbol,
        Command
    }

    /// <summary>
    /// Sequence of string literals and/or string embedded expressions.
    /// </summary>
    public partial class StringConstructor : Expression {
        private readonly StringKind _kind;
        private readonly List<Expression>/*!*/ _parts;

        /// <summary>
        /// The line of each part that reads a local variable, 0 for the others, or null (PrismAstBridge.WithPartLines): the
        /// variable's node carries its declaration's span, not the part's.
        /// </summary>
        internal int[] PartLines;

        public StringKind Kind {
            get { return _kind; }
        }

        public List<Expression>/*!*/ Parts {
            get { return _parts; }
        }

        // The encoding of the source a String is written in (PrismAstBridge), which the method JIT makes it in
        // (TransformWithoutScope); the generic body has it from its AstGenerator. Null where the parser did not say.
        internal RubyEncoding SourceEncoding { get; set; }

        public StringConstructor(List<Expression>/*!*/ parts, StringKind kind, SourceSpan location) 
            : base(location) {
            ContractUtils.RequiresNotNullItems(parts, "parts");

            _parts = parts;
            _kind = kind;
        }

        internal override MSA.Expression/*!*/ TransformReadCore(AstGenerator/*!*/ gen) {
            switch (_kind) {
                case StringKind.Mutable:
                    return TransformConcatentation(gen, _parts, StringFactory.Instance, PartLines);

                case StringKind.Symbol:
                    return TransformConcatentation(gen, _parts, SymbolFactory.Instance, PartLines);

                case StringKind.Command: {
                    var command = TransformConcatentation(gen, _parts, StringFactory.Instance, PartLines);

                    // `cmd` hands ` a frozen string, whatever the frozen_string_literal
                    // setting; an interpolated `cmd #{x}` hands it a mutable one. The
                    // concatenation allocates per evaluation, so freezing it is safe.
                    if (_parts.Count == 1 && _parts[0] is StringLiteral) {
                        command = Ast.Call(command, Methods.MutableString_Freeze);
                    }

                    return CallSiteBuilder.InvokeMethod(gen.Context, "`", new RubyCallSignature(1, RubyCallFlags.HasScope | RubyCallFlags.HasImplicitSelf),
                        gen.CurrentScopeVariable,
                        gen.CurrentSelfVariable,
                        command
                    );
                }
            }

            throw Assert.Unreachable;
        }
        
        /// <summary>
        /// The method JIT's typed body (JitCompiler.EmitInterpolation): the String TransformReadCore makes of a "a#{x}b",
        /// each interpolated part converted by <paramref name="convert"/>, in the order the generic body converts them
        /// through its scope (MakeConversion). Null for a Symbol or a command, for a String whose source encoding the
        /// parser did not record, and where literal parts of incompatible encodings leave the error to run time.
        /// </summary>
        internal MSA.Expression TransformWithoutScope(Func<Expression, MSA.Expression>/*!*/ convert) {
            var encoding = SourceEncoding;
            if (_kind != StringKind.Mutable || encoding == null) {
                return null;
            }

            var factory = StringFactory.Instance;
            if (_parts.Count == 1) {
                var literal = _parts[0] as StringLiteral;
                if (literal != null) {
                    var str = literal.Value as string;
                    return (str != null) ? factory.CreateExpression(null, str, literal.Encoding) : factory.CreateExpression(null, (byte[])literal.Value, literal.Encoding);
                }
                return Methods.CreateMutableString("M").OpCall(convert(_parts[0]), encoding.Expression);
            }

            var merged = new MSAst.ExpressionCollectionBuilder();
            var concat = new LiteralConcatenation(encoding);
            if (!ConcatLiteralsAndTransformRecursive(_parts, null, concat, merged, (part, line) => convert(part))) {
                return null;
            }
            if (concat.Count > 0) {
                merged.Add(TransformLiteralPart(concat.GetValue(), concat.Encoding));
            }
            if (merged.Count == 0) {
                return factory.CreateExpression(null, String.Empty, encoding);
            }
            if (merged.Count > RubyOps.MakeStringParamCount) {
                return factory.CreateExpressionN(null, merged);
            }
            string suffix = new String('M', merged.Count);
            merged.Add(encoding.Expression);
            return Methods.CreateMutableString(suffix).OpCall(merged);
        }

        internal static MSA.Expression/*!*/ MakeConversion(AstGenerator/*!*/ gen, Expression/*!*/ expression) {
            return MakeConversion(gen, expression, 0);
        }

        /// <param name="partLine">The part's own line when it reads a local variable (PartLines), or 0.</param>
        internal static MSA.Expression/*!*/ MakeConversion(AstGenerator/*!*/ gen, Expression/*!*/ expression, int partLine) {
            // an interpolation in a heredoc can be lines below the statement: a backtrace from it
            // names its own line
            // a to_s a refinement supplies is not visible to the conversion site - see RubyOps.TryConvertToSWithRefinements
            var value = Ast.Variable(typeof(object), "#interpolated");
            var conversion = Ast.Block(new[] { value },
                Ast.Assign(value, AstUtils.Box(expression.TransformRead(gen))),
                Ast.Coalesce(
                    Methods.TryConvertToSWithRefinements.OpCall(gen.CurrentScopeVariable, value),
                    AstUtils.LightDynamic(ConvertToSAction.Make(gen.Context), typeof(MutableString), value)
                )
            );
            // A local variable node is shared by every read of the variable and carries the span of
            // its declaration, which would move the statement's line back there (a call taking
            // "#{block_param}" reported the block's first line), so a read keeps the statement's.
            if (expression is LocalVariable) {
                // ... but a part on a later line of the string than the frame is at (a heredoc's) reports that line, as MRI's
                // does, and the frame's line again after it (as a call on a later line of a statement does)
                int current = gen.CurrentLine;
                return (AstGenerator.CallLines && partLine > 0 && current > 0 && partLine != current) ? gen.AddCallLine(conversion, partLine, current) : conversion;
            }
            return expression.Location.IsValid ? gen.AddDebugInfo(conversion, expression.Location) : conversion;
        }

        #region Factories

        internal interface IFactory {
            MSA.Expression/*!*/ CreateExpression(AstGenerator/*!*/ gen, string/*!*/ literal, RubyEncoding/*!*/ encoding);
            MSA.Expression/*!*/ CreateExpression(AstGenerator/*!*/ gen, byte[]/*!*/ literal, RubyEncoding/*!*/ encoding);
            MSA.Expression/*!*/ CreateExpressionN(AstGenerator/*!*/ gen, IEnumerable<MSA.Expression>/*!*/ args);
            MSA.Expression/*!*/ CreateExpressionM(AstGenerator/*!*/ gen, MSAst.ExpressionCollectionBuilder/*!*/ args);
        }

        private sealed class StringFactory : IFactory {
            public static readonly StringFactory Instance = new StringFactory();        
            
            public MSA.Expression/*!*/ CreateExpression(AstGenerator/*!*/ gen, string/*!*/ literal, RubyEncoding/*!*/ encoding) {
                return Methods.CreateMutableStringL.OpCall(Ast.Constant(literal), encoding.Expression);
            }

            public MSA.Expression/*!*/ CreateExpression(AstGenerator/*!*/ gen, byte[]/*!*/ literal, RubyEncoding/*!*/ encoding) {
                return Methods.CreateMutableStringB.OpCall(Ast.Constant(literal), encoding.Expression);
            }

            public MSA.Expression/*!*/ CreateExpressionN(AstGenerator/*!*/ gen, IEnumerable<MSA.Expression>/*!*/ args) {
                return Methods.CreateMutableString("N").OpCall(Ast.NewArrayInit(typeof(MutableString), args));
            }

            public MSA.Expression/*!*/ CreateExpressionM(AstGenerator/*!*/ gen, MSAst.ExpressionCollectionBuilder/*!*/ args) {
                string suffix = new String('M', args.Count);
                args.Add(gen.Encoding.Expression);
                return Methods.CreateMutableString(suffix).OpCall(args);
            }
        }

        internal sealed class SymbolFactory : IFactory {
            public static readonly SymbolFactory Instance = new SymbolFactory();

            public MSA.Expression/*!*/ CreateExpression(AstGenerator/*!*/ gen, string/*!*/ literal, RubyEncoding/*!*/ encoding) {
                return Ast.Constant(gen.Context.CreateSymbol(literal, encoding));
            }

            public MSA.Expression/*!*/ CreateExpression(AstGenerator/*!*/ gen, byte[]/*!*/ literal, RubyEncoding/*!*/ encoding) {
                return Ast.Constant(gen.Context.CreateSymbol(literal, encoding));
            }

            public MSA.Expression/*!*/ CreateExpressionN(AstGenerator/*!*/ gen, IEnumerable<MSA.Expression>/*!*/ args) {
                if (MethodDefinition.LightSymbolEnabled) {
                    // the String, then the runtime's Symbol of it: no scope, so a light frame takes it (MethodDefinition.IsScopeFree)
                    return Methods.CreateSymbolOf.OpCall(StringFactory.Instance.CreateExpressionN(gen, args), Ast.Constant(gen.Context));
                }
                return Methods.CreateSymbol("N").OpCall(Ast.NewArrayInit(typeof(MutableString), args), gen.CurrentScopeVariable);
            }

            public MSA.Expression/*!*/ CreateExpressionM(AstGenerator/*!*/ gen, MSAst.ExpressionCollectionBuilder/*!*/ args) {
                if (MethodDefinition.LightSymbolEnabled) {
                    return Methods.CreateSymbolOf.OpCall(StringFactory.Instance.CreateExpressionM(gen, args), Ast.Constant(gen.Context));
                }
                string suffix = new String('M', args.Count);
                args.Add(gen.Encoding.Expression);
                args.Add(gen.CurrentScopeVariable);
                return Methods.CreateSymbol(suffix).OpCall(args);
            }
        }

        #endregion

        #region Literal Concatenation

        private sealed class LiteralConcatenation : List<object> {
            private RubyEncoding/*!*/ _encoding;
            private int _length;
            private bool _isBinary;

            public LiteralConcatenation(RubyEncoding/*!*/ sourceEncoding) {
                Assert.NotNull(sourceEncoding);
                _encoding = sourceEncoding;
            }

            public bool IsBinary {
                get { return _isBinary; } 
            }

            public RubyEncoding/*!*/ Encoding {
                get { return _encoding; }
            }

            public new void Clear() {
                _length = 0;
                base.Clear();
            }

            // Returns false if the literal can't be concatenated due to incompatible encodings.
            public bool Add(StringLiteral/*!*/ literal) {
                var concatEncoding = MutableString.GetCompatibleEncoding(_encoding, literal.Encoding);
                if (concatEncoding == null) {
                    return false;
                }

                var str = literal.Value as string;
                if (str != null) {
                    if (_isBinary) {
                        _length += literal.Encoding.Encoding.GetByteCount(str);
                    } else {
                        _length += str.Length;
                    }
                } else {
                    var bytes = (byte[])literal.Value;
                    if (!_isBinary) {
                        _length = 0;
                        foreach (object item in this) { 
                            Debug.Assert(item is string);
                            _length += _encoding.Encoding.GetByteCount((string)item);
                        }
                        _isBinary = true;
                    }

                    _length += bytes.Length;
                }

                _encoding = concatEncoding;
                base.Add(literal.Value);
                return true;
            }

            public object/*!*/ GetValue() {
                if (Count == 1) {
                    return this[0];
                }

                if (_isBinary) {
                    int offset = 0;
                    var result = new byte[_length];

                    foreach (object item in this) {
                        byte[] bytes = item as byte[];
                        if (bytes != null) {
                            Buffer.BlockCopy(bytes, 0, result, offset, bytes.Length);
                            offset += bytes.Length;
                        } else {
                            string str = (string)item;
                            offset += _encoding.Encoding.GetBytes(str, 0, str.Length, result, offset);
                        }
                    }

                    Debug.Assert(offset == result.Length);
                    return result;
                } else {
                    var result = new StringBuilder(_length);
                    foreach (string item in this) {
                        result.Append(item);
                    }
                    return result.ToString();
                }
            }
        }

        internal static MSA.Expression/*!*/ TransformConcatentation(AstGenerator/*!*/ gen, List<Expression>/*!*/ parts, IFactory/*!*/ factory) {
            return TransformConcatentation(gen, parts, factory, null);
        }

        internal static MSA.Expression/*!*/ TransformConcatentation(AstGenerator/*!*/ gen, List<Expression>/*!*/ parts, IFactory/*!*/ factory,
            int[] partLines) {

            // fast path for a single element:
            if (parts.Count == 1) {
                var literal = parts[0] as StringLiteral;
                if (literal != null) {
                    var str = literal.Value as string;
                    if (str != null) {
                        return factory.CreateExpression(gen, str, literal.Encoding);
                    } else {
                        return factory.CreateExpression(gen, (byte[])literal.Value, literal.Encoding);
                    }
                } else {
                    return factory.CreateExpressionM(gen, new MSAst.ExpressionCollectionBuilder { MakeConversion(gen, parts[0], LineOf(partLines, 0)) });
                }
            }

            var merged = new MSAst.ExpressionCollectionBuilder();
            var concat = new LiteralConcatenation(gen.Encoding);

            if (!ConcatLiteralsAndTransformRecursive(parts, partLines, concat, merged, (part, line) => MakeConversion(gen, part, line))) {
                // TODO: we should emit Append calls directly, and not create an array first
                // TODO: MRI reports a syntax error
                // we can't concatenate due to encoding incompatibilities, report error at runtime:
                // Each part is a MutableString here: a literal as itself, anything else converted by #to_s
                // (the parts' plain Transform is typed object, which the MutableString[] can't hold).
                var unmerged = new List<MSA.Expression>();
                TransformPartsUnmerged(gen, parts, partLines, unmerged);
                return factory.CreateExpressionN(gen, unmerged);
            }

            // finish trailing literals:
            if (concat.Count > 0) {
                merged.Add(TransformLiteralPart(concat.GetValue(), concat.Encoding));
            }

            if (merged.Count <= RubyOps.MakeStringParamCount) {
                if (merged.Count == 0) {
                    return factory.CreateExpression(gen, String.Empty, gen.Encoding);
                }

                return factory.CreateExpressionM(gen, merged);
            } else {
                // TODO: we should emit Append calls directly, and not create an array first
                return factory.CreateExpressionN(gen, merged);
            } 
        }

        // The literal text between interpolations. Every CreateMutableString*, CreateSymbol* and
        // CreateRegex* helper the parts go to copies out of them, so one instance made here serves
        // every evaluation instead of a new string each time; frozen, so that a helper which ever
        // kept a part rather than copying it would fail loudly instead of sharing it.
        private static MSA.Expression/*!*/ TransformLiteralPart(object/*!*/ value, RubyEncoding/*!*/ encoding) {
            var str = value as string;
            var part = (str != null) ? MutableString.Create(str, encoding) : MutableString.CreateBinary((byte[])value, encoding);
            return AstUtils.Constant(part.Freeze(), typeof(MutableString));
        }

        private static int LineOf(int[] partLines, int index) {
            return (partLines != null && index < partLines.Length) ? partLines[index] : 0;
        }

        private static void TransformPartsUnmerged(AstGenerator/*!*/ gen, List<Expression>/*!*/ parts, int[] partLines, List<MSA.Expression>/*!*/ result) {
            for (int i = 0; i < parts.Count; i++) {
                Expression part = parts[i];
                StringLiteral literal;
                StringConstructor ctor;
                if ((literal = part as StringLiteral) != null) {
                    result.Add(TransformLiteralPart(literal.Value, literal.Encoding));
                } else if ((ctor = part as StringConstructor) != null) {
                    TransformPartsUnmerged(gen, ctor.Parts, ctor.PartLines, result);
                } else {
                    result.Add(MakeConversion(gen, part, LineOf(partLines, i)));
                }
            }
        }

        //
        // Traverses expressions in "parts" and concats all contiguous literal strings/bytes.
        // Notes: 
        //  - We place the string/byte[] values that can be concatenated so far in to "concat" list that keeps track of their total length. 
        //    If we reach a non-literal expression and we have some literals ready in "concat" list we perform concat and clear the list.
        //  - "result" contains argument expressions to be passed to a CreateMutableString* overload.
        //  - "opName" contains the name of the operation. This method appends either "non-literal" suffix (for each expression) 
        //    or "encoding" suffix (for each concatenated literal).
        //
        // Returns false if the parts can't be concatenated due to encoding incompatibilities.
        // "convert" makes the String of a part that is not a literal (MakeConversion), in the parts' order.
        // 
        private static bool ConcatLiteralsAndTransformRecursive(List<Expression>/*!*/ parts, int[] partLines,
            LiteralConcatenation/*!*/ concat, MSAst.ExpressionCollectionBuilder/*!*/ result, Func<Expression, int, MSA.Expression>/*!*/ convert) {

            for (int i = 0; i < parts.Count; i++) {
                Expression part = parts[i];
                StringLiteral literal;
                StringConstructor ctor;

                if ((literal = part as StringLiteral) != null) {
                    if (!concat.Add(literal)) {
                        return false;
                    }
                } else if ((ctor = part as StringConstructor) != null) {
                    if (!ConcatLiteralsAndTransformRecursive(ctor.Parts, ctor.PartLines, concat, result, convert)) {
                        return false;
                    }
                } else {
                    if (concat.Count > 0) {
                        result.Add(TransformLiteralPart(concat.GetValue(), concat.Encoding));
                        concat.Clear();
                    }

                    result.Add(convert(part, LineOf(partLines, i)));
                }
            }

            return true;
        }

        #endregion
    }
}
