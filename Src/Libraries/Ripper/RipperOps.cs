/* ****************************************************************************
 *
 * This source code is subject to terms and conditions of the Apache License, Version 2.0. A
 * copy of the license can be found in the License.html file at the root of this distribution. If
 * you cannot locate the  Apache License, Version 2.0, please send an email to
 * ironruby@microsoft.com. By using this source code in any fashion, you are agreeing to be bound
 * by the terms of the Apache License, Version 2.0.
 *
 * You must not remove this notice, or any other, from this software.
 *
 * ***************************************************************************/

using System;
using System.Collections.Generic;
using System.Reflection;
using IronRuby.Builtins;
using IronRuby.Prism;
using IronRuby.Prism.Ast;
using IronRuby.Runtime;
using Microsoft.Scripting.Runtime;

namespace IronRuby.StandardLibrary.Ripper {

    /// <summary>
    /// The two primitives Ripper is built on, both of them prism's: its token stream and
    /// its syntax tree. Everything Ripper-shaped - MRI's parser and scanner events, the
    /// order they are dispatched in and the positions they report - is Ruby, in
    /// Src/StdLib/ironruby/ripper/ironruby.rb, and CRuby's own lib/ripper/*.rb (the
    /// s-expression builders, Ripper::Lexer, Ripper::Filter) run on top of it unchanged.
    ///
    /// The tree is handed over generically (a Hash per node, keyed by prism's own field
    /// names, values raw byte offsets) rather than as typed objects, so that adding
    /// Ripper coverage for another node never needs a C# change.
    ///
    /// Ripper itself is an ordinary class: everything that uses its event API -
    /// Ripper::SexpBuilder, Ripper::Lexer, YARD, rdoc - subclasses it, so an instance is
    /// a plain RubyObject whose state lives in an instance variable.
    /// </summary>
    [RubyClass("Ripper", Inherits = typeof(object))]
    public class RipperOps : RubyObject {

        public RipperOps(RubyClass/*!*/ rubyClass)
            : base(rubyClass) {
        }

        protected override RubyObject/*!*/ CreateInstance() {
            return new RipperOps(ImmediateClass.NominalClass);
        }

        /// <summary>
        /// prism's tokens as [type, start, length, lex_state]; offsets are byte offsets
        /// into the source, which is what Ripper reports columns in.
        /// </summary>
        [RubyMethod("__lex__", RubyMethodAttributes.PublicSingleton)]
        public static RubyArray/*!*/ Lex(RubyClass/*!*/ self, [DefaultProtocol, NotNull]MutableString/*!*/ source) {
            var result = new RubyArray();
            foreach (var token in PrismLex.Lex(source.ToByteArray())) {
                var entry = new RubyArray(4);
                entry.Add(MutableString.CreateAscii(token.Type));
                entry.Add(token.Start);
                entry.Add(token.Length);
                entry.Add(token.LexState);
                result.Add(entry);
            }
            return result;
        }

        /// <summary>
        /// One scanner event, as RipperScanner worked it out: Ripper::Token to Ruby.
        /// </summary>
        [RubyClass("Token")]
        public sealed class RipperToken {
            internal RubySymbol/*!*/ _event;
            internal MutableString/*!*/ _value;
            internal int _start, _length, _line, _column, _state;
            internal bool _significant, _terminator;
            internal RubyArray/*!*/ _after;

            [RubyMethod("event")]
            public static RubySymbol/*!*/ Event(RipperToken/*!*/ self) { return self._event; }

            [RubyMethod("value")]
            public static MutableString/*!*/ Value(RipperToken/*!*/ self) { return self._value; }

            [RubyMethod("start")]
            public static int Start(RipperToken/*!*/ self) { return self._start; }

            [RubyMethod("length")]
            public static int Length(RipperToken/*!*/ self) { return self._length; }

            [RubyMethod("end_offset")]
            public static int EndOffset(RipperToken/*!*/ self) { return self._start + self._length; }

            [RubyMethod("line")]
            public static int Line(RipperToken/*!*/ self) { return self._line; }

            [RubyMethod("column")]
            public static int Column(RipperToken/*!*/ self) { return self._column; }

            /// <summary>The lexer state Ripper reports with the token.</summary>
            [RubyMethod("state")]
            public static int State(RipperToken/*!*/ self) { return self._state; }

            /// <summary>A grammar action can set the state the whitespace after it is reported with.</summary>
            [RubyMethod("state=")]
            public static int SetState(RipperToken/*!*/ self, int value) { return self._state = value; }

            /// <summary>Whether MRI's parser sees the token at all (whitespace and comments it does not).</summary>
            [RubyMethod("significant")]
            public static bool Significant(RipperToken/*!*/ self) { return self._significant; }

            /// <summary>A newline or semicolon (or a comment standing for one) that ends a statement.</summary>
            [RubyMethod("terminator")]
            public static bool Terminator(RipperToken/*!*/ self) { return self._terminator; }

            /// <summary>[line, column] of where the lexer is once it has read the token.</summary>
            [RubyMethod("after")]
            public static RubyArray/*!*/ After(RipperToken/*!*/ self) { return self._after; }
        }

        /// <summary>
        /// Ripper's scanner events for a source, in the order MRI's lexer reads them, and
        /// what the parser-event dispatcher needs to find its way among them:
        /// [tokens, next_significant, first_significant, heredoc_end, start_index,
        ///  end_index, end_seen] - see RipperScanner.
        /// </summary>
        [RubyMethod("__scan__", RubyMethodAttributes.PublicSingleton)]
        public static RubyArray/*!*/ Scan(RubyClass/*!*/ self, [DefaultProtocol, NotNull]MutableString/*!*/ source, int startLine) {
            RubyContext context = self.Context;
            byte[] bytes = source.ToByteArray();
            var scanner = new RipperScanner(bytes, startLine);
            RubyEncoding encoding = source.Encoding;

            var symbols = new Dictionary<string, RubySymbol>();
            var tokens = new RubyArray(scanner.Tokens.Count);
            var startIndex = new Hash(context);
            var endIndex = new Hash(context);
            for (int i = 0; i < scanner.Tokens.Count; i++) {
                RipperScanner.Token token = scanner.Tokens[i];
                RubySymbol evnt;
                if (!symbols.TryGetValue(token.Event, out evnt)) {
                    symbols[token.Event] = evnt = context.CreateAsciiSymbol(token.Event);
                }
                byte[] value = new byte[token.Length];
                Buffer.BlockCopy(bytes, token.Start, value, 0, token.Length);
                var after = new RubyArray(2);
                after.Add(token.AfterLine);
                after.Add(token.AfterColumn);
                tokens.Add(new RipperToken {
                    _event = evnt,
                    _value = MutableString.CreateBinary(value, encoding),
                    _start = token.Start,
                    _length = token.Length,
                    _line = token.Line,
                    _column = token.Column,
                    _state = token.State,
                    _significant = token.Significant,
                    _terminator = token.Terminator,
                    _after = after,
                });
                if (!startIndex.ContainsKey(token.Start)) {
                    startIndex[token.Start] = i;
                }
                if (token.Length > 0) {
                    // the last token ending there, in the order they are read
                    endIndex[token.Start + token.Length] = i;
                }
            }

            var nextSignificant = new RubyArray(scanner.NextSignificant.Length);
            foreach (int next in scanner.NextSignificant) {
                nextSignificant.Add(next);
            }
            var heredocEnd = new Hash(context);
            foreach (var pair in scanner.HeredocEnd) {
                heredocEnd[pair.Key] = pair.Value;
            }

            var result = new RubyArray(7);
            result.Add(tokens);
            result.Add(nextSignificant);
            result.Add(scanner.FirstSignificant);
            result.Add(heredocEnd);
            result.Add(startIndex);
            result.Add(endIndex);
            result.Add(scanner.EndSeen);
            return result;
        }

        /// <summary>
        /// prism's tree and its syntax errors, as [tree, [[message, start, length], ...]].
        /// Each node is a Hash with "type", "start", "length", "flags" and one entry per
        /// prism field. prism recovers from errors, so there is a tree either way; Ripper
        /// only walks it for a source without them.
        /// </summary>
        [RubyMethod("__parse__", RubyMethodAttributes.PublicSingleton)]
        public static RubyArray/*!*/ Parse(RubyClass/*!*/ self, [DefaultProtocol, NotNull]MutableString/*!*/ source) {
            PrismParseResult result = PrismParser.ParseBytes(source.ToByteArray());
            var errors = new RubyArray();
            if (result.Errors != null) {
                foreach (PrismError error in result.Errors) {
                    var entry = new RubyArray(3);
                    entry.Add(MutableString.CreateMutable(error.Message, RubyEncoding.UTF8));
                    entry.Add(error.Location.Start);
                    entry.Add(error.Location.Length);
                    errors.Add(entry);
                }
            }
            var pair = new RubyArray(2);
            pair.Add(ToRuby(self.Context, result.Root));
            pair.Add(errors);
            return pair;
        }

        private static object ToRuby(RubyContext/*!*/ context, PmNode node) {
            if (node == null) {
                return null;
            }

            string name = node.GetType().Name;
            var hash = new Hash(context);
            hash[MutableString.CreateAscii("type")] = MutableString.CreateAscii(name);
            hash[MutableString.CreateAscii("start")] = node.StartOffset;
            hash[MutableString.CreateAscii("length")] = node.Length;
            hash[MutableString.CreateAscii("flags")] = (int)node.Flags;

            string[][] fields;
            if (PrismMeta.NodeFields.TryGetValue(name, out fields)) {
                Type type = node.GetType();
                foreach (string[] field in fields) {
                    FieldInfo info = type.GetField(field[1]);
                    hash[MutableString.CreateAscii(field[0])] = ToRuby(context, info.GetValue(node));
                }
            }
            return hash;
        }

        private static object ToRuby(RubyContext/*!*/ context, object value) {
            if (value == null) {
                return null;
            }

            var node = value as PmNode;
            if (node != null) {
                return ToRuby(context, node);
            }

            // A location? field arrives boxed as a PmLocation, or as null when unset.
            if (value is PmLocation) {
                return Location((PmLocation)value);
            }

            var nodes = value as PmNode[];
            if (nodes != null) {
                var list = new RubyArray(nodes.Length);
                foreach (PmNode child in nodes) {
                    list.Add(ToRuby(context, child));
                }
                return list;
            }

            var strings = value as string[];
            if (strings != null) {
                var list = new RubyArray(strings.Length);
                foreach (string item in strings) {
                    list.Add(item != null ? MutableString.CreateMutable(item, RubyEncoding.UTF8) : null);
                }
                return list;
            }

            var bytes = value as byte[];
            if (bytes != null) {
                return MutableString.CreateBinary(bytes);
            }

            var str = value as string;
            if (str != null) {
                return MutableString.CreateMutable(str, RubyEncoding.UTF8);
            }

            if (value is byte) {
                return (int)(byte)value;
            }

            if (value is uint) {
                return unchecked((int)(uint)value);
            }

            return value;
        }

        private static RubyArray/*!*/ Location(PmLocation location) {
            var pair = new RubyArray(2);
            pair.Add(location.Start);
            pair.Add(location.Length);
            return pair;
        }
    }
}
