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

namespace IronRuby.Builtins {
    internal sealed partial class RegexpTransformer {
        /// <summary>
        /// Onigmo's check of a look-behind's body (regcomp.c setup_tree, check_type_tree and get_char_length_tree), which
        /// .NET, whose look-behind takes any pattern, does not make. The body may hold only strings, classes, '.', the
        /// anchors ^ $ \A \G \K \b \B and look-behinds, groups that capture (not in a negative look-behind), option groups,
        /// quantifiers and subexpression calls - not a look-ahead, an atomic group, a backreference, \z, \Z, \R, \X, an
        /// absence or a conditional group, or a possessive quantifier. And it must match a fixed number of characters: a
        /// quantifier only with as many repetitions at least as at most, alternatives of different lengths only at its
        /// top (`(?&lt;=a|bc)`, also inside a (?:...) group, which Onigmo reads as its body; not `(?&lt;=(a|bc))`).
        /// </summary>
        // groupsBefore: the groups that capture before the body, for its relative calls (\g<-1>)
        private void CheckLookBehind(string/*!*/ body, bool negative, bool extended, int groupsBefore) {
            var checker = new LookBehindChecker(this, body, negative, extended) { _groupCount = groupsBefore };
            int length;
            if (checker.CheckAlternation(out length) == LengthKind.Variable || checker.Position != body.Length) {
                throw MakeError("invalid pattern in look-behind");
            }
        }

        private enum LengthKind {
            Fixed,
            // alternatives of different fixed lengths, which only the look-behind's body itself may be
            TopAlternatives,
            Variable,
        }

        private sealed class LookBehindChecker {
            private readonly RegexpTransformer/*!*/ _owner;
            private readonly string/*!*/ _s;
            private readonly bool _negative;
            private bool _extended;
            private int _i;
            private int _callDepth;
            // the groups that capture before the current position, which a relative call counts back from (ResolveGroupNumber)
            internal int _groupCount;

            public LookBehindChecker(RegexpTransformer/*!*/ owner, string/*!*/ s, bool negative, bool extended) {
                _owner = owner;
                _s = s;
                _negative = negative;
                _extended = extended;
            }

            public int Position {
                get { return _i; }
            }

            private Exception/*!*/ Invalid() {
                return _owner.MakeError("invalid pattern in look-behind");
            }

            private int Peek(int offset = 0) {
                return (_i + offset < _s.Length) ? _s[_i + offset] : -1;
            }

            // alternation ::= sequence ('|' sequence)*, up to a ')' or the end
            public LengthKind CheckAlternation(out int length) {
                int first;
                LengthKind kind = CheckSequence(out first);
                length = first;
                bool alternatives = false;
                bool differ = false;
                while (Peek() == '|') {
                    _i++;
                    alternatives = true;
                    int next;
                    if (CheckSequence(out next) != LengthKind.Fixed) {
                        kind = LengthKind.Variable;
                    } else if (next != first) {
                        differ = true;
                    }
                }
                if (!alternatives) {
                    return kind;
                }
                if (kind != LengthKind.Fixed) {
                    // a branch made of a group of alternatives of different lengths is one level down
                    return LengthKind.Variable;
                }
                return differ ? LengthKind.TopAlternatives : LengthKind.Fixed;
            }

            // A sequence that is a single (?:...) group with no quantifier is that group's body.
            private LengthKind CheckSequence(out int length) {
                length = 0;
                int items = 0;
                LengthKind single = LengthKind.Fixed;
                bool variable = false;
                while (true) {
                    SkipSpaceAndComments();
                    int c = Peek();
                    if (c == -1 || c == '|' || c == ')') {
                        break;
                    }
                    int itemLength;
                    bool transparent;
                    LengthKind kind = CheckQuantifiedItem(out itemLength, out transparent);
                    if (_noNode) {
                        // a comment
                        _noNode = false;
                        continue;
                    }
                    items++;
                    single = transparent ? kind : (kind == LengthKind.Fixed ? LengthKind.Fixed : LengthKind.Variable);
                    if (kind != LengthKind.Fixed) {
                        variable = true;
                    }
                    length += itemLength;
                    if (_restConsumed) {
                        _restConsumed = false;
                        break;
                    }
                }
                if (items == 1) {
                    return single;
                }
                return variable ? LengthKind.Variable : LengthKind.Fixed;
            }

            // set when the item just read was a (?#...) comment, of which Onigmo makes no node
            private bool _noNode;

            // set when an inline option group (?i) has read the rest of the group as its own body
            private bool _restConsumed;

            private void SkipSpaceAndComments() {
                while (_extended && _i < _s.Length) {
                    char c = _s[_i];
                    if (c == '#') {
                        while (_i < _s.Length && _s[_i] != '\n') {
                            _i++;
                        }
                    } else if (IsExtendedSpace(c)) {
                        // extended mode's white space, not Unicode's: a U+00A0 is a character like any other
                        _i++;
                    } else {
                        break;
                    }
                }
            }

            // the characters of a \u{...} list before its last, which a quantifier after the list does not repeat
            private int _listPrefix;

            private LengthKind CheckQuantifiedItem(out int length, out bool transparent) {
                _listPrefix = 0;
                LengthKind kind = CheckAtom(out length, out transparent);
                int prefix = _listPrefix;
                _listPrefix = 0;
                length -= prefix;
                bool quantified = false;
                bool lastWasInterval = false;
                while (true) {
                    SkipSpaceAndComments();
                    int c = Peek();
                    int lower, upper;
                    if (c == '?' || c == '*' || c == '+') {
                        if (c == '?' && quantified && !lastWasInterval) {
                            // a lazy quantifier
                            _i++;
                            continue;
                        }
                        if (c == '+' && quantified && !lastWasInterval) {
                            // a possessive quantifier: an atomic group around the loop
                            throw Invalid();
                        }
                        _i++;
                        lower = (c == '+') ? 1 : 0;
                        upper = (c == '?') ? 1 : -1;
                        lastWasInterval = false;
                    } else if (c == '{' && TryReadInterval(out lower, out upper, out bool comma)) {
                        lastWasInterval = true;
                        if (comma && Peek() == '?') {
                            // a lazy interval ({n,n}? too); {n}? is a quantifier applied to {n}
                            _i++;
                        }
                    } else {
                        break;
                    }
                    quantified = true;
                    transparent = false;
                    if (kind != LengthKind.Fixed || lower != upper) {
                        kind = LengthKind.Variable;
                        length = 0;
                    } else {
                        length *= lower;
                    }
                }
                if (kind == LengthKind.Fixed) {
                    length += prefix;
                }
                return kind;
            }

            private bool TryReadInterval(out int lower, out int upper, out bool comma) {
                lower = upper = 0;
                comma = false;
                int j = _i + 1;
                int a = j;
                while (j < _s.Length && _s[j] >= '0' && _s[j] <= '9') j++;
                bool hasLower = j > a;
                int lowerEnd = j;
                comma = j < _s.Length && _s[j] == ',';
                int b = comma ? j + 1 : j;
                j = b;
                while (j < _s.Length && _s[j] >= '0' && _s[j] <= '9') j++;
                bool hasUpper = j > b;
                if (j >= _s.Length || _s[j] != '}' || (!hasLower && !hasUpper)) {
                    return false;
                }
                lower = hasLower ? ParseInt(a, lowerEnd) : 0;
                upper = comma ? (hasUpper ? ParseInt(b, j) : -1) : lower;
                _i = j + 1;
                return true;
            }

            private int ParseInt(int start, int end) {
                long value = 0;
                for (int k = start; k < end; k++) {
                    value = Math.Min(value * 10 + (_s[k] - '0'), Int32.MaxValue);
                }
                return (int)value;
            }

            private LengthKind CheckAtom(out int length, out bool transparent) {
                transparent = false;
                length = 1;
                int c = _s[_i++];
                switch (c) {
                    case '^':
                    case '$':
                        length = 0;
                        return LengthKind.Fixed;

                    case '.':
                        return LengthKind.Fixed;

                    case '[':
                        SkipClass();
                        return LengthKind.Fixed;

                    case '\\':
                        return CheckEscape(out length);

                    case '(':
                        return CheckGroup(out length, out transparent);

                    default:
                        if (Char.IsHighSurrogate((char)c) && Peek() >= 0xdc00 && Peek() <= 0xdfff) {
                            _i++;
                        }
                        return LengthKind.Fixed;
                }
            }

            private void SkipClass() {
                int depth = 1;
                if (Peek() == '^') _i++;
                if (Peek() == ']') _i++;
                while (_i < _s.Length && depth > 0) {
                    char c = _s[_i++];
                    if (c == '\\') {
                        _i++;
                    } else if (c == '[') {
                        depth++;
                        if (Peek() == '^') _i++;
                        if (Peek() == ']') _i++;
                    } else if (c == ']') {
                        depth--;
                    }
                }
            }

            private LengthKind CheckEscape(out int length) {
                length = 1;
                int c = Peek();
                if (c == -1) {
                    return LengthKind.Fixed;
                }
                _i++;
                switch (c) {
                    case 'A': case 'G': case 'K': case 'b': case 'B':
                        length = 0;
                        return LengthKind.Fixed;

                    case 'z': case 'Z': case 'R': case 'X':
                        throw Invalid();

                    case 'k':
                        if (Peek() == '<' || Peek() == '\'') {
                            throw Invalid();
                        }
                        return LengthKind.Fixed;

                    case 'g':
                        if (Peek() == '<' || Peek() == '\'') {
                            return CheckCall(out length);
                        }
                        return LengthKind.Fixed;

                    case 'p': case 'P':
                        if (Peek() == '{') {
                            while (_i < _s.Length && _s[_i] != '}') _i++;
                            _i++;
                        }
                        return LengthKind.Fixed;

                    case 'x':
                        if (Peek() == '{') {
                            while (_i < _s.Length && _s[_i] != '}') _i++;
                            _i++;
                        } else {
                            for (int n = 0; n < 2 && IsHexDigit(Peek()); n++) _i++;
                        }
                        return LengthKind.Fixed;

                    case 'u':
                        if (Peek() == '{') {
                            // \u{1 2 3} is as many characters as code points
                            int start = ++_i;
                            int count = 0;
                            bool inNumber = false;
                            while (_i < _s.Length && _s[_i] != '}') {
                                bool hex = IsHexDigit(_s[_i]);
                                if (hex && !inNumber) count++;
                                inNumber = hex;
                                _i++;
                            }
                            _i++;
                            length = count;
                            // a quantifier after the list applies to its last character only (\u{61 62}{2} is ab{2})
                            _listPrefix = Math.Max(count - 1, 0);
                        } else {
                            for (int n = 0; n < 4 && IsHexDigit(Peek()); n++) _i++;
                        }
                        return LengthKind.Fixed;

                    case 'c':
                        if (Peek() == '\\') _i++;
                        _i++;
                        return LengthKind.Fixed;

                    case 'C': case 'M':
                        if (Peek() == '-') {
                            _i++;
                            if (Peek() == '\\') _i++;
                            _i++;
                        }
                        return LengthKind.Fixed;

                    default:
                        if (c >= '1' && c <= '9') {
                            int start = _i - 1;
                            while (Peek() >= '0' && Peek() <= '9') _i++;
                            int number = ParseInt(start, _i);
                            if (number > 1000) {
                                // the digits as literal text (ParseNumericEscape)
                                length = _i - start;
                                return LengthKind.Fixed;
                            }
                            // as ParseNumericEscape reads it: a backreference when it names a group before it, or is below 10
                            // (a forward one); otherwise octal - (?<=\10)(a)...(j) is "\b" there, though the pattern has ten groups
                            if (number <= 9 || number <= _groupCount) {
                                throw Invalid();
                            }
                            // an octal escape, which takes up to three digits
                            _i = start;
                            for (int n = 0; n < 3 && Peek() >= '0' && Peek() <= '7'; n++) _i++;
                            if (_i == start) _i++;
                            return LengthKind.Fixed;
                        }
                        if (c == '0') {
                            for (int n = 0; n < 2 && Peek() >= '0' && Peek() <= '7'; n++) _i++;
                        } else if (Char.IsHighSurrogate((char)c) && Peek() >= 0xdc00 && Peek() <= 0xdfff) {
                            _i++;
                        }
                        return LengthKind.Fixed;
                }
            }

            private static bool IsHexDigit(int c) {
                return c >= '0' && c <= '9' || c >= 'a' && c <= 'f' || c >= 'A' && c <= 'F';
            }

            // \g<name>, \g<n>, \g<-n>, \g<+n>: as long as the group it calls; a recursive call has no fixed length
            private LengthKind CheckCall(out int length) {
                length = 0;
                char terminator = (_s[_i] == '<') ? '>' : '\'';
                int start = ++_i;
                while (_i < _s.Length && _s[_i] != terminator) _i++;
                string reference = _s.Substring(start, Math.Min(_i, _s.Length) - start);
                _i++;

                GroupDefinition definition = null;
                int number;
                if (Int32.TryParse(reference, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out number)) {
                    _owner._state.ByNumber.TryGetValue(number, out definition);
                } else if (reference.Length > 1 && reference[0] == '-' &&
                    Int32.TryParse(reference.Substring(1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out number)) {
                    // relative to the groups before the call, as ParseSubexpressionCall resolves it: (a+)(?<=\g<-1>) calls (a+)
                    _owner._state.ByNumber.TryGetValue(_groupCount + 1 - number, out definition);
                } else if (reference.Length > 0 && reference[0] != '-' && reference[0] != '+') {
                    _owner._state.ByName.TryGetValue(reference, out definition);
                }
                if (definition == null || definition.Source == null) {
                    // a group not read yet, or a call relative forward (\g<+1>): not measured here
                    return LengthKind.Fixed;
                }
                if (_callDepth > 8) {
                    return LengthKind.Variable;
                }
                // the called group's body, after its own number of groups (a copy counts from there, as ParseSubexpressionCall's does)
                var inner = new LookBehindChecker(_owner, definition.Source, _negative, _extended) { _callDepth = _callDepth + 1, _groupCount = definition.Number };
                int innerLength;
                LengthKind kind = inner.CheckAlternation(out innerLength);
                length = innerLength;
                return (kind == LengthKind.Fixed) ? LengthKind.Fixed : LengthKind.Variable;
            }

            private LengthKind CheckGroup(out int length, out bool transparent) {
                length = 0;
                transparent = false;
                bool capture = false;
                if (Peek() == '?') {
                    _i++;
                    int c = Peek();
                    switch (c) {
                        case '#':
                            while (_i < _s.Length && _s[_i] != ')') {
                                if (_s[_i] == '\\') _i++;
                                _i++;
                            }
                            _i++;
                            _noNode = true;
                            return LengthKind.Fixed;

                        case ':':
                            _i++;
                            transparent = true;
                            return CheckGroupBody(out length, true);

                        case '=': case '!': case '>': case '~': case '(':
                            throw Invalid();

                        case '<':
                            if (Peek(1) == '=' || Peek(1) == '!') {
                                // a look-behind of its own, which its own check measures: here it only has to hold what
                                // this one allows
                                bool saved = _extended;
                                _i += 2;
                                int ignored;
                                CheckAlternation(out ignored);
                                _i++;
                                _extended = saved;
                                return LengthKind.Fixed;
                            }
                            capture = true;
                            while (_i < _s.Length && _s[_i] != '>') _i++;
                            _i++;
                            break;

                        case '\'':
                            capture = true;
                            _i++;
                            while (_i < _s.Length && _s[_i] != '\'') _i++;
                            _i++;
                            break;

                        default: {
                            // (?imx-imx) or (?imx-imx:...)
                            bool on = true;
                            bool extended = _extended;
                            while (_i < _s.Length && _s[_i] != ':' && _s[_i] != ')') {
                                char o = _s[_i++];
                                if (o == '-') on = false;
                                else if (o == 'x') extended = on;
                            }
                            if (Peek() == ')') {
                                // the option applies to the rest of the enclosing group, which Onigmo makes its body
                                _i++;
                                _extended = extended;
                                int restLength;
                                LengthKind rest = CheckAlternation(out restLength);
                                _restConsumed = true;
                                length = restLength;
                                return (rest == LengthKind.Fixed) ? LengthKind.Fixed : LengthKind.Variable;
                            }
                            _i++;
                            bool saved = _extended;
                            _extended = extended;
                            LengthKind kind = CheckGroupBody(out length, false);
                            _extended = saved;
                            return kind;
                        }
                    }
                } else {
                    // with a named group anywhere, a plain group does not capture
                    capture = !_owner._hasNamedGroup;
                    if (!capture) {
                        transparent = true;
                        return CheckGroupBody(out length, true);
                    }
                }

                if (capture) {
                    _groupCount++;
                }
                if (capture && _negative) {
                    throw Invalid();
                }
                return CheckGroupBody(out length, false);
            }

            private LengthKind CheckGroupBody(out int length, bool transparent) {
                bool saved = _extended;
                LengthKind kind = CheckAlternation(out length);
                _extended = saved;
                if (Peek() == ')') {
                    _i++;
                }
                if (transparent) {
                    return kind;
                }
                return (kind == LengthKind.Fixed) ? LengthKind.Fixed : LengthKind.Variable;
            }
        }
    }
}
