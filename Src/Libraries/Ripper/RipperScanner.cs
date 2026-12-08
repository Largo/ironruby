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
using IronRuby.Prism;

namespace IronRuby.StandardLibrary.Ripper {

    /// <summary>
    /// Ripper's scanner events, out of prism's token stream: every token MRI's lexer
    /// would dispatch - whitespace, comments and the rest - in the order it reads them,
    /// each with the lexer state Ripper reports with it, whether MRI's parser sees it at
    /// all, and where the lexer is once it has read it.
    ///
    /// The prism token type -> Ripper event table is taken from ruby/prism's
    /// lib/prism/lex_compat.rb (MIT license, Copyright (c) Shopify).
    ///
    /// Everything here is about tokens; which parser events go between them is
    /// Src/StdLib/ironruby/ripper/ironruby/dispatcher.rb's business.
    /// </summary>
    internal sealed class RipperScanner {

        // MRI's lexer states (enum lex_state_e)
        internal const int ExprBeg = 1 << 0, ExprEnd = 1 << 1, ExprArg = 1 << 4, ExprFname = 1 << 7,
                           ExprDot = 1 << 8, ExprClass = 1 << 9, ExprLabeled = 1 << 11;

        internal sealed class Token {
            public string/*!*/ Event;
            public int Start;
            public int Length;
            public int Line;
            public int Column;
            public int State;
            public int RawState;
            public int NewlineState = -1;
            public bool Significant;
            public bool Terminator;
            // where the lexer is once it has read the token
            public int AfterLine;
            public int AfterColumn;
            public bool AfterSet;
            // ordering: the prism token the entry belongs to, whitespace in front of it
            public int Key;
            public int Sub;
            public int Seq;

            public int End { get { return Start + Length; } }
        }

        private static readonly Dictionary<string, string>/*!*/ _events = new Dictionary<string, string> {
            { "AMPERSAND", "on_op" }, { "AMPERSAND_AMPERSAND", "on_op" }, { "AMPERSAND_AMPERSAND_EQUAL", "on_op" },
            { "AMPERSAND_DOT", "on_op" }, { "AMPERSAND_EQUAL", "on_op" }, { "BACK_REFERENCE", "on_backref" },
            { "BACKTICK", "on_backtick" }, { "BANG", "on_op" }, { "BANG_EQUAL", "on_op" }, { "BANG_TILDE", "on_op" },
            { "BRACE_LEFT", "on_lbrace" }, { "BRACE_LEFT_ARGUMENT", "on_lbrace" }, { "BRACE_LEFT_HASH", "on_lbrace" },
            { "BRACE_RIGHT", "on_rbrace" }, { "BRACKET_LEFT", "on_lbracket" }, { "BRACKET_LEFT_ARRAY", "on_lbracket" },
            { "BRACKET_LEFT_RIGHT", "on_op" }, { "BRACKET_LEFT_RIGHT_EQUAL", "on_op" }, { "BRACKET_RIGHT", "on_rbracket" },
            { "CARET", "on_op" }, { "CARET_EQUAL", "on_op" }, { "CHARACTER_LITERAL", "on_CHAR" },
            { "CLASS_VARIABLE", "on_cvar" }, { "COLON", "on_op" }, { "COLON_COLON", "on_op" }, { "COMMA", "on_comma" },
            { "COMMENT", "on_comment" }, { "CONSTANT", "on_const" }, { "DOT", "on_period" }, { "DOT_DOT", "on_op" },
            { "DOT_DOT_DOT", "on_op" }, { "EMBDOC_BEGIN", "on_embdoc_beg" }, { "EMBDOC_END", "on_embdoc_end" },
            { "EMBDOC_LINE", "on_embdoc" }, { "EMBEXPR_BEGIN", "on_embexpr_beg" }, { "EMBEXPR_END", "on_embexpr_end" },
            { "EMBVAR", "on_embvar" }, { "EQUAL", "on_op" }, { "EQUAL_EQUAL", "on_op" }, { "EQUAL_EQUAL_EQUAL", "on_op" },
            { "EQUAL_GREATER", "on_op" }, { "EQUAL_TILDE", "on_op" }, { "FLOAT", "on_float" },
            { "FLOAT_IMAGINARY", "on_imaginary" }, { "FLOAT_RATIONAL", "on_rational" },
            { "FLOAT_RATIONAL_IMAGINARY", "on_imaginary" }, { "GREATER", "on_op" }, { "GREATER_EQUAL", "on_op" },
            { "GREATER_GREATER", "on_op" }, { "GREATER_GREATER_EQUAL", "on_op" }, { "GLOBAL_VARIABLE", "on_gvar" },
            { "HEREDOC_END", "on_heredoc_end" }, { "HEREDOC_START", "on_heredoc_beg" }, { "IDENTIFIER", "on_ident" },
            { "IGNORED_NEWLINE", "on_ignored_nl" }, { "INTEGER", "on_int" }, { "INTEGER_IMAGINARY", "on_imaginary" },
            { "INTEGER_RATIONAL", "on_rational" }, { "INTEGER_RATIONAL_IMAGINARY", "on_imaginary" },
            { "INSTANCE_VARIABLE", "on_ivar" }, { "KEYWORD___ENCODING__", "on_kw" }, { "KEYWORD___LINE__", "on_kw" },
            { "KEYWORD___FILE__", "on_kw" }, { "KEYWORD_ALIAS", "on_kw" }, { "KEYWORD_AND", "on_kw" },
            { "KEYWORD_BEGIN", "on_kw" }, { "KEYWORD_BEGIN_UPCASE", "on_kw" }, { "KEYWORD_BREAK", "on_kw" },
            { "KEYWORD_CASE", "on_kw" }, { "KEYWORD_CLASS", "on_kw" }, { "KEYWORD_DEF", "on_kw" },
            { "KEYWORD_DEFINED", "on_kw" }, { "KEYWORD_DO", "on_kw" }, { "KEYWORD_DO_BLOCK", "on_kw" },
            { "KEYWORD_DO_LAMBDA", "on_kw" }, { "KEYWORD_DO_LOOP", "on_kw" }, { "KEYWORD_ELSE", "on_kw" },
            { "KEYWORD_ELSIF", "on_kw" }, { "KEYWORD_END", "on_kw" }, { "KEYWORD_END_UPCASE", "on_kw" },
            { "KEYWORD_ENSURE", "on_kw" }, { "KEYWORD_FALSE", "on_kw" }, { "KEYWORD_FOR", "on_kw" },
            { "KEYWORD_IF", "on_kw" }, { "KEYWORD_IF_MODIFIER", "on_kw" }, { "KEYWORD_IN", "on_kw" },
            { "KEYWORD_MODULE", "on_kw" }, { "KEYWORD_NEXT", "on_kw" }, { "KEYWORD_NIL", "on_kw" },
            { "KEYWORD_NOT", "on_kw" }, { "KEYWORD_OR", "on_kw" }, { "KEYWORD_REDO", "on_kw" },
            { "KEYWORD_RESCUE", "on_kw" }, { "KEYWORD_RESCUE_MODIFIER", "on_kw" }, { "KEYWORD_RETRY", "on_kw" },
            { "KEYWORD_RETURN", "on_kw" }, { "KEYWORD_SELF", "on_kw" }, { "KEYWORD_SUPER", "on_kw" },
            { "KEYWORD_THEN", "on_kw" }, { "KEYWORD_TRUE", "on_kw" }, { "KEYWORD_UNDEF", "on_kw" },
            { "KEYWORD_UNLESS", "on_kw" }, { "KEYWORD_UNLESS_MODIFIER", "on_kw" }, { "KEYWORD_UNTIL", "on_kw" },
            { "KEYWORD_UNTIL_MODIFIER", "on_kw" }, { "KEYWORD_WHEN", "on_kw" }, { "KEYWORD_WHILE", "on_kw" },
            { "KEYWORD_WHILE_MODIFIER", "on_kw" }, { "KEYWORD_YIELD", "on_kw" }, { "LABEL", "on_label" },
            { "LABEL_END", "on_label_end" }, { "LAMBDA_BEGIN", "on_tlambeg" }, { "LESS", "on_op" },
            { "LESS_EQUAL", "on_op" }, { "LESS_EQUAL_GREATER", "on_op" }, { "LESS_LESS", "on_op" },
            { "LESS_LESS_EQUAL", "on_op" }, { "METHOD_NAME", "on_ident" }, { "MINUS", "on_op" },
            { "MINUS_EQUAL", "on_op" }, { "MINUS_GREATER", "on_tlambda" }, { "NEWLINE", "on_nl" },
            { "NUMBERED_REFERENCE", "on_backref" }, { "PARENTHESIS_LEFT", "on_lparen" },
            { "PARENTHESIS_LEFT_GROUPING", "on_lparen" }, { "PARENTHESIS_LEFT_PARENTHESES", "on_lparen" },
            { "PARENTHESIS_RIGHT", "on_rparen" }, { "PERCENT", "on_op" }, { "PERCENT_EQUAL", "on_op" },
            { "PERCENT_LOWER_I", "on_qsymbols_beg" }, { "PERCENT_LOWER_W", "on_qwords_beg" },
            { "PERCENT_LOWER_X", "on_backtick" }, { "PERCENT_UPPER_I", "on_symbols_beg" },
            { "PERCENT_UPPER_W", "on_words_beg" }, { "PIPE", "on_op" }, { "PIPE_EQUAL", "on_op" },
            { "PIPE_PIPE", "on_op" }, { "PIPE_PIPE_EQUAL", "on_op" }, { "PLUS", "on_op" }, { "PLUS_EQUAL", "on_op" },
            { "QUESTION_MARK", "on_op" }, { "RATIONAL_FLOAT", "on_rational" }, { "RATIONAL_INTEGER", "on_rational" },
            { "REGEXP_BEGIN", "on_regexp_beg" }, { "REGEXP_END", "on_regexp_end" }, { "SEMICOLON", "on_semicolon" },
            { "SLASH", "on_op" }, { "SLASH_EQUAL", "on_op" }, { "STAR", "on_op" }, { "STAR_EQUAL", "on_op" },
            { "STAR_STAR", "on_op" }, { "STAR_STAR_EQUAL", "on_op" }, { "STRING_BEGIN", "on_tstring_beg" },
            { "STRING_CONTENT", "on_tstring_content" }, { "STRING_END", "on_tstring_end" },
            { "SYMBOL_BEGIN", "on_symbeg" }, { "TILDE", "on_op" }, { "UAMPERSAND", "on_op" },
            { "UCOLON_COLON", "on_op" }, { "UDOT_DOT", "on_op" }, { "UDOT_DOT_DOT", "on_op" }, { "UMINUS", "on_op" },
            { "UMINUS_NUM", "on_op" }, { "UPLUS", "on_op" }, { "USTAR", "on_op" }, { "USTAR_STAR", "on_op" },
            { "WORDS_SEP", "on_words_sep" }, { "XSTRING_BEGIN", "on_backtick" }, { "__END__", "on___end__" },
        };

        private readonly byte[]/*!*/ _src;
        private readonly int _startLine;
        private readonly List<int>/*!*/ _lineStarts = new List<int>();
        private readonly bool _openEnd;

        internal List<Token>/*!*/ Tokens;
        internal int[]/*!*/ NextSignificant;   // index -> the next significant token's index (Count if none)
        internal int FirstSignificant;
        internal Dictionary<int, int>/*!*/ HeredocEnd = new Dictionary<int, int>();   // opener -> terminator
        internal bool EndSeen;

        internal RipperScanner(byte[]/*!*/ source, int startLine) {
            _src = source;
            _startLine = startLine;
            _lineStarts.Add(0);
            for (int i = 0; i < source.Length; i++) {
                if (source[i] == (byte)'\n') {
                    _lineStarts.Add(i + 1);
                }
            }
            if (source.Length > 0 && source[source.Length - 1] != (byte)'\n') {
                _lineStarts.Add(source.Length);
                _openEnd = true;
            }
            Tokens = Scan();
            ReportStates();
            CommentsBeforeNewlines();
            Index();
        }

        #region Positions

        // [line, column] of a byte offset; the end of a source whose last line has no
        // newline is still on that line.
        internal void Position(int offset, out int line, out int column) {
            if (_openEnd && offset >= _src.Length) {
                int last = _lineStarts.Count - 2;
                line = last + _startLine;
                column = offset - _lineStarts[last];
                return;
            }
            int index = _lineStarts.BinarySearch(offset);
            if (index < 0) {
                index = ~index - 1;
            }
            if (index >= _lineStarts.Count - 1 && _openEnd) {
                index = _lineStarts.Count - 2;
            }
            line = index + _startLine;
            column = offset - _lineStarts[index];
        }

        // The length in bytes of +line+, its terminator included.
        private int LineLength(int line) {
            int index = line - _startLine;
            if (index < 0 || index + 1 >= _lineStarts.Count) {
                return 0;
            }
            return _lineStarts[index + 1] - _lineStarts[index];
        }

        #endregion

        #region Scanning

        private Token/*!*/ MakeToken(string/*!*/ evnt, int start, int length, int rawState, bool significant) {
            var token = new Token { Event = evnt, Start = start, Length = length, State = rawState, RawState = rawState, Significant = significant };
            Position(start, out token.Line, out token.Column);
            return token;
        }

        private bool EndsWithNewline(Token/*!*/ token) {
            return token.Length > 0 && _src[token.End - 1] == (byte)'\n';
        }

        // Every token, in the order MRI's lexer reads them - which is the order prism
        // reports them in: a heredoc's body straight after the token that opens it, ahead
        // of the rest of that line. The whitespace between tokens is found in source order.
        private List<Token>/*!*/ Scan() {
            List<PrismLexToken> raw = PrismLex.Lex(_src);
            int eofEnd = _src.Length;
            var entries = new List<int>();
            var newlineTypes = new Dictionary<int, string>();
            for (int i = 0; i < raw.Count; i++) {
                PrismLexToken token = raw[i];
                if (token.Type == "EOF") {
                    eofEnd = token.Start + token.Length;
                    continue;
                }
                if (!_events.ContainsKey(token.Type)) {
                    continue;
                }
                if (token.Type == "NEWLINE" || token.Type == "IGNORED_NEWLINE") {
                    newlineTypes[token.Start] = token.Type;
                }
                entries.Add(i);
            }
            // source order (stable)
            entries.Sort((a, b) => raw[a].Start != raw[b].Start ? raw[a].Start.CompareTo(raw[b].Start) : a.CompareTo(b));

            var result = new List<Token>();
            var pending = new List<Token>();
            int previousEnd = 0;
            int skipNewlineAt = -1;
            Token comment = null;

            foreach (int key in entries) {
                PrismLexToken entry = raw[key];
                string evnt = _events[entry.Type];
                int start = entry.Start;
                int length = entry.Length;
                int state = entry.LexState;

                if (skipNewlineAt == start && (evnt == "on_nl" || evnt == "on_ignored_nl")) {
                    // part of the comment before it, but still the newline that resets the
                    // lexer state for whatever follows
                    skipNewlineAt = -1;
                    previousEnd = start + length;
                    comment.NewlineState = state;
                    continue;
                }
                if (start < previousEnd) {
                    continue;
                }

                int valueLength = length;
                bool significant = !IsInsignificant(evnt);
                bool terminator = evnt == "on_nl" || evnt == "on_semicolon";
                if (evnt == "on_comment") {
                    // Ripper's comment token takes the line terminator with it; the newline
                    // is still a token to the parser when it is a real one.
                    string absorbed;
                    newlineTypes.TryGetValue(start + length, out absorbed);
                    int after = start + length;
                    if (after + 1 < _src.Length && _src[after] == (byte)'\r' && _src[after + 1] == (byte)'\n') {
                        skipNewlineAt = after;
                        length += 2;
                    } else if (after < _src.Length && _src[after] == (byte)'\n') {
                        skipNewlineAt = after;
                        length += 1;
                    }
                    valueLength = length;
                    significant = terminator = absorbed == "NEWLINE";
                } else if (evnt == "on___end__") {
                    // the rest of the file is DATA, not part of the token
                    int lineEnd = Array.IndexOf(_src, (byte)'\n', start, length);
                    if (lineEnd >= 0) {
                        valueLength = lineEnd - start + 1;
                    }
                }

                if (start > previousEnd) {
                    AddSpaces(pending, previousEnd, start);
                }
                foreach (Token space in pending) {
                    space.Key = key;
                    space.Sub = -1;
                    result.Add(space);
                }
                pending.Clear();

                if (evnt == "on_words_sep" && Array.IndexOf(_src, (byte)'\n', start, valueLength) >= 0) {
                    // Ripper reports one separator per line of a %w/%i list; the parser sees
                    // a single one.
                    int offset = start;
                    int end = start + valueLength;
                    while (offset < end) {
                        int newline = Array.IndexOf(_src, (byte)'\n', offset, end - offset);
                        int pieceEnd = newline < 0 ? end : newline + 1;
                        Token piece = MakeToken(evnt, offset, pieceEnd - offset, state, pieceEnd == end);
                        piece.Key = key;
                        result.Add(piece);
                        offset = pieceEnd;
                    }
                } else {
                    Token token = MakeToken(evnt, start, valueLength, state, significant);
                    token.Terminator = terminator;
                    token.Key = key;
                    result.Add(token);
                    if (evnt == "on_comment") {
                        comment = token;
                    }
                }
                previousEnd = start + length;
            }

            if (previousEnd < eofEnd) {
                AddSpaces(pending, previousEnd, eofEnd);
                foreach (Token space in pending) {
                    space.Key = raw.Count;
                    space.Sub = -1;
                    result.Add(space);
                }
            }

            for (int i = 0; i < result.Count; i++) {
                result[i].Seq = i;
            }
            result.Sort((a, b) => {
                if (a.Key != b.Key) return a.Key.CompareTo(b.Key);
                int subA = a.Sub < 0 ? 0 : 1, subB = b.Sub < 0 ? 0 : 1;
                if (subA != subB) return subA.CompareTo(subB);
                return a.Seq.CompareTo(b.Seq);
            });
            return result;
        }

        private static bool IsInsignificant(string/*!*/ evnt) {
            switch (evnt) {
                case "on_sp": case "on_ignored_nl": case "on_comment": case "on_embdoc_beg":
                case "on_embdoc": case "on_embdoc_end": case "on_ignored_sp":
                    return true;
                default:
                    return false;
            }
        }

        // Whatever prism skipped between two tokens is whitespace, which Ripper reports as
        // :on_sp. A line continuation is split into up to three of them, as MRI's lexer
        // scans the backslash, the newline and the next line's indent separately.
        private void AddSpaces(List<Token>/*!*/ pending, int from, int to) {
            int backslash = Array.IndexOf(_src, (byte)'\\', from, to - from);
            if (backslash < 0) {
                pending.Add(MakeToken("on_sp", from, to - from, ExprBeg, false));
                return;
            }
            int tail = backslash + 1;
            if (tail < to && _src[tail] == (byte)'\r') tail++;
            tail++;
            if (tail > to) tail = to;
            if (backslash > from) {
                pending.Add(MakeToken("on_sp", from, backslash - from, ExprBeg, false));
            }
            pending.Add(MakeToken("on_sp", backslash, tail - backslash, ExprBeg, false));
            if (tail < to) {
                pending.Add(MakeToken("on_sp", tail, to - tail, ExprBeg, false));
            }
        }

        #endregion

        #region Lexer states

        // The lexer state each token is reported with, from prism's state after each token
        // (RawState), in the order the lexer reads them. Whitespace is reported with the
        // state the token before it left. MRI scans a regexp's closing delimiter before it
        // moves to EXPR_END, so the state it reports there is still the one from the token
        // before - and after an interpolation, the one the interpolation started in. A
        // heredoc's terminator and a comment are reported with the state that was current
        // when the scanner reached them, which for a comment an ignored newline in between
        // does not change.
        private void ReportStates() {
            int previous = ExprBeg;
            int significantState = ExprBeg;
            for (int index = 0; index < Tokens.Count; index++) {
                Token token = Tokens[index];
                int raw = token.RawState;
                switch (token.Event) {
                    case "on_sp": token.State = previous; break;
                    case "on_regexp_end": token.State = StateBeforeRegexpEnd(index, previous); break;
                    case "on_heredoc_end": token.State = previous; break;
                    case "on_comment": token.State = significantState; break;
                    default: token.State = raw; break;
                }
                if (token.Event == "on_sp") {
                    continue;
                }
                // A real newline puts MRI's lexer back in EXPR_BEG; an ignored one and a
                // comment leave the state where the last real token left it.
                switch (token.Event) {
                    case "on_nl": significantState = ExprBeg; break;
                    case "on_ignored_nl": case "on_comment": break;
                    default: significantState = raw; break;
                }
                previous = raw;
                if (token.Event == "on_comment" && token.NewlineState >= 0) {
                    // ... unless the comment took the newline with it
                    previous = token.NewlineState;
                    if (token.Significant) {
                        significantState = ExprBeg;
                    }
                }
            }
        }

        private int StateBeforeRegexpEnd(int at, int previous) {
            if (at == 0 || Tokens[at - 1].Event != "on_embexpr_end") {
                return previous;
            }
            int depth = 1;
            int index = at - 1;
            while (depth > 0 && index > 0) {
                index--;
                switch (Tokens[index].Event) {
                    case "on_embexpr_end": depth++; break;
                    case "on_embexpr_beg": depth--; break;
                }
            }
            return Tokens[index].State;
        }

        // MRI's lexer, at the newline that ends a statement, looks ahead for a line that
        // starts with `.` (a method chain continuing) - and the comment lines it passes on the
        // way are scanned, and dispatched, before the newline is. The parser gets the newline
        // token only after the last of them: a comment that took the newline with it passes
        // that on to the last comment line.
        private void CommentsBeforeNewlines() {
            int index = 0;
            while (index < Tokens.Count) {
                Token token = Tokens[index];
                bool peeks;
                switch (token.Event) {
                    case "on_nl": peeks = true; break;
                    case "on_comment": peeks = token.Significant; break;
                    case "on_ignored_nl": peeks = IsContinuationNewline(token.State); break;
                    default: peeks = false; break;
                }
                if (!peeks) {
                    index++;
                    continue;
                }
                int last = CommentRunEnd(index + 1);
                if (last < 0) {
                    index++;
                    continue;
                }
                Token final = Tokens[last];
                // scanned before the newline, they are reported with the lexer state the
                // newline has not yet reset
                int before = token.State;
                if (token.Event != "on_comment") {
                    int previous = index - 1;
                    while (previous > 0 && Tokens[previous].Event == "on_sp") previous--;
                    if (previous >= 0) before = Tokens[previous].RawState;
                }
                for (int run = index + 1; run <= last; run++) {
                    Tokens[run].State = before;
                }
                if (token.Event == "on_comment") {
                    token.Significant = token.Terminator = false;
                    final.Significant = final.Terminator = true;
                } else {
                    int line, column;
                    Position(final.End - 1, out line, out column);
                    token.AfterLine = line;
                    token.AfterColumn = column + 1;
                    token.AfterSet = true;
                    Tokens.RemoveAt(index);
                    Tokens.Insert(last, token);
                }
                index = last + 1;
            }
        }

        // The index of the last comment of the whole-line comments that start at +index+
        // (each perhaps indented), or -1 when there are none.
        private int CommentRunEnd(int index) {
            int last = -1;
            while (index < Tokens.Count) {
                Token token = Tokens[index];
                if (token.Event == "on_sp" && token.Column == 0 && index + 1 < Tokens.Count &&
                    Tokens[index + 1].Event == "on_comment" && Tokens[index + 1].Line == token.Line) {
                    index++;
                    token = Tokens[index];
                }
                bool wholeLine = token.Column == 0 || (Tokens[index - 1].Event == "on_sp" && Tokens[index - 1].Column == 0);
                if (!(token.Event == "on_comment" && EndsWithNewline(token) && wholeLine)) {
                    break;
                }
                last = index;
                index++;
            }
            return last;
        }

        // An ignored newline the lexer only ignores after looking at the next line.
        private static bool IsContinuationNewline(int state) {
            const int beginnings = ExprBeg | ExprClass | ExprFname | ExprDot;
            bool beginning = (state & beginnings) != 0 && (state & ExprLabeled) == 0;
            return !beginning && (state & (ExprArg | ExprLabeled)) != (ExprArg | ExprLabeled);
        }

        #endregion

        #region Index and positions after

        private void Index() {
            int count = Tokens.Count;
            NextSignificant = new int[count + 1];
            int following = count;
            for (int index = count - 1; index >= 0; index--) {
                NextSignificant[index] = following;
                if (Tokens[index].Significant) following = index;
            }
            NextSignificant[count] = count;
            FirstSignificant = following;

            // A heredoc's terminator is read after its body, and puts the lexer back on the
            // line that opened it. A `<<~` heredoc's lexer reads one line at a time.
            var open = new Stack<int>();
            var literals = new Stack<int>();   // 0 other, 1 squiggly heredoc
            var restore = new Dictionary<int, int[]>();
            var lineEnd = new Dictionary<int, int[]>();
            var squigglyContent = new HashSet<int>();
            for (int index = 0; index < count; index++) {
                Token token = Tokens[index];
                switch (token.Event) {
                    case "on_heredoc_beg":
                        open.Push(index);
                        literals.Push(token.Length >= 3 && _src[token.Start + 2] == (byte)'~' ? 1 : 0);
                        break;
                    case "on_heredoc_end":
                        if (literals.Count > 0) literals.Pop();
                        if (open.Count == 0) break;
                        int opener = open.Pop();
                        HeredocEnd[opener] = index;
                        Token start = Tokens[opener];
                        restore[index] = new[] { start.Line, start.Column + start.Length };
                        lineEnd[start.Line] = new[] { token.Line, token.End };
                        break;
                    case "on_tstring_beg": case "on_regexp_beg": case "on_backtick": case "on_embexpr_beg":
                    case "on_words_beg": case "on_qwords_beg": case "on_symbols_beg": case "on_qsymbols_beg":
                        literals.Push(0);
                        break;
                    case "on_symbeg":
                        if (token.Length > 1) literals.Push(0);
                        break;
                    case "on_tstring_end": case "on_regexp_end": case "on_label_end": case "on_embexpr_end":
                        if (literals.Count > 0) literals.Pop();
                        break;
                    case "on_tstring_content":
                        if (literals.Count > 0 && literals.Peek() == 1) squigglyContent.Add(index);
                        break;
                    case "on___end__":
                        EndSeen = true;
                        break;
                }
            }

            for (int index = 0; index < count; index++) {
                Token token = Tokens[index];
                if (token.AfterSet) continue;
                token.AfterSet = true;
                switch (token.Event) {
                    case "on_heredoc_beg":
                        // the lexer moves to the end of the line to read the heredoc's body
                        token.AfterLine = token.Line;
                        token.AfterColumn = LineLength(token.Line);
                        continue;
                    case "on_heredoc_end":
                        int[] back;
                        if (restore.TryGetValue(index, out back)) {
                            token.AfterLine = back[0];
                            token.AfterColumn = back[1];
                            continue;
                        }
                        break;
                    case "on_tstring_content":
                        // a string's lexer reads on into the next line before it hands over
                        // the text; a `<<~` heredoc's has it one line at a time
                        if (!squigglyContent.Contains(index)) {
                            Position(token.End, out token.AfterLine, out token.AfterColumn);
                            continue;
                        }
                        break;
                }
                if (token.Length == 0) {
                    token.AfterLine = token.Line;
                    token.AfterColumn = token.Column;
                    continue;
                }
                int line, column;
                Position(token.End - 1, out line, out column);
                column++;
                if (token.Significant && EndsWithNewline(token)) {
                    // After a newline MRI peeks at the next line; on a line that opened a
                    // heredoc that is the one after the terminator, and reading it leaves the
                    // line number at the terminator's.
                    int[] heredoc;
                    if (lineEnd.TryGetValue(token.Line, out heredoc) && heredoc[1] < _src.Length) {
                        line = heredoc[0];
                    }
                }
                token.AfterLine = line;
                token.AfterColumn = column;
            }
        }

        #endregion
    }
}
