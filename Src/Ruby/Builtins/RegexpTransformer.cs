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
using System.Diagnostics;
using Microsoft.Scripting.Runtime;
using Microsoft.Scripting.Utils;
using System.Text;
using System.Text.RegularExpressions;
using IronRuby.Compiler;
using IronRuby.Runtime;
using System.Collections.Generic;

namespace IronRuby.Builtins {
    /// <summary>
    /// A warning Onigmo gives about a pattern, as MRI prints it after "warning: ", and whether
    /// it is given only when $VERBOSE is true (ruby -w).
    /// </summary>
    internal struct RegexpWarning {
        public readonly string/*!*/ Message;
        public readonly bool IsVerbose;

        public RegexpWarning(string/*!*/ message, bool isVerbose) {
            Message = message;
            IsVerbose = isVerbose;
        }
    }

    /// <summary>
    /// Converts a Ruby regexp pattern to a CLR pattern
    /// </summary>
    internal sealed class RegexpTransformer {
        private readonly string/*!*/ _rubyPattern;
        private int _index;
        private StringBuilder/*!*/ _sb;
        private bool _hasGAnchor;

        // Capturing groups opened so far. Ruby resolves relative references such as \k<-1> and
        // (?(<-1>)...) against this, and reads \N as a backreference only while N is within it.
        private int _groupCount;

        // True when the pattern declares a named group anywhere. Ruby then rejects every numbered
        // backreference in the pattern, including one written before the named group.
        private readonly bool _hasNamedGroup;

        // Nesting depth of groups and of the absent operator's sub-buffer. \K rewrites everything
        // emitted so far as a lookbehind, which is only meaningful at the top level.
        private int _groupDepth;
        private int _absentDepth;

        /// <summary>
        /// Which repertoire \w \d \s and the POSIX bracket classes range over, selected by the
        /// (?a) (?d) (?u) inline modifiers. .NET has no equivalent flag, so the expansions have to
        /// differ instead. Ruby's default is (?d): \w and friends are ASCII only while the POSIX
        /// classes are Unicode aware.
        /// </summary>
        private enum CharacterClassMode {
            Default,
            Ascii,
            Unicode,
        }

        private CharacterClassMode _characterClassMode;

        // Whether '.' matches a newline here - (?m) in Ruby, RegexOptions.Singleline in .NET.
        // Tracked only to translate '.' for an astral subject; null in a copied group, whose
        // text lands wherever the copy is emitted and so cannot know.
        private bool? _dotAll;

        // Whether /i is in effect here; (?i) and (?-i) switch it. .NET's RegexOptions.IgnoreCase
        // is never used for it (it folds differently, see UnicodeCaseFolding): literals, classes
        // and properties are expanded to what Onigmo matches them with, and only a backreference
        // is left to .NET's (?i:...).
        private bool _ignoreCase;

        // Whether /x is in effect here: whitespace and # comments separate tokens.
        private bool _extended;

        // Inside (?<=...) or (?<!...), where Onigmo does not expand a /i literal to the multi-char
        // folds of its characters; and inside anything .NET matches right to left.
        private int _lookbehindDepth;
        private int _rightToLeftDepth;

        /// <summary>
        /// A capturing group as a subexpression call or a loop copy needs it: its Ruby body and
        /// the parser state at the start of that body, so that the body can be transformed again
        /// with its nested groups getting the numbers and names they have in the original.
        /// </summary>
        private sealed class GroupDefinition {
            public string/*!*/ Source;
            public int Number;
            public string Name;
            public int Occurrence;
            public Dictionary<string, int> OccurrencesBefore;
            public CharacterClassMode Mode;
            public bool IgnoreCase;
            public bool Extended;
        }

        /// <summary>
        /// State shared by a transformer and every sub-transformer it spawns to copy a group.
        /// </summary>
        private sealed class SharedState {
            // Every capturing group, recorded in a prescan so that a call may precede - or sit
            // inside - the group it calls.
            public readonly Dictionary<int, GroupDefinition>/*!*/ ByNumber = new Dictionary<int, GroupDefinition>();
            public readonly Dictionary<string, GroupDefinition>/*!*/ ByName = new Dictionary<string, GroupDefinition>();

            // Keys ("name" or "#number") of the groups whose body is being emitted - parsed in
            // place or copied for a call. A call to one of them is recursion; a backreference to
            // one of them never matches, as in Onigmo.
            public readonly List<string>/*!*/ OpenGroups = new List<string>();

            // Groups some \k<name+level> refers to, and the hidden per-level groups made for them.
            public readonly HashSet<string>/*!*/ LevelReferenced = new HashSet<string>();
            public readonly Dictionary<string, int>/*!*/ LevelGroups = new Dictionary<string, int>();
            public readonly HashSet<int>/*!*/ DefinedLevelGroups = new HashSet<int>();

            public string RootPattern;
            public bool Collecting;
            public int HiddenGroupCount;
            public RegexOptions ClrOptions = RegexOptions.Multiline | RegexOptions.CultureInvariant;
            public int MaxCallDepth = DefaultMaxCallDepth;
            public int Emitted;
            // see Transform(..., astralSafe)
            public bool AstralSafe;
            // /i folds only A-Z and a-z: the pattern is binary (ASCII-8BIT), whose Onigmo
            // encoding knows no other case pairs.
            public bool AsciiOnlyFold;
            // /i and /x as the options give them, for \g<0>
            public bool RootIgnoreCase;
            public bool RootExtended;
            // see IsMultiByte
            public bool MultiByte;
        }

        private sealed class ExpansionTooLargeException : Exception {
        }

        // .NET's Regex cannot recurse, so a recursive subexpression call is expanded inline this
        // many levels deep; deeper nesting fails to match. When the expansion grows too large
        // (a group calling itself more than once per level grows exponentially) the depth is
        // reduced until it fits.
        private const int DefaultMaxCallDepth = 50;
        private const int ExpansionBudget = 200000;

        // Hidden groups emitted for level-scoped backreferences are numbered from here, above any
        // group Ruby numbers, so MatchData can leave them out (see IsHiddenGroupNumber).
        internal const int HiddenGroupBase = 100000;

        private SharedState/*!*/ _state;
        private RegexOptions _clrOptions = RegexOptions.Multiline | RegexOptions.CultureInvariant;

        // Set on a sub-transformer that copies a group - for a \g<...> call or to unroll a loop:
        // the copy's groups are emitted under the numbers and names of the groups they copy.
        private bool _copyGroups;

        // How many subexpression calls deep the text being emitted is.
        private int _callDepth;

        // Backreferences and conditionals emitted so far, and empty capturing groups: a loop
        // whose body contains either can behave differently after an empty iteration (see
        // RewriteLoop).
        private int _backrefCount;
        private int _emptyCaptureCount;

        /// <summary>A quantified group, as RewriteLoop needs it.</summary>
        private sealed class LoopBody {
            public string Source;
            public int GroupCountBefore;
            public int GroupCountAfter;
            public int BackrefCountBefore;
            public int EmptyCaptureCountBefore;
            public Dictionary<string, int> OccurrencesBefore;
            public CharacterClassMode Mode;
            public bool IgnoreCase;
            public bool Extended;
        }

        #region Warnings

        // The warnings Onigmo gives while parsing the pattern (regparse.c onig_syntax_warn and the
        // warning macros around it), in the order it gives them.
        private List<RegexpWarning> _warnings;

        // "character class has duplicated range" is given once per pattern (warnings_flag).
        private bool _duplicatedRangeWarned;

        private void Warn(string/*!*/ message, bool verbose) {
            if (_warnings == null) {
                _warnings = new List<RegexpWarning>();
            }
            string pattern = _state.RootPattern ?? _rubyPattern;
            bool extended = (_clrOptions & RegexOptions.IgnorePatternWhitespace) != 0;
            _warnings.Add(new RegexpWarning(message + FormatPatternForWarning(PreprocessForWarning(pattern, extended), message.Length), verbose));
        }

        // WARN_BUFSIZE: onig_vsnprintf_with_pattern leaves the pattern out of a message it would not fit in
        private const int WarningBufferSize = 256;

        /// <summary>
        /// The ": /pattern/" Onigmo appends to a warning (regerror.c onig_vsnprintf_with_pattern),
        /// of the pattern as CRuby hands it over - \u escapes already turned into the characters,
        /// or into \xHH below U+0080 (re.c rb_reg_preprocess) - with '/' escaped and other
        /// unprintable ASCII as \xHH. Empty when the message and the pattern, each byte of it
        /// counted four times, would not fit Onigmo's buffer.
        /// </summary>
        internal static string/*!*/ FormatPatternForWarning(string/*!*/ source, int messageLength) {
            int bytes = Encoding.UTF8.GetByteCount(source);
            if (messageLength + bytes * 4 + 4 >= WarningBufferSize) {
                return String.Empty;
            }

            var sb = new StringBuilder(": /");
            for (int i = 0; i < source.Length; i++) {
                char c = source[i];
                if (c >= 0x80) {
                    sb.Append(c);
                } else if (c == '\\') {
                    sb.Append(c);
                    if (i + 1 < source.Length) {
                        sb.Append(source[++i]);
                    }
                } else if (c == '/') {
                    sb.Append("\\/");
                } else if (c < 0x20 || c == 0x7f) {
                    sb.Append("\\x").Append(((int)c).ToString("X2"));
                } else {
                    sb.Append(c);
                }
            }
            return sb.Append('/').ToString();
        }

        private sealed class PreprocessFrame {
            public bool Extended;
            public int Parens = 1;
            public bool Scoped;
            public PreprocessFrame Outer;
        }

        /// <summary>
        /// The pattern as re.c rb_reg_preprocess hands it to Onigmo, which is what Onigmo's
        /// warnings show: \uXXXX and \u{...} become the characters, or \xHH below U+0080; an ASCII
        /// \xHH, \0 octal, \cX, \C-X and \M-X become \xHH with uppercase digits; (?#...) comments
        /// go, and so do # comments under /x - (?x) and (?-x) switching it as the preprocessor
        /// sees them (a (?x) inside a group lasts past the group but in a (?x:...) or (?-x:...)).
        /// </summary>
        private static string/*!*/ PreprocessForWarning(string/*!*/ pattern, bool extended) {
            if (pattern.IndexOf('\\') < 0 && pattern.IndexOf('#') < 0) {
                return pattern;
            }

            var frame = new PreprocessFrame { Extended = extended };
            int inClass = 0;
            var sb = new StringBuilder(pattern.Length);
            for (int i = 0; i < pattern.Length; i++) {
                char c = pattern[i];
                if (c == '#' && frame.Extended && inClass == 0) {
                    // a comment, its newline included
                    while (i < pattern.Length && pattern[i] != '\n') {
                        i++;
                    }
                    continue;
                }
                if (c == '[') {
                    inClass++;
                } else if (c == ']') {
                    if (inClass > 0) {
                        inClass--;
                    }
                } else if (c == ')' && inClass == 0 && frame.Scoped) {
                    sb.Append(c);
                    if (--frame.Parens == 0) {
                        frame = frame.Outer;
                    }
                    continue;
                } else if (c == '(' && inClass == 0) {
                    if (i + 2 < pattern.Length && pattern[i + 1] == '?' && pattern[i + 2] == '#') {
                        int close = i + 3;
                        while (close < pattern.Length && pattern[close] != ')') {
                            close += (pattern[close] == '\\') ? 2 : 1;
                        }
                        if (close < pattern.Length) {
                            // (?#...) is dropped whole
                            i = close;
                            continue;
                        }
                    } else if (i + 1 < pattern.Length && pattern[i + 1] == '?') {
                        if (frame.Scoped) {
                            frame.Parens++;
                        }
                        // an option group that switches /x
                        int local = 0;
                        bool invert = false;
                        for (int s = i + 2; s < pattern.Length; s++) {
                            char o = pattern[s];
                            if (o == 'x') {
                                local = invert ? -1 : 1;
                            } else if (o == '-') {
                                invert = true;
                            } else if (o == ':' || o == ')') {
                                if (local != 0 && (local == 1) != frame.Extended) {
                                    if (o == ':') {
                                        frame = new PreprocessFrame { Extended = local == 1, Scoped = true, Outer = frame };
                                    } else {
                                        frame.Extended = local == 1;
                                    }
                                }
                                break;
                            } else if (o != 'i' && o != 'm' && o != 'a' && o != 'd' && o != 'u') {
                                break;
                            }
                        }
                    } else if (frame.Scoped) {
                        frame.Parens++;
                    }
                }

                if (c != '\\' || i + 1 == pattern.Length) {
                    sb.Append(c);
                    continue;
                }

                char e = pattern[i + 1];
                int j = i + 2;
                if (e == 'u') {
                    var codes = new List<int>();
                    if (j < pattern.Length && pattern[j] == '{') {
                        j++;
                        while (true) {
                            int start = j, value = 0;
                            while (j < pattern.Length && j - start < 6 && Tokenizer.ToDigit(pattern[j]) < 16) {
                                value = value * 16 + Tokenizer.ToDigit(pattern[j++]);
                            }
                            if (j == start) {
                                codes = null;
                                break;
                            }
                            codes.Add(value);
                            if (j < pattern.Length && pattern[j] == ' ') {
                                j++;
                            } else {
                                break;
                            }
                        }
                        if (codes == null || j >= pattern.Length || pattern[j] != '}') {
                            codes = null;
                        } else {
                            j++;
                        }
                    } else {
                        int value = 0, start = j;
                        while (j < pattern.Length && j - start < 4 && Tokenizer.ToDigit(pattern[j]) < 16) {
                            value = value * 16 + Tokenizer.ToDigit(pattern[j++]);
                        }
                        if (j - start == 4) {
                            codes.Add(value);
                        } else {
                            codes = null;
                        }
                    }
                    if (codes != null) {
                        foreach (int code in codes) {
                            if (code < 0x80) {
                                sb.Append("\\x").Append(code.ToString("X2"));
                            } else if (code <= 0x10ffff && (code < 0xd800 || code > 0xdfff)) {
                                sb.Append(Char.ConvertFromUtf32(code));
                            }
                        }
                        i = j - 1;
                        continue;
                    }
                } else if (e == 'x' || e == '0') {
                    int value = 0, start = j, max = (e == 'x') ? 2 : 2;
                    int radix = (e == 'x') ? 16 : 8;
                    while (j < pattern.Length && j - start < max && Tokenizer.ToDigit(pattern[j]) < radix) {
                        value = value * radix + Tokenizer.ToDigit(pattern[j++]);
                    }
                    if ((e == '0' || j > start) && value < 0x80) {
                        sb.Append("\\x").Append(value.ToString("X2"));
                        i = j - 1;
                        continue;
                    }
                } else if (e == 'c' && j < pattern.Length && pattern[j] < 0x80 && pattern[j] != '\\') {
                    sb.Append("\\x").Append((pattern[j] & 0x9f).ToString("X2"));
                    i = j;
                    continue;
                } else if (e == 'C' && j + 1 < pattern.Length && pattern[j] == '-' && pattern[j + 1] < 0x80 && pattern[j + 1] != '\\') {
                    sb.Append("\\x").Append((pattern[j + 1] & 0x9f).ToString("X2"));
                    i = j + 1;
                    continue;
                }
                sb.Append(c).Append(e);
                i++;
            }
            return sb.ToString();
        }

        // Letters Onigmo knows escaped outside a class (regparse.c fetch_token) and in one
        // (fetch_token_in_cc), their own and those fetch_escaped_value knows. Any other stands for
        // itself, with a warning under -w (UNKNOWN_ESC_WARN).
        private const string KnownEscapeLetters = "wWbBsSdDhHAZzGxuokgQpPRXK" + "ntrfaevMCc";
        private const string KnownClassEscapeLetters = "wWdDsShHpPxuo" + "ntrfabevMCc";

        private void WarnUnknownEscape(int escape, bool inClass) {
            if ((escape >= 'a' && escape <= 'z' || escape >= 'A' && escape <= 'Z') &&
                (inClass ? KnownClassEscapeLetters : KnownEscapeLetters).IndexOf((char)escape) < 0) {
                Warn("Unknown escape \\" + (char)escape + " is ignored", true);
            }
        }

        /// <summary>A ']' outside a class stands for itself, with a warning unless it starts the pattern.</summary>
        private void WarnCloseBracket(int index) {
            if (index > 0) {
                Warn("regular expression has ']' without escape", false);
            }
        }

        // The last quantifier as one of Onigmo's "popular" ones - ? * + ?? *? +? - or null.
        private string _lastQuantifierKind;

        // Set by Parse at the end of a group's body: the kind of the quantifier the body is when
        // it is one quantified entity, else null; kept by ParseGroup for (?:...) alone, which
        // Onigmo reduces to its body.
        private string _groupBodyQuantifierKind;

        private static readonly string[] PopularQuantifiers = { "?", "*", "+", "??", "*?", "+?" };

        // regparse.c ReduceTypeTable[inner, outer]: 0 as is, 1 redundant, otherwise the index into ReducedQuantifiers
        private static readonly int[,] ReduceTypeTable = {
            /* '?' '*' '+' '??' '*?' '+?'   outer / inner */
            { 1, 2, 2, 4, 3, 0 },  /* '?'  */
            { 1, 1, 1, 5, 5, 1 },  /* '*'  */
            { 2, 2, 1, 0, 5, 1 },  /* '+'  */
            { 1, 3, 3, 1, 3, 3 },  /* '??' */
            { 1, 1, 1, 1, 1, 1 },  /* '*?' */
            { 0, 0, 0, 3, 3, 1 },  /* '+?' */
        };

        private static readonly string[] ReducedQuantifiers = { "", "", "*", "*?", "??", "+ and ??", "+? and ?" };

        private void CheckNestedQuantifier(string/*!*/ inner, string/*!*/ outer) {
            int i = Array.IndexOf(PopularQuantifiers, inner);
            int o = Array.IndexOf(PopularQuantifiers, outer);
            if (i < 0 || o < 0) {
                return;
            }

            int reduction = ReduceTypeTable[i, o];
            if (reduction == 0) {
                return;
            }

            Warn(reduction == 1
                ? "regular expression has redundant nested repeat operator '" + inner + "'"
                : "nested repeat operator '" + inner + "' and '" + outer + "' was replaced with '" + ReducedQuantifiers[reduction] + "' in regular expression",
                false
            );
        }

        /// <summary>
        /// The warnings Onigmo gives while compiling the pattern with the given options, each with
        /// the ": /pattern/" MRI appends. Null if there are none; those given before an error
        /// when the pattern does not compile.
        /// </summary>
        internal static List<RegexpWarning> GetWarnings(string/*!*/ rubyPattern, RubyRegexOptions options) {
            var transformer = new RegexpTransformer(rubyPattern);
            transformer._clrOptions = RubyRegex.ToClrOptions(options);
            transformer._state.MultiByte = IsMultiByte(rubyPattern, options);
            try {
                transformer.Transform();
            } catch (Exception) {
                // the warnings Onigmo gave before the error
            }
            return transformer._warnings;
        }

        /// <summary>
        /// Whether CRuby compiles the pattern in a multibyte encoding (UTF-8) rather than as
        /// US-ASCII: a pattern that is all ASCII is US-ASCII, unless a \p{...} or a \u escape of
        /// a non-ASCII character fixes its encoding. It changes which duplicated class members
        /// Onigmo notices (see TrackClassMember).
        /// </summary>
        private static bool IsMultiByte(string/*!*/ pattern, RubyRegexOptions options) {
            if ((options & RubyRegexOptions.UTF8) != 0) {
                return true;
            }
            for (int i = 0; i < pattern.Length; i++) {
                char c = pattern[i];
                if (c >= 0x80) {
                    return true;
                }
                if (c == '\\' && i + 1 < pattern.Length) {
                    char e = pattern[i + 1];
                    if (e == 'p' || e == 'P') {
                        return true;
                    }
                    if (e == 'u') {
                        // \u00e9 and \u{e9}: anything that is not a run of zeros and 0-7 first
                        int j = i + 2;
                        if (j < pattern.Length && pattern[j] == '{') {
                            j++;
                        }
                        while (j < pattern.Length && pattern[j] == '0') {
                            j++;
                        }
                        int k = j;
                        while (k < pattern.Length && Tokenizer.ToDigit(pattern[k]) < 16) {
                            k++;
                        }
                        if (k - j > 2 || k - j == 2 && pattern[j] >= '8') {
                            return true;
                        }
                    }
                    i++;
                }
            }
            return false;
        }

        #endregion

        internal static string Transform(string/*!*/ rubyPattern, RubyRegexOptions options, out bool hasGAnchor) {
            return Transform(rubyPattern, options, out hasGAnchor, false);
        }

        /// <summary>
        /// With <paramref name="astralSafe"/> the translation is for a subject that holds
        /// surrogate pairs: '.' matches a pair as a whole and never half of one, and \B does not
        /// match between the halves. Without it '.' stays .NET's own, which is all a subject
        /// with no pairs needs and is what keeps the common case as fast as it was.
        /// </summary>
        internal static string Transform(string/*!*/ rubyPattern, RubyRegexOptions options, out bool hasGAnchor, bool astralSafe) {
            return Transform(rubyPattern, options, out hasGAnchor, astralSafe, false);
        }

        /// <summary>
        /// The result is for a .NET Regex without RegexOptions.IgnoreCase, whatever the options:
        /// /i is spelled out in the pattern (see _ignoreCase). <paramref name="asciiOnlyFold"/>
        /// is for a binary pattern, whose /i folds A-Z and a-z only.
        /// </summary>
        internal static string Transform(string/*!*/ rubyPattern, RubyRegexOptions options, out bool hasGAnchor, bool astralSafe, bool asciiOnlyFold) {
            List<RegexpWarning> warnings;
            return Transform(rubyPattern, options, out hasGAnchor, astralSafe, asciiOnlyFold, out warnings);
        }

        /// <summary>
        /// <paramref name="warnings"/>: what Onigmo warns about the pattern (see GetWarnings), or null.
        /// </summary>
        internal static string Transform(string/*!*/ rubyPattern, RubyRegexOptions options, out bool hasGAnchor, bool astralSafe, bool asciiOnlyFold,
            out List<RegexpWarning> warnings) {
            // TODO: surrogates (REXML uses this pattern)
            if (rubyPattern == "^[\t\n\r -\uD7FF\uE000-\uFFFD\uD800\uDC00-\uDBFF\uDFFF]*$") {
                hasGAnchor = false;
                warnings = null;
                return "^(?:[\t\n\r -\uD7FF\uE000-\uFFFD]|[\uD800-\uDBFF][\uDC00-\uDFFF])*$";
            }
            
            RegexpTransformer transformer = new RegexpTransformer(rubyPattern);
            transformer._clrOptions = RubyRegex.ToClrOptions(options);
            transformer._state.AstralSafe = astralSafe;
            transformer._state.AsciiOnlyFold = asciiOnlyFold;
            transformer._state.MultiByte = IsMultiByte(rubyPattern, options);
            string result;
            try {
                result = transformer.Transform();
            } catch (RegexpError e) {
                // Onigmo gives the warnings it has come across before the error
                AttachWarnings(e, transformer._warnings);
                throw;
            }
            hasGAnchor = transformer._hasGAnchor;
            warnings = transformer._warnings;
            return result;
        }

        private const string WarningsKey = "IronRuby.RegexpWarnings";

        internal static void AttachWarnings(Exception/*!*/ error, List<RegexpWarning> warnings) {
            if (warnings != null && !error.Data.Contains(WarningsKey)) {
                error.Data[WarningsKey] = warnings;
            }
        }

        internal static List<RegexpWarning> GetAttachedWarnings(Exception/*!*/ error) {
            return error.Data[WarningsKey] as List<RegexpWarning>;
        }

        private RegexpTransformer(string/*!*/ rubyPattern) {
            _rubyPattern = rubyPattern;
            _groupNameCounts = CountGroupNames(rubyPattern);
            _hasNamedGroup = _groupNameCounts.Count > 0;
            _state = new SharedState();
        }

        /// <summary>
        /// A transformer for <paramref name="source"/>, the body of a group of the pattern
        /// <paramref name="parent"/> is transforming, that emits the body's groups under the
        /// numbers and names they have in the whole pattern.
        /// </summary>
        private RegexpTransformer(RegexpTransformer/*!*/ parent, string/*!*/ source, int groupCount,
            Dictionary<string, int> occurrences, CharacterClassMode mode, bool ignoreCase, bool extended, int callDepth) {
            _rubyPattern = source;
            _groupNameCounts = parent._groupNameCounts;
            _hasNamedGroup = parent._hasNamedGroup;
            _state = parent._state;
            _clrOptions = parent._clrOptions;
            _copyGroups = true;
            _groupCount = groupCount;
            if (occurrences != null) {
                _groupNameOccurrences = new Dictionary<string, int>(occurrences);
            }
            _characterClassMode = mode;
            _ignoreCase = ignoreCase;
            _extended = extended;
            // the copy's text lands where the parent is
            _lookbehindDepth = parent._lookbehindDepth;
            _rightToLeftDepth = parent._rightToLeftDepth;
            _callDepth = callDepth;
            // a copy is never the top level of the pattern (\K)
            _groupDepth = 1;
        }

        private string/*!*/ TransformCopy(RegexpTransformer/*!*/ copy) {
            string result = copy.Transform();
            _hasGAnchor |= copy._hasGAnchor;
            _backrefCount += copy._backrefCount;
            _state.Emitted += result.Length;
            if (_state.Emitted > ExpansionBudget) {
                throw new ExpansionTooLargeException();
            }
            return result;
        }

        internal static bool IsHiddenGroupNumber(int number) {
            return number >= HiddenGroupBase;
        }

        private static string/*!*/ GroupKey(int number, string name) {
            return name ?? "#" + number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        private void OpenGroup(string/*!*/ key) {
            _state.OpenGroups.Add(key);
        }

        private void CloseGroup(string/*!*/ key) {
            _state.OpenGroups.RemoveAt(_state.OpenGroups.LastIndexOf(key));
        }

        private bool IsOpenGroup(string/*!*/ key) {
            return _state.OpenGroups.Contains(key);
        }

        /// <summary>
        /// The number of the hidden group that records what group <paramref name="key"/> captures
        /// at subexpression call level <paramref name="level"/>.
        /// </summary>
        private int GetLevelGroup(string/*!*/ key, int level) {
            string id = key + "@" + level.ToString(System.Globalization.CultureInfo.InvariantCulture);
            int number;
            if (!_state.LevelGroups.TryGetValue(id, out number)) {
                number = AllocateHiddenGroup();
                _state.LevelGroups.Add(id, number);
            }
            return number;
        }

        private int AllocateHiddenGroup() {
            return HiddenGroupBase + _state.HiddenGroupCount++;
        }

        /// <summary>
        /// Opens the hidden per-level group of a capturing group when a level-scoped
        /// backreference refers to it. Returns whether one was opened.
        /// </summary>
        private bool OpenLevelGroup(string/*!*/ key) {
            if (_state.Collecting || !_state.LevelReferenced.Contains(key)) {
                return false;
            }
            int number = GetLevelGroup(key, _callDepth);
            _state.DefinedLevelGroups.Add(number);
            _sb.Append("(?<").Append(number).Append('>');
            return true;
        }

        // How many groups the pattern declares under each name. Ruby lets several groups share a
        // name and numbers them all; .NET would merge them into one group, so every occurrence
        // after the first is given a name of its own (see DuplicateGroupName).
        private readonly Dictionary<string, int>/*!*/ _groupNameCounts;
        private readonly Dictionary<string, int>/*!*/ _groupNameOccurrences = new Dictionary<string, int>();

        private const string DuplicateGroupNameSeparator = "__ir";

        // A name .NET would not accept - Ruby allows `(?<a+>...)' for a group only ever called
        // with \g - is spelled with its other characters as hex codes behind this prefix.
        private const string EncodedGroupNamePrefix = "__irn";

        private static string/*!*/ DuplicateGroupName(string/*!*/ name, int occurrence) {
            string clrName = IsClrGroupName(name) ? name : EncodeGroupName(name);
            return occurrence <= 1 ? clrName : clrName + DuplicateGroupNameSeparator + occurrence.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        private static bool IsClrGroupName(string/*!*/ name) {
            if (name.Length == 0 || !(Char.IsLetter(name[0]) || name[0] == '_')) {
                return false;
            }
            foreach (char c in name) {
                if (!Char.IsLetterOrDigit(c) && c != '_') {
                    return false;
                }
            }
            return true;
        }

        private static string/*!*/ EncodeGroupName(string/*!*/ name) {
            var result = new StringBuilder(EncodedGroupNamePrefix);
            foreach (char c in name) {
                if (Char.IsLetterOrDigit(c)) {
                    result.Append(c);
                } else {
                    result.Append('_').Append(((int)c).ToString("x4"));
                }
            }
            return result.ToString();
        }

        private static string/*!*/ DecodeGroupName(string/*!*/ clrName) {
            if (!clrName.StartsWith(EncodedGroupNamePrefix, StringComparison.Ordinal)) {
                return clrName;
            }
            var result = new StringBuilder();
            for (int i = EncodedGroupNamePrefix.Length; i < clrName.Length; i++) {
                if (clrName[i] == '_' && i + 4 < clrName.Length) {
                    result.Append((char)Convert.ToInt32(clrName.Substring(i + 1, 4), 16));
                    i += 4;
                } else {
                    result.Append(clrName[i]);
                }
            }
            return result.ToString();
        }

        /// <summary>
        /// The Ruby name of a .NET group: the name the pattern gave it, whichever occurrence of
        /// the name it is. Null for a group .NET only knows by number.
        /// </summary>
        internal static string GetRubyGroupName(string/*!*/ clrName) {
            if (clrName.Length == 0 || Char.IsDigit(clrName[0])) {
                return null;
            }
            int separator = clrName.LastIndexOf(DuplicateGroupNameSeparator, StringComparison.Ordinal);
            if (separator > 0 && separator + DuplicateGroupNameSeparator.Length < clrName.Length) {
                for (int i = separator + DuplicateGroupNameSeparator.Length; i < clrName.Length; i++) {
                    if (!Char.IsDigit(clrName[i])) {
                        return clrName;
                    }
                }
                return DecodeGroupName(clrName.Substring(0, separator));
            }
            return DecodeGroupName(clrName);
        }

        private static Dictionary<string, int>/*!*/ CountGroupNames(string/*!*/ pattern) {
            var result = new Dictionary<string, int>();
            bool inCharacterClass = false;
            for (int i = 0; i < pattern.Length; i++) {
                char c = pattern[i];
                if (c == '\\') {
                    i++;
                } else if (inCharacterClass) {
                    inCharacterClass = c != ']';
                } else if (c == '[') {
                    inCharacterClass = true;
                } else if (c == '(' && i + 2 < pattern.Length && pattern[i + 1] == '?') {
                    char d = pattern[i + 2];
                    char terminator;
                    if (d == '\'') {
                        terminator = '\'';
                    } else if (d == '<' && i + 3 < pattern.Length && pattern[i + 3] != '=' && pattern[i + 3] != '!') {
                        terminator = '>';
                    } else {
                        continue;
                    }
                    int end = pattern.IndexOf(terminator, i + 3);
                    if (end > i + 3) {
                        string name = pattern.Substring(i + 3, end - i - 3);
                        int count;
                        result.TryGetValue(name, out count);
                        result[name] = count + 1;
                    }
                }
            }
            return result;
        }

        /// <summary>
        /// Whether the pattern opens a named group anywhere. Has to be known up front: Ruby
        /// rejects (a)(?&lt;a&gt;a)\1 as well as (?&lt;a&gt;a)\1, so the decision cannot wait
        /// until the named group is reached.
        /// </summary>
        private static bool HasNamedGroup(string/*!*/ pattern) {
            bool inCharacterClass = false;
            for (int i = 0; i < pattern.Length; i++) {
                char c = pattern[i];
                if (c == '\\') {
                    i++;
                } else if (inCharacterClass) {
                    inCharacterClass = c != ']';
                } else if (c == '[') {
                    inCharacterClass = true;
                } else if (c == '(' && i + 2 < pattern.Length && pattern[i + 1] == '?') {
                    char d = pattern[i + 2];
                    if (d == '\'') {
                        return true;
                    }
                    // (?<= and (?<! are lookbehind, not a named group
                    if (d == '<' && i + 3 < pattern.Length && pattern[i + 3] != '=' && pattern[i + 3] != '!') {
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// A group name that carries a level specifier - anything with a '+' or a '-' in it - can
        /// be declared but not referenced; Ruby raises when one is used in \k&lt;&gt; or in a
        /// conditional. .NET rejects such names outright, so this only has to produce the error.
        /// </summary>
        private static bool IsLevelSpecifier(string/*!*/ name) {
            return name.IndexOf('+') >= 0 || name.IndexOf('-') >= 0;
        }

        /// <summary>
        /// Parses <paramref name="text"/> as Ruby writes a group number in a reference: an
        /// optional '-' for a relative index, then decimal digits which may have leading zeros.
        /// Returns the absolute group number, or -1 when the text is not a number at all.
        /// </summary>
        private int ResolveGroupNumber(string/*!*/ text) {
            if (text.Length == 0) {
                return -1;
            }
            bool relative = text[0] == '-';
            int i = relative ? 1 : 0;
            if (i == text.Length) {
                return -1;
            }

            int value = 0;
            for (; i < text.Length; i++) {
                if (!Tokenizer.IsDecimalDigit(text[i])) {
                    return -1;
                }
                value = value * 10 + (text[i] - '0');
            }

            if (relative) {
                value = _groupCount + 1 - value;
            }
            if (value <= 0) {
                throw MakeError("invalid group name <" + text + ">");
            }
            return value;
        }

        #region Buffer Ops

        private int Peek() {
            return _index < _rubyPattern.Length ? _rubyPattern[_index] : -1;
        }

        private int Peek(int disp) {
            int i = _index + disp;
            return i < _rubyPattern.Length ? _rubyPattern[i] : -1;
        }

        private int Read() {
            return _index < _rubyPattern.Length ? _rubyPattern[_index++] : -1;
        }

        private void Back() {
            _index--;
            Debug.Assert(_index >= 0);
        }
        
        private void Skip(int n) {
            _index += n;
            Debug.Assert(_index <= _rubyPattern.Length);
        }

        private void Skip() {
            Skip(1);
        }

        private void Skip(char c) {
            Debug.Assert(Peek() == c);
            Skip();
        }

        private bool Read(int c) {
            if (Peek() == c) {
                Skip();
                return true;
            } else {
                return false;
            }
        }

        private void Append(char c) {
            _sb.Append(c);
        }

        private void AppendEscaped(int c) {
            AppendEscaped(_sb, c);
        }

        private static StringBuilder/*!*/ AppendEscaped(StringBuilder/*!*/ builder, string/*!*/ str) {
            for (int i = 0; i < str.Length; i++) {
                AppendEscaped(builder, str[i]);
            }
            return builder;
        }

        private static StringBuilder/*!*/ AppendEscaped(StringBuilder/*!*/ builder, int c) {
            if (IsMetaCharacter(c)) {
                builder.Append('\\');
            }
            builder.Append((char)c);
            return builder;
        }

        private static string/*!*/ Escape(int c) {
            return IsMetaCharacter(c) ? "\\" + (char)c : ((char)c).ToString();
        }

        private static bool IsMetaCharacter(int c) {
            switch (c) {
                case '$':
                case '^':
                case '|':
                case '[':
                case ']':
                case '(':
                case ')':
                case '\\':
                case '.':
                case '#':
                case '-':
                case '{':
                case '}':
                case '*':
                case '+':
                case '?':
                case '\n':
                case '\r':
                case '\t':
                case ' ':
                    return true;
            }

            return false;
        }

        #endregion

        private Exception/*!*/ MakeError(string/*!*/ message) {
            // MRI quotes the offending pattern as a regexp literal, options included:
            // "invalid hex escape: /\xn/", "invalid POSIX bracket type: /[[:foo:]]/mix".
            var options = _clrOptions;
            return new RegexpError(message + ": /" + _rubyPattern + "/" +
                ((options & RegexOptions.Singleline) != 0 ? "m" : "") +
                ((options & RegexOptions.IgnoreCase) != 0 ? "i" : "") +
                ((options & RegexOptions.IgnorePatternWhitespace) != 0 ? "x" : ""));
        }

        private string/*!*/ Transform() {
            if (_copyGroups) {
                return TransformBody();
            }

            // A call may precede the group it calls, and a level-scoped backreference decides how
            // the group it refers to is emitted, so both need the whole pattern scanned first.
            bool prescan = _rubyPattern.IndexOf("\\g", StringComparison.Ordinal) >= 0
                || _rubyPattern.IndexOf("\\k", StringComparison.Ordinal) >= 0;

            for (int depth = DefaultMaxCallDepth; ; depth /= 2) {
                bool astralSafe = _state.AstralSafe;
                bool asciiOnlyFold = _state.AsciiOnlyFold;
                bool multiByte = _state.MultiByte;
                _state = new SharedState();
                _state.AstralSafe = astralSafe;
                _state.AsciiOnlyFold = asciiOnlyFold;
                _state.MultiByte = multiByte;
                _state.MaxCallDepth = depth;
                // the pattern spells /i out itself
                _state.ClrOptions = _clrOptions & ~RegexOptions.IgnoreCase;
                _state.RootPattern = _rubyPattern;
                _state.RootIgnoreCase = (_clrOptions & RegexOptions.IgnoreCase) != 0;
                _state.RootExtended = (_clrOptions & RegexOptions.IgnorePatternWhitespace) != 0;
                if (prescan) {
                    var collector = new RegexpTransformer(_rubyPattern);
                    collector._state = _state;
                    collector._clrOptions = _clrOptions;
                    collector._ignoreCase = _state.RootIgnoreCase;
                    collector._extended = _state.RootExtended;
                    _state.Collecting = true;
                    collector.TransformBody();
                    _state.Collecting = false;
                    _state.OpenGroups.Clear();
                }

                _index = 0;
                _groupCount = 0;
                _groupDepth = 0;
                _absentDepth = 0;
                _lookbehindDepth = 0;
                _rightToLeftDepth = 0;
                _hasGAnchor = false;
                _warnings = null;
                _duplicatedRangeWarned = false;
                _backrefCount = 0;
                _characterClassMode = CharacterClassMode.Default;
                _dotAll = (_clrOptions & RegexOptions.Singleline) != 0;
                _ignoreCase = _state.RootIgnoreCase;
                _extended = _state.RootExtended;
                _groupNameOccurrences.Clear();
                try {
                    string result = TransformBody();
                    // A level-scoped backreference may name a level no group is ever emitted at;
                    // it never matches, but .NET requires the group to exist.
                    StringBuilder undefined = null;
                    foreach (int number in _state.LevelGroups.Values) {
                        if (!_state.DefinedLevelGroups.Contains(number)) {
                            if (undefined == null) {
                                undefined = new StringBuilder(result).Append("(?:(?!)");
                            }
                            undefined.Append("(?<").Append(number).Append(">)");
                        }
                    }
                    return undefined != null ? undefined.Append(")?").ToString() : result;
                } catch (ExpansionTooLargeException) {
                    if (depth <= 1) {
                        throw MakeError("too big regular expression");
                    }
                }
            }
        }

        private string/*!*/ TransformBody() {
            _sb = new StringBuilder(_rubyPattern.Length);
            Parse(false);
            var result = _sb.ToString();
            _sb = null;
            return result;
        }

        private void Parse(bool isSubexpression) {
            int lastEntityIndex = 0;
            // The group the next quantifier would apply to, when its loop needs RewriteLoop.
            LoopBody lastEntity = null;
            // Ruby allows a quantifier to be quantified again (a***, a+?*); .NET rejects that as a
            // nested quantifier, so the whole quantified entity has to be wrapped first.
            bool lastWasQuantifier = false;
            // For Onigmo's nested-quantifier warnings: a (?:...) group whose body is a single
            // quantified entity is that quantifier to Onigmo, so (?:a+)+ nests too - groupKind
            // is its kind - and the entities of this body, whether it is one.
            string groupKind = null;
            int entities = 0;
            bool alternation = false;
            int c;
            while (true) {
                if (_extended && SkipExtendedSpace(true)) {
                    // whitespace and comments are not tokens: what was before them stays the
                    // entity a quantifier after them applies to
                    continue;
                }

                // set by AppendCharacterSet for the token right after it only
                bool loopGuard = _loopGuardPending;
                _loopGuardPending = false;
                switch (c = Read()) {
                    case -1:
                        if (isSubexpression) {
                            throw MakeError("end pattern in group");
                        }
                        return;
                    
                    case '\\':
                        lastEntityIndex = _sb.Length;
                        lastWasQuantifier = false;
                        lastEntity = null;
                        groupKind = null;
                        entities++;
                        _literalRunLastNode = -1;
                        _literalRunNodes = 1;
                        ParseEscape();
                        if (_literalRunLastNode >= 0) {
                            // a /i literal run: a quantifier applies to its last node
                            lastEntityIndex = _literalRunLastNode;
                        }
                        entities += _literalRunNodes - 1;
                        break;

                    case '?':
                    case '*':
                    case '+': {
                        string inner = lastWasQuantifier ? _lastQuantifierKind : groupKind;
                        groupKind = null;
                        if (c != '?' && !lastWasQuantifier && Peek() != '+' &&
                            RewriteLoop(lastEntity, lastEntityIndex, c == '+' ? 1 : 0, -1, Peek() == '?')) {
                            _lastQuantifierKind = ((char)c).ToString() + (Peek() == '?' ? "?" : "");
                            Read('?');
                            lastWasQuantifier = true;
                            break;
                        }
                        if (lastWasQuantifier) {
                            // a*** == (?:(?:a*)*)*
                            _sb.Insert(lastEntityIndex, "(?:");
                            Append(')');
                        }
                        Append((char)c);
                        int next = Peek();
                        // `?+ *+ ++` are possessive, not a quantifier applied to a quantifier
                        string kind = (next == '+') ? null : ((char)c).ToString() + (next == '?' ? "?" : "");
                        if (inner != null && kind != null) {
                            CheckNestedQuantifier(inner, kind);
                        }
                        _lastQuantifierKind = kind;
                        // A quantifier that got wrapped is already a group, so a further
                        // quantifier can apply to it directly.
                        lastWasQuantifier = !ParsePostQuantifier(lastEntityIndex, true, false);
                        if (loopGuard) {
                            _sb.Append(CharacterSet.LoopEndGuard);
                        }
                        break;
                    }

                    case '{': {
                        bool isExactCount;
                        string inner = lastWasQuantifier ? _lastQuantifierKind : groupKind;
                        groupKind = null;
                        int start = _index;
                        int min, max, end;
                        if (!lastWasQuantifier && lastEntity != null && TryReadInterval(out min, out max, out end) &&
                            (end == _rubyPattern.Length || _rubyPattern[end] != '+') &&
                            // {n}? is a quantified quantifier, not a lazy one
                            (max != min || end == _rubyPattern.Length || _rubyPattern[end] != '?') &&
                            RewriteLoop(lastEntity, lastEntityIndex, min, max, end < _rubyPattern.Length && _rubyPattern[end] == '?')) {
                            _index = end;
                            if (Peek() == '?') {
                                Skip();
                            }
                            _lastQuantifierKind = null;
                            lastWasQuantifier = true;
                            break;
                        }
                        if (ParseConstrainedQuantifier(lastWasQuantifier, lastEntityIndex, out isExactCount)) {
                            // Onigmo tells the popular quantifiers by their counts (regparse.c
                            // popular_quantifier_num): {0,1} and {,1} are ?, {0,} is *, {1,} is +
                            int next = Peek();
                            int intervalMin, intervalMax, intervalEnd;
                            string kind = null;
                            if (TryReadIntervalAt(start, out intervalMin, out intervalMax, out intervalEnd)) {
                                if (intervalMin == 0 && intervalMax == 1) {
                                    kind = "?";
                                } else if (intervalMin == 0 && intervalMax < 0) {
                                    kind = "*";
                                } else if (intervalMin == 1 && intervalMax < 0) {
                                    kind = "+";
                                }
                                if (kind != null && next == '?') {
                                    kind += "?";
                                }
                            }
                            if (inner != null && kind != null) {
                                CheckNestedQuantifier(inner, kind);
                            }
                            if (kind != null && next == '+') {
                                // {n,m}+ is not possessive in Ruby: the + quantifies again
                                CheckNestedQuantifier(kind, "+");
                                kind = null;
                            }
                            _lastQuantifierKind = kind;
                            lastWasQuantifier = !ParsePostQuantifier(lastEntityIndex, false, isExactCount);
                        } else {
                            goto default;
                        }
                        break;
                    }

                    case '(': {
                        lastEntityIndex = _sb.Length;
                        lastWasQuantifier = false;
                        entities++;
                        lastEntity = new LoopBody {
                            GroupCountBefore = _groupCount,
                            BackrefCountBefore = _backrefCount,
                            EmptyCaptureCountBefore = _emptyCaptureCount,
                            OccurrencesBefore = _hasNamedGroup ? new Dictionary<string, int>(_groupNameOccurrences) : null,
                            Mode = _characterClassMode,
                            IgnoreCase = _ignoreCase,
                            Extended = _extended,
                        };
                        int entityStart = _index - 1;
                        _groupBodyQuantifierKind = null;
                        ParseGroup();
                        groupKind = _groupBodyQuantifierKind;
                        _groupBodyQuantifierKind = null;
                        lastEntity.Source = _rubyPattern.Substring(entityStart, _index - entityStart);
                        lastEntity.GroupCountAfter = _groupCount;
                        if (lastEntity.GroupCountBefore == _groupCount ||
                            (lastEntity.BackrefCountBefore == _backrefCount && lastEntity.EmptyCaptureCountBefore == _emptyCaptureCount)) {
                            // no capture that an empty iteration could set, or nothing that could
                            // observe it: .NET's loop gives the same result
                            lastEntity = null;
                        }
                        break;
                    }

                    case ')':
                        if (isSubexpression) {
                            _groupBodyQuantifierKind = (entities == 1 && !alternation) ? (lastWasQuantifier ? _lastQuantifierKind : groupKind) : null;
                            return;
                        } else {
                            throw MakeError("unmatched close parenthesis");
                        }
                    
                    case '[':
                        lastEntityIndex = _sb.Length;
                        lastWasQuantifier = false;
                        lastEntity = null;
                        groupKind = null;
                        entities++;
                        if (_ignoreCase) {
                            _literalRunLastNode = -1;
                            _literalRunNodes = 1;
                            ParseFoldedCharacterClass();
                            if (_literalRunLastNode >= 0) {
                                lastEntityIndex = _literalRunLastNode;
                            }
                            entities += _literalRunNodes - 1;
                        } else {
                            bool topLevelPosixClass;
                            CharacterSet asc;
                            AppendCharacterSet(ParseCharacterGroup(false, out topLevelPosixClass, out asc), true);
                        }
                        break;

                    case '.':
                        lastEntityIndex = _sb.Length;
                        lastWasQuantifier = false;
                        lastEntity = null;
                        groupKind = null;
                        entities++;
                        AppendAnyCharacter();
                        break;

                    case '|':
                        Append('|');
                        lastEntityIndex = _sb.Length;
                        lastWasQuantifier = false;
                        lastEntity = null;
                        groupKind = null;
                        alternation = true;
                        break;

                    case '^':
                        // RegexOptions.Multiline is always on, and .NET's ^ then also matches the
                        // empty line it considers a trailing \n to open. Ruby has no such line:
                        // ^ matches at the start of the string and after a \n that is not the last
                        // character. "a\n\nb".scan(/^/).size is 3 in Ruby, 4 in .NET.
                        lastEntityIndex = _sb.Length;
                        lastWasQuantifier = false;
                        lastEntity = null;
                        groupKind = null;
                        entities++;
                        _sb.Append("(?:\\A|(?<=\\n)(?!\\z))");
                        break;

                    default:
                        lastEntityIndex = _sb.Length;
                        lastWasQuantifier = false;
                        lastEntity = null;
                        groupKind = null;
                        entities++;
                        if (c == ']') {
                            WarnCloseBracket(_index - 1);
                        }
                        if (_ignoreCase) {
                            if (Char.IsHighSurrogate((char)c) && Peek() >= 0xdc00 && Peek() <= 0xdfff) {
                                c = Char.ConvertToUtf32((char)c, (char)Read());
                            }
                            _literalRunNodes = 1;
                            ParseLiteralRun(new List<int> { c }, false);
                            lastEntityIndex = _literalRunLastNode;
                            entities += _literalRunNodes - 1;
                            break;
                        }
                        if (Char.IsHighSurrogate((char)c) && Peek() >= 0xdc00 && Peek() <= 0xdfff) {
                            // A literal character above U+FFFF is a surrogate pair, and a quantifier
                            // after it applies to the whole of it, not to its trailing half.
                            int low = Read();
                            bool group = IsQuantifierNext();
                            if (group) {
                                _sb.Append("(?:");
                            }
                            Append((char)c);
                            Append((char)low);
                            if (group) {
                                _sb.Append(')');
                            }
                            break;
                        }
                        Append((char)c);
                        break;
                }
            }
        }

        private bool IsQuantifierNext() {
            int next = Peek(SignificantOffset(_index) - _index);
            return next == '*' || next == '+' || next == '?' || next == '{';
        }

        /// <summary>
        /// Under /x: skips one whitespace character or one # comment at the current position, and
        /// returns whether there was one. Whitespace is kept in the output when
        /// <paramref name="emit"/> says so - .NET, which has the x option too, ignores it - but a
        /// comment is dropped: .NET would read its text as pattern.
        /// </summary>
        private bool SkipExtendedSpace(bool emit) {
            Debug.Assert(_extended);
            int c = Peek();
            if (c == '#') {
                while ((c = Peek()) != -1 && c != '\n') {
                    Skip();
                }
                return true;
            }
            if (!IsExtendedSpace(c)) {
                return false;
            }
            Skip();
            if (emit) {
                Append((char)c);
            }
            return true;
        }

        // what Onigmo's fetch_token skips under /x (not \v, which .NET's x option also skips)
        private static bool IsExtendedSpace(int c) {
            return c == ' ' || c == '\t' || c == '\n' || c == '\r' || c == '\f';
        }

        /// <summary>
        /// The index of the next token at or after <paramref name="index"/>: past whitespace and
        /// comments under /x.
        /// </summary>
        private int SignificantOffset(int index) {
            if (!_extended) {
                return index;
            }
            while (index < _rubyPattern.Length) {
                char c = _rubyPattern[index];
                if (c == '#') {
                    while (index < _rubyPattern.Length && _rubyPattern[index] != '\n') {
                        index++;
                    }
                } else if (IsExtendedSpace(c)) {
                    index++;
                } else {
                    break;
                }
            }
            return index;
        }

        // Onigmo's word characters - the Unicode "word" property - as a .NET entity that takes a
        // character above U+FFFF as its surrogate pair.
        private static string _astralWordCharacter;

        /// <summary>
        /// \b and \B for a subject with surrogate pairs. .NET's \b looks at single UTF-16 units, to
        /// which both halves of a pair are non-word characters: it would see a boundary around 𝒳 but
        /// none between 😀 and a letter after it, and a \B between the halves of every pair. So the
        /// boundary is spelled out with lookarounds over whole characters.
        /// </summary>
        private void AppendAstralWordBoundary(bool boundary) {
            string w = _astralWordCharacter;
            if (w == null) {
                var sb = new StringBuilder();
                CharacterSet.MakeProperty(UnicodeProperties.Find("word"), true).AppendTo(sb, true);
                _astralWordCharacter = w = sb.ToString();
            }
            if (boundary) {
                _sb.Append("(?:(?<=").Append(w).Append(")(?!").Append(w).Append(")|(?<!").Append(w).Append(")(?=").Append(w).Append("))");
            } else {
                _sb.Append("(?:(?<=").Append(w).Append(")(?=").Append(w).Append(")|(?<!").Append(w).Append(")(?!").Append(w).Append("))");
                // not between the two halves of a pair, both of which are non-word units
                _sb.Append("(?<![\\ud800-\\udbff])");
            }
        }

        /// <summary>
        /// Reads the interval of a {n,m} {n,} {,m} or {n} quantifier whose '{' has just been read,
        /// without consuming it. <paramref name="max"/> is -1 when unbounded;
        /// <paramref name="end"/> is the index just past the '}'.
        /// </summary>
        private bool TryReadInterval(out int min, out int max, out int end) {
            return TryReadIntervalAt(_index, out min, out max, out end);
        }

        private bool TryReadIntervalAt(int i, out int min, out int max, out int end) {
            min = max = end = -1;
            int n = -1, m = -1;
            bool comma = false;
            while (true) {
                if (i >= _rubyPattern.Length) {
                    return false;
                }
                char c = _rubyPattern[i++];
                if (c == '}') {
                    break;
                } else if (c == ',' && !comma) {
                    comma = true;
                } else if (Tokenizer.IsDecimalDigit(c)) {
                    int value = comma ? m : n;
                    value = (value < 0 ? 0 : value) * 10 + (c - '0');
                    if (value > 100000) {
                        return false;
                    }
                    if (comma) { m = value; } else { n = value; }
                } else {
                    return false;
                }
            }
            if (n < 0 && m < 0) {
                return false;
            }
            min = n < 0 ? 0 : n;
            max = comma ? m : min;
            end = i;
            return max < 0 || max >= min;
        }

        /// <summary>
        /// Onigmo ends a loop after an iteration that matched the empty string only if the
        /// iteration left the captures as they were; .NET ends it after any empty iteration past
        /// the minimum count. It matters when a later iteration can observe the capture - through
        /// a backreference, as in (a|\2b|())* on "aaabbb", or through the capture's final value.
        /// Such a loop of a group X is rewritten so that no .NET loop has to go on past an empty
        /// iteration: iterations are grouped into units of up to K+1, X' being a copy of X whose
        /// groups keep their numbers, and only a unit that is empty as a whole ends the loop.
        /// A unit only continues while it is still empty (E: the input left is the same as at
        /// the unit start S), so each run of iterations divides into units in exactly one way.
        ///
        ///   X*      (?:S X(?:E X'(?:E X')?)?)*       (K = 2; lazily (?:S X(?:|E X'(?:|E X')))*?)
        ///   X{n,}   X{n}(?:S X'(?:E X'(?:E X')?)?)*
        ///   X{n,m}  X{n}(?:X'(?:X')?)?         (the optional iterations nested: no loop at all)
        ///
        /// K bounds how many empty iterations in a row are possible; each of them has to set
        /// another group, so it is one less than the groups in X, at most 3.
        /// Only loops of a group that can match the empty string and has a backreference or an
        /// empty capture () in its body are rewritten - the units cost more: Onigmo itself only
        /// checks the captures after an empty iteration when a backreference could observe them.
        /// </summary>
        private bool RewriteLoop(LoopBody entity, int entityIndex, int min, int max, bool lazy) {
            if (entity == null || _state.Collecting || _absentDepth != 0) {
                return false;
            }
            Debug.Assert(entity.Source != null);
            if (!CanMatchEmpty(_sb.ToString(entityIndex, _sb.Length - entityIndex))) {
                return false;
            }

            // An optional part: (?:...)? or, lazily, (?:|...) - .NET overflows its backtracking
            // stack on (?:...)?? nested in a lazy loop.
            string open = lazy ? "(?:|" : "(?:";
            string close = lazy ? ")" : ")?";
            if (max < 0) {
                int units = Math.Max(1, Math.Min(entity.GroupCountAfter - entity.GroupCountBefore - 1, 3));
                string copy = CopyLoopBody(entity);
                // A unit goes on only while it is still empty, so that a run of iterations can
                // be cut into units in just one way: otherwise a failing match would try them all.
                // The unit start is remembered as the rest of the input, in a hidden group.
                int rest = AllocateHiddenGroup();
                string start = "(?=(?<" + rest + ">[\\s\\S]*))";
                string stillEmpty = "(?=\\k<" + rest + ">\\z)";
                string more = "";
                for (int i = 0; i < units; i++) {
                    more = open + stillEmpty + copy + more + close;
                }
                if (min == 0) {
                    _sb.Insert(entityIndex, "(?:" + start);
                    _sb.Append(more).Append(")*");
                } else {
                    if (min > 1) {
                        _sb.Append('{').Append(min).Append('}');
                    }
                    _sb.Append("(?:").Append(start).Append(copy).Append(more).Append(")*");
                }
                if (lazy) {
                    _sb.Append('?');
                }
                return true;
            }

            int optional = max - min;
            if (optional <= 0) {
                return false;
            }
            string body = CopyLoopBody(entity);
            if ((long)body.Length * optional > ExpansionBudget / 10) {
                return false;
            }
            if (min == 0) {
                _sb.Insert(entityIndex, open);
                optional--;
            } else if (min > 1) {
                _sb.Append('{').Append(min).Append('}');
            }
            for (int i = 0; i < optional; i++) {
                _sb.Append(open).Append(body);
            }
            for (int i = 0; i < optional; i++) {
                _sb.Append(close);
            }
            if (min == 0) {
                _sb.Append(close);
            }
            return true;
        }

        /// <summary>
        /// Whether the translated group can match the empty string - when unsure, true. A
        /// backreference to a group outside of it makes .NET reject the pattern alone.
        /// </summary>
        private bool CanMatchEmpty(string/*!*/ clrPattern) {
            try {
                return new Regex("\\A(?:" + clrPattern + ")\\z", _state.ClrOptions, TimeSpan.FromSeconds(1)).IsMatch(String.Empty);
            } catch (ArgumentException) {
                return true;
            } catch (RegexMatchTimeoutException) {
                return true;
            }
        }

        private string/*!*/ CopyLoopBody(LoopBody/*!*/ entity) {
            return TransformCopy(new RegexpTransformer(this, entity.Source, entity.GroupCountBefore, entity.OccurrencesBefore, entity.Mode,
                entity.IgnoreCase, entity.Extended, _callDepth));
        }

        // {n,m}
        // {n,}
        // {,m}
        // {n}
        private bool ParseConstrainedQuantifier(bool lastWasQuantifier, int lastEntityIndex, out bool isExactCount) {
            Debug.Assert(_rubyPattern[_index - 1] == '{');
            isExactCount = false;

            int c;
            int m = -1;
            bool hasDigits = false;
            bool hasDigitsAfterComma = false;

            int i = 0;
            while (true) {
                c = Peek(i++);
                if (c == ',') {
                    if (m != -1) {
                        // not a quantifier
                        return false;
                    }
                    m = i;                    
                } else if (c == '}') {
                    break;
                } else if (!Tokenizer.IsDecimalDigit(c)) {
                    return false;
                } else {
                    hasDigits = true;
                    if (m != -1) {
                        hasDigitsAfterComma = true;
                    }
                }
            }

            // {} and {,} carry no count: Ruby and .NET both read them as literal text, so they go
            // through untouched and are not treated as a quantifier for the purposes below.
            if (hasDigits) {
                if (lastWasQuantifier) {
                    // a*{2} == (?:a*){2}
                    _sb.Insert(lastEntityIndex, "(?:");
                    Append(')');
                }
                if (m == 1 && hasDigitsAfterComma) {
                    // Ruby's {,m} means {0,m}; .NET has no such form and reads it as literal text.
                    _sb.Append("{0");
                    _sb.Append(_rubyPattern, _index, i);
                } else {
                    _sb.Append(_rubyPattern, _index - 1, i + 1);
                    isExactCount = m == -1;
                }
            } else {
                _sb.Append(_rubyPattern, _index - 1, i + 1);
            }
            _index += i;
            return true;
        }

        /// <summary>Returns true when the quantified entity was wrapped in a group.</summary>
        private bool ParsePostQuantifier(int lastEntityIndex, bool possessive, bool questionIsQuantifier) {
            int c = Peek();

            if (c == '+') {
                // nested possessive quantifiers not directly supported by Regex:
                Skip();
                _sb.Insert(lastEntityIndex, possessive ? "(?>" : "(?:");
                Append(')');
                if (!possessive) {
                    Append('+');
                }
                return true;
            } else if (c == '?') {
                Skip();
                if (questionIsQuantifier) {
                    // After an exact count Ruby reads ? as another quantifier: a{1}? == (?:a{1})?.
                    // After a range it is the ordinary laziness marker: a{1,2}? matches one 'a'.
                    _sb.Insert(lastEntityIndex, "(?:");
                    _sb.Append(")?");
                    return true;
                }
                Append('?');
            }
            return false;
        }

        //
        // (?#...)            comment
        // (?imx-imx)         option on/off
        // (?imx-imx:subexp)  option on/off for subexp
        // (?:subexp)         not captured group
        // (?=subexp)         look-ahead
        // (?!subexp)         negative look-ahead
        // (?<=subexp)        look-behind
        // (?<!subexp)        negative look-behind
        // (?>subexp)         atomic group
        //                    don't backtrack in subexp.
        // 
        // (?<name>subexp)
        // (?'name'subexp)
        //
        // (subexp)           captured group
        //
        private void ParseGroup() {
            Debug.Assert(_rubyPattern[_index - 1] == '(');
            int groupNumber = -1;
            string groupName = null;
            bool isLookbehind = false;
            bool isPlainGroup = false;
            if (Read('?')) {
                int c = Read();
                if (c == '#') {
                    while (true) {
                        c = Read();
                        if (c == -1) {
                            throw MakeError("end pattern in group");
                        }
                        if (c == ')') {
                            break;
                        }
                        if (c == '\\') {
                            // an escaped ')' does not end the comment (re.c rb_reg_preprocess)
                            Read();
                        }
                    }
                    return;
                }

                if (c == '~') {
                    ParseAbsentExpression();
                    _groupBodyQuantifierKind = null;
                    return;
                }

                if (c == '-' || c == 'i' || c == 'm' || c == 'x' || c == 'a' || c == 'd' || c == 'u') {
                    // (?i:...) is an option node to Onigmo, not its body
                    ParseGroupOptions(c);
                    _groupBodyQuantifierKind = null;
                    return;
                }

                Append('(');
                Append('?');

                switch (c) {
                    case ':':
                        // non-captured group
                        Append(':');
                        isPlainGroup = true;
                        break;

                    case '=':
                        // positive lookahead
                        Append('=');
                        break;

                    case '!':
                        // negative lookahead
                        Append('!');
                        break;

                    case '>':
                        // greedy subexpression
                        Append('>');
                        break;

                    case '<':
                        c = Read();
                        if (c == '=' || c == '!') {
                            // positive/negative lookbehind assertion
                            Append('<');
                            Append((char)c);
                            isLookbehind = true;
                        } else {
                            _groupCount++;
                            groupNumber = _groupCount;
                            groupName = ParseGroupName(c, '>', '<');
                        }
                        break;

                    case '\'':
                        _groupCount++;
                        groupNumber = _groupCount;
                        groupName = ParseGroupName(Read(), '\'', '\'');
                        break;

                    case '(': {
                        // conditional group: (?(1)yes|no), (?(<name>)...) or (?('name')...).
                        // .NET has the same construct but spells the named form without the
                        // brackets Onigmo requires around the name.
                        Append('(');
                        int delimiter = Read();
                        int closing = (delimiter == '<') ? '>' : (delimiter == '\'') ? '\'' : -1;
                        if (closing == -1) {
                            Back();
                        }

                        var condition = new StringBuilder();
                        while (true) {
                            c = Read();
                            if (c == -1) {
                                throw MakeError("end pattern in group");
                            }
                            if (c == (closing == -1 ? ')' : closing)) {
                                if (closing != -1 && Read() != ')') {
                                    throw MakeError("invalid conditional pattern");
                                }
                                break;
                            }
                            condition.Append((char)c);
                        }

                        string name = condition.ToString();
                        _backrefCount++;
                        int number = ResolveGroupNumber(name);
                        if (number >= 0) {
                            // (?(01)...), (?(<-1>)...) - .NET only understands a plain number
                            _sb.Append(number);
                        } else if (closing == -1) {
                            // Ruby requires <> or '' around a name; .NET would accept a bare one
                            throw MakeError("invalid conditional pattern");
                        } else if (IsLevelSpecifier(name)) {
                            throw MakeError("invalid group name <" + name + ">");
                        } else {
                            _sb.Append(name);
                        }
                        Append(')');
                        break;
                    }

                    default:
                        throw MakeError("undefined group option");
                }
            } else if (_hasNamedGroup) {
                // with a named group anywhere in the pattern, Ruby's plain groups do not capture
                _sb.Append("(?:");
            } else {
                _groupCount++;
                groupNumber = _groupCount;
                if (_copyGroups) {
                    // a copy's group is the same group as the one it copies
                    _sb.Append("(?<").Append(groupNumber).Append('>');
                } else {
                    _sb.Append('(');
                }
            }
            var savedMode = _characterClassMode;
            var savedDotAll = _dotAll;
            bool savedIgnoreCase = _ignoreCase;
            bool savedExtended = _extended;
            int bodyStart = _index;
            GroupDefinition definition = null;
            bool hasLevelGroup = false;
            if (groupNumber >= 0) {
                OpenGroup("#" + groupNumber);
                if (groupName != null) {
                    OpenGroup(groupName);
                }
                hasLevelGroup = OpenLevelGroup(GroupKey(groupNumber, groupName));
                if (!_copyGroups) {
                    int occurrence = 0;
                    if (groupName != null) {
                        _groupNameOccurrences.TryGetValue(groupName, out occurrence);
                    }
                    definition = new GroupDefinition {
                        Number = groupNumber,
                        Name = groupName,
                        Occurrence = occurrence,
                        OccurrencesBefore = _hasNamedGroup ? new Dictionary<string, int>(_groupNameOccurrences) : null,
                        Mode = _characterClassMode,
                        IgnoreCase = _ignoreCase,
                        Extended = _extended,
                    };
                }
            }
            _groupDepth++;
            if (isLookbehind) {
                _lookbehindDepth++;
                _rightToLeftDepth++;
            }
            Parse(true);
            if (isLookbehind) {
                _lookbehindDepth--;
                _rightToLeftDepth--;
            }
            if (!isPlainGroup) {
                // only (?:...) is its body to Onigmo; a capture, a lookaround... is a node of its own
                _groupBodyQuantifierKind = null;
            }
            _groupDepth--;
            _characterClassMode = savedMode;
            _dotAll = savedDotAll;
            _ignoreCase = savedIgnoreCase;
            _extended = savedExtended;
            if (groupNumber >= 0) {
                CloseGroup("#" + groupNumber);
                if (groupName != null) {
                    CloseGroup(groupName);
                }
                if (hasLevelGroup) {
                    Append(')');
                }
                string body = _rubyPattern.Substring(bodyStart, _index - 1 - bodyStart);
                if (body.Length == 0) {
                    // () - a capture that is only ever set without consuming anything (see RewriteLoop)
                    _emptyCaptureCount++;
                }
                if (definition != null) {
                    // _index is now just past the ')' Parse consumed
                    definition.Source = body;
                    _state.ByNumber[groupNumber] = definition;
                    if (groupName != null && !_state.ByName.ContainsKey(groupName)) {
                        _state.ByName[groupName] = definition;
                    }
                }
            }
            Append(')');
        }

        //
        // (?imxadu-imx)          option on/off for the rest of the enclosing group
        // (?imxadu-imx:subexp)   option on/off for subexp
        //
        // a, d and u select the repertoire of \w, \d, \s and the POSIX bracket classes. .NET has
        // no such flag, so they are not emitted; they change how those classes are expanded.
        //
        private void ParseGroupOptions(int c) {
            // .NET flags: on, then off; 'i' never goes to .NET (see _ignoreCase)
            var on = new StringBuilder();
            var off = new StringBuilder();
            var mode = _characterClassMode;
            var dotAll = _dotAll;
            bool ignoreCase = _ignoreCase;
            bool extended = _extended;
            bool isScoped = false;
            bool negative = false;

            while (true) {
                if (c == 'm') {
                    // Map (?m) to (?s) ie. RegexOptions.SingleLine
                    (negative ? off : on).Append('s');
                    if (dotAll != null) {
                        dotAll = !negative;
                    }
                } else if (c == 'i') {
                    ignoreCase = !negative;
                } else if (c == 'x') {
                    (negative ? off : on).Append('x');
                    extended = !negative;
                } else if (c == '-') {
                    negative = true;
                } else if (c == 'a') {
                    mode = CharacterClassMode.Ascii;
                } else if (c == 'd') {
                    mode = CharacterClassMode.Default;
                } else if (c == 'u') {
                    mode = CharacterClassMode.Unicode;
                } else if (c == ':') {
                    isScoped = true;
                    break;
                } else if (c == ')') {
                    break;
                } else if (c == -1) {
                    throw MakeError("end pattern in group");
                } else {
                    throw MakeError("undefined group option");
                }
                c = Read();
            }

            // a lone '-' turns nothing off and .NET rejects it
            string options = on.ToString() + (off.Length != 0 ? "-" + off.ToString() : "");

            if (!isScoped) {
                _characterClassMode = mode;
                _dotAll = dotAll;
                _ignoreCase = ignoreCase;
                _extended = extended;
                if (options.Length != 0) {
                    _sb.Append("(?").Append(options).Append(')');
                }
                return;
            }

            _sb.Append("(?").Append(options).Append(':');
            var savedMode = _characterClassMode;
            var savedDotAll = _dotAll;
            bool savedIgnoreCase = _ignoreCase;
            bool savedExtended = _extended;
            _characterClassMode = mode;
            _dotAll = dotAll;
            _ignoreCase = ignoreCase;
            _extended = extended;
            _groupDepth++;
            Parse(true);
            _groupDepth--;
            _characterClassMode = savedMode;
            _dotAll = savedDotAll;
            _ignoreCase = savedIgnoreCase;
            _extended = savedExtended;
            _sb.Append(')');
        }

        /// <summary>
        /// (?~E) matches the longest string that contains no match of E.
        ///
        /// .NET has no absent operator but does support variable-length lookbehind, so
        /// "consume one character provided we have not just completed an E" renders it.
        /// (?:(?!E)[\s\S])* is NOT equivalent: the lookahead sees past the intended match end
        /// and stops too early ("xfooy" would give "x" where Onigmo gives "xfo").
        ///
        /// The lookbehind alone is still not enough, because it also sees occurrences of E that
        /// began before the match started - "foo".scan(/(?~foo)/) would give ["fo", "", ""] where
        /// Onigmo gives ["fo", "o", ""]. An E of fixed length L can only be completed inside the
        /// match once L-1 characters have been consumed, so the first L-1 characters are consumed
        /// unconditionally. Both parts are greedy and consuming in the unconstrained part is never
        /// worse, so the result is still the longest match.
        ///
        /// When E has no computable fixed length the plain lookbehind form is emitted; it is exact
        /// for a match at the start of the input and conservative elsewhere.
        /// </summary>
        private void ParseAbsentExpression() {
            var outer = _sb;
            _sb = new StringBuilder();
            _absentDepth++;
            // The body ends up in a lookbehind, and has a fixed length only if a /i literal in
            // it matches one character per character: so, as in a lookbehind, it does not match
            // the folds to several characters ("\u00df" for "ss").
            _rightToLeftDepth++;
            _lookbehindDepth++;
            bool savedIgnoreCase = _ignoreCase;
            bool savedExtended = _extended;
            Parse(true);
            _ignoreCase = savedIgnoreCase;
            _extended = savedExtended;
            _lookbehindDepth--;
            _rightToLeftDepth--;
            _absentDepth--;
            string absent = _sb.ToString();
            _sb = outer;

            if (absent.Length == 0) {
                // (?~) can never complete, so it matches everything remaining.
                _sb.Append("[\\s\\S]*");
                return;
            }

            int fixedLength = GetLiteralLength(absent);
            _sb.Append("(?:");
            if (fixedLength > 1) {
                _sb.Append("[\\s\\S]{0,").Append(fixedLength - 1).Append('}');
            }
            _sb.Append("(?:[\\s\\S](?<!").Append(absent).Append("))*)");
        }

        /// <summary>
        /// The number of characters a translated pattern matches when it is a plain literal
        /// sequence - of characters and of BMP classes such as a /i literal's [kK\u212a] - or -1
        /// when it contains anything whose length is not fixed and obvious.
        /// </summary>
        private static int GetLiteralLength(string/*!*/ pattern) {
            int length = 0;
            for (int i = 0; i < pattern.Length; i++) {
                char c = pattern[i];
                if (c == '[') {
                    // one character (a translated class never matches a lone surrogate); may
                    // nest for a subtraction: [\0-\uffff-[...]]
                    int depth = 1;
                    for (i++; i < pattern.Length && depth > 0; i++) {
                        if (pattern[i] == '\\') {
                            i++;
                        } else if (pattern[i] == '[') {
                            depth++;
                        } else if (pattern[i] == ']') {
                            depth--;
                        }
                    }
                    if (depth != 0) {
                        return -1;
                    }
                    // (a quantifier after it is a metacharacter, and ends the count below)
                    i--;
                } else if (c == '\\') {
                    if (i + 1 == pattern.Length || !IsMetaCharacter(pattern[i + 1])) {
                        return -1;
                    }
                    i++;
                } else if (IsMetaCharacter(c)) {
                    return -1;
                }
                length++;
            }
            return length;
        }

        /// <summary>
        /// Reads a group name and emits the .NET spelling of the declaration. Returns the name.
        /// </summary>
        private string/*!*/ ParseGroupName(int c, int terminator, int opening) {
            if (c == terminator || c == -1) {
                throw MakeError("group name is empty");
            }
            var name = new StringBuilder();
            int closing;
            while (true) {
                name.Append((char)c);
                c = Read();
                if (c == terminator || c == ')') {
                    closing = c;
                    break;
                } else if (c == -1) {
                    throw MakeError("unterminated group name");
                }
            }

            if (name[0] == '-' || Tokenizer.IsDecimalDigit(name[0])) {
                throw MakeError("invalid group name <" + name + ">");
            }

            string text = name.ToString();
            int occurrence;
            _groupNameOccurrences.TryGetValue(text, out occurrence);
            _groupNameOccurrences[text] = ++occurrence;

            Append((char)opening);
            _sb.Append(DuplicateGroupName(text, occurrence));
            Append((char)closing);
            return text;
        }

        #region Escapes

        private void ParseEscape() {
            int c = Read();
            if (c == -1) {
                throw MakeError("too short escape sequence");
            }
            ParseEscape(c);
        }
        
        // escape outside of character group
        private void ParseEscape(int escape) {
            switch (escape) {
                case 'b':   // word boundary
                case 'B':   // not a word boundary
                    if (_state.AstralSafe) {
                        AppendAstralWordBoundary(escape == 'b');
                    } else {
                        Append('\\');
                        Append((char)escape);
                    }
                    break;

                case 'A':   // beginning a string
                case 'Z':   // end of string or a new line
                case 'z':   // end of string
                    Append('\\');
                    Append((char)escape);
                    break;

                // \g<n>
                // \g'n'
                // \g<-n>         
                // \g'-n'
                // \g<name>
                // \g'name'
                case 'g':
                case 'k':
                    if (Peek() != '<' && Peek() != '\'') {
                        // not a call or reference: Onigmo warns (unless the pattern ends here)
                        // and goes on with the letter itself
                        if (Peek() != -1) {
                            Warn(escape == 'k' ? "invalid back reference" : "invalid subexp call", false);
                        }
                        AppendEscapedLiteral(escape);
                    } else if (escape == 'k') {
                        ParseBackreference();
                    } else {
                        ParseSubexpressionCall();
                    }
                    break;

                case 'p':
                case 'P':
                    if (Peek() != '{') {
                        Warn("invalid Unicode Property \\" + (char)escape, false);
                        AppendEscapedLiteral(escape);
                        break;
                    }
                    goto default;

                case 'X':
                    // An extended grapheme cluster, which .NET has no escape for. This covers what
                    // text commonly holds (UAX #29 without the Hangul and prepend rules): CRLF, a
                    // regional indicator pair (a flag), and a code point followed by combining
                    // marks, variation selectors, emoji modifiers and tags, or joined to further
                    // code points by ZWJ. Atomic, like Onigmo's.
                    _sb.Append(
                        "(?>\\r\\n|\\uD83C[\\uDDE6-\\uDDFF]\\uD83C[\\uDDE6-\\uDDFF]|" +
                        "(?:[\\uD800-\\uDBFF][\\uDC00-\\uDFFF]|[^\\uD800-\\uDFFF])" +
                        "(?:\\p{M}|[\\uFE00-\\uFE0F\\u200C]|\\uD83C[\\uDFFB-\\uDFFF]|\\uDB40[\\uDC20-\\uDC7F]|" +
                        "\\u200D(?:[\\uD800-\\uDBFF][\\uDC00-\\uDFFF]|[^\\uD800-\\uDFFF]))*)"
                    );
                    break;

                case 'R':
                    // A generic line break: CRLF as a unit, or any single line terminator.
                    // Atomic so that CRLF never backtracks into matching just the CR.
                    _sb.Append("(?>\\r\\n|[\\n\\v\\f\\r\\u0085\\u2028\\u2029])");
                    break;

                case 'K':
                    // Keep: everything matched so far is excluded from the reported match. .NET
                    // has no such operator but does support variable-length lookbehind, so the
                    // pattern emitted so far becomes the lookbehind of what follows.
                    if (_absentDepth != 0 || _groupDepth != 0) {
                        throw MakeError("\\K is only supported at the top level of a pattern");
                    }
                    _sb.Insert(0, "(?<=").Append(')');
                    break;

                case 'G':   // start position
                    _hasGAnchor = true;
                    Append('\\');
                    Append((char)escape);
                    break;

                case 'u':
                    if (_ignoreCase) {
                        ParseFoldedUnicodeEscape();
                        break;
                    }
                    if (Peek() == '{') {
                        // \u{1234 12345 123}
                        var codepoints = new List<int>(ParseUnicodeEscapeList());
                        for (int i = 0; i < codepoints.Count; i++) {
                            // a quantifier after the list applies to its last character, all of it
                            if (i == codepoints.Count - 1 && codepoints[i] >= 0x10000 && IsQuantifierNext()) {
                                _sb.Append("(?:");
                                AppendUnicodeCodePoint(_sb, codepoints[i]);
                                _sb.Append(')');
                            } else {
                                AppendUnicodeCodePoint(_sb, codepoints[i]);
                            }
                        }
                    } else {
                        // \u1234
                        AppendUnicodeCodePoint(_sb, ParseUnicodeEscape());
                    }
                    break;
                    
                default:
                    if (Tokenizer.IsDecimalDigit(escape)) {
                        ParseNumericEscape(escape);
                        break;
                    }

                    WarnUnknownEscape(escape, false);
                    var set = ParseCharacterEscape(escape);
                    if (_ignoreCase) {
                        if (set.IsSingleCharacter) {
                            // \xHH, \cX, \C-X and \M-X are raw bytes to Onigmo, a string of their own
                            bool rawByte = escape == 'x' || escape == 'c' || escape == 'C' || escape == 'M';
                            ParseLiteralRun(new List<int> { set.SingleCodepoint }, rawByte);
                            break;
                        }
                        if ((escape == 'p' || escape == 'P') && !_lastPropertyIsAscii) {
                            // \p{...} is case folded, \w \d \s \h and \p{ASCII} are not
                            AppendFoldedProperty(set);
                            break;
                        }
                    }
                    if ((escape == 'w' || escape == 'W') && _characterClassMode == CharacterClassMode.Unicode) {
                        // Outside a class Onigmo tests a (?u)\w below U+0100 against its ISO-8859-1
                        // ctype table, which also counts the superscripts and vulgar fractions
                        // (U+00B2 U+00B3 U+00B9 U+00BC-U+00BE) as word characters.
                        var latin1Word = CharacterSet.MakeSet(_latin1WordQuirk, null);
                        set = (escape == 'w') ? set.Union(latin1Word) : set.Subtract(latin1Word);
                    }
                    AppendCharacterSet(set, false);
                    break;
            }
        }

        // \g<n>  \g'n'  \g<-n>  \g'-n'  \g<name>  \g'name'  \g<0>
        //
        // A subexpression call re-runs a group's pattern at this point. .NET has no such construct,
        // so the group's Ruby source is transformed again and spliced in here. The copy is emitted
        // under the called group's own name or number, and so are the groups nested in it, which
        // .NET permits and treats as the same groups: as in Onigmo, running the copy updates those
        // groups' captures, and the numbering of the rest of the pattern is unchanged.
        //
        // A recursive call is expanded the same way, up to SharedState.MaxCallDepth levels deep;
        // at that depth the call fails to match. Input nested deeper than that is not matched.
        private void ParseSubexpressionCall() {
            int terminator;
            int c = Read();
            if (c == '<') {
                terminator = '>';
            } else if (c == '\'') {
                terminator = '\'';
            } else {
                throw MakeError("invalid group call");
            }

            var reference = new StringBuilder();
            while (true) {
                c = Read();
                if (c == terminator) {
                    break;
                } else if (c == -1) {
                    throw MakeError("invalid group name");
                }
                reference.Append((char)c);
            }

            string name = reference.ToString();
            if (name.Length == 0) {
                throw MakeError("group name is empty");
            }

            if (_state.Collecting) {
                // the groups are not all known yet; this pass only records them
                return;
            }

            // Unlike \k<...>, a call may name a group whose name carries a '+' or a '-'.
            GroupDefinition definition;
            string key;
            if (name == "0") {
                // \g<0> calls the whole pattern
                key = "#0";
                definition = new GroupDefinition {
                    Source = _state.RootPattern, Number = 0, IgnoreCase = _state.RootIgnoreCase, Extended = _state.RootExtended,
                };
            } else if (IsGroupNumber(name)) {
                if (_hasNamedGroup) {
                    throw MakeError("numbered backref/call is not allowed. (use name)");
                }
                int number = ResolveGroupNumber(name);
                key = "#" + number;
                if (!_state.ByNumber.TryGetValue(number, out definition)) {
                    throw MakeError("undefined group <" + name + ">");
                }
            } else {
                key = name;
                if (!_state.ByName.TryGetValue(name, out definition)) {
                    throw MakeError("undefined group name <" + name + ">");
                }
            }

            bool recursive = key == "#0" || IsOpenGroup(key);
            if (recursive && _callDepth >= _state.MaxCallDepth) {
                _sb.Append("(?!)");
                return;
            }

            int depth = _callDepth + 1;
            var copy = new RegexpTransformer(this, definition.Source, definition.Number, definition.OccurrencesBefore, definition.Mode,
                definition.IgnoreCase, definition.Extended, depth);
            string numberKey = "#" + definition.Number;
            OpenGroup(numberKey);
            if (definition.Name != null) {
                OpenGroup(definition.Name);
            }
            string body;
            try {
                body = TransformCopy(copy);
            } finally {
                CloseGroup(numberKey);
                if (definition.Name != null) {
                    CloseGroup(definition.Name);
                }
            }

            if (definition.Number == 0) {
                _sb.Append("(?:").Append(body).Append(')');
                return;
            }

            _sb.Append("(?<").Append(definition.Name != null ? DuplicateGroupName(definition.Name, definition.Occurrence) : definition.Number.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('>');
            string levelKey = GroupKey(definition.Number, definition.Name);
            if (_state.LevelReferenced.Contains(levelKey)) {
                int level = GetLevelGroup(levelKey, depth);
                _state.DefinedLevelGroups.Add(level);
                _sb.Append("(?<").Append(level).Append('>').Append(body).Append(')');
            } else {
                _sb.Append(body);
            }
            _sb.Append(')');
        }

        private static bool IsGroupNumber(string/*!*/ text) {
            int i = (text.Length != 0 && text[0] == '-') ? 1 : 0;
            if (i == text.Length) {
                return false;
            }
            for (; i < text.Length; i++) {
                if (!Tokenizer.IsDecimalDigit(text[i])) {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// \N after a backslash is a backreference, an octal escape or plain text depending on the
        /// number and on how many groups have been opened. .NET decides differently from Ruby, so
        /// the choice has to be made here.
        /// </summary>
        private void ParseNumericEscape(int firstDigit) {
            if (firstDigit == '0') {
                // A leading zero always means an octal escape: (a)\01 matches "a\x01", not "aa".
                Back();
                AppendOctalEscape(ParseSingleByteCharacterEscape(Read()));
                return;
            }

            int start = _index - 1;
            int value = 0;
            _index = start;
            while (Tokenizer.IsDecimalDigit(Peek())) {
                if (value < 100000) {
                    value = value * 10 + (Read() - '0');
                } else {
                    Skip();
                }
            }
            int digitCount = _index - start;

            if (value > 1000) {
                // Onigmo gives up on a number this large and matches the digits as literal text.
                AppendEscaped(_sb, _rubyPattern.Substring(start, digitCount));
                return;
            }

            if (value <= _groupCount) {
                if (_hasNamedGroup) {
                    throw MakeError("numbered backref/call is not allowed. (use name)");
                }
                AppendBackreference(value, false);
                return;
            }

            if (value >= 10) {
                // Not a group that exists, and too long to be a forward reference: Ruby re-reads
                // the digits as an octal escape, so \10 is "\b".
                _index = start;
                AppendOctalEscape(ParseSingleByteCharacterEscape(Read()));
                return;
            }

            // A forward reference below 10. .NET accepts these as long as the group eventually
            // appears; it reports its own error if it does not.
            if (_hasNamedGroup) {
                throw MakeError("numbered backref/call is not allowed. (use name)");
            }
            AppendBackreference(value, false);
        }

        /// <summary>
        /// A backreference to a group that has not been closed yet - \1 inside (a\1?)+ - never
        /// matches in Onigmo, even when an earlier iteration captured the group; in .NET it would
        /// match that earlier capture.
        /// </summary>
        private void AppendBackreference(int number, bool bracketed) {
            _backrefCount++;
            if (IsOpenGroup("#" + number)) {
                _sb.Append("(?!)");
            } else {
                OpenBackreference();
                if (bracketed) {
                    _sb.Append("\\k<").Append(number).Append('>');
                } else {
                    _sb.Append('\\').Append(number);
                }
                CloseBackreference();
            }
        }

        /// <summary>
        /// Under /i a backreference is the one thing left to .NET's own case-insensitive
        /// comparison, which is close to Onigmo's (each character folded, same length) but for
        /// the pairs .NET does not know (see UnicodeCaseFolding).
        /// </summary>
        private void OpenBackreference() {
            if (_ignoreCase) {
                _sb.Append("(?i:");
            }
        }

        private void CloseBackreference() {
            if (_ignoreCase) {
                _sb.Append(')');
            }
        }

        // \k<n>
        // \k'n'
        // \k<-n>         
        // \k'-n'
        // \k<m+n>
        // \k<m-n>
        // \k'm+n'
        // \k'm-n'
        // \k<name>
        // \k'name'
        // \k<name+n>
        // \k<name-n>
        // \k'name+n'
        // \k'name-n'
        private void ParseBackreference() {
            Debug.Assert(_rubyPattern[_index - 1] == 'k');
            
            int terminator;
            int c = Read();
            if (c == '<') {
                terminator = '>';                
            } else if (c == '\'') {
                terminator = '\'';
            } else {
                throw MakeError("invalid back reference");
            }

            var reference = new StringBuilder();
            while (true) {
                c = Read();
                if (c == terminator) {
                    break;
                } else if (c == -1) {
                    throw MakeError("invalid group name");
                }
                reference.Append((char)c);
            }

            string name = reference.ToString();
            if (name.Length == 0) {
                throw MakeError("group name is empty");
            }

            // \k<0> and \k<-n> that reaches past the first group are rejected by ResolveGroupNumber.
            int number = ResolveGroupNumber(name);
            if (number >= 0) {
                if (_hasNamedGroup) {
                    throw MakeError("numbered backref/call is not allowed. (use name)");
                }
                AppendBackreference(number, true);
                return;
            }

            if (IsLevelSpecifier(name)) {
                ParseLevelBackreference(name);
                return;
            }

            _backrefCount++;
            int count;
            if (_groupNameCounts.TryGetValue(name, out count) && count > 1) {
                // a name several groups share refers to whichever of them has matched
                _sb.Append(_ignoreCase ? "(?i:" : "(?:");
                for (int i = count; i >= 1; i--) {
                    _sb.Append("\\k<").Append(DuplicateGroupName(name, i)).Append('>');
                    if (i > 1) {
                        _sb.Append('|');
                    }
                }
                _sb.Append(')');
                return;
            }

            if (IsOpenGroup(name)) {
                // see AppendBackreference
                _sb.Append("(?!)");
                return;
            }
            OpenBackreference();
            _sb.Append("\\k<").Append(name).Append('>');
            CloseBackreference();
        }

        /// <summary>
        /// \k<name+n> and \k<name-n> refer to what the group captured at the subexpression call
        /// level n above or below the reference's own (\k<name-0>: the same level). Each level
        /// of an expanded call is a separate copy, so a group referred to this way is wrapped,
        /// in every copy, in a hidden group of its own for that level (see OpenLevelGroup).
        /// </summary>
        private void ParseLevelBackreference(string/*!*/ reference) {
            int separator = Math.Max(reference.LastIndexOf('+'), reference.LastIndexOf('-'));
            string name = reference.Substring(0, separator);
            string levelText = reference.Substring(separator + 1);
            int offset = 0;
            bool valid = separator > 0 && levelText.Length > 0;
            foreach (char d in levelText) {
                if (!Tokenizer.IsDecimalDigit(d) || offset > 1000) {
                    valid = false;
                    break;
                }
                offset = offset * 10 + (d - '0');
            }

            string key = null;
            if (valid) {
                int number = IsGroupNumber(name) ? ResolveGroupNumber(name) : -1;
                if (number >= 0) {
                    if (_hasNamedGroup) {
                        throw MakeError("numbered backref/call is not allowed. (use name)");
                    }
                    key = "#" + number;
                } else if (_groupNameCounts.ContainsKey(name)) {
                    key = name;
                }
            }
            if (key == null) {
                throw MakeError("invalid group name <" + reference + ">");
            }

            _backrefCount++;
            _state.LevelReferenced.Add(key);
            int level = _callDepth + (reference[separator] == '+' ? offset : -offset);
            if (level < 0 || _state.Collecting) {
                _sb.Append("(?!)");
            } else {
                OpenBackreference();
                _sb.Append("\\k<").Append(GetLevelGroup(key, level)).Append('>');
                CloseBackreference();
            }
        }

        //
        // group_escape ::= 
        //     '\' '\'
        //   | '\' 'c' character
        //   | '\' 'C' '-' character
        //   | '\' 'M' '-' character
        //   | '\' 'M' '-' '\' 'C' '-' character
        //   | '\' 'p' '{' character_name '}'
        //   | '\' 'P' '{' character_name '}'
        //   | '\' 'x' hex_digit{1-2}
        //   | '\' 'u' hex_digit{4}
        //   | '\' octal{1-3}
        //   | '\' 'h'                                                 # hex digit
        //   | '\' 'H'                                                 # non-hex digit
        //   | '\' 's'                                                 # whitespace 
        //   | '\' 'S'                                                 # non-whitespace 
        //   | '\' 'w'                                                 # word character
        //   | '\' 'W'                                                 # non-word character
        //   | '\' 'd'                                                 # decimal digit 
        //   | '\' 'D'                                                 # non-decimal digit 
        //   | '\' 'b'                                                 # \u0008
        //   | '\' 't'                                                 # \u0009
        //   | '\' 'n'                                                 # \u000A
        //   | '\' 'v'                                                 # \u000B
        //   | '\' 'f'                                                 # \u000C
        //   | '\' other-character                                           
        //
        private int ParseSingleByteCharacterEscape(int escape) {
            bool hasControlModifier = false, hasMetaModifier = false;
            return ParseSingleByteCharacterEscape(escape, ref hasControlModifier, ref hasMetaModifier);
        }

        private int ParseSingleByteCharacterEscape(int escape, ref bool hasControlModifier, ref bool hasMetaModifier) {
            int c;
            switch (escape) {
                case -1: 
                    throw MakeError("too short escape sequence");

                case '\\': return '\\';
                case 'n': return '\n';
                case 't': return '\t';
                case 'r': return '\r';
                case 'f': return '\f';
                case 'v': return '\v';
                case 'a': return '\a';
                case 'e': return 27;
                case 'b': return '\b';
                
                case 'M':
                    if (!Read('-')) {
                        throw MakeError("too short meta escape");
                    }
                    if (hasMetaModifier) {
                        throw MakeError("duplicate meta escape");
                    }

                    hasMetaModifier = true;
                    c = Read();
                    if (c == -1) {
                        throw MakeError("too short escape sequence");
                    }
                    if (c == '\\') {
                        c = ParseSingleByteCharacterEscape(Read(), ref hasControlModifier, ref hasMetaModifier);
                    }
                    
                    return (c & 0xff) | 0x80;

                case 'C':
                    if (!Read('-')) {
                        throw MakeError("too short control escape");
                    }
                    goto case 'c';

                case 'c':
                    c = Read();
                    if (c == -1) {
                        throw MakeError("too short escape sequence");
                    }
                    if (hasControlModifier) {
                        throw MakeError("duplicate control escape");
                    }

                    hasControlModifier = true;
                    if (c == '\\') {
                        c = ParseSingleByteCharacterEscape(Read(), ref hasControlModifier, ref hasMetaModifier);
                    }
                    
                    return c & 0x9f;

                case 'x':
                    // hexa
                    c = Peek();
                    int d1 = Tokenizer.ToDigit(c);
                    if (d1 > 15) {
                        throw MakeError("invalid hex escape");
                    }
                    Skip();

                    c = Peek();
                    int d2 = Tokenizer.ToDigit(c);
                    if (d2 > 15) {
                        return d1;
                    }
                    Skip();

                    return (d1 << 4) | d2;
                
                default:
                    // octal
                    int o1 = Tokenizer.ToDigit(escape);
                    if (o1 > 7) {
                        return -1;
                    }

                    int o2 = Tokenizer.ToDigit(Peek());
                    if (o2 > 7) {
                        return o1;
                    }
                    Skip();

                    int o3 = Tokenizer.ToDigit(Peek());
                    if (o3 > 7) {
                        return (o1 << 3) | o2;
                    }
                    Skip();

                    return (o1 << 6) | (o2 << 3) | o3;
            }
        }

        private CharacterSet/*!*/ ParseCharacterEscape(int escape) {
            int result = ParseSingleByteCharacterEscape(escape);
            if (result != -1) {
                return CharacterSet.MakeCharacter(result, Escape(result));
            }
                    
            switch (escape) {
                case 'h':
                case 'H': 
                    // [0-9a-fA-F] whatever the mode
                    var hex = CharacterSet.MakeSet(_asciiHexDigit, "a-fA-F0-9");
                    return (escape == 'h') ? hex : hex.Complement();
                    
                case 'p':
                case 'P':
                    return ParseCharacterCategoryName(escape);

                // \w, \d and \s are ASCII only in Ruby unless (?u) is in effect, where .NET's
                // \w, \d and \s are always Unicode aware.
                case 's':
                    return MakeAsciiAware("space", _asciiSpace, "\u0020\u0009-\u000d", true);

                case 'S':
                    return MakeAsciiAware("space", _asciiSpace, "\u0020\u0009-\u000d", false);

                case 'd':
                    return MakeAsciiAware("digit", _asciiDigit, "0-9", true);

                case 'D':
                    return MakeAsciiAware("digit", _asciiDigit, "0-9", false);

                case 'w':
                    return MakeAsciiAware("word", _asciiWord, "a-zA-Z0-9_", true);

                case 'W':
                    return MakeAsciiAware("word", _asciiWord, "a-zA-Z0-9_", false);

                default:
                    // ignore backslash unless needed
                    if (escape >= 0xd800 && escape <= 0xdbff && Peek() >= 0xdc00 && Peek() <= 0xdfff) {
                        return MakeCodePointSet(Char.ConvertToUtf32((char)escape, (char)Read()));
                    }
                    return CharacterSet.MakeCharacter(escape, Escape(escape));
            }
        }

        // Set when the entity just emitted is a class loop body that needs CharacterSet.LoopEndGuard
        // after its quantifier.
        private bool _loopGuardPending;

        /// <summary>
        /// '.': .NET's own unless the subject holds surrogate pairs. Then a lone '.' is a pair or
        /// any BMP character but a surrogate - so it can neither match half a pair nor, when
        /// something after it fails, backtrack to half a pair. In a * or + loop '.' stays as it
        /// is, a one-class loop that takes both halves of a pair as two iterations, with the loop
        /// guard after it so that it cannot stop between them - the same trick as [^"]* (see
        /// AppendCharacterSet), and what keeps .* the fast loop it is.
        /// </summary>
        private void AppendAnyCharacter() {
            if (!_state.AstralSafe) {
                Append('.');
                return;
            }

            int next = Peek();
            if (next == '*' || next == '+') {
                Append('.');
                _loopGuardPending = true;
            } else if (_dotAll == true) {
                _sb.Append("(?:[\\ud800-\\udbff][\\udc00-\\udfff]|[^\\ud800-\\udfff])");
            } else if (_dotAll == false) {
                _sb.Append("(?:[\\ud800-\\udbff][\\udc00-\\udfff]|[^\\n\\ud800-\\udfff])");
            } else {
                _sb.Append("(?:[\\ud800-\\udbff][\\udc00-\\udfff]|(?![\\ud800-\\udfff]).)");
            }
        }

        /// <summary>
        /// Emits a character set as a pattern entity. A set holding every non-BMP character that
        /// a * or + follows is emitted as one class (CharacterSet.AppendLoopBodyTo), for speed.
        /// </summary>
        private void AppendCharacterSet(CharacterSet/*!*/ set, bool parenthesize) {
            int next = Peek();
            if ((next == '*' || next == '+') && set.HasAllAstral) {
                set.AppendLoopBodyTo(_sb);
                _loopGuardPending = true;
            } else {
                set.AppendTo(_sb, parenthesize);
            }
        }

        private static readonly int[] _latin1WordQuirk = new int[] { 0xb2, 0xb3, 0xb9, 0xb9, 0xbc, 0xbe };
        private static readonly int[] _asciiHexDigit = new int[] { '0', '9', 'A', 'F', 'a', 'f' };
        private static readonly int[] _asciiSpace = new int[] { 0x09, 0x0d, 0x20, 0x20 };
        private static readonly int[] _asciiDigit = new int[] { '0', '9' };
        private static readonly int[] _asciiWord = new int[] { '0', '9', 'A', 'Z', '_', '_', 'a', 'z' };

        /// <summary>
        /// \s, \d and \w: ASCII only in Ruby unless (?u) is in effect, where they are Onigmo's
        /// Space, Digit and Word properties.
        /// </summary>
        private CharacterSet/*!*/ MakeAsciiAware(string/*!*/ property, int[]/*!*/ ascii, string/*!*/ asciiText, bool positive) {
            if (_characterClassMode == CharacterClassMode.Unicode) {
                return CharacterSet.MakeProperty(UnicodeProperties.Find(property), positive);
            }
            var result = CharacterSet.MakeSet(ascii, asciiText);
            return positive ? result : result.Complement();
        }

        #endregion

        #region Unicode Codepoints

        // Peeks exactly 4 hexadecimal characters (\uFFFF).
        private int ParseUnicodeEscape() {
            int d4 = Tokenizer.ToDigit(Read());
            int d3 = Tokenizer.ToDigit(Read());
            int d2 = Tokenizer.ToDigit(Read());
            int d1 = Tokenizer.ToDigit(Read());

            if (d1 >= 16 || d2 >= 16 || d3 >= 16 || d4 >= 16) {
                throw MakeError("invalid Unicode escape");
            }

            int codepoint = (d4 << 12) | (d3 << 8) | (d2 << 4) | d1;
            if (codepoint >= 0xd800 && codepoint <= 0xdfff) {
                throw MakeError("invalid Unicode range");
            }
            return codepoint;
        }

        private IEnumerable<int>/*!*/ ParseUnicodeEscapeList() {
            Skip('{');
            while (true) {
                int codepoint = ParseUnicodeCodePoint();
                int c = Read();
                yield return codepoint;
                if (c == '}') {
                    break;
                }
                if (c != ' ') {
                    throw MakeError("invalid Unicode list");
                }
            }
        }

        // Parses [0-9A-F]{1,6}
        private int ParseUnicodeCodePoint() {
            int codepoint = 0;
            int i = 0;
            while (true) {
                int digit = Tokenizer.ToDigit(Peek());
                if (digit >= 16) {
                    break;
                }

                if (i < 7) {
                    codepoint = (codepoint << 4) | digit;
                }

                i++;
                Skip();
            }

            if (i == 0) {
                throw MakeError("invalid Unicode list");
            }

            // \u{} takes at most six hexadecimal digits; more is a range error even when the
            // leading digits are zeros, which is what MRI reports for \u{0ffffff}.
            if (i > 6) {
                throw MakeError("invalid Unicode range");
            }

            return codepoint;
        }

        private string/*!*/ UnicodeCodePointToString(int codepoint) {
            var sb = new StringBuilder(2);
            AppendUnicodeCodePoint(sb, codepoint);
            return sb.ToString();
        }

        /// <summary>
        /// A character-class member for a single codepoint. Non-BMP codepoints cannot be class
        /// members in .NET (see CharacterSet._astral), so they get their own representation.
        /// </summary>
        private CharacterSet/*!*/ MakeCodePointSet(int codepoint) {
            if (codepoint >= 0xd800 && codepoint <= 0xdfff || codepoint > 0x10ffff) {
                throw MakeError("invalid Unicode range");
            }
            return CharacterSet.MakeCharacter(codepoint, (codepoint >= 0x10000) ? null : UnicodeCodePointToString(codepoint));
        }

        private void AppendUnicodeCodePoint(StringBuilder/*!*/ builder, int codepoint) {
            if (codepoint >= 0xd800 && codepoint <= 0xdfff || codepoint > 0x10ffff) {
                throw MakeError("invalid Unicode range");
            } else if (codepoint < 0x10000) {
                AppendEscaped(builder, codepoint);
            } else {
                codepoint -= 0x10000;
                builder.Append((char)((codepoint / 0x400) + 0xd800));
                builder.Append((char)((codepoint % 0x400) + 0xdc00));
            }
        }

        #endregion

        #region Chracter Groups

        // A character class: its members as code point ranges, so that union, intersection,
        // subtraction and negation are exact - over the whole of Unicode, non-BMP members included.
        //
        // .NET's Regex matches UTF-16 code units, so a non-BMP code point cannot be a member of a
        // .NET character class: [\uD83E\uDD8A] would match either surrogate half on its own. A
        // class with such members is emitted as (?:[bmp members]|<surrogate pairs>), the pairs
        // grouped by leading surrogate, and a BMP class never matches a lone surrogate. The one
        // exception is a * or + loop over a class that holds *every* non-BMP code point - [^"]*,
        // \W+ - which stays a single .NET class loop that takes in the surrogate block, so that
        // the common negated classes are as fast as they were (see AppendLoopBodyTo).
        private sealed class CharacterSet {
            public static readonly CharacterSet Empty = new CharacterSet(CodePointRanges.Empty, false, "", -1, -1);

            private static readonly int[] BmpRange = CodePointRanges.Single(0, 0xffff);
            private static readonly int[] AstralRange = CodePointRanges.Single(0x10000, CodePointRanges.MaxCodePoint);
            private static readonly int[] SurrogateRange = CodePointRanges.Single(0xd800, 0xdfff);

            private const string SurrogateBlock = "\\ud800-\\udfff";
            private const string AnySurrogatePair = "[\\ud800-\\udbff][\\udc00-\\udfff]";

            // The members are _ranges, or every code point but those when _negated. Keeping the
            // complement symbolic lets a negated class be emitted as [\0-\uffff-[...]], which
            // .NET's IgnoreCase folds the way Onigmo does: /[^a]/i does not match "A".
            private readonly int[]/*!*/ _ranges;
            private readonly bool _negated;

            // The body of a .NET character class for _ranges, spelled as the pattern wrote it,
            // while the set is nothing but a union of BMP characters and ranges; null once it is
            // anything else. Keeps the translation of ordinary classes - [a-zA-Z\d_] - as it was.
            private readonly string _text;

            // The code point, if the set was written as a single character (it may bound a range).
            private readonly int _singleCodepoint;

            // The property table the set is (or is the complement of), for the rendering cache.
            private readonly int _table;

            private string _rendered;

            private CharacterSet(int[]/*!*/ ranges, bool negated, string text, int singleCodepoint, int table) {
                _ranges = ranges;
                _negated = negated;
                _text = text;
                _singleCodepoint = singleCodepoint;
                _table = table;
            }

            private CharacterSet(int[]/*!*/ ranges, bool negated)
                : this(ranges, negated, null, -1, -1) {
            }

            /// <summary>A single character; <paramref name="text"/> is its class-body spelling, null for a non-BMP one.</summary>
            internal static CharacterSet/*!*/ MakeCharacter(int codepoint, string text) {
                Debug.Assert((codepoint < 0x10000) == (text != null));
                return new CharacterSet(CodePointRanges.Single(codepoint, codepoint), false, text, codepoint, -1);
            }

            internal static CharacterSet/*!*/ MakeRange(int low, int high, string text) {
                return new CharacterSet(CodePointRanges.Single(low, high), false, text, -1, -1);
            }

            /// <summary>A set of explicit members; <paramref name="text"/> spells the BMP ones, if they all are.</summary>
            internal static CharacterSet/*!*/ MakeSet(int[]/*!*/ ranges, string text) {
                return new CharacterSet(ranges, false, text, -1, -1);
            }

            /// <summary>An Onigmo character property (see UnicodeProperties), or its complement.</summary>
            internal static CharacterSet/*!*/ MakeProperty(int table, bool positive) {
                return new CharacterSet(UnicodeProperties.GetRanges(table), !positive, null, -1, table);
            }

            internal bool IsSingleCharacter {
                get { return _singleCodepoint >= 0; }
            }

            internal int SingleCodepoint {
                get { return _singleCodepoint; }
            }

            /// <summary>The class-body spelling of a BMP single character.</summary>
            internal string Text {
                get { return _text; }
            }

            public bool IsEmpty {
                get { return !_negated && _ranges.Length == 0; }
            }

            /// <summary>The members, a complement spelled out as ranges.</summary>
            internal int[]/*!*/ GetMembers() {
                return _negated ? CodePointRanges.Complement(_ranges) : _ranges;
            }

            /// <summary>The property table the set is, or is the complement of; -1 for any other set.</summary>
            internal int Table {
                get { return _table; }
            }

            internal bool IsNegated {
                get { return _negated; }
            }

            internal CharacterSet/*!*/ Complement() {
                return new CharacterSet(_ranges, !_negated, _text, -1, _table);
            }

            internal CharacterSet/*!*/ Union(CharacterSet/*!*/ set) {
                if (ReferenceEquals(this, Empty)) {
                    return set;
                } else if (ReferenceEquals(set, Empty)) {
                    return this;
                }

                if (!_negated && !set._negated) {
                    return new CharacterSet(CodePointRanges.Union(_ranges, set._ranges), false,
                        (_text != null && set._text != null) ? _text + set._text : null, -1, -1);
                } else if (_negated && set._negated) {
                    // ^A or ^B == ^(A and B)
                    return new CharacterSet(CodePointRanges.Intersect(_ranges, set._ranges), true);
                } else if (_negated) {
                    // ^A or B == ^(A \ B)
                    return new CharacterSet(CodePointRanges.Subtract(_ranges, set._ranges), true);
                } else {
                    return set.Union(this);
                }
            }

            internal CharacterSet/*!*/ Intersect(CharacterSet/*!*/ set) {
                if (!_negated && !set._negated) {
                    return new CharacterSet(CodePointRanges.Intersect(_ranges, set._ranges), false);
                } else if (_negated && set._negated) {
                    // ^A and ^B == ^(A or B)
                    return new CharacterSet(CodePointRanges.Union(_ranges, set._ranges), true);
                } else if (set._negated) {
                    // A and ^B == A \ B
                    return new CharacterSet(CodePointRanges.Subtract(_ranges, set._ranges), false);
                } else {
                    return set.Intersect(this);
                }
            }

            internal CharacterSet/*!*/ Subtract(CharacterSet/*!*/ set) {
                return Intersect(set.Complement());
            }

            private static bool HasAstral(int[]/*!*/ ranges) {
                return ranges.Length != 0 && ranges[ranges.Length - 1] >= 0x10000;
            }

            /// <summary>
            /// The class body as written. A body that starts with '^' would be read as a negation,
            /// so a leading '^' is escaped: Ruby's /[^^]/ ("anything but a caret") went through
            /// as [\0-\uffff-[^]] without this.
            /// </summary>
            private void AppendText(StringBuilder/*!*/ sb) {
                if (_text.Length != 0 && _text[0] == '^') {
                    sb.Append("\\^").Append(_text, 1, _text.Length - 1);
                } else {
                    sb.Append(_text);
                }
            }

            /// <summary>
            /// Whether every non-BMP code point is a member - [^a], \W, \P{ASCII} - so that a
            /// loop over the set can be emitted as a single .NET class (see AppendLoopBodyTo).
            /// </summary>
            internal bool HasAllAstral {
                get {
                    int[] astral = CodePointRanges.Intersect(_ranges, AstralRange);
                    return _negated
                        ? astral.Length == 0
                        : astral.Length == 2 && astral[0] == 0x10000 && astral[1] == CodePointRanges.MaxCodePoint;
                }
            }

            /// <summary>
            /// The body of a * or + loop over a set that HasAllAstral, as one .NET class that takes
            /// in the whole surrogate block: a non-BMP character is then matched as two iterations.
            /// That is what keeps [^"]* a class loop - the surrogate-pair alternation AppendTo emits
            /// makes it several times slower - and it is exact as long as the loop never stops
            /// between the two halves of a pair, which the caller ensures by following the loop
            /// with LoopEndGuard. (A greedy loop over such a class cannot stop there on its own:
            /// the class has both halves.)
            /// </summary>
            internal void AppendLoopBodyTo(StringBuilder/*!*/ sb) {
                Debug.Assert(HasAllAstral);
                if (_text != null && _negated) {
                    sb.Append("[\0-\uffff");
                    if (_ranges.Length != 0) {
                        sb.Append("-[");
                        AppendText(sb);
                        sb.Append(']');
                    }
                    sb.Append(']');
                    return;
                }

                int[] bmp = CodePointRanges.Intersect(_ranges, BmpRange);
                if (_negated) {
                    bmp = CodePointRanges.Subtract(bmp, SurrogateRange);
                    sb.Append("[\0-\uffff");
                    if (bmp.Length != 0) {
                        sb.Append("-[");
                        AppendClassBody(sb, bmp);
                        sb.Append(']');
                    }
                    sb.Append(']');
                } else {
                    sb.Append('[');
                    AppendClassBody(sb, CodePointRanges.Union(bmp, SurrogateRange));
                    sb.Append(']');
                }
            }

            /// <summary>Follows a loop emitted by AppendLoopBodyTo: it may not end after a leading surrogate.</summary>
            internal const string LoopEndGuard = "(?<![\\ud800-\\udbff])";

            public StringBuilder/*!*/ AppendTo(StringBuilder/*!*/ sb, bool parenthesize) {
                if (_text != null && !HasAstral(_ranges)) {
                    if (_negated) {
                        // Any BMP character outside the class - but never a lone surrogate, which
                        // would be half of a character - or any non-BMP character, as a whole.
                        sb.Append("(?:[\0-\uffff-[");
                        AppendText(sb);
                        sb.Append(SurrogateBlock).Append("]]|").Append(AnySurrogatePair).Append(')');
                    } else if (_ranges.Length == 0) {
                        sb.Append("[a-[a]]");
                    } else if (IsSingleCharacter && !parenthesize) {
                        // Outside a class a bare '^' is the anchor, so it is escaped here too.
                        AppendText(sb);
                    } else {
                        sb.Append('[');
                        AppendText(sb);
                        sb.Append(']');
                    }
                    return sb;
                }

                if (_rendered == null) {
                    _rendered = (_table >= 0) ? GetCachedRendering(_table, _negated) : Render(_ranges, _negated);
                }
                return sb.Append(_rendered);
            }

            // Renderings of the bare properties, which are large and asked for again and again
            // (every Regexp.new of a pattern that uses one): per table, positive and negated.
            private static readonly Dictionary<int, string> _renderings = new Dictionary<int, string>();

            private static string/*!*/ GetCachedRendering(int table, bool negated) {
                int key = table * 2 + (negated ? 1 : 0);
                lock (_renderings) {
                    string result;
                    if (_renderings.TryGetValue(key, out result)) {
                        return result;
                    }
                }
                string rendered = Render(UnicodeProperties.GetRanges(table), negated);
                lock (_renderings) {
                    _renderings[key] = rendered;
                }
                return rendered;
            }

            private static string/*!*/ Render(int[]/*!*/ ranges, bool negated) {
                int[] bmp = CodePointRanges.Intersect(ranges, BmpRange);
                int[] astral = CodePointRanges.Intersect(ranges, AstralRange);
                var sb = new StringBuilder();

                if (negated) {
                    // The members are the code points *not* in ranges: the BMP ones as the
                    // complement of a class that also takes out the surrogate block (a lone
                    // surrogate would be half of a character), then the non-BMP ones.
                    bmp = CodePointRanges.Union(bmp, SurrogateRange);
                    astral = CodePointRanges.Subtract(AstralRange, astral);

                    if (astral.Length != 0) {
                        sb.Append("(?:");
                    }
                    sb.Append("[\0-\uffff-[");
                    AppendClassBody(sb, bmp);
                    sb.Append("]]");
                    if (astral.Length != 0) {
                        sb.Append('|');
                        AppendSurrogatePairs(sb, astral);
                        sb.Append(')');
                    }
                    return sb.ToString();
                }

                bmp = CodePointRanges.Subtract(bmp, SurrogateRange);
                if (astral.Length == 0) {
                    if (bmp.Length == 0) {
                        return "[a-[a]]";
                    }
                    sb.Append('[');
                    AppendClassBody(sb, bmp);
                    return sb.Append(']').ToString();
                }

                sb.Append("(?:");
                if (bmp.Length != 0) {
                    sb.Append('[');
                    AppendClassBody(sb, bmp);
                    sb.Append("]|");
                }
                AppendSurrogatePairs(sb, astral);
                return sb.Append(')').ToString();
            }

            private static void AppendClassBody(StringBuilder/*!*/ sb, int[]/*!*/ ranges) {
                for (int i = 0; i < ranges.Length; i += 2) {
                    AppendClassCharacter(sb, ranges[i]);
                    if (ranges[i + 1] != ranges[i]) {
                        if (ranges[i + 1] > ranges[i] + 1) {
                            sb.Append('-');
                        }
                        AppendClassCharacter(sb, ranges[i + 1]);
                    }
                }
            }

            private static void AppendClassCharacter(StringBuilder/*!*/ sb, int c) {
                if (c >= '0' && c <= '9' || c >= 'A' && c <= 'Z' || c >= 'a' && c <= 'z') {
                    sb.Append((char)c);
                } else {
                    sb.Append("\\u").Append(c.ToString("x4"));
                }
            }

            private static string/*!*/ Unit(int c) {
                return "\\u" + c.ToString("x4");
            }

            /// <summary>
            /// Non-BMP ranges as an alternation of surrogate pairs: [leading][trailing] per set of
            /// leading surrogates that share the same trailing ones. The branches begin with
            /// disjoint leading surrogates, so at most one of them gets past its first code unit.
            /// </summary>
            private static void AppendSurrogatePairs(StringBuilder/*!*/ sb, int[]/*!*/ ranges) {
                // trailing-surrogate ranges (0..0x3ff) per leading surrogate (0..0x3ff)
                var trails = new List<int>[0x400];
                for (int i = 0; i < ranges.Length; i += 2) {
                    int low = ranges[i] - 0x10000, high = ranges[i + 1] - 0x10000;
                    for (int lead = low >> 10; lead <= high >> 10; lead++) {
                        int from = (lead == low >> 10) ? low & 0x3ff : 0;
                        int to = (lead == high >> 10) ? high & 0x3ff : 0x3ff;
                        var list = trails[lead] ?? (trails[lead] = new List<int>());
                        list.Add(from);
                        list.Add(to);
                    }
                }

                // group the leading surrogates by their trailing class, in order of first appearance
                var order = new List<string>();
                var leads = new Dictionary<string, List<int>>();
                for (int lead = 0; lead < 0x400; lead++) {
                    if (trails[lead] == null) {
                        continue;
                    }
                    var trail = new StringBuilder();
                    var list = trails[lead];
                    for (int i = 0; i < list.Count; i += 2) {
                        trail.Append(Unit(0xdc00 + list[i]));
                        if (list[i + 1] != list[i]) {
                            if (list[i + 1] > list[i] + 1) {
                                trail.Append('-');
                            }
                            trail.Append(Unit(0xdc00 + list[i + 1]));
                        }
                    }
                    string key = (list.Count == 2 && list[0] == list[1]) ? trail.ToString() : "[" + trail + "]";
                    List<int> leadList;
                    if (!leads.TryGetValue(key, out leadList)) {
                        leads[key] = leadList = new List<int>();
                        order.Add(key);
                    }
                    leadList.Add(lead);
                }

                for (int k = 0; k < order.Count; k++) {
                    if (k > 0) {
                        sb.Append('|');
                    }
                    var leadList = leads[order[k]];
                    if (leadList.Count == 1) {
                        sb.Append(Unit(0xd800 + leadList[0]));
                    } else {
                        sb.Append('[');
                        for (int i = 0; i < leadList.Count; ) {
                            int j = i;
                            while (j + 1 < leadList.Count && leadList[j + 1] == leadList[j] + 1) {
                                j++;
                            }
                            sb.Append(Unit(0xd800 + leadList[i]));
                            if (j > i) {
                                if (j > i + 1) {
                                    sb.Append('-');
                                }
                                sb.Append(Unit(0xd800 + leadList[j]));
                            }
                            i = j + 1;
                        }
                        sb.Append(']');
                    }
                    sb.Append(order[k]);
                }
            }

            public override string/*!*/ ToString() {
                return IsEmpty ? String.Empty : AppendTo(new StringBuilder(), false).ToString();
            }
        }

        //
        // group ::= '[' negation_opt intersection ']'
        //
        // negation_opt ::= '^' | <empty>
        //
        // While /i is in effect <paramref name="asc"/> is the class's companion that Onigmo's
        // case folding consults (asc_cc in regparse.c parse_char_class): the same members, but
        // for \w, \p{ASCII}, [[:word:]], [[:ascii:]] and - under (?a) - the POSIX brackets, which
        // it leaves out. Folding adds the other case of a member only when the two are both
        // ASCII or both not, or the member is also in asc: [a-z]/i matches KELVIN SIGN, but
        // [[:ascii:]]/i and (?a)[[:alpha:]]/i do not. Null otherwise.
        //
        private CharacterSet/*!*/ ParseCharacterGroup(bool nested, out bool posixClass, out CharacterSet asc) {
            Debug.Assert(_rubyPattern[_index - 1] == '[');

            // a nested [:alnum:] is taken care of by ParseClassTerm
            posixClass = false;

            bool negated;
            CharacterSet result;
            ParseCharacterGroupBody(out negated, out result, out asc);
            if (negated) {
                result = result.Complement();
                if (asc != null) {
                    asc = asc.Complement();
                }
            }
            return result;
        }

        /// <summary>
        /// The part of a class after its '[': whether it is negated, and its members before the
        /// negation - Onigmo negates after case folding - with their companion for case folding.
        /// </summary>
        private void ParseCharacterGroupBody(out bool negated, out CharacterSet body, out CharacterSet asc) {
            negated = Read('^');
            if (Peek() == ']' && _rubyPattern.IndexOf(']', _index + 1) >= 0) {
                // []a] and [^]a]: a ']' first is a member when another follows anywhere after it
                // (regparse.c code_exist_check, which in effect sees escaped ones too)
                Warn("character class has ']' without escape", false);
                _literalCloseBracket = true;
            }
            body = ParseCharacterGroupIntersections(out asc);
            Debug.Assert(Peek() == -1 || Peek() == ']');
            Read(']');
        }

        // set when the ']' about to be read is a member of the class, not its end
        private bool _literalCloseBracket;

        // 
        // intersection ::= intersection '&' '&' union
        //                | union
        // 
        private CharacterSet/*!*/ ParseCharacterGroupIntersections(out CharacterSet asc) {
            CharacterSet result = null;
            asc = null;
            int c;
            while ((c = Peek()) != -1 && (c != ']' || _literalCloseBracket)) {
                // eats &&
                CharacterSet setAsc;
                var set = ParseCharacterGroupUnion(out setAsc, result != null);

                // result = result and set
                if (setAsc != null) {
                    asc = (result != null) ? asc.Intersect(setAsc) : setAsc;
                }
                result = (result != null) ? result.Intersect(set) : set;
            }

            if (result == null) {
                throw MakeError((c == -1) ? "premature end of char-class" : "empty char-class");
            }

            return result;
        }

        /// <summary>What a term of a class is, as far as ranges and duplicate warnings go.</summary>
        private enum ClassTerm {
            // a character: [a], [\n], [\u3042]
            Value,
            // \w \d \s \h and their negations, \p{...}, [:alpha:]
            Type,
            // the same, but one Onigmo adds as an ASCII-only work class (see TrackClassMember)
            AsciiRangeType,
            // [[a-z]]
            Nested,
        }

        //
        // union ::= union term
        //         | term
        //
        // term ::= escape
        //        | group
        //        | posix_character_class
        //        | character '-' character
        //        | character
        //
        // posix_character_class ::= '[' negation_opt ':' posix_character_class_name ':' ']' 
        //
        // <paramref name="afterAnd"/>: the union follows a '&&'.
        //
        private CharacterSet ParseCharacterGroupUnion(out CharacterSet asc, bool afterAnd) {
            CharacterSet result = CharacterSet.Empty;
            asc = _ignoreCase ? CharacterSet.Empty : null;

            // \u{1 2 3} produces multiple characters, the first and the last might be range bounds:
            IEnumerator<int> codepoints = null;

            // What Onigmo's parse_char_class has added to this operand so far, for its duplicate
            // warning; and the character it has read but not yet added (it adds a character when
            // the next term comes, as that might make it the start of a range).
            var tracker = new ClassTracker();

            // whether the last term was a range (Onigmo's CCS_COMPLETE): a '-' after it is a
            // member, with a warning unless the class ends there
            bool afterRange = false;
            bool atStart = true;

            while (true) {
                if (codepoints == null && Peek() == '-' && (atStart || afterRange)) {
                    int next = Peek(1);
                    if (atStart) {
                        // [-a] is fine, [--a] and [a&&-b] are not
                        if (next == '-' || afterAnd) {
                            Warn("character class has '-' without escape", false);
                        }
                    } else if (next != ']') {
                        // [a-b-c] and [a-b-&&c], but not [a-b-]
                        Warn("character class has '-' without escape", false);
                    }
                }
                atStart = false;

                bool mayStartRange;
                CharacterSet setAsc;
                ClassTerm kind;
                var set = ParseCharacter(ref codepoints, out mayStartRange, out setAsc, out kind);
                if (set == null) {
                    break;
                }
                afterRange = false;

                if (codepoints == null && Read('-')) {
                    // A '-' straight after a nested character class is a literal member of the
                    // outer class, not the start of a range - MRI reads [[[:alnum:]]-_.], which is
                    // kramdown's autolink pattern, as alnum plus '-', '_' and '.'. (A '-' after
                    // \p{...} is an error there, and still is below: mayStartRange is false only
                    // for the nested-class case.)
                    var dash = CharacterSet.MakeCharacter('-', @"\-");
                    if (!mayStartRange) {
                        TrackClassMember(tracker, set, kind);
                        TrackClassMember(tracker, dash, ClassTerm.Value);
                        result = result.Union(set).Union(dash);
                        if (asc != null) {
                            asc = asc.Union(setAsc).Union(dash);
                        }
                        continue;
                    }

                    // [a-]
                    // [a-&&b]
                    if (codepoints == null && Peek() == '-' && kind == ClassTerm.Value) {
                        // [!--x]: the range ends at '-' ([\w--] is an error before it gets here)
                        Warn("character class has '-' without escape", false);
                    }
                    bool mayEndRange;
                    CharacterSet rangeEndAsc;
                    ClassTerm endKind;
                    var rangeEnd = ParseCharacter(ref codepoints, out mayEndRange, out rangeEndAsc, out endKind);
                    if (rangeEnd == null) {
                        if (Peek() != ']') {
                            // the '&&' has been read
                            Warn("character class has '-' without escape", false);
                        }
                        TrackClassMember(tracker, set, kind);
                        TrackClassMember(tracker, dash, ClassTerm.Value);
                        result = result.Union(set).Union(dash);
                        if (asc != null) {
                            asc = asc.Union(setAsc).Union(dash);
                        }
                        break;
                    }

                    // [a-b]-z
                    // \p{L}-z
                    if (!mayStartRange || !set.IsSingleCharacter) {
                        throw MakeError("unmatched range specifier in char-class");
                    }

                    // a-[a-z]
                    // a-\p{L}
                    if (!mayEndRange || !rangeEnd.IsSingleCharacter) {
                        throw MakeError("char-class value at end of range");
                    }

                    int low = set.SingleCodepoint, high = rangeEnd.SingleCodepoint;
                    if (low > high) {
                        throw MakeError("empty range in char class");
                    }

                    // A range reaching past U+FFFF has non-BMP members, which CharacterSet emits
                    // as surrogate pairs. ActionView's token pattern is one of these:
                    // [0-9A-Za-z_ and U+0080 to U+10FFFF, then '-'].
                    set = CharacterSet.MakeRange(low, high, (high < 0x10000) ? set.Text + "-" + rangeEnd.Text : null);
                    setAsc = set;
                    // the character before it is added now, the range right away
                    TrackClassMember(tracker, null, ClassTerm.Value);
                    TrackRange(tracker, set);
                    afterRange = true;
                } else {
                    TrackClassMember(tracker, set, kind);
                }

                result = result.Union(set);
                if (asc != null) {
                    asc = asc.Union(setAsc);
                }
            }
            TrackClassMember(tracker, null, ClassTerm.Value);
            return result;
        }

        private sealed class ClassTracker {
            public int[] Members = CodePointRanges.Empty;
            public CharacterSet Pending;
        }

        private static readonly int[] _nonAsciiRange = new int[] { 0x80, CodePointRanges.MaxCodePoint };

        /// <summary>
        /// Follows what Onigmo's parse_char_class adds to a class operand, for its warning
        /// "character class has duplicated range" (regparse.c CC_DUP_WARN, -w only, once per
        /// pattern): a member added again, except where the class is merged by or_cclass - a
        /// nested class, or \w \d \s \h and (?a)'s POSIX brackets, which it builds on the side -
        /// whose ASCII part is a bitset merged unchecked. A pattern all ASCII is US-ASCII to
        /// CRuby, a single-byte encoding: all of it is bitset there, and those two never warn.
        /// A character is added when the term after it comes (<paramref name="set"/> null: the
        /// end of the operand, or a range it started); <paramref name="set"/> is the next term.
        /// </summary>
        private void TrackClassMember(ClassTracker/*!*/ tracker, CharacterSet set, ClassTerm kind) {
            if (_duplicatedRangeWarned) {
                // given once per pattern: nothing left to follow
                return;
            }
            if (set != null && kind != ClassTerm.Value) {
                // a type is added before the pending character, a nested class leaves it pending
                int[] members = set.GetMembers();
                if (kind == ClassTerm.Type || kind == ClassTerm.AsciiRangeType && !_state.MultiByte) {
                    CheckDuplicate(tracker, members);
                } else if (_state.MultiByte) {
                    // merged by or_cclass: only the part that is not in the bitset is checked
                    CheckDuplicate(tracker, CodePointRanges.Intersect(members, _nonAsciiRange));
                }
                tracker.Members = CodePointRanges.Union(tracker.Members, members);
                if (kind == ClassTerm.Nested) {
                    return;
                }
            }

            if (tracker.Pending != null) {
                int[] members = tracker.Pending.GetMembers();
                CheckDuplicate(tracker, members);
                tracker.Members = CodePointRanges.Union(tracker.Members, members);
                tracker.Pending = null;
            }
            if (set != null && kind == ClassTerm.Value) {
                tracker.Pending = set;
            }
        }

        private void TrackRange(ClassTracker/*!*/ tracker, CharacterSet/*!*/ range) {
            if (_duplicatedRangeWarned) {
                return;
            }
            // the range's start was the pending character, now part of the range
            int[] members = range.GetMembers();
            CheckDuplicate(tracker, members);
            tracker.Members = CodePointRanges.Union(tracker.Members, members);
        }

        private void CheckDuplicate(ClassTracker/*!*/ tracker, int[]/*!*/ members) {
            if (_duplicatedRangeWarned || tracker.Members.Length == 0 || members.Length == 0) {
                return;
            }
            int[] overlap = CodePointRanges.Intersect(tracker.Members, members);
            if (!_state.MultiByte) {
                // US-ASCII: what the bitset holds
                overlap = CodePointRanges.Intersect(overlap, _asciiRange);
            }
            if (overlap.Length != 0) {
                _duplicatedRangeWarned = true;
                Warn("character class has duplicated range", true);
            }
        }

        /// <summary>
        /// One term of a class; while /i is in effect <paramref name="asc"/> is the term's part of
        /// the class's companion for case folding (see ParseCharacterGroup), else null.
        /// </summary>
        private CharacterSet ParseCharacter(ref IEnumerator<int> codepoints, out bool mayStartRange, out CharacterSet asc, out ClassTerm kind) {
            asc = null;
            var result = ParseClassTerm(ref codepoints, out mayStartRange, ref asc, out kind);
            if (_ignoreCase && asc == null) {
                asc = result;
            }
            return result;
        }

        private CharacterSet ParseClassTerm(ref IEnumerator<int> codepoints, out bool mayStartRange, ref CharacterSet asc, out ClassTerm kind) {
            kind = ClassTerm.Value;
            if (codepoints != null) {
                mayStartRange = true;
                int current = codepoints.Current;
                if (!codepoints.MoveNext()) {
                    codepoints = null;
                }
                return MakeCodePointSet(current);
            }

            int c;
            switch (c = Read()) {
                case -1:
                    throw MakeError("premature end of char-class");

                case ']':
                    if (_literalCloseBracket) {
                        _literalCloseBracket = false;
                        mayStartRange = true;
                        return CharacterSet.MakeCharacter(']', @"\]");
                    }
                    Back();
                    mayStartRange = false;
                    return null;

                case '&':
                    if (Read('&')) {
                        mayStartRange = false;
                        return null;
                    }
                    goto default;

                case '\\':
                    int escape = Read();
                    mayStartRange = true;
                    if (escape == 'u') {
                        int codepoint;
                        if (Peek() == '{') {
                            codepoints = ParseUnicodeEscapeList().GetEnumerator();
                            if (!codepoints.MoveNext()) {
                                throw MakeError("invalid Unicode list");
                            }
                            codepoint = codepoints.Current;
                            if (!codepoints.MoveNext()) {
                                codepoints = null;
                            }
                        } else {
                            codepoint = ParseUnicodeEscape();
                        }
                        return MakeCodePointSet(codepoint);
                    }

                    if ((escape == 'p' || escape == 'P') && Peek() != '{') {
                        // the letter itself (at the end of the pattern the class is unterminated anyway)
                        if (Peek() != -1) {
                            Warn("invalid Unicode Property \\" + (char)escape, false);
                        }
                        return CharacterSet.MakeCharacter(escape, ((char)escape).ToString());
                    }

                    WarnUnknownEscape(escape, true);
                    var set = ParseCharacterEscape(escape);
                    switch (escape) {
                        case 'w': case 'W': case 'd': case 'D': case 's': case 'S': case 'h': case 'H':
                            kind = (_characterClassMode == CharacterClassMode.Unicode) ? ClassTerm.Type : ClassTerm.AsciiRangeType;
                            break;
                        case 'p': case 'P':
                            kind = ClassTerm.Type;
                            break;
                    }
                    if (_ignoreCase && (escape == 'w' || escape == 'W' || (escape == 'p' || escape == 'P') && _lastPropertyIsAscii)) {
                        // not seen by Onigmo's case folding (ONIGENC_CTYPE_WORD and _ASCII)
                        asc = CharacterSet.Empty;
                    }
                    return set;

                case '[': {
                    // A POSIX class - [:alnum:] - may not be a range bound, and MRI says so;
                    // a nested class - [[:alnum:]] or [a-b] - may not either, but there MRI
                    // reads the '-' after it as an ordinary member instead of complaining.
                    // mayStartRange tells the two apart for the caller.
                    if (Peek() == ':' && HasPosixBracketEnd(_index + 1)) {
                        string posixName;
                        var posix = ParsePosixCharacterClass(out posixName);
                        if (posix == null) {
                            // not a POSIX bracket after all: the '[' is a member
                            Warn("character class has '[' without escape", false);
                            mayStartRange = true;
                            return CharacterSet.MakeCharacter('[', @"\[");
                        }
                        mayStartRange = true;
                        kind = (_characterClassMode == CharacterClassMode.Ascii) ? ClassTerm.AsciiRangeType : ClassTerm.Type;
                        if (_ignoreCase) {
                            asc = (posixName == "word" || posixName == "ascii" || _characterClassMode == CharacterClassMode.Ascii)
                                ? CharacterSet.Empty
                                : posix;
                        }
                        return posix;
                    }
                    bool posixClass;
                    var group = ParseCharacterGroup(true, out posixClass, out asc);
                    mayStartRange = false;
                    kind = ClassTerm.Nested;
                    return group;
                }

                case '-':
                    // [--x]: see ParseCharacterGroupUnion
                    mayStartRange = true;
                    return CharacterSet.MakeCharacter('-', @"\-");

                default:
                    mayStartRange = true;
                    if (c >= 0xd800 && c <= 0xdbff && Peek() >= 0xdc00 && Peek() <= 0xdfff) {
                        // a literal non-BMP character, written as its surrogate pair
                        return MakeCodePointSet(Char.ConvertToUtf32((char)c, (char)Read()));
                    }
                    return CharacterSet.MakeCharacter(c, ((char)c).ToString());
            }
        }

        /// <summary>
        /// Whether a [: in a class starts a POSIX bracket to Onigmo: a ":]" comes before the first
        /// ']' that is not escaped (regparse.c str_exist_check_with_esc); otherwise the '[' opens
        /// a nested class. <paramref name="i"/> is just past the ':'.
        /// </summary>
        private bool HasPosixBracketEnd(int i) {
            bool escaped = false;
            for (; i < _rubyPattern.Length; i++) {
                char c = _rubyPattern[i];
                if (escaped) {
                    escaped = false;
                } else if (c == ':' && i + 1 < _rubyPattern.Length && _rubyPattern[i + 1] == ']') {
                    return true;
                } else if (c == ']') {
                    return false;
                } else if (c == '\\') {
                    escaped = true;
                }
            }
            return false;
        }

        //
        //  \p{property-name}
        //  \p{^property-name}    (negative)
        //  \P{property-name}     (negative)
        //
        // Every property Onigmo knows - the general categories (L, Lu, Letter...), the scripts
        // (Han, Hiragana, Greek, Grek...), the binary properties (Emoji, Emoji_Presentation,
        // Extended_Pictographic, Alphabetic, White_Space...), the blocks (In_Greek_and_Coptic),
        // Age=N.N, Any, Assigned and the POSIX names (Alpha, Word, Punct...) - is spelled out from
        // Onigmo's own tables (UnicodeProperties), never handed to .NET's \p{...}: that knows only
        // the general categories and some BMP blocks, of an older Unicode version, and none of it
        // outside the BMP. Onigmo matches the name ignoring case, ' ', '-' and '_'. (?a) does not
        // restrict a property - it restricts the POSIX brackets and \w, \d, \s only.
        //
        private CharacterSet/*!*/ ParseCharacterCategoryName(int escape) {
            bool positive = escape == 'p';

            int c = Peek();
            if (c != '{') {
                throw MakeError("invalid Unicode property");
            }
            Skip();

            if (Peek() == '^') {
                positive = !positive;
                Skip();
            }

            int start = _index;

            while ((c = Peek()) != '}' && c != -1) {
                Skip();
            }

            // trailing }
            if (c == -1) {
                throw MakeError("invalid character property name {}");
            }

            string name = _rubyPattern.Substring(start, _index - start);
            Skip();

            string normalized = UnicodeProperties.NormalizeName(name);
            int table = (normalized != null) ? UnicodeProperties.Find(normalized) : -1;
            if (table < 0) {
                throw MakeError("invalid character property name {" + name + "}");
            }
            // ONIGENC_CTYPE_ASCII, which /i leaves alone - unlike In_Basic_Latin, the same table
            _lastPropertyIsAscii = normalized == "ascii";
            return CharacterSet.MakeProperty(table, positive);
        }

        // whether the last \p{...} parsed was \p{ASCII}
        private bool _lastPropertyIsAscii;

        // Onigmo's POSIX bracket names, in the order it tries them as prefixes
        private static readonly string[] _posixBracketNames = {
            "alnum", "alpha", "blank", "cntrl", "digit", "graph", "lower", "print", "punct", "space", "upper", "xdigit", "ascii", "word",
        };

        /// <summary>
        /// [:xxx:] or [:^xxx:] in a class, the '[' read and a ":]" known to follow before any ']'
        /// (see HasPosixBracketEnd) - regparse.c parse_posix_bracket. Null when it is no POSIX
        /// bracket after all, nothing consumed then; an error for [:foo:], a name Onigmo does not know.
        /// </summary>
        private CharacterSet ParsePosixCharacterClass(out string name) {
            Debug.Assert(Peek() == ':');
            name = null;
            int i = _index + 1;
            bool positive = true;
            if (i < _rubyPattern.Length && _rubyPattern[i] == '^') {
                positive = false;
                i++;
            }

            // POSIX_BRACKET_NAME_MIN_LEN + 3
            if (_rubyPattern.Length - i >= 7) {
                foreach (string candidate in _posixBracketNames) {
                    if (String.CompareOrdinal(_rubyPattern, i, candidate, 0, candidate.Length) == 0) {
                        int end = i + candidate.Length;
                        if (end + 1 >= _rubyPattern.Length || _rubyPattern[end] != ':' || _rubyPattern[end + 1] != ']') {
                            throw MakeError("invalid POSIX bracket type");
                        }
                        name = candidate;
                        _index = end + 2;
                        return MakePosixCharacterClass(UnicodeProperties.FindPosix(candidate), positive);
                    }
                }
            }

            // not a name: an error if what follows looks like one ([:foo:]), else a plain '['
            // (POSIX_BRACKET_CHECK_LIMIT_LENGTH)
            int count = 0;
            int c = -1;
            while (i < _rubyPattern.Length && (c = _rubyPattern[i]) != ':' && c != ']') {
                i++;
                if (++count > 20) {
                    break;
                }
            }
            if (c == ':' && i < _rubyPattern.Length) {
                i++;
                if (i < _rubyPattern.Length && _rubyPattern[i] == ']') {
                    throw MakeError("invalid POSIX bracket type");
                }
            }
            return null;
        }

        private static readonly int[] _asciiRange = new int[] { 0, 0x7f };

        /// <summary>[[:name:]]: Onigmo's property of that name, all of Unicode unless (?a) is in effect.</summary>
        private CharacterSet/*!*/ MakePosixCharacterClass(int table, bool positive) {
            var result = CharacterSet.MakeProperty(table, true);
            if (_characterClassMode == CharacterClassMode.Ascii) {
                // (?a) restricts the POSIX classes to ASCII. A negated class still matches
                // non-ASCII: (?a)[[:^alpha:]] accepts a Hiragana character.
                result = result.Intersect(CharacterSet.MakeSet(_asciiRange, null));
            }
            return positive ? result : result.Complement();
        }

        #endregion

        #region Case folding (/i)

        //
        // Onigmo matches /i by case folding (UnicodeCaseFolding), in three ways that differ:
        //
        // - A literal string (regcomp.c expand_case_fold_string) is compared with the subject
        //   folded a character at a time. Only where a character can take part in a fold to
        //   several characters - "ss" and "\u00df", "ff" and "\ufb00" - is it expanded to
        //   alternatives, and after too many of those (THRESHOLD_CASE_FOLD_ALT_FOR_EXPANSION) the
        //   rest of the string is compared folded again. So /\u00df/i matches "ss" and /ss/i
        //   matches "\u00df", but /s/i does not match "\u00df".
        // - A character class (regparse.c cclass_case_fold) gains, for each member, the characters
        //   it folds together with - the "asc" rule of ParseCharacterGroup aside - and, unless it
        //   is negated, the strings a member folds to as alternatives. A class of one character
        //   is a literal instead.
        // - \p{...} is folded as a class of its own; \w, \d, \s, \h, \p{ASCII} and '.' are not
        //   folded at all.
        //
        // All of it is spelled out here and the .NET regex runs without IgnoreCase.
        //

        // Set by the methods that emit a /i literal: where in _sb the last string node they
        // emitted starts, the one a quantifier after them applies to; -1 when none was. And how
        // many nodes they emitted (see Parse's entities).
        private int _literalRunLastNode = -1;
        private int _literalRunNodes;

        private void AppendOctalEscape(int code) {
            if (_ignoreCase) {
                // a raw byte to Onigmo, a string of its own
                ParseLiteralRun(new List<int> { code }, true);
            } else {
                AppendEscaped(code);
            }
        }

        /// <summary>An escaped character that stands for itself (\k not followed by a name, \pa).</summary>
        private void AppendEscapedLiteral(int c) {
            if (_ignoreCase) {
                ParseLiteralRun(new List<int> { c }, false);
            } else {
                AppendEscaped(c);
            }
        }

        /// <summary>
        /// \uXXXX and \u{...} under /i. CRuby hands Onigmo the characters themselves, but those
        /// below U+0080 as \xHH, a raw byte and so a string of its own.
        /// </summary>
        private void ParseFoldedUnicodeEscape() {
            if (Peek() != '{') {
                int codepoint = ParseUnicodeEscape();
                ParseLiteralRun(new List<int> { codepoint }, codepoint < 0x80);
                return;
            }

            var codepoints = new List<int>(ParseUnicodeEscapeList());
            var pending = new List<int>();
            int nodes = 0;
            for (int i = 0; i < codepoints.Count; i++) {
                int codepoint = codepoints[i];
                if (codepoint >= 0xd800 && codepoint <= 0xdfff || codepoint > 0x10ffff) {
                    throw MakeError("invalid Unicode range");
                }
                if (codepoint >= 0x80) {
                    pending.Add(codepoint);
                    continue;
                }
                if (pending.Count != 0) {
                    _literalRunLastNode = _sb.Length;
                    EmitFoldedString(pending.ToArray(), 0, pending.Count, false);
                    pending.Clear();
                    nodes++;
                }
                _literalRunLastNode = _sb.Length;
                EmitFoldedString(new[] { codepoint }, 0, 1, i == codepoints.Count - 1 && IsQuantifierAhead());
                nodes++;
            }
            _literalRunNodes = nodes;
            if (pending.Count != 0) {
                ParseLiteralRun(pending, false);
                _literalRunNodes += nodes;
            }
        }

        /// <summary>
        /// Under /i: <paramref name="codes"/>, just read, start a literal string. Unless
        /// <paramref name="standalone"/>, the literal characters after them belong to the same
        /// string, as in Onigmo (plain characters, escaped ones, \n and the like, and \u escapes
        /// of non-ASCII characters). Emits the string's case-fold expansion; a quantifier after
        /// the string applies to its last character only.
        /// </summary>
        private void ParseLiteralRun(List<int>/*!*/ codes, bool standalone) {
            if (!standalone) {
                while (true) {
                    int save = _index;
                    _index = SignificantOffset(_index);
                    if (!TryReadRunLiteral(codes)) {
                        _index = save;
                        break;
                    }
                }
            }

            int[] text = codes.ToArray();
            bool quantified = IsQuantifierAhead();
            if (quantified && text.Length > 1) {
                EmitFoldedString(text, 0, text.Length - 1, false);
                _literalRunLastNode = _sb.Length;
                if (!TryEmitRepeatedString(text[text.Length - 1])) {
                    EmitFoldedString(text, text.Length - 1, text.Length, true);
                }
                _literalRunNodes = 2;
            } else {
                _literalRunLastNode = _sb.Length;
                if (!quantified || text.Length != 1 || !TryEmitRepeatedString(text[0])) {
                    EmitFoldedString(text, 0, text.Length, quantified);
                }
                _literalRunNodes = 1;
            }
        }

        // EXPAND_STRING_MAX_LENGTH, in bytes of UTF-8
        private const int MaxExpandedStringLength = 100;

        /// <summary>
        /// A character compared folded with a count {n,m} after it, n at least 2: Onigmo turns
        /// the n it must match into one string of n copies (regcomp.c setup_tree, "expand
        /// string"), compared folded as a whole - so s{2}/i matches "\u00df" - followed by the
        /// character for the rest of the count. Consumes the count (and a lazy '?') when so.
        /// </summary>
        private bool TryEmitRepeatedString(int c) {
            int i = SignificantOffset(_index);
            int min, max, end;
            if (i >= _rubyPattern.Length || _rubyPattern[i] != '{' || !TryReadIntervalAt(i + 1, out min, out max, out end) || min < 2) {
                return false;
            }
            // {n,m}+ is a quantified quantifier, not a possessive one (see Parse)
            bool lazy = max != min && end < _rubyPattern.Length && _rubyPattern[end] == '?';

            if (!(ExpandCaseFoldString(new[] { c }, 0, 1) is FoldAmbiguous)) {
                // it has alternatives: not a string any more
                return false;
            }

            List<int> folded = FoldCodes(new List<int> { c });
            int bytes = 0;
            foreach (int f in folded) {
                bytes += (f < 0x80) ? 1 : (f < 0x800) ? 2 : (f < 0x10000) ? 3 : 4;
            }
            int copies = 1;
            while (copies < min && (copies + 1) * bytes <= MaxExpandedStringLength) {
                copies++;
            }

            _index = lazy ? end + 1 : end;
            var sb = new StringBuilder();
            var repeated = new List<int>();
            for (int k = 0; k < copies; k++) {
                repeated.AddRange(folded);
            }
            bool atomic = AppendFoldedText(sb, repeated);
            if (max < 0 || copies < max) {
                // the rest of the count, on the character alone
                var single = new StringBuilder();
                if (AppendFoldedText(single, folded)) {
                    sb.Append(single);
                } else {
                    sb.Append("(?:").Append(single).Append(')');
                }
                sb.Append('{').Append(min - copies).Append(',');
                if (max >= 0) {
                    sb.Append(max - copies);
                }
                sb.Append('}');
                if (lazy) {
                    sb.Append('?');
                }
                atomic = false;
            }

            if (!atomic && IsQuantifierAhead()) {
                _sb.Append("(?:").Append(sb).Append(')');
            } else {
                _sb.Append(sb);
            }
            return true;
        }

        /// <summary>
        /// Reads the next character of a literal string, if what follows is one that Onigmo
        /// appends to the string (fetch_token's TK_STRING and TK_CODE_POINT).
        /// </summary>
        private bool TryReadRunLiteral(List<int>/*!*/ codes) {
            int c = Peek();
            switch (c) {
                case '(':
                    if (Peek(1) == '?' && Peek(2) == '#') {
                        // a comment is not a token: the string goes on after it
                        int close = _rubyPattern.IndexOf(')', _index + 3);
                        if (close >= 0) {
                            _index = close + 1;
                            return true;
                        }
                    }
                    return false;

                case -1:
                case ')':
                case '[':
                case '|':
                case '.':
                case '^':
                case '$':
                case '?':
                case '*':
                case '+':
                    return false;

                case '{':
                    if (LooksLikeInterval(_index + 1)) {
                        return false;
                    }
                    break;

                case '\\': {
                    int escape = Peek(1);
                    switch (escape) {
                        case 'n': case 't': case 'r': case 'f': case 'v': case 'a': case 'e':
                            Skip(2);
                            codes.Add(ParseSingleByteCharacterEscape(escape));
                            return true;

                        case 'u': {
                            // the characters themselves, unless one is ASCII
                            int save = _index;
                            Skip(2);
                            try {
                                if (Peek() == '{') {
                                    var list = new List<int>(ParseUnicodeEscapeList());
                                    foreach (int codepoint in list) {
                                        if (codepoint < 0x80 || codepoint >= 0xd800 && codepoint <= 0xdfff || codepoint > 0x10ffff) {
                                            _index = save;
                                            return false;
                                        }
                                    }
                                    codes.AddRange(list);
                                    return true;
                                }
                                int single = ParseUnicodeEscape();
                                if (single >= 0x80) {
                                    codes.Add(single);
                                    return true;
                                }
                            } catch (RegexpError) {
                                // reported when it is parsed as a token of its own
                            }
                            _index = save;
                            return false;
                        }

                        case -1:
                        case 'b': case 'B': case 'A': case 'Z': case 'z': case 'g': case 'k': case 'X': case 'R': case 'K': case 'G':
                        case 'h': case 'H': case 'p': case 'P': case 's': case 'S': case 'd': case 'D': case 'w': case 'W':
                        // raw bytes
                        case 'x': case 'c': case 'C': case 'M':
                            return false;

                        default:
                            if (Tokenizer.IsDecimalDigit(escape)) {
                                return false;
                            }
                            // an escaped character that means itself
                            WarnUnknownEscape(escape, false);
                            Skip(2);
                            if (Char.IsHighSurrogate((char)escape) && Peek() >= 0xdc00 && Peek() <= 0xdfff) {
                                escape = Char.ConvertToUtf32((char)escape, (char)Read());
                            }
                            codes.Add(escape);
                            return true;
                    }
                }
            }

            if (c == ']') {
                WarnCloseBracket(_index);
            }
            Skip();
            if (Char.IsHighSurrogate((char)c) && Peek() >= 0xdc00 && Peek() <= 0xdfff) {
                c = Char.ConvertToUtf32((char)c, (char)Read());
            }
            codes.Add(c);
            return true;
        }

        /// <summary>
        /// Whether a quantifier comes next - one that applies to the last thing before it.
        /// </summary>
        private bool IsQuantifierAhead() {
            int i = SignificantOffset(_index);
            if (i >= _rubyPattern.Length) {
                return false;
            }
            char c = _rubyPattern[i];
            if (c == '?' || c == '*' || c == '+') {
                return true;
            }
            int min, max, end;
            return c == '{' && TryReadIntervalAt(i + 1, out min, out max, out end);
        }

        /// <summary>
        /// Whether the text at <paramref name="i"/>, just after a '{', is what Parse hands to
        /// ParseConstrainedQuantifier: digits and at most one comma up to a '}'.
        /// </summary>
        private bool LooksLikeInterval(int i) {
            bool comma = false;
            while (i < _rubyPattern.Length) {
                char c = _rubyPattern[i++];
                if (c == '}') {
                    return true;
                }
                if (c == ',') {
                    if (comma) {
                        return false;
                    }
                    comma = true;
                } else if (!Tokenizer.IsDecimalDigit(c)) {
                    return false;
                }
            }
            return false;
        }

        #region Literal strings

        // Onigmo's expansion of a /i string (regcomp.c expand_case_fold_string): exact strings,
        // strings compared folded, lists and alternatives.
        private abstract class FoldNode {
        }

        private sealed class FoldExact : FoldNode {
            public readonly int[]/*!*/ Codes;

            public FoldExact(int[]/*!*/ codes) {
                Codes = codes;
            }
        }

        private sealed class FoldAmbiguous : FoldNode {
            // the characters as written; they are compared folded
            public readonly List<int>/*!*/ Codes = new List<int>();

            public FoldAmbiguous() {
            }

            public FoldAmbiguous(int[]/*!*/ text, int start, int end) {
                for (int i = start; i < end; i++) {
                    Codes.Add(text[i]);
                }
            }
        }

        private sealed class FoldList : FoldNode {
            public readonly List<FoldNode>/*!*/ Items = new List<FoldNode>();

            public FoldList(params FoldNode[]/*!*/ items) {
                Items.AddRange(items);
            }
        }

        private sealed class FoldAlternation : FoldNode {
            public readonly List<FoldNode>/*!*/ Branches = new List<FoldNode>();
        }

        // THRESHOLD_CASE_FOLD_ALT_FOR_EXPANSION
        private const int MaxCaseFoldAlternatives = 8;

        private void EmitFoldedString(int[]/*!*/ text, int start, int end, bool atomic) {
            if (IsPlainFoldedString(text, start, end)) {
                EmitPlainFoldedString(text, start, end, atomic);
                return;
            }
            var node = ExpandCaseFoldString(text, start, end);
            var sb = new StringBuilder();
            if (!AppendFoldNode(sb, node) && atomic) {
                _sb.Append("(?:").Append(sb).Append(')');
            } else {
                _sb.Append(sb);
            }
        }

        /// <summary>
        /// Whether no character of the string takes part in a fold to several: Onigmo then
        /// compares the whole of it folded, a character per character - what ExpandCaseFoldString
        /// comes to, without the work. (In a lookbehind it never expands.)
        /// </summary>
        private bool IsPlainFoldedString(int[]/*!*/ text, int start, int end) {
            if (_state.AsciiOnlyFold || _lookbehindDepth > 0) {
                return true;
            }
            for (int p = start; p < end; p++) {
                if (UnicodeCaseFolding.IsMultiCharFoldAt(text, p, end)) {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// A string compared folded that has no multi-char folds: each folded code point as the
        /// class of the characters that fold to it. A run of ASCII is handed to .NET's own
        /// (?i:...) instead, which for these - but s, whose class also holds U+017F - makes the
        /// very classes Onigmo's folding does (k with KELVIN SIGN too), and is cheaper to build.
        /// </summary>
        private void EmitPlainFoldedString(int[]/*!*/ text, int start, int end, bool atomic) {
            var folded = FoldCodes(text, start, end);
            int pieces = 0;
            bool lastAtomic = false;
            var sb = new StringBuilder();
            AppendPlainFoldedCodes(sb, folded, 0, folded.Count, ref pieces, ref lastAtomic);
            if (atomic && !(pieces == 1 && lastAtomic)) {
                _sb.Append("(?:").Append(sb).Append(')');
            } else {
                _sb.Append(sb);
            }
        }

        /// <summary>
        /// folded[from..to), each code point matched by a character folding to it alone. Counts
        /// the atoms appended into <paramref name="pieces"/>, and whether the last is one a
        /// quantifier could follow as it is.
        /// </summary>
        private void AppendPlainFoldedCodes(StringBuilder/*!*/ sb, List<int>/*!*/ folded, int from, int to, ref int pieces, ref bool lastAtomic) {
            // not in the absent operator's body, whose length GetLiteralLength reads off the text
            bool inline = to - from > 1 && _absentDepth == 0;
            for (int i = from; i < to; ) {
                // the longest run from here that .NET's (?i:...) folds the same, with a letter in it
                int j = i;
                bool letter = false;
                while (inline && j < to && IsInlineFoldable(folded[j])) {
                    letter |= folded[j] >= 'a' && folded[j] <= 'z';
                    j++;
                }
                pieces++;
                if (letter && j - i > 1) {
                    sb.Append("(?i:");
                    for (int k = i; k < j; k++) {
                        AppendEscaped(sb, folded[k]);
                    }
                    sb.Append(')');
                    lastAtomic = true;
                    i = j;
                } else {
                    string rendering = GetFoldClassRendering(folded[i]);
                    sb.Append(rendering);
                    lastAtomic = folded[i] < 0x10000 || rendering[0] == '(';
                    i++;
                }
            }
        }

        // ASCII that .NET's (?i:...) folds just as Onigmo does: all of it but s, whose Onigmo
        // class also has U+017F - and k in a binary pattern, which .NET gives KELVIN SIGN.
        private bool IsInlineFoldable(int folded) {
            return folded < 0x80 && folded != 's' && (folded != 'k' || !_state.AsciiOnlyFold);
        }

        // The class of the characters that fold to a code point, as .NET pattern text; per mode.
        private static readonly Dictionary<int, string> _foldClassRenderings = new Dictionary<int, string>();
        private static readonly Dictionary<int, string> _asciiFoldClassRenderings = new Dictionary<int, string>();

        private string/*!*/ GetFoldClassRendering(int folded) {
            var cache = _state.AsciiOnlyFold ? _asciiFoldClassRenderings : _foldClassRenderings;
            string result;
            lock (cache) {
                if (cache.TryGetValue(folded, out result)) {
                    return result;
                }
            }
            var sb = new StringBuilder();
            AppendCodePointClass(sb, GetFoldClass(folded));
            result = sb.ToString();
            lock (cache) {
                cache[folded] = result;
            }
            return result;
        }

        private List<int>/*!*/ FoldCodes(int[]/*!*/ text, int start, int end) {
            var result = new List<int>(end - start);
            for (int i = start; i < end; i++) {
                int c = text[i];
                if (_state.AsciiOnlyFold) {
                    result.Add(c >= 'A' && c <= 'Z' ? c + ('a' - 'A') : c);
                } else {
                    UnicodeCaseFolding.AppendFold(result, c);
                }
            }
            return result;
        }

        private void GetFoldItems(int[]/*!*/ text, int position, int end, List<UnicodeCaseFolding.FoldItem>/*!*/ items) {
            if (_state.AsciiOnlyFold) {
                items.Clear();
                int other = AsciiOtherCase(text[position]);
                if (other >= 0) {
                    items.Add(new UnicodeCaseFolding.FoldItem(1, new[] { other }));
                }
                return;
            }
            UnicodeCaseFolding.GetCaseFoldItems(text, position, end, items);
        }

        private static int AsciiOtherCase(int c) {
            if (c >= 'a' && c <= 'z') {
                return c - ('a' - 'A');
            }
            if (c >= 'A' && c <= 'Z') {
                return c + ('a' - 'A');
            }
            return -1;
        }

        private List<int>/*!*/ FoldCodes(List<int>/*!*/ codes) {
            var result = new List<int>(codes.Count);
            foreach (int c in codes) {
                if (_state.AsciiOnlyFold) {
                    result.Add(c >= 'A' && c <= 'Z' ? c + ('a' - 'A') : c);
                } else {
                    UnicodeCaseFolding.AppendFold(result, c);
                }
            }
            return result;
        }

        /// <summary>regcomp.c expand_case_fold_string, for text[start..end).</summary>
        private FoldNode/*!*/ ExpandCaseFoldString(int[]/*!*/ text, int start, int end) {
            bool inLookbehind = _lookbehindDepth > 0;
            FoldList root = null;
            FoldNode topRoot = null, previous = null;
            FoldAmbiguous current = null;
            int alternatives = 1;
            var items = new List<UnicodeCaseFolding.FoldItem>();

            int p = start;
            for (; p < end; p++) {
                GetFoldItems(text, p, end, items);
                bool variableLength = false;
                foreach (var item in items) {
                    if (item.Length != 1 || item.Codes.Length != 1) {
                        variableLength = true;
                        break;
                    }
                }

                if (items.Count == 0 || !variableLength || inLookbehind) {
                    // compared folded, together with its neighbors
                    if (current == null) {
                        if (root == null && previous != null) {
                            topRoot = root = new FoldList(previous);
                        }
                        previous = current = new FoldAmbiguous();
                        if (root != null) {
                            root.Items.Add(current);
                        }
                    }
                    current.Codes.Add(text[p]);
                    continue;
                }

                alternatives *= items.Count + 1;
                if (alternatives > MaxCaseFoldAlternatives) {
                    break;
                }

                if (root == null && previous != null) {
                    topRoot = root = new FoldList(previous);
                }
                FoldList firstBranch;
                previous = ExpandCaseFoldAlternatives(items, text, p, end, out firstBranch);
                if (firstBranch != null) {
                    // the rest of the string goes on in the branch of the character as written
                    if (root == null) {
                        topRoot = previous;
                    } else {
                        root.Items.Add(previous);
                    }
                    root = firstBranch;
                } else if (root != null) {
                    root.Items.Add(previous);
                }
                current = null;
            }

            if (p < end) {
                // the rest, compared folded
                var rest = new FoldAmbiguous(text, p, end);
                if (previous != null && root == null) {
                    topRoot = root = new FoldList(previous);
                }
                if (root == null) {
                    previous = rest;
                } else {
                    root.Items.Add(rest);
                }
            }

            return topRoot ?? previous;
        }

        /// <summary>
        /// regcomp.c expand_case_fold_string_alt: the character at <paramref name="p"/> or one of
        /// its alternatives. When an alternative stands for several characters of the string
        /// ("\u00df" for "ss") the result is an alternation whose first branch,
        /// <paramref name="firstBranch"/>, the rest of the string is to be added to; the other
        /// branches carry the rest themselves, compared folded.
        /// </summary>
        private FoldNode/*!*/ ExpandCaseFoldAlternatives(List<UnicodeCaseFolding.FoldItem>/*!*/ items, int[]/*!*/ text, int p, int end,
            out FoldList firstBranch) {

            bool variableLength = false;
            foreach (var item in items) {
                if (item.Length != 1) {
                    variableLength = true;
                    break;
                }
            }

            var alternation = new FoldAlternation();
            alternation.Branches.Add(new FoldExact(new[] { text[p] }));

            FoldAlternation outer = null;
            FoldNode result;
            if (variableLength) {
                outer = new FoldAlternation();
                firstBranch = new FoldList(alternation);
                outer.Branches.Add(firstBranch);
                result = outer;
            } else {
                firstBranch = null;
                result = alternation;
            }

            foreach (var item in items) {
                var exact = new FoldExact(item.Codes);
                if (item.Length != 1) {
                    int q = p + item.Length;
                    outer.Branches.Add(q < end ? (FoldNode)new FoldList(exact, new FoldAmbiguous(text, q, end)) : exact);
                } else {
                    alternation.Branches.Add(exact);
                }
            }
            return result;
        }

        /// <summary>
        /// Appends the .NET spelling of <paramref name="node"/>; returns whether it is a single
        /// atom, that a quantifier can follow as it is.
        /// </summary>
        private bool AppendFoldNode(StringBuilder/*!*/ sb, FoldNode/*!*/ node) {
            var exact = node as FoldExact;
            if (exact != null) {
                foreach (int code in exact.Codes) {
                    AppendUnicodeCodePoint(sb, code);
                }
                return exact.Codes.Length == 1 && exact.Codes[0] < 0x10000;
            }

            var ambiguous = node as FoldAmbiguous;
            if (ambiguous != null) {
                return AppendFoldedText(sb, FoldCodes(ambiguous.Codes));
            }

            var list = node as FoldList;
            if (list != null) {
                bool atomic = false;
                foreach (var item in list.Items) {
                    atomic = AppendFoldNode(sb, item);
                }
                return list.Items.Count == 1 && atomic;
            }

            // an alternation; the branches that are one character each go in a class together
            var branches = ((FoldAlternation)node).Branches;
            var singles = new List<int>();
            foreach (var branch in branches) {
                var e = branch as FoldExact;
                if (e != null && e.Codes.Length == 1) {
                    singles.Add(e.Codes[0]);
                }
            }
            if (singles.Count == branches.Count) {
                AppendCodePointClass(sb, singles);
                return true;
            }

            sb.Append("(?:");
            for (int i = 0; i < branches.Count; ) {
                if (i > 0) {
                    sb.Append('|');
                }
                var run = new List<int>();
                while (i < branches.Count) {
                    var e = branches[i] as FoldExact;
                    if (e == null || e.Codes.Length != 1) {
                        break;
                    }
                    run.Add(e.Codes[0]);
                    i++;
                }
                if (run.Count != 0) {
                    AppendCodePointClass(sb, run);
                } else {
                    AppendFoldNode(sb, branches[i]);
                    i++;
                }
            }
            sb.Append(')');
            return true;
        }

        /// <summary>
        /// A class of the given code points (a single one as itself). Always an atom but for a
        /// lone non-BMP character.
        /// </summary>
        private void AppendCodePointClass(StringBuilder/*!*/ sb, List<int>/*!*/ codes) {
            if (codes.Count == 1) {
                AppendUnicodeCodePoint(sb, codes[0]);
                return;
            }
            codes.Sort();
            var ranges = new List<int>();
            foreach (int c in codes) {
                if (ranges.Count > 0 && c <= ranges[ranges.Count - 1] + 1) {
                    ranges[ranges.Count - 1] = Math.Max(ranges[ranges.Count - 1], c);
                } else {
                    ranges.Add(c);
                    ranges.Add(c);
                }
            }
            CharacterSet.MakeSet(ranges.ToArray(), null).AppendTo(sb, true);
        }

        /// <summary>The characters whose folding is <paramref name="folded"/>: it, and those that fold to it.</summary>
        private List<int>/*!*/ GetFoldClass(int folded) {
            var result = new List<int> { folded };
            if (_state.AsciiOnlyFold) {
                int other = AsciiOtherCase(folded);
                if (other >= 0) {
                    result.Add(other);
                }
            } else {
                int[] others = UnicodeCaseFolding.Unfold1(folded);
                if (others != null) {
                    result.AddRange(others);
                }
            }
            return result;
        }

        // A cluster of positions with this many ways of matching is expanded to them all; past
        // it the positions are chained with balancing groups instead.
        private const int MaxExpandedFoldTilings = 64;

        /// <summary>
        /// A string Onigmo compares folded: <paramref name="folded"/> (already folded) against
        /// the subject folded a character at a time. A subject character matches one folded code
        /// point - it is one of GetFoldClass - or, where the string holds a sequence some
        /// character folds to ("ss", "ffi"), two or three at once. Returns whether the result is
        /// a single atom.
        ///
        /// Within a lookbehind Onigmo steps back as many characters as the string has, so only
        /// the one-to-one matches count there.
        /// </summary>
        private bool AppendFoldedText(StringBuilder/*!*/ sb, List<int>/*!*/ folded) {
            int n = folded.Count;
            int[][] two = new int[n][], three = new int[n][];
            bool multi = _lookbehindDepth == 0 && !_state.AsciiOnlyFold;
            if (multi) {
                for (int i = 0; i + 1 < n; i++) {
                    two[i] = UnicodeCaseFolding.Unfold2(folded[i], folded[i + 1]);
                    if (i + 2 < n) {
                        three[i] = UnicodeCaseFolding.Unfold3(folded[i], folded[i + 1], folded[i + 2]);
                    }
                }
            }

            int pieces = 0;
            bool atomic = false;
            for (int i = 0; i < n; ) {
                // the positions a character folding to several could span from here
                int last = i;
                for (int j = i; j <= last; j++) {
                    if (two[j] != null) {
                        last = Math.Max(last, j + 1);
                    }
                    if (three[j] != null) {
                        last = Math.Max(last, j + 2);
                    }
                }

                if (last == i) {
                    // up to the next such position, one code point per character
                    int stop = i + 1;
                    while (stop < n && two[stop] == null && three[stop] == null) {
                        stop++;
                    }
                    AppendPlainFoldedCodes(sb, folded, i, stop, ref pieces, ref atomic);
                    i = stop;
                    continue;
                }

                pieces++;
                long tilings = CountFoldTilings(two, three, i, last);
                if (tilings <= MaxExpandedFoldTilings) {
                    AppendFoldTilings(sb, folded, two, three, i, last);
                    atomic = true;
                } else if (_rightToLeftDepth == 0) {
                    AppendFoldChain(sb, folded, two, three, i, last);
                    atomic = false;
                    pieces++;
                } else {
                    // .NET would run a chain backwards: one-to-one matches only, as in a lookbehind
                    for (int j = i; j <= last; j++) {
                        sb.Append(GetFoldClassRendering(folded[j]));
                    }
                    pieces++;
                }
                i = last + 1;
            }
            return pieces == 1 && atomic;
        }

        private static long CountFoldTilings(int[][]/*!*/ two, int[][]/*!*/ three, int first, int last) {
            // ways[i]: the ways of matching positions i..last
            var ways = new long[last - first + 4];
            ways[last - first + 1] = 1;
            for (int i = last; i >= first; i--) {
                int k = i - first;
                long w = ways[k + 1];
                if (two[i] != null && i + 1 <= last) {
                    w += ways[k + 2];
                }
                if (three[i] != null && i + 2 <= last) {
                    w += ways[k + 3];
                }
                ways[k] = Math.Min(w, Int32.MaxValue);
            }
            return ways[0];
        }

        /// <summary>
        /// Positions i..last as alternatives: position i matched by a character that folds to
        /// its code point, then the rest; or by one that folds to it and the next one or two.
        /// </summary>
        private void AppendFoldTilings(StringBuilder/*!*/ sb, List<int>/*!*/ folded, int[][]/*!*/ two, int[][]/*!*/ three, int i, int last) {
            if (i > last) {
                return;
            }
            bool hasTwo = two[i] != null && i + 1 <= last;
            bool hasThree = three[i] != null && i + 2 <= last;
            if (!hasTwo && !hasThree) {
                sb.Append(GetFoldClassRendering(folded[i]));
                AppendFoldTilings(sb, folded, two, three, i + 1, last);
                return;
            }
            sb.Append("(?:");
            sb.Append(GetFoldClassRendering(folded[i]));
            AppendFoldTilings(sb, folded, two, three, i + 1, last);
            if (hasTwo) {
                sb.Append('|');
                AppendCodePointClass(sb, new List<int>(two[i]));
                AppendFoldTilings(sb, folded, two, three, i + 2, last);
            }
            if (hasThree) {
                sb.Append('|');
                AppendCodePointClass(sb, new List<int>(three[i]));
                AppendFoldTilings(sb, folded, two, three, i + 3, last);
            }
            sb.Append(')');
        }

        /// <summary>
        /// Positions first..last in sequence, for too many ways to spell out. A character that
        /// folds to several code points pushes a hidden group, and each position it spans after
        /// its own is then skipped - the last one popping the group - instead of matched.
        /// Pushes and pops pair up within one pass, so a loop around it starts afresh.
        /// </summary>
        private void AppendFoldChain(StringBuilder/*!*/ sb, List<int>/*!*/ folded, int[][]/*!*/ two, int[][]/*!*/ three, int first, int last) {
            var twoGroup = new int[last + 1];
            var threeGroup = new int[last + 1];
            for (int i = first; i <= last; i++) {
                twoGroup[i] = (two[i] != null && i + 1 <= last) ? AllocateHiddenGroup() : -1;
                threeGroup[i] = (three[i] != null && i + 2 <= last) ? AllocateHiddenGroup() : -1;
            }

            for (int i = first; i <= last; i++) {
                var consume = new StringBuilder();
                consume.Append("(?:");
                consume.Append(GetFoldClassRendering(folded[i]));
                if (twoGroup[i] >= 0) {
                    consume.Append("|(?<").Append(twoGroup[i]).Append('>');
                    AppendCodePointClass(consume, new List<int>(two[i]));
                    consume.Append(')');
                }
                if (threeGroup[i] >= 0) {
                    consume.Append("|(?<").Append(threeGroup[i]).Append('>');
                    AppendCodePointClass(consume, new List<int>(three[i]));
                    consume.Append(')');
                }
                consume.Append(')');

                string result = consume.ToString();
                // the last position a three-character fold spans: pop it
                if (i - 2 >= first && threeGroup[i - 2] >= 0) {
                    result = "(?(" + threeGroup[i - 2] + ")(?<-" + threeGroup[i - 2] + ">)|" + result + ")";
                }
                // the middle one: skip
                if (i - 1 >= first && threeGroup[i - 1] >= 0) {
                    result = "(?(" + threeGroup[i - 1] + ")|" + result + ")";
                }
                if (i - 1 >= first && twoGroup[i - 1] >= 0) {
                    result = "(?(" + twoGroup[i - 1] + ")(?<-" + twoGroup[i - 1] + ">)|" + result + ")";
                }
                sb.Append(result);
            }
        }

        #endregion

        #region Classes

        /// <summary>
        /// A top-level class under /i. One of a single character is a literal string to Onigmo,
        /// going on with the literals after it ([s]s/i matches "\u00df"); any other is folded.
        /// </summary>
        private void ParseFoldedCharacterClass() {
            bool negated;
            CharacterSet body, asc;
            ParseCharacterGroupBody(out negated, out body, out asc);

            int[] members = body.GetMembers();
            if (!negated && members.Length == 2 && members[0] == members[1]) {
                ParseLiteralRun(new List<int> { members[0] }, false);
                return;
            }

            int[] ascMembers = asc.GetMembers();
            List<int[]> multi;
            int[] folded = FoldClassMembersCached(members, ascMembers, negated, out multi);
            var set = ReferenceEquals(folded, members) ? body : CharacterSet.MakeSet(folded, null);
            AppendFoldedSet(negated ? set.Complement() : set, multi);
        }

        // Classes folded so far - the same few ([a-z], [\w-]...) come again and again - keyed by
        // their members, companion and negation. Bounded: cleared when full.
        private static readonly Dictionary<string, KeyValuePair<int[], List<int[]>>> _foldedClasses =
            new Dictionary<string, KeyValuePair<int[], List<int[]>>>();
        private const int FoldedClassCacheSize = 512;
        private const int FoldedClassCacheMaxKey = 256;

        private int[]/*!*/ FoldClassMembersCached(int[]/*!*/ members, int[]/*!*/ asc, bool negated, out List<int[]> multi) {
            if (members.Length + asc.Length > FoldedClassCacheMaxKey) {
                multi = new List<int[]>();
                return FoldClassMembers(members, asc, negated, multi);
            }

            var key = new StringBuilder();
            key.Append(negated ? '^' : '+').Append(_state.AsciiOnlyFold ? 'a' : 'u');
            foreach (int c in members) {
                key.Append(c).Append(',');
            }
            key.Append('/');
            foreach (int c in asc) {
                key.Append(c).Append(',');
            }
            string text = key.ToString();

            KeyValuePair<int[], List<int[]>> cached;
            lock (_foldedClasses) {
                if (_foldedClasses.TryGetValue(text, out cached)) {
                    multi = cached.Value;
                    // the cached members are equal to these when nothing was added
                    return CodePointRanges.Equals(cached.Key, members) ? members : cached.Key;
                }
            }

            multi = new List<int[]>();
            int[] result = FoldClassMembers(members, asc, negated, multi);
            lock (_foldedClasses) {
                if (_foldedClasses.Count >= FoldedClassCacheSize) {
                    _foldedClasses.Clear();
                }
                _foldedClasses[text] = new KeyValuePair<int[], List<int[]>>(result, multi);
            }
            return result;
        }

        // \p{...} under /i, folded once per property: the set, and the strings its members fold to
        private static readonly Dictionary<int, KeyValuePair<CharacterSet, List<int[]>>> _foldedProperties =
            new Dictionary<int, KeyValuePair<CharacterSet, List<int[]>>>();

        /// <summary>\p{...} under /i (but \p{ASCII}), which Onigmo folds as a class of its own.</summary>
        private void AppendFoldedProperty(CharacterSet/*!*/ property) {
            Debug.Assert(property.Table >= 0);
            int key = (property.Table * 2 + (property.IsNegated ? 1 : 0)) * 2 + (_state.AsciiOnlyFold ? 1 : 0);
            KeyValuePair<CharacterSet, List<int[]>> folded;
            bool found;
            lock (_foldedProperties) {
                found = _foldedProperties.TryGetValue(key, out folded);
            }
            if (!found) {
                int[] members = UnicodeProperties.GetRanges(property.Table);
                var multi = new List<int[]>();
                // the property itself is what decides which folds apply (asc_cc is cc)
                int[] foldedMembers = FoldClassMembers(members, null, property.IsNegated, multi);
                CharacterSet set = ReferenceEquals(foldedMembers, members) ? property : CharacterSet.MakeSet(foldedMembers, null);
                if (!ReferenceEquals(set, property) && property.IsNegated) {
                    set = set.Complement();
                }
                folded = new KeyValuePair<CharacterSet, List<int[]>>(set, multi);
                lock (_foldedProperties) {
                    _foldedProperties[key] = folded;
                }
            }
            AppendFoldedSet(folded.Key, folded.Value);
        }

        private void AppendFoldedSet(CharacterSet/*!*/ set, List<int[]>/*!*/ multi) {
            if (multi.Count == 0) {
                AppendCharacterSet(set, true);
                return;
            }
            _sb.Append("(?:");
            set.AppendTo(_sb, true);
            foreach (int[] codes in multi) {
                _sb.Append('|');
                AppendFoldedText(_sb, new List<int>(codes));
            }
            _sb.Append(')');
        }

        /// <summary>
        /// regparse.c cclass_case_fold: <paramref name="members"/> (a class's members before its
        /// negation) with what onigenc_unicode_apply_all_case_fold adds, walking the fold pairs in
        /// Onigmo's order - what it adds can depend on it. A pair (from, to) adds 'to' when 'from'
        /// is a member, and, when <paramref name="asc"/> is given (see ParseCharacterGroup), the
        /// two are both ASCII or both not or 'from' is in asc. A member that folds to several
        /// characters adds them to <paramref name="multi"/> as a string alternative, unless the
        /// class is negated. Returns <paramref name="members"/> itself when nothing is added.
        /// </summary>
        private int[]/*!*/ FoldClassMembers(int[]/*!*/ members, int[] asc, bool negated, List<int[]>/*!*/ multi) {
            HashSet<int> added = null;

            if (_state.AsciiOnlyFold) {
                for (int c = 'a'; c <= 'z'; c++) {
                    int upper = c - ('a' - 'A');
                    if (CodePointRanges.Contains(members, c, c) || CodePointRanges.Contains(members, upper, upper)) {
                        (added ?? (added = new HashSet<int>())).Add(c);
                        added.Add(upper);
                    }
                }
            } else {
                int[] pairFrom, pairStart, pairCodes, sortedFrom, sortedPair;
                UnicodeCaseFolding.GetPairs(out pairFrom, out pairStart, out pairCodes);
                UnicodeCaseFolding.GetPairIndex(out sortedFrom, out sortedPair);

                // Only the pairs whose 'from' is a member do anything; they are visited in
                // Onigmo's order, and a code point added on the way brings in its own pairs that
                // come later in it (the earlier ones Onigmo has gone past).
                bool[] active = null;
                int first = pairFrom.Length;
                for (int r = 0; r < members.Length; r += 2) {
                    for (int k = LowerBound(sortedFrom, members[r]); k < sortedFrom.Length && sortedFrom[k] <= members[r + 1]; k++) {
                        (active ?? (active = new bool[pairFrom.Length]))[sortedPair[k]] = true;
                        first = Math.Min(first, sortedPair[k]);
                    }
                }
                if (active == null) {
                    return members;
                }

                HashSet<string> seen = null;
                for (int pair = first; pair < pairFrom.Length; pair++) {
                    if (!active[pair]) {
                        continue;
                    }
                    int from = pairFrom[pair];
                    int start = pairStart[pair], length = pairStart[pair + 1] - start;
                    if (length == 1) {
                        int to = pairCodes[start];
                        if ((asc == null || (from < 0x80) == (to < 0x80) || CodePointRanges.Contains(asc, from, from)) &&
                            !CodePointRanges.Contains(members, to, to) && (added == null || !added.Contains(to))) {
                            (added ?? (added = new HashSet<int>())).Add(to);
                            for (int k = LowerBound(sortedFrom, to); k < sortedFrom.Length && sortedFrom[k] == to; k++) {
                                if (sortedPair[k] > pair) {
                                    active[sortedPair[k]] = true;
                                }
                            }
                        }
                    } else if (!negated) {
                        var codes = new int[length];
                        Array.Copy(pairCodes, start, codes, 0, length);
                        if ((seen ?? (seen = new HashSet<string>())).Add(String.Join(",", codes))) {
                            multi.Add(codes);
                        }
                    }
                }
            }

            if (added == null) {
                return members;
            }
            return AddCodePoints(members, added);
        }

        /// <summary>The first index of a sorted array whose element is not below <paramref name="value"/>.</summary>
        private static int LowerBound(int[]/*!*/ sorted, int value) {
            int lo = 0, hi = sorted.Length;
            while (lo < hi) {
                int mid = (lo + hi) >> 1;
                if (sorted[mid] < value) {
                    lo = mid + 1;
                } else {
                    hi = mid;
                }
            }
            return lo;
        }

        private static int[]/*!*/ AddCodePoints(int[]/*!*/ members, HashSet<int>/*!*/ added) {
            var list = new List<int>(added);
            list.Sort();
            var ranges = new List<int>();
            foreach (int c in list) {
                if (ranges.Count > 0 && c <= ranges[ranges.Count - 1] + 1) {
                    ranges[ranges.Count - 1] = Math.Max(ranges[ranges.Count - 1], c);
                } else {
                    ranges.Add(c);
                    ranges.Add(c);
                }
            }
            int[] result = CodePointRanges.Union(members, ranges.ToArray());
            return CodePointRanges.Equals(result, members) ? members : result;
        }

        #endregion

        #endregion
    }
}
