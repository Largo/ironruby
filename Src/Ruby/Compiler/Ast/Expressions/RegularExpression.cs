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
using System.Runtime.CompilerServices;
using Microsoft.Scripting;
using Microsoft.Scripting.Utils;
using IronRuby.Builtins;

namespace IronRuby.Compiler.Ast {
    using Ast = MSA.Expression;
    using MSAst = Microsoft.Scripting.Ast;
    using AstUtils = Microsoft.Scripting.Ast.Utils;
    
    // /pattern/options
    public partial class RegularExpression : Expression, StringConstructor.IFactory {
        private readonly RubyRegexOptions _options;
        private readonly List<Expression>/*!*/ _pattern;

        public RubyRegexOptions Options {
            get { return _options; }
        }

        public List<Expression>/*!*/ Pattern {
            get { return _pattern; }
        }

        public RegularExpression(List<Expression>/*!*/ pattern, RubyRegexOptions options, SourceSpan location) 
            : this(pattern, options, false, location) {
        }

        public RegularExpression(List<Expression>/*!*/ pattern, RubyRegexOptions options, bool isCondition, SourceSpan location)
            : base(location) {
            Assert.NotNull(pattern);

            _pattern = pattern;
            _options = options;
        }

        internal override MSA.Expression/*!*/ TransformReadCore(AstGenerator/*!*/ gen) {
            var create = StringConstructor.TransformConcatentation(gen, _pattern, this);
            if ((_options & RubyRegexOptions.Once) == 0 || _pattern.TrueForAll(part => part is StringLiteral)) {
                return create;
            }

            // An interpolated /.../o runs its interpolations once, as MRI's `once' instruction does:
            // 3.times { /#{p 1}/o } prints 1 once, and a second thread waits for the first's regexp.
            var box = Ast.Variable(typeof(StrongBox<RubyRegex>), "#onceBox");
            var result = Ast.Variable(typeof(RubyRegex), "#onceRegex");
            return Ast.Block(new[] { box, result },
                Ast.Assign(box, gen.RegexCacheBox()),
                Ast.Assign(result, Methods.EnterRegexOnce.OpCall(box)),
                Ast.Condition(
                    Ast.Equal(result, AstUtils.Constant(null, typeof(RubyRegex))),
                    Ast.TryFinally(
                        Methods.SetRegexOnce.OpCall(box, create),
                        Methods.ExitRegexOnce.OpCall(box)
                    ),
                    result
                )
            );
        }

        MSA.Expression/*!*/ StringConstructor.IFactory.CreateExpression(AstGenerator/*!*/ gen, string/*!*/ literal, RubyEncoding/*!*/ encoding) {
            // TODO: create the regex here, not at runtime:
            gen.HasLiteralState = true;
            return Methods.CreateRegexL.OpCall(
                Ast.Constant(literal), encoding.Expression, AstUtils.Constant(_options), gen.RegexCacheBox()
            );
        }

        MSA.Expression/*!*/ StringConstructor.IFactory.CreateExpression(AstGenerator/*!*/ gen, byte[]/*!*/ literal, RubyEncoding/*!*/ encoding) {
            // TODO: create the regex here, not at runtime:
            gen.HasLiteralState = true;
            return Methods.CreateRegexB.OpCall(
                Ast.Constant(literal), encoding.Expression, AstUtils.Constant(_options), gen.RegexCacheBox()
            );
        }


        MSA.Expression/*!*/ StringConstructor.IFactory.CreateExpressionN(AstGenerator/*!*/ gen, IEnumerable<MSA.Expression>/*!*/ args) {
            gen.HasLiteralState = true;
            // the runtime the regexp's warnings go to, as Symbol's (CreateSymbolOf): it reads no scope
            return Methods.CreateRegex("N").OpCall(
                Ast.NewArrayInit(typeof(MutableString), args),
                AstUtils.Constant(_options), 
                gen.RegexCacheBox(),
                Ast.Constant(gen.Context)
            );
        }

        MSA.Expression/*!*/ StringConstructor.IFactory.CreateExpressionM(AstGenerator/*!*/ gen, MSAst.ExpressionCollectionBuilder/*!*/ args) {
            gen.HasLiteralState = true;
            // Literal parts only (/a#{"b"}c/, folded by the parser), merged into one constant: the regexp
            // is as static as /abc/, built once and a SyntaxError if Onigmo rejects it, as MRI compiles it.
            // The text gets the encoding CreateMutableStringM would give it.
            if (args.Count == 1 && args.Expression0 is MSA.ConstantExpression constant && constant.Value is MutableString literal) {
                var encoding = literal.Encoding;
                var sourceEncoding = gen.Encoding;
                if (encoding != sourceEncoding && sourceEncoding != RubyEncoding.Ascii && sourceEncoding.IsAsciiIdentity && literal.IsAscii()) {
                    encoding = sourceEncoding;
                }
                return Methods.CreateRegexB.OpCall(
                    Ast.Constant(literal.ToByteArray()), encoding.Expression, AstUtils.Constant(_options), gen.RegexCacheBox()
                );
            }

            string suffix = new String('M', args.Count);
            args.Add(gen.Encoding.Expression);
            args.Add(AstUtils.Constant(_options));
            args.Add(gen.RegexCacheBox());
            args.Add(Ast.Constant(gen.Context));
            return Methods.CreateRegex(suffix).OpCall(args);
        }

        internal override Expression/*!*/ ToCondition(LexicalScope/*!*/ currentScope) {
            return new RegularExpressionCondition(this);
        }
    }

    public partial class RegularExpressionCondition : Expression {
        private readonly RegularExpression/*!*/ _regex;

        public RegularExpression/*!*/ RegularExpression {
            get { return _regex; }
        }

        public RegularExpressionCondition(RegularExpression/*!*/ regex)
            : base(regex.Location) {
            Assert.NotNull(regex);
            _regex = regex;
        }

        internal override MSA.Expression/*!*/ TransformReadCore(AstGenerator/*!*/ gen) {
            return Methods.MatchLastInputLine.OpCall(_regex.TransformRead(gen), gen.CurrentScopeVariable);
        }
    }
}
