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
using System.Numerics;
using System.Text.RegularExpressions;
using System.Collections;
using System.Reflection;
using System.Runtime.InteropServices;
using IronRuby.Runtime;
using IronRuby.Runtime.Calls;
using Microsoft.Scripting.Runtime;
using System.Collections.Generic;

namespace IronRuby.Builtins {
    // Not Includes(typeof(Enumerable)): MRI's Regexp is not enumerable, and pretending it is
    // gives it #to_a, which is what a splat looks for. `Regexp.union(*re)` - mustermann's
    // escape helper, so every Sinatra route - then called Enumerable#to_a on the Regexp and
    // died in #each instead of splatting to a one-element array.
    [RubyClass("Regexp", Extends = typeof(RubyRegex), Inherits = typeof(Object))]
    public static class RegexpOps {
        /// <summary>
        /// Raised when a match runs longer than `Regexp.timeout' or the pattern's own `timeout:'
        /// allows. .NET's own exception for this is the one that travels: it is thrown from deep
        /// inside the matching engine, and wrapping it at every call would only risk missing one.
        /// </summary>
        [RubyException("TimeoutError", Extends = typeof(RegexMatchTimeoutException), Inherits = typeof(RegexpError))]
        public static class TimeoutErrorOps {
            [RubyMethod("message"), RubyMethod("to_s")]
            public static MutableString/*!*/ GetMessage(RegexMatchTimeoutException/*!*/ self) {
                return MutableString.CreateAscii("regexp match timeout");
            }
        }

        #region Helpers

        internal static bool NormalizeGroupIndex(ref int index, int groupCount) {
            // Normalize index against # Groups in Match
            if (index < 0) {
                index += groupCount;
                // Cannot refer to zero using negative indices 
                if (index == 0) {
                    return false;
                }
            }

            if (index < 0 || index > groupCount) {
                return false;
            }

            return true;
        }

        #endregion

        #region constructors, compile

        [RubyConstructor]
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static RubyRegex/*!*/ Create(RubyClass/*!*/ self, 
            [NotNull]RubyRegex/*!*/ other) {
            
            return new RubyRegex(other);
        }

        // Regexp.new(source, options = nil, timeout: nil). Ruby 3.3 dropped the third positional argument (an encoding
        // "n"), so Regexp.new("a", nil, "n") is "given 3, expected 1..2".
        [RubyConstructor]
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static RubyRegex/*!*/ Create(RubyClass/*!*/ self,
            [NotNull]RubyRegex/*!*/ other, int options, [Keywords, Optional]object keywords) {
            // (not a tail call, which optimized code made of it, taking this frame with it: see RangeOps.Each)
            RubyRegex kept = Create(self, other, (object)options, keywords);
            GC.KeepAlive(self);
            return kept;
        }

        [RubyConstructor]
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static RubyRegex/*!*/ Create(RubyClass/*!*/ self,
            [NotNull]RubyRegex/*!*/ other, [Optional]object options, [Keywords, Optional]object keywords) {

            double? timeout = TakeTimeout(self.Context, ref options, keywords);
            ReportFlagsIgnoredWarning(self.Context, options);
            return new RubyRegex(other) { Timeout = timeout };
        }
                
        [RubyConstructor]
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static RubyRegex/*!*/ Create(RubyClass/*!*/ self,
            [DefaultProtocol, NotNull]MutableString/*!*/ pattern, [Optional]object options, [Keywords, Optional]object keywords) {

            double? timeout = TakeTimeout(self.Context, ref options, keywords);
            RubyRegexOptions regexOptions = MakeOptions(self.Context, options, null);
            try {
                RubyRegex.RequireValidPattern(pattern, regexOptions);
                var result = new RubyRegex(pattern, regexOptions) { Timeout = timeout };
                result.ReportWarnings(self.Context);
                return result;
            } catch (RegexpError e) {
                RubyRegex.ReportWarnings(self.Context, e, pattern);
                // the message quotes the pattern as the default external encoding has it written
                RubyRegex.DescribeIn(e, self.Context);
                throw;
            }
        }

        [RubyConstructor]
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static RubyRegex/*!*/ Create(RubyClass/*!*/ self, DynamicNull pattern, [Optional]object options, [Keywords, Optional]object keywords) {
            throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateImplicitConversionError("nil", "String"));
        }

        [RubyMethod("compile", RubyMethodAttributes.PublicSingleton)]
        public static RuleGenerator/*!*/ Compile() {
            return new RuleGenerator(RuleGenerators.InstanceConstructor);
        }

        /// <summary>
        /// MRI's rb_reg_check: a Regexp.allocate that was never initialized has no pattern, and
        /// everything that needs one - source, to_s, ==, hash, matching - is a TypeError.
        /// </summary>
        private static void RequireInitialized(RubyRegex/*!*/ self) {
            if (!self.IsInitialized) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("uninitialized Regexp"));
            }
        }

        [RubyMethod("timeout")]
        public static object GetTimeout(RubyRegex/*!*/ self) {
            RequireInitialized(self);
            double? timeout = self.Timeout;
            return timeout == null ? null : (object)timeout.Value;
        }

        [RubyMethod("timeout", RubyMethodAttributes.PublicSingleton)]
        public static object GetGlobalTimeout(RubyClass/*!*/ self) {
            double? timeout = RubyRegex.GlobalTimeout;
            return timeout == null ? null : (object)timeout.Value;
        }

        [RubyMethod("timeout=", RubyMethodAttributes.PublicSingleton)]
        public static object SetGlobalTimeout(RubyClass/*!*/ self, object value) {
            RubyRegex.GlobalTimeout = ToTimeout(self.Context, value);
            return value;
        }

        /// <summary>
        /// A timeout is a number of seconds, and nil means none. MRI rejects zero and negative
        /// values rather than treating them as "give up at once".
        /// </summary>
        private static double? ToTimeout(RubyContext/*!*/ context, object value) {
            if (value == null) {
                return null;
            }

            double seconds;
            if (value is double) {
                seconds = (double)value;
            } else if (value is int) {
                seconds = (int)value;
            } else if (value is long) {
                seconds = (long)value;
            } else if (value is BigInteger) {
                seconds = Protocols.ConvertToDouble(context, (BigInteger)value);
            } else {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("no implicit conversion to float from {0}",
                    context.GetClassDisplayName(value).ToLowerInvariant()));
            }

            if (Double.IsNaN(seconds) || seconds <= 0) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("invalid timeout: {0}", context.Inspect(value).ToString()));
            }

            // MRI keeps a timeout as a number of nanoseconds (double2hrtime) and reads it back as
            // seconds (hrtime2double), so that is what Regexp.timeout and #timeout answer. From
            // 2**63 seconds (TIMESPEC_SEC_MAX + 1) up it is the largest count there is; below that
            // the seconds times 10**9 go into a uint64 as x86-64 converts them, a product too big
            // for it giving 0. Fewer than one nanosecond, 0, is no timeout at all.
            ulong nanoseconds;
            if (seconds >= 9223372036854775808.0) {
                nanoseconds = UInt64.MaxValue;
            } else {
                double product = seconds * 1e9;
                nanoseconds = product >= 18446744073709551616.0 ? 0 : (ulong)product;
            }
            return nanoseconds == 0 ? (double?)null : nanoseconds / 1e9;
        }

        /// <summary>
        /// Regexp.new's `timeout:' keyword, its only one. The keywords arrive in their own parameter, or in the place the
        /// flags go when they are the only argument after the source; there only a Hash written as keywords counts, because
        /// `Regexp.new(src, {})' is a positional argument MRI warns about instead.
        /// </summary>
        private static double? TakeTimeout(RubyContext/*!*/ context, ref object options, object keywords) {
            if (keywords == Missing.Value && RubyOps.IsKeywordArgumentsHash(options)) {
                keywords = options;
                options = Missing.Value;
            }

            var hash = keywords as Hash;
            if (hash == null) {
                return null;
            }

            object timeout = null;
            var unknown = new List<string>();
            foreach (var entry in hash) {
                var key = entry.Key as RubySymbol;
                if (key != null && key.ToString() == "timeout") {
                    timeout = entry.Value;
                } else {
                    unknown.Add(context.Inspect(entry.Key).ToString());
                }
            }
            if (unknown.Count > 0) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("unknown keyword{0}: {1}", unknown.Count > 1 ? "s" : "", String.Join(", ", unknown)));
            }

            return ToTimeout(context, timeout);
        }

        /// <summary>
        /// A Regexp is initialized once. MRI rejects a second #initialize rather than quietly
        /// rewriting a pattern other code may already have matched with.
        /// </summary>
        private static void RequireUninitialized(RubyContext/*!*/ context, RubyRegex/*!*/ self) {
            if (context.IsObjectFrozen(self)) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateObjectFrozenError(context, self));
            }

            if (self.IsInitialized) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("already initialized regexp"));
            }
        }

        [RubyMethod("initialize", RubyMethodAttributes.PrivateInstance)]
        public static RubyRegex/*!*/ Reinitialize(RubyContext/*!*/ context, RubyRegex/*!*/ self, [NotNull]RubyRegex/*!*/ other) {
            RequireUninitialized(context, self);
            RequireInitialized(other);
            self.Set(other.Pattern, other.Options);
            return self;
        }

        [RubyMethod("initialize", RubyMethodAttributes.PrivateInstance)]
        public static RubyRegex/*!*/ Reinitialize(RubyContext/*!*/ context, RubyRegex/*!*/ self,
            [NotNull]RubyRegex/*!*/ regex, int options, [Keywords, Optional]object keywords) {

            return Reinitialize(context, self, regex, (object)options, keywords);
        }

        [RubyMethod("initialize", RubyMethodAttributes.PrivateInstance)]
        public static RubyRegex/*!*/ Reinitialize(RubyContext/*!*/ context, RubyRegex/*!*/ self,
            [NotNull]RubyRegex/*!*/ regex, [Optional]object ignoreCase, [Keywords, Optional]object keywords) {

            double? timeout = TakeTimeout(context, ref ignoreCase, keywords);
            ReportFlagsIgnoredWarning(context, ignoreCase);
            Reinitialize(context, self, regex);
            self.Timeout = timeout;
            return self;
        }

        [RubyMethod("initialize", RubyMethodAttributes.PrivateInstance)]
        public static RubyRegex/*!*/ Reinitialize(RubyContext/*!*/ context, RubyRegex/*!*/ self,
            [DefaultProtocol, NotNull]MutableString/*!*/ pattern, [Optional]object options, [Keywords, Optional]object keywords) {

            RequireUninitialized(context, self);
            double? timeout = TakeTimeout(context, ref options, keywords);
            try {
                self.Set(pattern, MakeOptions(context, options, null));
            } catch (RegexpError e) {
                RubyRegex.ReportWarnings(context, e, pattern);
                throw;
            }
            self.Timeout = timeout;
            self.ReportWarnings(context);
            return self;
        }

        // Flags given with a Regexp, which has its own: MRI warns for any but false, for nil only in verbose mode.
        private static void ReportFlagsIgnoredWarning(RubyContext/*!*/ context, object options) {
            if (options != Missing.Value && !(options is bool && !(bool)options)) {
                context.ReportWarning("flags ignored", options == null);
            }
        }

        internal static RubyRegexOptions MakeOptions(bool ignoreCase, MutableString encoding) {
            return (ignoreCase ? RubyRegexOptions.IgnoreCase : RubyRegexOptions.NONE) | StringToRegexEncoding(encoding);
        }

        /// <summary>
        /// Regexp.new's second argument. MRI takes an Integer bit vector, a String of i/m/x flags,
        /// nil/false for none, and treats anything else as "true" after warning - notably it never
        /// calls #to_int or #to_str on it.
        /// </summary>
        internal static RubyRegexOptions MakeOptions(RubyContext/*!*/ context, object options, MutableString encoding) {
            RubyRegexOptions result;

            if (options == null || options is bool && !(bool)options || options == Missing.Value) {
                result = RubyRegexOptions.NONE;
            } else if (options is bool) {
                result = RubyRegexOptions.IgnoreCase;
            } else if (options is int) {
                result = PublicToInternalOptions((int)options);
            } else {
                var str = options as MutableString;
                if (str != null) {
                    result = ParseOptionString(str);
                } else {
                    context.ReportWarning("expected true or false as ignorecase: " + context.Inspect(options), true);
                    result = RubyRegexOptions.IgnoreCase;
                }
            }

            return result | StringToRegexEncoding(encoding);
        }

        private static RubyRegexOptions ParseOptionString(MutableString/*!*/ flags) {
            var result = RubyRegexOptions.NONE;
            int count = flags.GetCharCount();

            for (int i = 0; i < count; i++) {
                switch (flags.GetChar(i)) {
                    case 'i': result |= RubyRegexOptions.IgnoreCase; break;
                    case 'm': result |= RubyRegexOptions.Multiline; break;
                    case 'x': result |= RubyRegexOptions.Extended; break;
                    default:
                        throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("unknown regexp option: {0}", flags.ToString()));
                }
            }

            return result;
        }

        internal static RubyRegexOptions MakeOptions(int options, MutableString encoding) {
            return PublicToInternalOptions(options) | StringToRegexEncoding(encoding);
        }

        /// <summary>
        /// Maps the bit vector Ruby exposes (IGNORECASE|EXTENDED|MULTILINE|FIXEDENCODING|NOENCODING)
        /// onto the internal flags. The two encoding bits collide with IronRuby's historical
        /// EUC/SJIS/UTF8 numbering, so they have to be translated rather than cast.
        /// </summary>
        internal static RubyRegexOptions PublicToInternalOptions(int options) {
            var result = (RubyRegexOptions)(options & (IGNORECASE | EXTENDED | MULTILINE));

            if ((options & NOENCODING) != 0) {
                result |= RubyRegexOptions.FIXED;
            }

            if ((options & FIXEDENCODING) != 0) {
                result |= RubyRegexOptions.FixedEncoding;
            }

            return result;
        }

        /// <summary>
        /// The inverse of <see cref="PublicToInternalOptions"/>: what Regexp#options returns.
        /// </summary>
        internal static int InternalToPublicOptions(RubyRegexOptions options) {
            int result = (int)(options & (RubyRegexOptions.IgnoreCase | RubyRegexOptions.Extended | RubyRegexOptions.Multiline));

            if ((options & (RubyRegexOptions.EUC | RubyRegexOptions.SJIS | RubyRegexOptions.UTF8 | RubyRegexOptions.FixedEncoding)) != 0) {
                result |= FIXEDENCODING;
            }

            if ((options & RubyRegexOptions.FIXED) != 0) {
                result |= NOENCODING;
            }

            return result;
        }

        internal static RubyRegexOptions StringToRegexEncoding(MutableString encoding) {
            if (MutableString.IsNullOrEmpty(encoding)) {
                return RubyRegexOptions.NONE;
            }

            switch (encoding.GetChar(0)) {
                case 'N':
                case 'n': return RubyRegexOptions.FIXED; 
                case 'E':
                case 'e': return RubyRegexOptions.EUC; 
                case 'S':
                case 's': return RubyRegexOptions.SJIS;
                case 'U':
                case 'u': return RubyRegexOptions.UTF8;
            }

            return RubyRegexOptions.NONE; 
        }
        
        #endregion

        [RubyConstant]
        public const int IGNORECASE = (int)RubyRegexOptions.IgnoreCase;

        [RubyConstant]
        public const int EXTENDED = (int)RubyRegexOptions.Extended;

        [RubyConstant]
        public const int MULTILINE = (int)RubyRegexOptions.Multiline;

        /// <summary>
        /// Set on a regexp whose encoding is fixed by its source or by an /u, /e or /s modifier.
        /// The value is MRI's, not RubyRegexOptions.FixedEncoding's: the two numbering schemes
        /// only agree on IGNORECASE, EXTENDED and MULTILINE.
        /// </summary>
        [RubyConstant]
        public const int FIXEDENCODING = 16;

        /// <summary>
        /// Set by the /n modifier: the regexp matches bytes rather than characters.
        /// </summary>
        [RubyConstant]
        public const int NOENCODING = 32;

        /// <summary>
        /// Returns "(?{enabled-options}-{disabled-options}:{pattern-with-forward-slash-escaped})".
        /// Doesn't escape forward slashes that are already escaped.
        /// </summary>
        [RubyMethod("to_s")]
        public static MutableString/*!*/ ToS(RubyRegex/*!*/ self) {
            // Ruby: doesn't wrap if there is a single embedded expression that evaluates to non-nil:
            // puts(/#{nil}#{/a/}#{nil}/)
            // We don't do that.

            RequireInitialized(self);
            return self.ToMutableString();
        }

        /// <summary>
        /// Returns "/{pattern-with-forward-slash-escaped}/"
        /// Doesn't escape forward slashes that are already escaped.
        /// An uninitialized Regexp shows as a plain object, "#&lt;Regexp:0x...&gt;", as in MRI.
        /// Like String#inspect, it is written for the default internal encoding, or the default
        /// external one when there is none (rb_reg_desc): a character that encoding does not hold
        /// is escaped, so Regexp.new("\u3042").inspect is "/\\u3042/" where the terminal is US-ASCII.
        /// </summary>
        [RubyMethod("inspect")]
        public static MutableString/*!*/ Inspect(RubyContext/*!*/ context, RubyRegex/*!*/ self) {
            if (!self.IsInitialized) {
                return RubyUtils.ObjectToMutableString(context, self);
            }
            return self.Inspect(context.DefaultInternalEncoding ?? context.DefaultExternalEncoding);
        }

        [RubyMethod("options")]
        public static int GetOptions(RubyRegex/*!*/ self) {
            if (!self.IsInitialized) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("uninitialized Regexp"));
            }
            // FIXEDENCODING is set on any regexp whose encoding is pinned, by a modifier or by its
            // source: /\u3042/, /\xc2\xa1/n and /\p{L}/ have it as much as /x/u.
            int result = InternalToPublicOptions(self.Options);
            return self.IsFixedEncoding ? result | FIXEDENCODING : result;
        }

        [RubyMethod("encoding")]
        public static RubyEncoding/*!*/ GetEncoding(RubyRegex/*!*/ self) {
            return self.Encoding;
        }

        /// <summary>
        /// True when the regexp can only match strings of one particular encoding, i.e. when an
        /// encoding modifier other than /n was given or the pattern itself isn't ASCII only.
        /// </summary>
        [RubyMethod("fixed_encoding?")]
        public static bool IsFixedEncoding(RubyRegex/*!*/ self) {
            // an uninitialized Regexp has no flags at all (MRI reads the FIXEDENCODING bit)
            return self.IsInitialized && self.IsFixedEncoding;
        }

        [RubyMethod("names")]
        public static RubyArray/*!*/ GetNames(RubyRegex/*!*/ self) {
            RequireInitialized(self);
            var result = new RubyArray();
            var seen = new List<string>();
            foreach (var name in self.GetGroupNames()) {
                if (!seen.Contains(name)) {
                    seen.Add(name);
                    result.Add(MutableString.Create(name, self.Encoding));
                }
            }
            return result;
        }

        [RubyMethod("named_captures")]
        public static Hash/*!*/ GetNamedCaptures(RubyContext/*!*/ context, RubyRegex/*!*/ self) {
            RequireInitialized(self);
            var result = new Hash(context);
            var names = self.GetGroupNames();
            for (int i = 0; i < names.Length; i++) {
                var key = MutableString.Create(names[i], self.Encoding).Freeze();
                RubyArray indices;
                object existing;
                if (result.TryGetValue(key, out existing)) {
                    indices = (RubyArray)existing;
                } else {
                    indices = new RubyArray();
                    result[key] = indices;
                }
                indices.Add(ScriptingRuntimeHelpers.Int32ToObject(i + 1));
            }
            return result;
        }

        [RubyMethod("casefold?")]
        public static bool IsCaseInsensitive(RubyRegex/*!*/ self) {
            RequireInitialized(self);
            return (self.Options & RubyRegexOptions.IgnoreCase) != 0;
        }

        /// <summary>
        /// Plain match used by the CLR callers (String#=~, String#index, ...): no block, no start
        /// offset, and it still sets $~.
        /// </summary>
        internal static MatchData Match(RubyScope/*!*/ scope, RubyRegex/*!*/ self, MutableString str) {
            return RubyRegex.SetCurrentMatchData(scope, self, str);
        }

        [RubyMethod("match")]
        public static object Match(RubyScope/*!*/ scope, [Optional]BlockParam block, RubyRegex/*!*/ self,
            [DefaultProtocol]MutableString str, [DefaultProtocol, DefaultParameterValue(0)]int start) {

            if (!self.IsInitialized) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("uninitialized Regexp"));
            }

            MatchData match;
            if (str == null) {
                match = null;
            } else {
                self.WarnHistoricalBinaryMatch(scope.RubyContext, str);
                match = self.MatchFromCharacter(str, start, true, true);
            }

            scope.GetInnerMostClosureScope().CurrentMatch = match;

            if (match != null && block != null) {
                object blockResult;
                block.Yield(match, out blockResult);
                return blockResult;
            }

            return match;
        }

        [RubyMethod("match")]
        public static object Match(RubyScope/*!*/ scope, [Optional]BlockParam block, RubyRegex/*!*/ self,
            [NotNull]RubySymbol/*!*/ symbol, [DefaultProtocol, DefaultParameterValue(0)]int start) {

            return Match(scope, block, self, symbol.String, start);
        }

        /// <summary>
        /// Whether the pattern matches from character <paramref name="start"/> on, as Regexp#match
        /// would, but without a MatchData or $~. \A and ^ still mean the start of the string.
        /// </summary>
        [RubyMethod("match?")]
        public static bool IsMatch(RubyRegex/*!*/ self, [DefaultProtocol]MutableString str, [DefaultProtocol, DefaultParameterValue(0)]int start) {
            if (!self.IsInitialized) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("uninitialized Regexp"));
            }
            if (str == null) {
                return false;
            }
            // IR_FAST_SEARCH=0: the MatchData is made and thrown away, as it used to be.
            return MutableStringOps.FastSearchEnabled
                ? self.IsMatchFromCharacter(str, start)
                : self.MatchFromCharacter(str, start, false) != null;
        }

        [RubyMethod("match?")]
        public static bool IsMatch(RubyRegex/*!*/ self, [NotNull]RubySymbol/*!*/ symbol, [DefaultProtocol, DefaultParameterValue(0)]int start) {
            return IsMatch(self, symbol.String, start);
        }

        [RubyMethod("hash")]
        public static int GetHash(RubyRegex/*!*/ self) {
            RequireInitialized(self);
            return self.GetHashCode();
        }

        [RubyMethod("=="), RubyMethod("eql?")]
        public static bool Equals(RubyRegex/*!*/ self, object other) {
            return false;
        }

        [RubyMethod("=="), RubyMethod("eql?")]
        public static bool Equals(RubyContext/*!*/ context, RubyRegex/*!*/ self, [NotNull]RubyRegex/*!*/ other) {
            if (ReferenceEquals(self, other)) {
                return true;
            }
            RequireInitialized(self);
            RequireInitialized(other);
            return self.Equals(other);
        }

        [RubyMethod("=~")]
        public static object MatchIndex(RubyScope/*!*/ scope, RubyRegex/*!*/ self, [DefaultProtocol]MutableString/*!*/ str) {
            MatchData match = RubyRegex.SetCurrentMatchData(scope, self, str);
            return (match != null) ? ScriptingRuntimeHelpers.Int32ToObject(match.CharacterIndex) : null;
        }

        [RubyMethod("=~")]
        public static object MatchIndex(RubyScope/*!*/ scope, RubyRegex/*!*/ self, [NotNull]RubySymbol/*!*/ symbol) {
            return MatchIndex(scope, self, symbol.String);
        }

        [RubyMethod("===")]
        public static bool CaseCompare(ConversionStorage<MutableString>/*!*/ stringTryCast, RubyScope/*!*/ scope, RubyRegex/*!*/ self, object obj) {
            MutableString str = RegexpOperand(stringTryCast, obj);
            if (str == null) {
                // MRI's rb_reg_eqq clears $~ for an operand that is not a String.
                scope.GetInnerMostClosureScope().CurrentMatch = null;
                return false;
            }
            return Match(scope, self, str) != null;
        }

        /// <summary>
        /// MRI's reg_operand: what a Regexp matches against is a String, or a Symbol standing
        /// for its own name. That is a special case of Regexp's own, not of the implicit String
        /// conversion - `"a" + :b` is still a TypeError. Answers null if it is neither.
        /// </summary>
        private static MutableString RegexpOperand(ConversionStorage<MutableString>/*!*/ stringTryCast, object obj) {
            var symbol = obj as RubySymbol;
            if (symbol != null) {
                return symbol.String;
            }
            return Protocols.TryCastToString(stringTryCast, obj);
        }

        [RubyMethod("~")]
        public static object ImplicitMatch(ConversionStorage<MutableString>/*!*/ stringCast, RubyScope/*!*/ scope, RubyRegex/*!*/ self) {
            // rb_reg_match2: anything but a String in $_ (nil, typically) clears $~ and answers
            // nil, before the regexp itself is even looked at
            var closureScope = scope.GetInnerMostClosureScope();
            var line = closureScope.LastInputLine as MutableString;
            if (line == null) {
                closureScope.CurrentMatch = null;
                return null;
            }
            return MatchIndex(scope, self, line);
        }

        [RubyMethod("source")]
        public static MutableString/*!*/ Source(RubyRegex/*!*/ self) {
            RequireInitialized(self);
            // The source carries the regexp's own encoding, not the encoding of whatever string it
            // was built from: Regexp.new("abc") is US-ASCII even when "abc" was BINARY.
            var result = self.Pattern.Clone();
            result.ForceEncoding(self.Encoding);
            return result;
        }

        [RubyMethod("escape", RubyMethodAttributes.PublicSingleton)]
        [RubyMethod("quote", RubyMethodAttributes.PublicSingleton)]
        public static MutableString/*!*/ Escape(RubyClass/*!*/ self, [NotNull]RubySymbol/*!*/ symbol) {
            return Escape(self, symbol.String);
        }

        [RubyMethod("escape", RubyMethodAttributes.PublicSingleton)]
        [RubyMethod("quote", RubyMethodAttributes.PublicSingleton)]
        public static MutableString/*!*/ Escape(RubyClass/*!*/ self, [DefaultProtocol, NotNull]MutableString/*!*/ str) {
            MutableString result = RubyRegex.Escape(str);
            // rb_reg_quote: an ASCII-only string in an ASCII-compatible encoding comes back US-ASCII.
            if (str.Encoding.IsAsciiIdentity && result.IsAscii()) {
                result.ForceEncoding(RubyEncoding.Ascii);
            }
            return result;
        }

        [RubyMethod("try_convert", RubyMethodAttributes.PublicSingleton)]
        public static RubyRegex TryConvert(RespondToStorage/*!*/ respondToStorage, UnaryOpStorage/*!*/ toRegexpStorage,
            RubyClass/*!*/ self, object obj) {

            var regex = obj as RubyRegex;
            if (regex != null) {
                return regex;
            }

            if (!Protocols.RespondTo(respondToStorage, obj, "to_regexp")) {
                return null;
            }

            var site = toRegexpStorage.GetCallSite("to_regexp");
            object result = site.Target(site, obj);

            regex = result as RubyRegex;
            if (regex == null) {
                var context = respondToStorage.Context;
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("can't convert {0} to Regexp ({0}#to_regexp gives {1})",
                    context.GetClassDisplayName(obj), context.GetClassDisplayName(result)
                ));
            }

            return regex;
        }

        /// <summary>
        /// Whether MRI's matcher would match the pattern in linear time: whether it is free of the
        /// constructs its match cache cannot handle (RubyRegex.IsLinearTime).
        /// </summary>
        [RubyMethod("linear_time?", RubyMethodAttributes.PublicSingleton)]
        public static bool IsLinearTime(RubyContext/*!*/ context, RubyClass/*!*/ self, [NotNull]RubyRegex/*!*/ regex, [Optional]object options,
            [Keywords, Optional]object keywords) {

            RequireInitialized(regex);
            TakeTimeout(context, ref options, keywords);
            if (options != Missing.Value && options != null) {
                context.ReportWarning("flags ignored");
            }
            return RubyRegex.IsLinearTime(regex.Pattern, (regex.Options & RubyRegexOptions.Extended) != 0);
        }

        [RubyMethod("linear_time?", RubyMethodAttributes.PublicSingleton)]
        public static bool IsLinearTime(RubyContext/*!*/ context, RubyClass/*!*/ self, [DefaultProtocol, NotNull]MutableString/*!*/ pattern,
            [Optional]object options, [Keywords, Optional]object keywords) {

            TakeTimeout(context, ref options, keywords);
            // the flags are Regexp.new's, and only the x option changes how the source reads
            return RubyRegex.IsLinearTime(pattern, (MakeOptions(context, options, null) & RubyRegexOptions.Extended) != 0);
        }

        [RubyMethod("last_match", RubyMethodAttributes.PublicSingleton)]
        public static MatchData LastMatch(RubyScope/*!*/ scope, RubyClass/*!*/ self) {
            return scope.GetInnerMostClosureScope().CurrentMatch;
        }

        [RubyMethod("last_match", RubyMethodAttributes.PublicSingleton)]
        public static MutableString LastMatch(ConversionStorage<int>/*!*/ fixnumCast, RubyScope/*!*/ scope, RubyClass/*!*/ self,
            object groupIndex) {

            MatchData match = scope.GetInnerMostClosureScope().CurrentMatch;
            if (match == null) {
                // With no match at all MRI answers nil for any argument, without converting it.
                return null;
            }

            string name = GroupName(groupIndex);
            if (name != null) {
                if (!match.HasNamedGroup(name)) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateIndexError("undefined group name reference: {0}", name));
                }
                return match.GetNamedGroupValue(name);
            }

            return match.GetNthGroupValue(Protocols.CastToFixnum(fixnumCast, groupIndex));
        }

        private static string GroupName(object groupIndex) {
            var symbol = groupIndex as RubySymbol;
            if (symbol != null) {
                return symbol.ToString();
            }

            var str = groupIndex as MutableString;
            return str != null ? str.ToString() : null;
        }

        [RubyMethod("union", RubyMethodAttributes.PublicSingleton)]
        public static RubyRegex/*!*/ Union(ConversionStorage<MutableString>/*!*/ stringCast, RespondToStorage/*!*/ respondToStorage,
            UnaryOpStorage/*!*/ toRegexpStorage, ConversionStorage<IList>/*!*/ toAry, RubyClass/*!*/ self, [NotNull]object/*!*/ obj) {

            IList list = Protocols.TryCastToArray(toAry, obj);
            if (list != null) {
                return Union(stringCast, respondToStorage, toRegexpStorage, list);
            }

            return Union(stringCast, respondToStorage, toRegexpStorage, new object[] { obj });
        }

        [RubyMethod("union", RubyMethodAttributes.PublicSingleton)]
        public static RubyRegex/*!*/ Union(ConversionStorage<MutableString>/*!*/ stringCast, RespondToStorage/*!*/ respondToStorage,
            UnaryOpStorage/*!*/ toRegexpStorage, RubyClass/*!*/ self, [NotNull]IList/*!*/ objs) {

            return Union(stringCast, respondToStorage, toRegexpStorage, objs);
        }

        [RubyMethod("union", RubyMethodAttributes.PublicSingleton)]
        public static RubyRegex/*!*/ Union(ConversionStorage<MutableString>/*!*/ stringCast, RespondToStorage/*!*/ respondToStorage,
            UnaryOpStorage/*!*/ toRegexpStorage, RubyClass/*!*/ self, [NotNullItems]params object/*!*/[]/*!*/ objs) {

            return Union(stringCast, respondToStorage, toRegexpStorage, objs);
        }

        private static RubyRegex/*!*/ Union(ConversionStorage<MutableString>/*!*/ stringCast, RespondToStorage/*!*/ respondToStorage,
            UnaryOpStorage/*!*/ toRegexpStorage, ICollection/*!*/ objs) {

            if (objs.Count == 0) {
                return new RubyRegex(MutableString.CreateAscii("(?!)"), RubyRegexOptions.NONE);
            }

            // Each part is either a Regexp, which contributes its (?opts:...) form, or a string
            // whose metacharacters are escaped. The result's encoding is negotiated first, because
            // a conflict there is an error rather than a regexp.
            var parts = new List<object>(objs.Count);
            foreach (var obj in objs) {
                var regex = obj as RubyRegex;
                if (regex == null) {
                    regex = TryConvert(respondToStorage, toRegexpStorage, null, obj);
                }
                if (regex != null) {
                    parts.Add(regex);
                } else if (objs.Count == 1 && obj is RubySymbol) {
                    parts.Add(((RubySymbol)obj).String);
                } else {
                    parts.Add(Protocols.CastToString(stringCast, obj));
                }
            }

            if (parts.Count == 1) {
                var single = parts[0] as RubyRegex;
                if (single != null) {
                    return single;
                }
            }

            var encoding = NegotiateUnionEncoding(parts);

            // A string with bytes that are not valid in its encoding makes no pattern, and MRI says
            // so about the whole source: Regexp.union("a", "\xFF") is "invalid multibyte character: /a|\xFF/".
            foreach (var part in parts) {
                var str = part as MutableString;
                if (str != null && str.Encoding != RubyEncoding.Binary && str.ContainsInvalidCharacters()) {
                    MutableString source = MutableString.CreateBinary(encoding);
                    for (int i = 0; i < parts.Count; i++) {
                        if (i > 0) {
                            source.Append('|');
                        }
                        var regex = parts[i] as RubyRegex;
                        if (regex != null) {
                            regex.AppendTo(source, false);
                        } else {
                            source.Append(((MutableString)parts[i]).ToByteArray());
                        }
                    }
                    RubyRegex.RequireValidPattern(source);
                }
            }

            MutableString result = MutableString.CreateMutable(encoding);
            for (int i = 0; i < parts.Count; i++) {
                if (i > 0) {
                    result.Append('|');
                }

                var regex = parts[i] as RubyRegex;
                if (regex != null) {
                    // its bytes as they are: a US-ASCII regexp may hold bytes outside ASCII
                    // (RubyRegex.HasLiteralNonAscii), tagged with whatever encoding its source had
                    result.Append(regex.AppendTo(MutableString.CreateBinary(), false).ToByteArray());
                } else {
                    result.Append(RubyRegex.Escape((MutableString)parts[i]));
                }
            }

            // Such bytes can also leave the source as a whole invalid in its encoding:
            // Regexp.union(Regexp.new("\\\xFF".b), /\u00FF/) is UTF-8.
            try {
                RubyRegex.RequireValidPattern(result, RubyRegexOptions.NONE);
            } catch (RegexpError e) {
                RubyRegex.DescribeIn(e, stringCast.Context);
                throw;
            }
            return new RubyRegex(result, RubyRegexOptions.NONE);
        }

        /// <summary>
        /// MRI's rb_reg_s_union, which takes the parts in order. Only the parts that are not ASCII
        /// only get a say in the result's encoding: the ASCII incompatible ones have to agree, and
        /// so do the others; an ASCII incompatible part goes with neither an ASCII only part nor
        /// one of another encoding that is not ASCII only. Each part's text is then appended to
        /// the source (rb_str_append), which can still fail: a US-ASCII regexp that holds bytes
        /// outside ASCII (RubyRegex.HasLiteralNonAscii) has a say in nothing, but its text is not
        /// ASCII only. The source is BINARY when no part had a say, which Regexp.new makes
        /// US-ASCII when it can.
        /// </summary>
        private static RubyEncoding/*!*/ NegotiateUnionEncoding(List<object>/*!*/ parts) {
            RubyEncoding incompatible = null, compatibleFixed = null;
            bool hasAsciiOnlyPart = false;
            RubyEncoding sourceEncoding = null;
            bool sourceIsAscii = true;

            foreach (var part in parts) {
                RubyEncoding encoding, textEncoding;
                bool isFixed, textIsAscii;
                var regex = part as RubyRegex;
                if (regex != null) {
                    // rb_reg_fixed_encoding_p: a regexp has a say when its encoding is pinned, by a
                    // modifier or by its source (non-ASCII text, a \u escape, a \p property)
                    encoding = textEncoding = regex.Encoding;
                    isFixed = regex.IsFixedEncoding;
                    textIsAscii = regex.TextPattern.IsAscii();
                } else {
                    var str = (MutableString)part;
                    encoding = str.Encoding;
                    isFixed = !IsAsciiOnly(str);
                    // Regexp.escape: US-ASCII when ASCII only
                    textIsAscii = encoding.IsAsciiIdentity && str.IsAscii();
                    textEncoding = textIsAscii ? RubyEncoding.Ascii : encoding;
                }

                if (!encoding.IsAsciiIdentity) {
                    if (incompatible == null) {
                        incompatible = encoding;
                    } else if (incompatible != encoding) {
                        throw IncompatibleEncodings(incompatible, encoding);
                    }
                } else if (isFixed) {
                    if (compatibleFixed == null) {
                        compatibleFixed = encoding;
                    } else if (compatibleFixed != encoding) {
                        throw IncompatibleEncodings(compatibleFixed, encoding);
                    }
                } else {
                    hasAsciiOnlyPart = true;
                }

                if (incompatible != null) {
                    if (hasAsciiOnlyPart) {
                        throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("ASCII incompatible encoding: {0}", incompatible.Name));
                    }
                    if (compatibleFixed != null) {
                        throw IncompatibleEncodings(incompatible, compatibleFixed);
                    }
                }

                if (sourceEncoding != null && sourceEncoding != textEncoding && !sourceIsAscii && !textIsAscii) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateEncodingCompatibilityError(sourceEncoding, textEncoding));
                }
                if (sourceEncoding == null || sourceIsAscii && !textIsAscii) {
                    sourceEncoding = textEncoding;
                }
                sourceIsAscii &= textIsAscii;
            }

            return incompatible ?? compatibleFixed ?? RubyEncoding.Binary;
        }

        private static Exception/*!*/ IncompatibleEncodings(RubyEncoding/*!*/ first, RubyEncoding/*!*/ second) {
            return RubyExceptions.CreateArgumentError("incompatible encodings: {0} and {1}", first.Name, second.Name);
        }

        private static bool IsAsciiOnly(MutableString/*!*/ str) {
            // rb_enc_str_asciionly_p. An ASCII incompatible encoding is never "ASCII only" however
            // plain its characters look: "a" in UTF-16LE is the two bytes 61 00. What looks like
            // an escape in the string does not count: Regexp.union quotes the backslash.
            return str.Encoding.IsAsciiIdentity && str.IsAscii();
        }
    }
}
