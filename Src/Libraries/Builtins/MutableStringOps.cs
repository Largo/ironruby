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
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Numerics;
using Microsoft.Scripting.Runtime;
using Microsoft.Scripting.Utils;
using IronRuby.Compiler;
using IronRuby.Runtime;
using IronRuby.Runtime.Calls;

namespace IronRuby.Builtins {
    using BinaryOpStorageWithScope = CallSiteStorage<Func<CallSite, RubyScope, object, object, object>>;

    [RubyClass("String", Extends = typeof(MutableString), Inherits = typeof(Object))]
    [Includes(typeof(Comparable))]
    public class MutableStringOps {

        // MRI defines new on the class itself (String.singleton_methods(false) includes it); it
        // does exactly what Class#new does.
        [RubyMethod("new", RubyMethodAttributes.PublicSingleton)]
        public static RuleGenerator/*!*/ New() {
            return new RuleGenerator(RuleGenerators.InstanceConstructor);
        }

        [RubyConstructor]
        public static MutableString/*!*/ Create(RubyClass/*!*/ self) {
            return MutableString.CreateEmpty();
        }
        
        [RubyConstructor]
        public static MutableString/*!*/ Create(RubyClass/*!*/ self, [DefaultProtocol, NotNull]MutableString/*!*/ value) {
            return MutableString.Create(value);
        }

        // Ruby 2.x: String.new(str, encoding: enc, capacity: n). The capacity is only a hint
        // about how much room to reserve, so it is accepted and ignored.
        [RubyConstructor]
        public static MutableString/*!*/ Create(ConversionStorage<MutableString>/*!*/ toStr, RubyContext/*!*/ context, RubyClass/*!*/ self,
            [DefaultProtocol, Optional, NotNull]MutableString value, [Keywords, NotNull]IDictionary<object, object>/*!*/ options) {

            MutableString result = (value != null) ? MutableString.Create(value) : MutableString.CreateEmpty();
            foreach (var entry in options) {
                var name = (entry.Key as RubySymbol)?.ToString();
                if (name == "encoding") {
                    if (entry.Value != null) {
                        result.ForceEncoding(Protocols.ConvertToEncoding(toStr, entry.Value));
                    }
                } else if (name != "capacity") {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("unknown keyword: {0}", context.Inspect(entry.Key).ToString()));
                }
            }
            return result;
        }

        [RubyConstructor]
        public static MutableString/*!*/ Create(RubyClass/*!*/ self, [NotNull]byte[]/*!*/ value) {
            return MutableString.CreateBinary(value);
        }

        // MRI defines #freeze and #hash on String itself (#owner, instance_methods(false), super), with Kernel's behaviour; a C#
        // method rather than a copy of Kernel's, which a call cannot bind as quickly.
        [RubyMethod("freeze")]
        public static MutableString/*!*/ Freeze(RubyContext/*!*/ context, MutableString/*!*/ self) {
            KernelOps.Freeze(context, self);
            return self;
        }

        [RubyMethod("hash")]
        public static int GetHashCode(MutableString/*!*/ self) {
            return self.GetHashCode();
        }

        #region Helpers

        // Ruby indexes a String by character, the CLR by UTF-16 code unit, and the two differ for
        // a character above U+FFFF (a surrogate pair). The methods that take or answer an index
        // work in characters - GetCharacterLength - and translate to CLR indices only at the
        // point they touch the content, with MutableString.ToClrIndex / ToClrRange /
        // ToCharacterIndex (MutableString.CharIndex.cs). For a string without pairs every one
        // of those is the identity decided by a cached flag.

        /// <summary>
        /// The length in characters, as Ruby counts it, with the content switched to characters so
        /// that the CLR indices translated from it address characters too.
        /// </summary>
        internal static int GetCharacterLength(MutableString/*!*/ self) {
            self.PrepareForCharacterRead();
            return self.KnowsCharIndexIsClrIndex ? self.GetCharCount() : self.GetCharacterCount();
        }

        /// <summary>
        /// The characters [start, start + count), both already normalized against
        /// GetCharacterLength.
        /// </summary>
        internal static MutableString/*!*/ GetCharacterSlice(MutableString/*!*/ self, int start, int count) {
            self.ToClrRange(ref start, ref count);
            return self.GetSlice(start, count);
        }

        internal static bool InExclusiveRangeNormalized(int length, ref int index) {
            if (index < 0) {
                index = index + length;
            }
            return index >= 0 && index < length;
        }

        private static bool InInclusiveRangeNormalized(int length, ref int index) {
            if (index < 0) {
                index = index + length;
            }
            return index >= 0 && index <= length;
        }

        internal static bool NormalizeSubstringRange(ConversionStorage<int>/*!*/ fixnumCast, Range/*!*/ range, int length, out int begin, out int count) {
            // Ruby 2.6/2.7 beginless and endless ranges: a missing bound is the
            // start resp. the end of the string, and an open end is never exclusive.
            begin = (range.Begin == null) ? 0 : IListOps.CastToRangeComponent(fixnumCast, range.Begin);

            begin = IListOps.NormalizeIndex(length, begin);
            if (begin < 0 || begin > length) {
                count = 0;
                return false;
            }

            if (range.End == null) {
                count = length - begin;
                return true;
            }

            int end = IListOps.NormalizeIndex(length, IListOps.CastToRangeComponent(fixnumCast, range.End));

            count = range.ExcludeEnd ? end - begin : end - begin + 1;
            return true;
        }

        internal static bool NormalizeSubstringRange(int length, ref int start, ref int count) {
            if (start < 0) {
                start += length;
            }

            if (start < 0 || start >= length || count < 0) {
                return false;
            }

            // In long arithmetic: a count near Int32.MaxValue would otherwise overflow past the
            // clamp and ask for a string of that length.
            if ((long)start + count > length) {
                count = length - start;
            }

            return true;
        }

        internal static int NormalizeInsertIndex(int index, int length) {
            int result = index < 0 ? index + length + 1 : index;
            if (result > length || result < 0) {
                // MRI inserts before index + 1 for a negative index and reports that one
                throw RubyExceptionData.Unkept(RubyExceptions.CreateIndexError("index {0} out of string", index < 0 ? index + 1 : index));
            }
            return result;
        }
        
        // Parses interval strings that are of this form:
        //
        // abc         # abc
        // abc-efg-h   # abcdefgh
        // ^abc        # all characters in range 0-255 except abc
        // \x00-0xDD   # all characters in hex range
        public class IntervalParser {
            private readonly MutableString/*!*/ _range;
            private int _pos;
            private bool _rangeStarted;
            private int _startRange;

            public IntervalParser(MutableString/*!*/ range) {
                _range = range;
                _pos = 0;
                _rangeStarted = false;
            }

            public int PeekChar() {
                return _pos >= _range.Length ? -1 : _range.GetChar(_pos);
            }

            public int GetChar() {
                return _pos >= _range.Length ? -1 : _range.GetChar(_pos++);
            }

            public int NextToken() {
                int current = GetChar();

                if (current == '\\') {
                    int next = PeekChar();
                    switch (next) {
                        case 'x':
                            _pos++;
                            int digit1 = Tokenizer.ToDigit(GetChar());
                            int digit2 = Tokenizer.ToDigit(GetChar());

                            if (digit1 >= 16) {
                                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("Invalid escape character syntax"));
                            }

                            if (digit2 >= 16) {
                                current = digit1;
                            } else {
                                current = ((digit1 << 4) + digit2);
                            }
                            break;

                        case 't':
                            current = '\t';
                            break;

                        case 'n':
                            current = '\n';
                            break;

                        case 'r':
                            current = '\r';
                            break;

                        case 'v':
                            current = '\v';
                            break;

                        case '\\':
                            current = '\\';
                            break;

                        default:
                            break;
                    }
                }

                return current;
            }

            public BitArray/*!*/ Parse() {
                _pos = 0;

                BitArray result = new BitArray(256);
                if (_range.Length == 0) {
                    return result;
                }

                bool negate = false;
                if (_range.StartsWith('^')) {
                    // Special case of ^
                    if (_range.GetLength() == 1) {
                        result.Set('^', true);
                        return result;
                    }

                    negate = true;
                    _pos = 1;
                    result.Not();
                }

                int c;
                while ((c = NextToken()) != -1) {
                    if (_rangeStarted) {
                        // _startRange - c. ignore ranges which are the reverse sequence
                        if (_startRange <= c) {
                            for (int i = _startRange; i <= c; ++i)
                                result.Set(i, !negate);
                        }
                        _rangeStarted = false;
                    } else {
                        int p = PeekChar();
                        if (p == '-') {
                            // z- is treated as a literal 'z', '-'
                            if (_pos == _range.Length - 1) {
                                result.Set(c, !negate);
                                result.Set('-', !negate);
                                break;
                            }

                            _startRange = c;
                            if (_rangeStarted) {
                                result.Set('-', !negate);
                                _rangeStarted = false;
                            } else {
                                _rangeStarted = true;
                            }
                            _pos++; // consume -
                        } else {
                            result.Set(c, !negate);
                        }
                    }
                }

                return result;
            }
        }

        public class RangeParser {

            private readonly MutableString[]/*!*/ _ranges;

            public RangeParser(params MutableString[]/*!*/ ranges) {
                ContractUtils.RequiresNotNull(ranges, "ranges");
                _ranges = ranges;
            }

            public BitArray Parse() {
                BitArray result = new IntervalParser(_ranges[0]).Parse();
                for (int i = 1; i < _ranges.Length; i++) {
                    result.And(new IntervalParser(_ranges[i]).Parse());
                }
                return result;
            }
        }

        /// <summary>
        /// The set of characters a tr-style selector ("a-z", "^abc", "a\\-b") describes.
        ///
        /// This replaces IntervalParser.Parse's 256-entry BitArray for #count, #delete and
        /// #squeeze: a selector may name any character, not just a Latin-1 one, and an
        /// unrepresentable one used to index past the end of the bit array and surface as a
        /// CLR IndexOutOfRangeException. The parse follows MRI's trnext: a backslash escapes
        /// the next character unless it is the last one, a trailing '-' is a literal, and a
        /// descending range is an error rather than an empty set.
        /// </summary>
        public sealed class CharacterSelector {
            private readonly bool _negated;
            private readonly HashSet<int>/*!*/ _singles = new HashSet<int>();
            private readonly List<int>/*!*/ _rangeBounds = new List<int>();

            private CharacterSelector(bool negated) {
                _negated = negated;
            }

            // Which of the ASCII characters the selector picks, bit c of _ascii0 (c < 64) or of
            // _ascii1 (64 <= c < 128), negation applied: the common case answers with a shift.
            private ulong _ascii0, _ascii1;

            internal ulong Ascii0 { get { return _ascii0; } }
            internal ulong Ascii1 { get { return _ascii1; } }

            // the largest character named, single or range end
            private int _maxCharacter = -1;

            /// <summary>No character above U+007F is selected.</summary>
            internal bool SelectsOnlyAscii {
                get { return !_negated && _maxCharacter < 128; }
            }

            private void ComputeAsciiMask() {
                ulong m0 = 0, m1 = 0;
                foreach (int c in _singles) {
                    SetAsciiBit(ref m0, ref m1, c);
                }
                for (int i = 0; i < _rangeBounds.Count; i += 2) {
                    int last = Math.Min(_rangeBounds[i + 1], 127);
                    for (int c = Math.Max(_rangeBounds[i], 0); c <= last; c++) {
                        SetAsciiBit(ref m0, ref m1, c);
                    }
                }
                _ascii0 = _negated ? ~m0 : m0;
                _ascii1 = _negated ? ~m1 : m1;
            }

            private static void SetAsciiBit(ref ulong m0, ref ulong m1, int c) {
                if ((uint)c < 64) {
                    m0 |= 1UL << c;
                } else if ((uint)c < 128) {
                    m1 |= 1UL << (c - 64);
                }
            }

            public bool Contains(int c) {
                if ((uint)c < 128) {
                    return ((c < 64 ? _ascii0 >> c : _ascii1 >> (c - 64)) & 1) != 0;
                }
                return ContainsSlow(c);
            }

            private bool ContainsSlow(int c) {
                bool hit = _singles.Contains(c);
                if (!hit) {
                    for (int i = 0; i < _rangeBounds.Count; i += 2) {
                        if (c >= _rangeBounds[i] && c <= _rangeBounds[i + 1]) {
                            hit = true;
                            break;
                        }
                    }
                }
                return _negated ? !hit : hit;
            }

            private static int CodepointAt(MutableString/*!*/ str, ref int position) {
                char c = str.GetChar(position++);
                if (Char.IsHighSurrogate(c) && position < str.Length) {
                    char low = str.GetChar(position);
                    if (Char.IsLowSurrogate(low)) {
                        position++;
                        return Char.ConvertToUtf32(c, low);
                    }
                }
                return c;
            }

            public static CharacterSelector/*!*/ Parse(MutableString/*!*/ selector) {
                selector.PrepareForCharacterRead();
                int length = selector.Length;
                int position = 0;

                // A lone "^" selects the circumflex itself.
                bool negated = length > 1 && selector.GetChar(0) == '^';
                if (negated) {
                    position = 1;
                }

                var result = new CharacterSelector(negated);
                while (position < length) {
                    if (selector.GetChar(position) == '\\' && position < length - 1) {
                        position++;
                    }
                    int first = CodepointAt(selector, ref position);

                    // "a-z" is a range only when something follows the dash.
                    if (position < length - 1 && selector.GetChar(position) == '-') {
                        position++;
                        int last = CodepointAt(selector, ref position);
                        if (first > last) {
                            if (first < 0x80 && last < 0x80) {
                                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError(
                                    String.Format("invalid range \"{0}-{1}\" in string transliteration", (char)first, (char)last)
                                ));
                            }
                            throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("invalid range in string transliteration"));
                        }
                        result._rangeBounds.Add(first);
                        result._rangeBounds.Add(last);
                        result._maxCharacter = Math.Max(result._maxCharacter, last);
                    } else {
                        result._singles.Add(first);
                        result._maxCharacter = Math.Max(result._maxCharacter, first);
                    }
                }

                result.ComputeAsciiMask();
                return result;
            }
        }

        /// <summary>A character is selected when every one of the selectors picks it.</summary>
        public sealed class CharacterSelectorSet {
            private readonly CharacterSelector[]/*!*/ _selectors;

            // the intersection of the selectors' ASCII masks, see CharacterSelector
            private readonly ulong _ascii0, _ascii1;

            // Nothing above U+007F is selected, so a non-ASCII character needs no test.
            private readonly bool _asciiOnly;

            // The one character selected, when that is all the set is ("l"), else -1: the
            // vectorized MemoryExtensions.Count counts it many characters at a time. (Deleting
            // it by searching for each occurrence is slower than the plain loop when it is
            // frequent, as "l" is in English text.)
            private readonly int _single;

            private CharacterSelectorSet(CharacterSelector[]/*!*/ selectors) {
                _selectors = selectors;
                ulong m0 = UInt64.MaxValue, m1 = UInt64.MaxValue;
                bool asciiOnly = false;
                foreach (var selector in selectors) {
                    m0 &= selector.Ascii0;
                    m1 &= selector.Ascii1;
                    asciiOnly |= selector.SelectsOnlyAscii;
                }
                _ascii0 = m0;
                _ascii1 = m1;
                _asciiOnly = asciiOnly;

                _single = -1;
                if (asciiOnly && BitOperations.PopCount(m0) + BitOperations.PopCount(m1) == 1) {
                    _single = (m0 != 0) ? BitOperations.TrailingZeroCount(m0) : 64 + BitOperations.TrailingZeroCount(m1);
                }
            }

            // Inlined into the callers' per-character loops (the loop for the rest would keep it
            // from being inlined, and the call cost more than the test).
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool Contains(int c) {
                if ((uint)c < 128) {
                    return (((c < 64 ? _ascii0 : _ascii1) >> (c & 63)) & 1) != 0;
                }
                return ContainsNonAscii(c);
            }

            // kept out of the loops that call it, which it would otherwise crowd out of registers
            [MethodImpl(MethodImplOptions.NoInlining)]
            private bool ContainsNonAscii(int c) {
                for (int i = 0; i < _selectors.Length; i++) {
                    if (!_selectors[i].Contains(c)) {
                        return false;
                    }
                }
                return true;
            }

            // From this many characters on, the loops look the ASCII characters up in a table of
            // the masks' bits, built on first use: one load per character, about two thirds of the
            // time of picking a mask and shifting it. Building it costs about as much as 200
            // characters do, so a short string does without.
            private const int TableThreshold = 256;

            private byte[] _asciiTable;

            private byte[]/*!*/ GetAsciiTable() {
                byte[] table = _asciiTable;
                if (table == null) {
                    table = new byte[128];
                    ulong m0 = _ascii0, m1 = _ascii1;
                    for (int c = 0; c < 64; c++) {
                        table[c] = (byte)((m0 >> c) & 1);
                        table[c + 64] = (byte)((m1 >> c) & 1);
                    }
                    _asciiTable = table;
                }
                return table;
            }

            /// <summary>Whether the character with code <paramref name="c"/> is selected, as 0 or 1.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal int Selected(int c) {
                if ((uint)c < 128) {
                    return (int)(((c < 64 ? _ascii0 : _ascii1) >> (c & 63)) & 1);
                }
                return (!_asciiOnly && ContainsNonAscii(c)) ? 1 : 0;
            }

            // Not inlined: inlined into its caller, a large method, the loop's index lived on the
            // stack and each character waited for it to be stored and reloaded (about 3x slower).
            [MethodImpl(MethodImplOptions.NoInlining)]
            public int Count(ReadOnlySpan<char> chars) {
                if (_single >= 0) {
                    return chars.Count((char)_single);
                }
                if (chars.Length >= TableThreshold) {
                    byte[] table = GetAsciiTable();
                    int hits = 0;
                    foreach (char c in chars) {
                        if (c < (uint)table.Length) {
                            hits += table[c];
                        } else if (!_asciiOnly && ContainsNonAscii(c)) {
                            hits++;
                        }
                    }
                    return hits;
                }
                ulong ascii0 = _ascii0, ascii1 = _ascii1;
                int count = 0;
                foreach (char c in chars) {
                    if (c < 128) {
                        count += (int)(((c < 64 ? ascii0 : ascii1) >> (c & 63)) & 1);
                    } else if (!_asciiOnly && ContainsNonAscii(c)) {
                        count++;
                    }
                }
                return count;
            }

            [MethodImpl(MethodImplOptions.NoInlining)] // see Count(ReadOnlySpan<char>)
            public int Count(ReadOnlySpan<byte> bytes) {
                if (_single >= 0) {
                    return bytes.Count((byte)_single);
                }
                if (bytes.Length >= TableThreshold) {
                    byte[] table = GetAsciiTable();
                    int hits = 0;
                    foreach (byte b in bytes) {
                        if (b < (uint)table.Length) {
                            hits += table[b];
                        } else if (!_asciiOnly && ContainsNonAscii(b)) {
                            hits++;
                        }
                    }
                    return hits;
                }
                ulong ascii0 = _ascii0, ascii1 = _ascii1;
                int count = 0;
                foreach (byte b in bytes) {
                    if (b < 128) {
                        count += (int)(((b < 64 ? ascii0 : ascii1) >> (b & 63)) & 1);
                    } else if (!_asciiOnly && ContainsNonAscii(b)) {
                        count++;
                    }
                }
                return count;
            }

            // The characters not selected, copied to kept (at least as long as chars); answers how many.
            [MethodImpl(MethodImplOptions.NoInlining)] // see Count(ReadOnlySpan<char>)
            public int CopyUnselected(ReadOnlySpan<char> chars, char[]/*!*/ kept) {
                Debug.Assert(kept.Length >= chars.Length);
                ref char dst = ref MemoryMarshal.GetArrayDataReference(kept);
                int count = 0;
                if (chars.Length >= TableThreshold) {
                    byte[] table = GetAsciiTable();
                    foreach (char c in chars) {
                        Unsafe.Add(ref dst, count) = c;
                        if (c < (uint)table.Length) {
                            count += 1 - table[c];
                        } else if (_asciiOnly || !ContainsNonAscii(c)) {
                            count++;
                        }
                    }
                    return count;
                }
                ulong ascii0 = _ascii0, ascii1 = _ascii1;
                foreach (char c in chars) {
                    // stored unconditionally and kept by advancing past it: no branch to mispredict
                    // (count never passes the index of c, so the store stays inside kept)
                    Unsafe.Add(ref dst, count) = c;
                    if (c < 128) {
                        count += 1 - (int)(((c < 64 ? ascii0 : ascii1) >> (c & 63)) & 1);
                    } else if (_asciiOnly || !ContainsNonAscii(c)) {
                        count++;
                    }
                }
                return count;
            }

            [MethodImpl(MethodImplOptions.NoInlining)] // see Count(ReadOnlySpan<char>)
            public int CopyUnselected(ReadOnlySpan<byte> bytes, byte[]/*!*/ kept) {
                Debug.Assert(kept.Length >= bytes.Length);
                ref byte dst = ref MemoryMarshal.GetArrayDataReference(kept);
                int count = 0;
                if (bytes.Length >= TableThreshold) {
                    byte[] table = GetAsciiTable();
                    foreach (byte b in bytes) {
                        Unsafe.Add(ref dst, count) = b;
                        if (b < (uint)table.Length) {
                            count += 1 - table[b];
                        } else if (_asciiOnly || !ContainsNonAscii(b)) {
                            count++;
                        }
                    }
                    return count;
                }
                ulong ascii0 = _ascii0, ascii1 = _ascii1;
                foreach (byte b in bytes) {
                    Unsafe.Add(ref dst, count) = b;
                    if (b < 128) {
                        count += 1 - (int)(((b < 64 ? ascii0 : ascii1) >> (b & 63)) & 1);
                    } else if (_asciiOnly || !ContainsNonAscii(b)) {
                        count++;
                    }
                }
                return count;
            }

            public static CharacterSelectorSet/*!*/ Parse(MutableString/*!*/ self, MutableString[]/*!*/ selectors) {
                var parsed = new CharacterSelector[selectors.Length];
                for (int i = 0; i < selectors.Length; i++) {
                    self.RequireCompatibleEncoding(selectors[i]);
                    RequireValidEncoding(selectors[i]);
                    parsed[i] = CharacterSelector.Parse(selectors[i]);
                }
                return new CharacterSelectorSet(parsed);
            }
        }

        #endregion


        #region initialize, initialize_copy

        // Reinitialization. Not called when a factory/non-default ctor is called.
        // Nothing is changed, so MRI does not object to a frozen receiver here.
        [RubyMethod("initialize", RubyMethodAttributes.PrivateInstance)]
        public static MutableString/*!*/ Reinitialize(MutableString/*!*/ self) {
            return self;
        }

        // "initialize" not called when a factory/non-default ctor is called.
        // "initialize_copy" called from "dup" and "clone"
        [RubyMethod("initialize", RubyMethodAttributes.PrivateInstance)]
        [RubyMethod("initialize_copy", RubyMethodAttributes.PrivateInstance)]
        public static MutableString/*!*/ Reinitialize(MutableString/*!*/ self, [DefaultProtocol, NotNull]MutableString other) {
            self.RequireNotFrozen();
            if (ReferenceEquals(self, other)) {
                return self;
            }

            // The encoding comes across too: "".send(:initialize, utf16) is a UTF-16 string. The
            // content is shared, copy-on-write, so #dup of a long string does not copy it.
            return self.Replace(other);
        }

        /// <summary>
        /// String#dup, MRI's rb_str_dup_m: a bare string - of class String itself, with no singleton class and no instance
        /// variables - is copied as it is (str_duplicate: the content and the encoding, neither frozen nor chilled) without
        /// calling initialize_dup or initialize_copy, whatever they are; any other goes through Kernel#dup (rb_obj_dup), which
        /// calls them. IR_FAST_DUP=0 sends every string through Kernel#dup.
        /// </summary>
        [RubyMethod("dup")]
        public static object/*!*/ Duplicate(
            CallSiteStorage<Func<CallSite, object, object, object>>/*!*/ initializeCopyStorage,
            CallSiteStorage<Func<CallSite, RubyClass, object>>/*!*/ allocateStorage,
            MutableString/*!*/ self) {

            if (FastDup && self.GetType() == typeof(MutableString) && IsBare(allocateStorage.Context, self)) {
                // the copy constructor: what CreateInstance().Replace(self) leaves, without the empty content made for it
                return self.Clone();
            }
            return KernelOps.Duplicate(initializeCopyStorage, allocateStorage, self);
        }

        private static readonly bool FastDup = Environment.GetEnvironmentVariable("IR_FAST_DUP") != "0";

        // BARE_STRING_P: no instance variables and the class String itself (the caller has seen the CLR type is MutableString,
        // so the class is String unless the string has a singleton class).
        private static bool IsBare(RubyContext/*!*/ context, MutableString/*!*/ self) {
            return context.HasNoInstanceVariablesOrSingleton(self);
        }

        private const int MaxCapacityHint = 1 << 24;

        // String.new(capacity: n) (the prelude's #initialize): the capacity is only a hint about how much room to reserve,
        // which is taken when it is not absurd - a pointer [s].pack("p") wrote stays good while s grows within it, as in MRI.
        [RubyMethod("__ir_reserve__", RubyMethodAttributes.PrivateInstance)]
        public static MutableString/*!*/ Reserve(MutableString/*!*/ self, int capacity) {
            if (capacity > self.Capacity && capacity <= MaxCapacityHint) {
                self.EnsureCapacity(capacity);
            }
            return self;
        }

        [RubyMethod("initialize", RubyMethodAttributes.PrivateInstance)]
        public static MutableString/*!*/ Reinitialize(MutableString/*!*/ self, [NotNull]byte[] other) {
            self.Clear();
            self.Append(other);
            return self;
        }

        #endregion


        #region %, *, +

        [RubyMethod("%")]
        public static MutableString/*!*/ Format(StringFormatterSiteStorage/*!*/ storage, MutableString/*!*/ self, [NotNull]IList/*!*/ args) {
            StringFormatter formatter = new StringFormatter(storage, self.ConvertToString(), self.Encoding, args);
            if (args is RubyArray) {
                formatter.CheckArgumentArray();
            }
            // (not a tail call, which optimized code made of it, taking this frame with it: see RangeOps.Each)
            MutableString result = formatter.Format();
            GC.KeepAlive(formatter);
            return result;
        }

        [RubyMethod("%")]
        public static MutableString/*!*/ Format(StringFormatterSiteStorage/*!*/ storage, ConversionStorage<IList>/*!*/ arrayTryCast,
            MutableString/*!*/ self, object args) {
            // (not a tail call, which optimized code made of it, taking this frame with it: see RangeOps.Each)
            MutableString result = Format(storage, self, Protocols.TryCastToArray(arrayTryCast, args) ?? new[] { args });
            GC.KeepAlive(self);
            return result;
        }

        // encoding aware
        [RubyMethod("*")]
        public static MutableString/*!*/ Repeat(MutableString/*!*/ self, [DefaultProtocol]int times) {
            if (times < 0) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("negative argument"));
            }

            // Ruby 3.0 dropped subclass preservation here: "MyString.new("x") * 2".class is String.
            var result = MutableString.CreateMutable(self.Encoding);
            if (self.IsEmpty) {
                // AppendMultiple would spin `times` times appending nothing: "" * 2_000_000_000 hung.
                return result;
            }
            if ((long)self.GetByteCount() * times > Int32.MaxValue) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("argument too big"));
            }
            return result.AppendMultiple(self, times);
        }

        /// <summary>
        /// A count that does not fit in a Fixnum. MRI's limit is a C long, not an int, so
        /// "" * (2 ** 63 - 1) is "" rather than a RangeError, and only a genuinely out-of-range
        /// count (past a C long) is a RangeError.
        /// </summary>
        [RubyMethod("*")]
        public static MutableString/*!*/ Repeat(MutableString/*!*/ self, [NotNull]BigInteger/*!*/ times) {
            if (times.Sign < 0) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("negative argument"));
            }
            if (times > Int64.MaxValue) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateRangeError("bignum too big to convert into 'long'"));
            }

            // Ruby 3.0 dropped subclass preservation here: "MyString.new("x") * 2".class is String.
            var result = MutableString.CreateMutable(self.Encoding);
            if (self.IsEmpty) {
                return result;
            }
            throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("argument too big"));
        }

        // encoding aware
        [RubyMethod("+")]
        public static MutableString/*!*/ Concatenate(MutableString/*!*/ self, [DefaultProtocol, NotNull]MutableString/*!*/ other) {
            // doesn't create a subclass:
            return self.Concat(other);
        }

        // No Symbol overload: `"a" + :b` is a TypeError in Ruby 1.9 and later, not "ab".

        #endregion

        #region <<, concat

        // encoding aware
        [RubyMethod("<<")]
        [RubyStackTraceOperator]
        public static MutableString/*!*/ Append(MutableString/*!*/ self, [DefaultProtocol, NotNull]MutableString/*!*/ other) {
            // the encodings are resolved after the chilled warning, whose Warning.warn may change the
            // receiver - and the argument, when it is the receiver (rb_str_buf_append)
            self.ReportChilledMutation();
            // (not `return self.Append(other)', which optimized code made a tail call, taking the frame of String#<< with it:
            // the one `str.send(:<<, x)' shows, RubyStackTraceOperatorAttribute. MutableString.Append answers self anyway.)
            self.Append(other);
            return self;
        }

        // #concat of one value: #<<'s, in a frame of its own, as MRI's String#concat has one where String#<< has none
        // (RubyStackTraceOperatorAttribute). Not inlined, which would leave the frame of #<< in its place.

        [RubyMethod("concat")]
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static MutableString/*!*/ Concat(MutableString/*!*/ self, [DefaultProtocol, NotNull]MutableString/*!*/ other) {
            return Append(self, other);
        }

        [RubyMethod("concat")]
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static MutableString/*!*/ Concat(MutableString/*!*/ self, int c) {
            return Append(self, c);
        }

        [RubyMethod("concat")]
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static MutableString/*!*/ Concat(MutableString/*!*/ self, [NotNull]BigInteger/*!*/ c) {
            return Append(self, c);
        }

        [RubyMethod("<<")]
        [RubyStackTraceOperator]
        public static MutableString/*!*/ Append(MutableString/*!*/ self, int c) {
            if (c < 0) {
                // MRI's rb_str_concat checks the receiver first: a frozen string raises FrozenError whatever it is given
                self.RequireNotFrozen();
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateRangeError("{0} out of char range", c));
            }

            // #5855: appending a 0x80-0xff code point to a US-ASCII string widens the receiver
            // to BINARY instead of failing. Integer#chr is stricter - 0x80.chr("US-ASCII") is a
            // RangeError - so this case cannot go through ToChr.
            // The common shapes - a byte onto a binary buffer (protobuf/msgpack encoders), an ASCII
            // character onto an ASCII-compatible string - append in place without building a
            // one-character string first.
            if (c <= 0xff && self.Encoding == RubyEncoding.Binary) {
                return self.Append((byte)c);
            }
            if (c < 0x80 && self.Encoding.IsAsciiIdentity) {
                return self.Append((char)c);
            }
            if (c >= 0x80 && c <= 0xff && self.Encoding == RubyEncoding.Ascii) {
                self.ForceEncoding(RubyEncoding.Binary);
                return self.Append((byte)c);
            }
            // (ToChr may refuse the code: the frozen check comes first, as above)
            self.RequireNotFrozen();
            RequireByteCode(self, (uint)c);
            return self.Append(Integer.ToChr(self.Encoding, self.Encoding, c));
        }

        // MRI's rb_str_concat takes a code onto a BINARY or US-ASCII string as a byte, and one above 0xFF is "256 out of char
        // range" there, where Integer#chr in those encodings says "invalid codepoint 0x100 in ASCII-8BIT".
        private static void RequireByteCode(MutableString/*!*/ self, uint c) {
            if (c > 0xff && (self.Encoding == RubyEncoding.Binary || self.Encoding == RubyEncoding.Ascii)) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateRangeError("{0} out of char range", c));
            }
        }

        [RubyMethod("<<")]
        [RubyStackTraceOperator]
        public static MutableString/*!*/ Append(MutableString/*!*/ self, [NotNull]BigInteger/*!*/ c) {
            self.RequireNotFrozen();

            // A code above the int range is still a number of 32 bits to MRI's rb_str_concat, and
            // a character where the encoding has one that wide: 0x8431A430 in GB18030. A wider
            // one that is still a Fixnum in MRI is named in the message.
            if (c.Sign > 0 && c <= UInt32.MaxValue) {
                RequireByteCode(self, (uint)c);
                return self.Append(Integer.ToChr(self.Encoding, self.Encoding, (uint)c));
            }
            if (c >= -((BigInteger)1 << 62) && c < ((BigInteger)1 << 62)) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateRangeError("{0} out of char range", c));
            }
            throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateRangeError("bignum out of char range"));
        }

        /// <summary>
        /// Anything else: MRI's rb_str_concat checks the receiver before it converts the argument,
        /// so a frozen string raises FrozenError whatever it is given ("a".freeze << Object.new),
        /// where the binder's conversion of a [DefaultProtocol] parameter would raise the TypeError first.
        /// </summary>
        [RubyMethod("<<")]
        [RubyStackTraceOperator]
        public static MutableString/*!*/ Append(ConversionStorage<MutableString>/*!*/ stringCast, MutableString/*!*/ self, object other) {
            self.RequireNotFrozen();
            return self.Append(Protocols.CastToString(stringCast, other));
        }

        // Ruby 1.9 gave #concat - but not #<< - any number of arguments. Each one is an
        // Integer codepoint or something String-convertible, and they are appended in order,
        // so "s.concat(s, s)" triples s rather than looping.
        [RubyMethod("concat")]
        public static MutableString/*!*/ Append(ConversionStorage<MutableString>/*!*/ stringCast, MutableString/*!*/ self,
            [NotNull]params object/*!*/[]/*!*/ others) {
            self.RequireNotFrozen();

            var pieces = new object[others.Length];
            for (int i = 0; i < others.Length; i++) {
                if (others[i] is int || others[i] is long || others[i] is BigInteger) {
                    pieces[i] = others[i];
                } else {
                    // A copy, so that "s.concat(s, s)" sees the original both times.
                    pieces[i] = Protocols.CastToString(stringCast, others[i]).Clone();
                }
            }

            for (int i = 0; i < pieces.Length; i++) {
                if (pieces[i] is int) {
                    Append(self, (int)pieces[i]);
                } else if (pieces[i] is long) {
                    Append(self, (BigInteger)(long)pieces[i]);
                } else if (pieces[i] is BigInteger) {
                    Append(self, (BigInteger)pieces[i]);
                } else {
                    Append(self, (MutableString)pieces[i]);
                }
            }
            return self;
        }

        #endregion

        #region <=>, ==, ===

        [RubyMethod("<=>")]
        public static int Compare(MutableString/*!*/ self, [NotNull]MutableString/*!*/ other) {
            return Math.Sign(self.CompareTo(other));
        }

        [RubyMethod("<=>")]
        public static int Compare(MutableString/*!*/ self, [NotNull]string/*!*/ other) {
            return Math.Sign(self.CompareTo(other));
        }

        /// <summary>Pairs whose inverse comparison is in progress; see Compare below.</summary>
        [ThreadStatic]
        private static List<object> _inverseComparisons;

        [RubyMethod("<=>")]
        public static object Compare(ConversionStorage<MutableString>/*!*/ stringTryCast, BinaryOpStorage/*!*/ comparisonStorage,
            RespondToStorage/*!*/ respondToStorage, MutableString/*!*/ self, object other) {
            // MRI converts with #to_str and compares the result; only when that is not
            // available does it ask the argument to compare itself and negate the answer.
            MutableString converted = (other is RubySymbol) ? null : Protocols.TryCastToString(stringTryCast, other);
            if (converted != null) {
                return ScriptingRuntimeHelpers.Int32ToObject(Compare(self, converted));
            }
            return Compare(comparisonStorage, respondToStorage, (object)self, other);
        }

        /// <summary>
        /// The "ask the other object and negate" half, which is all the CLR String and ClrName
        /// wrappers need.
        /// </summary>
        public static object Compare(BinaryOpStorage/*!*/ comparisonStorage, RespondToStorage/*!*/ respondToStorage,
            object/*!*/ self, object other) {
            if (!Protocols.RespondTo(respondToStorage, other, "<=>")) {
                return null;
            }

            // "other <=> self" may well be defined as "self <=> other", so the pair being
            // compared is remembered and a second, identical question answers nil - which is
            // what MRI's rb_invcmp recursion guard does.
            var pending = _inverseComparisons ?? (_inverseComparisons = new List<object>());
            for (int i = 0; i + 1 < pending.Count; i += 2) {
                if (ReferenceEquals(pending[i], self) && ReferenceEquals(pending[i + 1], other)) {
                    return null;
                }
            }

            pending.Add(self);
            pending.Add(other);
            try {
                var site = comparisonStorage.GetCallSite("<=>");
                object answer = site.Target(site, other, self);
                if (answer == null) {
                    return null;
                }
                // rb_invcmp answers -rb_cmpint(answer): -1, 0 or 1 whatever number the other side gave
                // (2**100 is -1, not -(2**100)), asking a non-Integer how it compares with 0.
                if (answer is int) {
                    int i = (int)answer;
                    return ScriptingRuntimeHelpers.Int32ToObject(i > 0 ? -1 : (i < 0 ? 1 : 0));
                }
                var context = comparisonStorage.Context;
                var greaterThan = context.GetOrCreateSendSite<Func<CallSite, object, object, object>>(">", RubyCallSignature.Simple(1));
                if (RubyOps.IsTrue(greaterThan.Target(greaterThan, answer, ScriptingRuntimeHelpers.Int32ToObject(0)))) {
                    return ScriptingRuntimeHelpers.Int32ToObject(-1);
                }
                var lessThan = context.GetOrCreateSendSite<Func<CallSite, object, object, object>>("<", RubyCallSignature.Simple(1));
                return ScriptingRuntimeHelpers.Int32ToObject(
                    RubyOps.IsTrue(lessThan.Target(lessThan, answer, ScriptingRuntimeHelpers.Int32ToObject(0))) ? 1 : 0);
            } finally {
                pending.RemoveRange(pending.Count - 2, 2);
            }
        }

        [RubyMethod("eql?")]
        public static bool Eql(MutableString/*!*/ lhs, [NotNull]MutableString/*!*/ rhs) {
            return lhs.Equals(rhs);
        }

        [RubyMethod("eql?")]
        public static bool Eql(MutableString/*!*/ lhs, [NotNull]string/*!*/ rhs) {
            return lhs.Equals(rhs);
        }

        [RubyMethod("eql?")]
        public static bool Eql(MutableString/*!*/ lhs, object rhs) {
            return false;
        }

        [RubyMethod("==")]
        [RubyMethod("===")]
        public static bool StringEquals(MutableString/*!*/ lhs, [NotNull]MutableString/*!*/ rhs) {
            return lhs.Equals(rhs);
        }

        [RubyMethod("==")]
        [RubyMethod("===")]
        public static bool StringEquals(MutableString/*!*/ lhs, [NotNull]string/*!*/ rhs) {
            return lhs.Equals(rhs);
        }

        [RubyMethod("==")]
        [RubyMethod("===")]
        public static bool Equals(RespondToStorage/*!*/ respondToStorage, BinaryOpStorage/*!*/ equalsStorage,
            object/*!*/ self, object other) {
            // Self is object so that we can reuse this method.

            if (!Protocols.RespondTo(respondToStorage, other, "to_str")) {
                return false;
            }

            var equals = equalsStorage.GetCallSite("==");
            return Protocols.IsTrue(equals.Target(equals, other, self));
        }

        #endregion


        #region slice!

        [RubyMethod("slice!")]
        public static object RemoveCharInPlace(RubyContext/*!*/ context, MutableString/*!*/ self, [DefaultProtocol]int index) {
            // The frozen check happens before the index is bounds checked: MRI raises
            // FrozenError even when the call would be a no-op.
            self.RequireNotFrozen();

            // Ruby 1.9 returns the character at the index, not its first byte.
            if (!InExclusiveRangeNormalized(GetCharacterLength(self), ref index)) {
                return null;
            }

            int count = 1;
            self.ToClrRange(ref index, ref count);
            MutableString result = self.GetSlice(index, count);
            self.Remove(index, count);
            return result;
        }

        [RubyMethod("slice!")]
        public static MutableString RemoveSubstringInPlace(MutableString/*!*/ self, [DefaultProtocol]int start, [DefaultProtocol]int length) {
            self.RequireNotFrozen();
            if (length < 0) {
                return null;
            }

            int charCount = GetCharacterLength(self);
            if (!InInclusiveRangeNormalized(charCount, ref start)) {
                return null;
            }

            if ((long)start + length > charCount) {
                length = charCount - start;
            }

            self.ToClrRange(ref start, ref length);
            return RemoveClrRange(self, start, length);
        }

        /// <summary>Removes and answers the CLR range [start, start + length).</summary>
        private static MutableString/*!*/ RemoveClrRange(MutableString/*!*/ self, int start, int length) {
            MutableString result = self.GetSlice(start, length);
            self.Remove(start, length);
            return result;
        }

        [RubyMethod("slice!")]
        public static MutableString RemoveSubstringInPlace(ConversionStorage<int>/*!*/ fixnumCast, 
            MutableString/*!*/ self, [NotNull]Range/*!*/ range) {
            self.RequireNotFrozen();
            // Through NormalizeSubstringRange so that a beginless or endless range means the start
            // resp. the end of the string, as it does for #slice: `str.slice!(0..)` clears it.
            int begin, count;
            if (!NormalizeSubstringRange(fixnumCast, range, GetCharacterLength(self), out begin, out count)) {
                return null;
            }

            return count < 0 ? self.CreateDerived() : RemoveSubstringInPlace(self, begin, count);
        }

        [RubyMethod("slice!")]
        public static MutableString RemoveSubstringInPlace(RubyScope/*!*/ scope, MutableString/*!*/ self, [NotNull]RubyRegex/*!*/ regex) {
            self.RequireNotFrozen();
            MatchData match = RegexpOps.Match(scope, regex, self);
            if (match == null) {
                return null;
            }

            return RemoveClrRange(self, match.Index, match.Length);
        }

        [RubyMethod("slice!")]
        public static MutableString RemoveSubstringInPlace(RubyScope/*!*/ scope, MutableString/*!*/ self, 
            [NotNull]RubyRegex/*!*/ regex, [DefaultProtocol]int occurrance) {

            self.RequireNotFrozen();
            MatchData match = RegexpOps.Match(scope, regex, self);
            if (match == null || !RegexpOps.NormalizeGroupIndex(ref occurrance, match.GroupCount)) {
                return null;
            }

            return match.GroupSuccess(occurrance) ?
                RemoveClrRange(self, match.GetGroupStart(occurrance), match.GetGroupLength(occurrance)) : null;
        }

        [RubyMethod("slice!")]
        public static MutableString RemoveSubstringInPlace(MutableString/*!*/ self, [NotNull]MutableString/*!*/ searchStr) {
            self.RequireNotFrozen();
            if (searchStr.IsEmpty) {
                return searchStr.CloneDerived();
            }

            // CLR indices of the character representations: a byte-level operation (#start_with?,
            // #getbyte) may have left either one as bytes.
            // rb_str_index: incompatible encodings are an error before anything is searched
            self.RequireCompatibleEncoding(searchStr);
            if (IsBrokenNeedle(searchStr)) {
                return null;
            }
            self.PrepareForCharacterRead();
            searchStr.PrepareForCharacterRead();
            int index = self.IndexOf(searchStr);
            if (index < 0) {
                return null;
            }

            RemoveClrRange(self, index, searchStr.Length);
            return searchStr.CloneDerived();
        }

        #endregion

        #region [], slice, getbyte, setbyte, ord

        [RubyMethod("[]")]
        [RubyMethod("slice")]
        public static MutableString GetChar(ConversionStorage<int>/*!*/ fixnumCast, RangeValuesStorage/*!*/ rangeValues,
            MutableString/*!*/ self, object index) {
            int i;
            if (index is int) {
                i = (int)index;
            } else {
                // rb_str_aref asks rb_range_beg_len before it converts the index: an object with
                // #begin, #end and #exclude_end? stands for the Range it describes. The range is
                // normalized against the length before those methods ran (MRI reads str_strlen
                // first) and read from the string as they left it.
                int length = GetCharacterLength(self);
                Range range = rangeValues.TryConvert(index);
                if (range != null) {
                    int begin, count;
                    if (!NormalizeSubstringRange(fixnumCast, range, length, out begin, out count)) {
                        return null;
                    }
                    return (count < 0) ? self.CreateDerived() : GetSubstring(self, begin, count);
                }
                i = Protocols.CastToFixnum(fixnumCast, index);
            }
            return GetChar(self, i);
        }

        public static MutableString GetChar(MutableString/*!*/ self, int index) {
            return InExclusiveRangeNormalized(GetCharacterLength(self), ref index) ? GetCharacterSlice(self, index, 1) : null;
        }

        [RubyMethod("[]")]
        [RubyMethod("slice")]
        public static MutableString GetSubstring(MutableString/*!*/ self, [DefaultProtocol]int start, [DefaultProtocol]int count) {
            int charCount = GetCharacterLength(self);
            if (!NormalizeSubstringRange(charCount, ref start, ref count)) {
                return (start == charCount && count >= 0) ? self.CreateDerived() : null;
            }

            // a long substring shares the receiver's array (MutableString.GetSlice), and so does a long tail
            self.ToClrRange(ref start, ref count);
            return self.GetSlice(start, count, true);
        }

        #region byteslice

        // String#[] on byte offsets. Used to be Ruby that made a BINARY copy of the whole string to
        // index it, which made every call cost the length of the receiver.

        [RubyMethod("byteslice")]
        public static MutableString ByteSlice(MutableString/*!*/ self, [DefaultProtocol]int index) {
            return InExclusiveRangeNormalized(self.GetByteCount(), ref index) ? GetByteSubstring(self, index, 1) : null;
        }

        [RubyMethod("byteslice")]
        public static MutableString ByteSlice(MutableString/*!*/ self, [NotNull]BigInteger/*!*/ index) {
            return ByteSlice(self, NarrowIndex(index));
        }

        [RubyMethod("byteslice")]
        public static MutableString ByteSlice(MutableString/*!*/ self, [DefaultProtocol]int start, [DefaultProtocol]int count) {
            int byteCount = self.GetByteCount();
            if (!NormalizeSubstringRange(byteCount, ref start, ref count)) {
                return (start == byteCount && count >= 0) ? self.CreateDerived() : null;
            }
            return GetByteSubstring(self, start, count);
        }

        [RubyMethod("byteslice")]
        public static MutableString ByteSlice(MutableString/*!*/ self, [DefaultProtocol]int start, [NotNull]BigInteger/*!*/ count) {
            return ByteSlice(self, start, NarrowIndex(count));
        }

        [RubyMethod("byteslice")]
        public static MutableString ByteSlice(MutableString/*!*/ self, [NotNull]BigInteger/*!*/ start, [DefaultProtocol]int count) {
            return ByteSlice(self, NarrowIndex(start), count);
        }

        [RubyMethod("byteslice")]
        public static MutableString ByteSlice(MutableString/*!*/ self, [NotNull]BigInteger/*!*/ start, [NotNull]BigInteger/*!*/ count) {
            return ByteSlice(self, NarrowIndex(start), NarrowIndex(count));
        }

        [RubyMethod("byteslice")]
        public static MutableString ByteSlice(ConversionStorage<int>/*!*/ fixnumCast, MutableString/*!*/ self, [NotNull]Range/*!*/ range) {
            int begin, count;
            if (!NormalizeSubstringRange(fixnumCast, range, self.GetByteCount(), out begin, out count)) {
                return null;
            }
            return (count < 0) ? self.CreateDerived() : ByteSlice(self, begin, count);
        }

        private static MutableString/*!*/ GetByteSubstring(MutableString/*!*/ self, int start, int count) {
            return self.GetByteSlice(start, count);
        }

        #endregion

        /// <summary>
        /// An index or a length too large for an Int32 still means something: MRI narrows it to a
        /// C long, so a value out of range on the negative side simply misses the string and
        /// answers nil, while one too large for a long is the RangeError it always was.
        /// </summary>
        private static int NarrowIndex(BigInteger value) {
            if (value > Int64.MaxValue || value < Int64.MinValue) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateRangeError("bignum too big to convert into 'long'"));
            }
            if (value > Int32.MaxValue) {
                return Int32.MaxValue;
            }
            if (value < Int32.MinValue) {
                return Int32.MinValue;
            }
            return (int)value;
        }

        [RubyMethod("[]")]
        [RubyMethod("slice")]
        public static MutableString GetSubstring(MutableString/*!*/ self, [DefaultProtocol]int start, [NotNull]BigInteger/*!*/ count) {
            return GetSubstring(self, start, NarrowIndex(count));
        }

        [RubyMethod("[]")]
        [RubyMethod("slice")]
        public static MutableString GetSubstring(MutableString/*!*/ self, [NotNull]BigInteger/*!*/ start, [DefaultProtocol]int count) {
            return GetSubstring(self, NarrowIndex(start), count);
        }

        [RubyMethod("[]")]
        [RubyMethod("slice")]
        public static MutableString GetSubstring(MutableString/*!*/ self, [NotNull]BigInteger/*!*/ start, [NotNull]BigInteger/*!*/ count) {
            return GetSubstring(self, NarrowIndex(start), NarrowIndex(count));
        }

        [RubyMethod("[]")]
        [RubyMethod("slice")]
        public static MutableString GetSubstring(ConversionStorage<int>/*!*/ fixnumCast, MutableString/*!*/ self, [NotNull]Range/*!*/ range) {
            int begin, count;
            if (!NormalizeSubstringRange(fixnumCast, range, GetCharacterLength(self), out begin, out count)) {
                return null;
            }
            return (count < 0) ? self.CreateDerived() : GetSubstring(self, begin, count);
        }

        [RubyMethod("[]")]
        [RubyMethod("slice")]
        public static MutableString GetSubstring(MutableString/*!*/ self, [NotNull]MutableString/*!*/ searchStr) {
            self.RequireCompatibleEncoding(searchStr);
            // #include? decides it: a match has to start on a character boundary (MRI's
            // rb_str_index), which a search of content held as bytes does not see -
            // "\xC2\xA1\xC2\xA2"["\xA1\xC2"] in EUC-JP is nil
            return (!IsBrokenNeedle(searchStr) && Include(self, searchStr)) ? searchStr.CloneDerived() : null;
        }

        [RubyMethod("[]")]
        [RubyMethod("slice")]
        public static MutableString GetSubstring(RubyScope/*!*/ scope, MutableString/*!*/ self, [NotNull]RubyRegex/*!*/ regex) {
            MatchData match = RegexpOps.Match(scope, regex, self);
            if (match == null) {
                return null;
            }

            return self.CreateDerived().Append(self, match.Index, match.Length);
        }

        [RubyMethod("[]")]
        [RubyMethod("slice")]
        public static MutableString GetSubstring(RubyScope/*!*/ scope, MutableString/*!*/ self, 
            [NotNull]RubyRegex/*!*/ regex, [DefaultProtocol]int occurrance) {
            MatchData match = RegexpOps.Match(scope, regex, self);
            if (match == null || !RegexpOps.NormalizeGroupIndex(ref occurrance, match.GroupCount)) {
                return null;
            }

            MutableString result = match.AppendGroupValue(occurrance, self.CreateDerived());
            return result;
        }

        // MRI also addresses a capture by its name, as a String or a Symbol.
        [RubyMethod("[]")]
        [RubyMethod("slice")]
        public static MutableString GetSubstring(RubyScope/*!*/ scope, MutableString/*!*/ self,
            [NotNull]RubyRegex/*!*/ regex, [NotNull]MutableString/*!*/ groupName) {
            return GetNamedGroupSubstring(scope, self, regex, groupName.ConvertToString());
        }

        [RubyMethod("[]")]
        [RubyMethod("slice")]
        public static MutableString GetSubstring(RubyScope/*!*/ scope, MutableString/*!*/ self,
            [NotNull]RubyRegex/*!*/ regex, [NotNull]RubySymbol/*!*/ groupName) {
            return GetNamedGroupSubstring(scope, self, regex, groupName.ToString());
        }

        private static MutableString GetNamedGroupSubstring(RubyScope/*!*/ scope, MutableString/*!*/ self,
            RubyRegex/*!*/ regex, string/*!*/ groupName) {
            MatchData match = RegexpOps.Match(scope, regex, self);
            if (match == null) {
                // MRI only reports an unknown name once something matched.
                return null;
            }

            if (!match.HasNamedGroup(groupName)) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateIndexError("undefined group name reference: {0}", groupName));
            }

            return match.GetNamedGroupValue(groupName);
        }

        [RubyMethod("getbyte")]
        public static object GetByte(MutableString/*!*/ self, [DefaultProtocol]int index) {
            return InExclusiveRangeNormalized(self.GetByteCount(), ref index) ? ScriptingRuntimeHelpers.Int32ToObject(self.GetByte(index)) : null;
        }

        /// <summary>
        /// Returns the first codepoint.
        /// </summary>
        /// <summary>
        /// Whether the character at the index is a byte that is not valid in the string's encoding,
        /// which EscapingEncoding holds as a lone low surrogate, U+DC00 plus the byte.
        /// </summary>
        private static bool IsEscapedByte(MutableString/*!*/ str, int index) {
            char c = str.GetChar(index);
            return c >= '\uDC00' && c <= '\uDCFF' && (index == 0 || !Char.IsHighSurrogate(str.GetChar(index - 1)));
        }

        [RubyMethod("ord")]
        public static object Ord(MutableString/*!*/ str) {
            if (str.IsEmpty) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("empty string"));
            }

            // The first character, as the string's characters are walked: taking the first char
            // of the content answered the first byte of a UTF-16 or UTF-32 string held as bytes,
            // 66 for "\u3042" in UTF-16LE.
            //
            // An ASCII character of an encoding that keeps ASCII where it is needs no walk, and
            // the walk is not free: GetCharacters marks the content copy-on-write, so that
            // s << c; s.ord in a loop would copy the string each time round.
            if (str.Encoding.MinBytesPerChar == 1 && str.Encoding.IsAsciiIdentity) {
                char c1 = str.GetChar(0);
                if (c1 < 0x80) {
                    return ScriptingRuntimeHelpers.Int32ToObject(c1);
                }
            }

            var characters = str.GetCharacters();
            characters.MoveNext();
            var first = characters.Current;
            if (first.IsValid) {
                return CodeToObject(NativeCode(str.Encoding, first));
            }

            // A byte with no Unicode counterpart is held as an escape (U+DC80 plus the byte, see
            // EscapingEncoding). In a single byte encoding other than US-ASCII it is a character
            // all the same - GB1988, macThai and the like have nothing but such bytes above 0x7F.
            if (first.Invalid.Length == 1 && str.Encoding.StrictEncoding.IsSingleByte && str.Encoding != RubyEncoding.Ascii) {
                return ScriptingRuntimeHelpers.Int32ToObject(first.Invalid[0]);
            }

            throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("invalid byte sequence in {0}", str.Encoding));
        }

        // In an encoding that is not Unicode the ordinal is the character's own code, the bytes
        // read as a big-endian number: "\x81\x40" in Shift_JIS is 0x8140, not U+3000, and
        // "\x80" in Windows-1252 is 0x80, not U+20AC.
        /// <summary>
        /// What #codepoints and #each_codepoint answer for a character: its code in the string's
        /// encoding, as #ord does - 0x82A0 for a Shift_JIS "あ", not U+3042.
        /// </summary>
        private static long NativeCode(RubyEncoding/*!*/ encoding, MutableString.Character character) {
            int codepoint = character.Codepoint;
            if (codepoint < 0x80 && encoding.IsAsciiIdentity) {
                return codepoint;
            }
            return NativeCode(encoding,
                character.IsSurrogate ? new[] { character.Value, character.LowSurrogate } : new[] { character.Value }, codepoint);
        }

        private static long NativeCode(RubyEncoding/*!*/ encoding, char[]/*!*/ character, int codepoint) {
            if (encoding.HasUnicodeCodePoints || ReferenceEquals(encoding, RubyEncoding.Binary) || encoding.IsDummy) {
                return codepoint;
            }
            // four bytes with the first above 0x7F - GB18030's, EUC-TW's - do not fit an int:
            // "\x84\x31\xA4\x30" is 2217845808
            long code = 0;
            // not the strict encoding: a well formed sequence its table has no character for is
            // still a character, held as one the escaping encoding writes back as its bytes
            foreach (byte b in encoding.EscapingEncoding.GetBytes(character)) {
                code = (code << 8) | b;
            }
            return code;
        }

        private static object CodeToObject(long code) {
            return (code <= Int32.MaxValue) ? ScriptingRuntimeHelpers.Int32ToObject((int)code) : (BigInteger)code;
        }

        #endregion

        #region []=

        [RubyMethod("setbyte")]
        public static object SetByte(MutableString/*!*/ self, [DefaultProtocol]int index, [DefaultProtocol]int value) {
            // the length is read after the chilled warning, whose Warning.warn may change it (rb_str_setbyte)
            self.RequireNotFrozen();
            self.ReportChilledMutation();
            int count = self.GetByteCount();
            int at = index < 0 ? index + count : index;
            if (at < 0 || at >= count) {
                throw RubyExceptionData.Unkept(RubyExceptions.CreateIndexError("index {0} out of string", index));
            }
            self.SetByte(at, unchecked((byte)value));
            // MRI answers the value that was written, not the receiver.
            return ScriptingRuntimeHelpers.Int32ToObject(value);
        }

        // An index past Fixnum that still fits a C long is simply out of the string in MRI
        // (rb_str_aset: "index N out of string"); only a wider one fails to convert.
        [RubyMethod("[]=")]
        public static MutableString/*!*/ ReplaceCharacter(MutableString/*!*/ self,
            [NotNull]BigInteger/*!*/ index, [DefaultProtocol, NotNull]MutableString/*!*/ value) {
            if (index < Int64.MinValue || index > Int64.MaxValue) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateRangeError("bignum too big to convert into 'long'"));
            }
            self.RequireNotFrozen();
            throw RubyExceptionData.Unkept(RubyExceptions.CreateIndexError("index {0} out of string", index));
        }

        // MRI's rb_str_setbyte takes the low byte of any Integer (rb_int_and(value, 0xff)).
        [RubyMethod("setbyte")]
        public static object SetByte(MutableString/*!*/ self, [DefaultProtocol]int index, [NotNull]BigInteger/*!*/ value) {
            SetByte(self, index, (int)(value & 0xff));
            return value;
        }

        [RubyMethod("[]=")]
        public static MutableString/*!*/ ReplaceCharacter(ConversionStorage<int>/*!*/ fixnumCast, ConversionStorage<MutableString>/*!*/ stringCast,
            RangeValuesStorage/*!*/ rangeValues, MutableString/*!*/ self, object index, object value) {

            // The replacement is untyped so that a Regexp index still picks its own overload; it is
            // converted after the index, as rb_str_aset does.

            if (!(index is int)) {
                // rb_str_aset: an object with #begin, #end and #exclude_end? assigns to the Range it
                // describes, and one starting outside the string is reported by its #inspect. As in
                // MRI the range is resolved against the length before those methods ran and before
                // the replacement is converted; the replacement goes where it says in the string as
                // the conversion left it.
                int length = GetCharacterLength(self);
                Range range = rangeValues.TryConvert(index);
                if (range != null) {
                    if (range.Begin is int) {
                        int begin = (int)range.Begin < 0 ? (int)range.Begin + length : (int)range.Begin;
                        if (begin < 0 || begin > length) {
                            throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateRangeError("{0} out of range", (object)rangeValues.Context.Inspect(index).ToString()));
                        }
                    }
                    int start, count;
                    NormalizeReplacedRange(fixnumCast, range, length, out start, out count);
                    return ReplaceSubstring(self, start, count, Protocols.CastToString(stringCast, value));
                }
            }
            int i = index is int ? (int)index : Protocols.CastToFixnum(fixnumCast, index);
            return ReplaceCharacter(self, i, Protocols.CastToString(stringCast, value));
        }

        [RubyMethod("[]=")]
        public static MutableString/*!*/ ReplaceCharacter(MutableString/*!*/ self, int index, [DefaultProtocol, NotNull]MutableString/*!*/ value) {
            // MRI's rb_str_update checks the encodings (rb_enc_check) before the index.
            self.RequireCompatibleEncoding(value);

            // The index counts characters: content left as bytes by a byte operation (#bytesize,
            // #getbyte, ...) is switched back first, or a multibyte character would be split.
            int length = GetCharacterLength(self);
            int at = index < 0 ? index + length : index;
            // Appending at the very end is allowed, which is the only way "" can be assigned to.
            if (at < 0 || at > length) {
                // MRI quotes the index as it was given
                throw RubyExceptionData.Unkept(RubyExceptions.CreateIndexError("index {0} out of string", index));
            }

            if (at == length) {
                self.Append(value);
                return value;
            }

            int count = 1;
            self.ToClrRange(ref at, ref count);
            if (value.IsEmpty) {
                self.Remove(at, count);
                return MutableString.CreateEmpty();
            }

            self.Replace(at, count, value);
            return value;
        }

        [RubyMethod("[]=")]
        public static MutableString/*!*/ ReplaceSubstring(MutableString/*!*/ self, 
            [DefaultProtocol]int start, [DefaultProtocol]int charsToOverwrite, [DefaultProtocol, NotNull]MutableString/*!*/ value) {
            
            if (charsToOverwrite < 0) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateIndexError("negative length {0}", charsToOverwrite));
            }
            self.RequireCompatibleEncoding(value);

            int length = GetCharacterLength(self);
            if (System.Math.Abs((long)start) > length) {
                throw RubyExceptionData.Unkept(RubyExceptions.CreateIndexError("index {0} out of string", start));
            }

            start = start < 0 ? start + length : start;
            int count = System.Math.Min(charsToOverwrite, length - start);
            self.ToClrRange(ref start, ref count);
            return ReplaceClrRange(self, start, count, value);
        }

        /// <summary>Replaces the CLR range [start, start + count) with value.</summary>
        // str[/re/] = obj: obj#to_str runs after the match, and can shorten the string the match
        // was made in. MRI's rb_str_subpat_set checks the matched range against the string's
        // length once the conversion is done and raises "string modified" rather than splice
        // past the end.
        private static MutableString/*!*/ ReplaceMatchedRange(MutableString/*!*/ self, int start, int count, MutableString/*!*/ value) {
            if (start + count > self.Length) {
                throw RubyExceptions.CreateRuntimeError("string modified");
            }
            return ReplaceClrRange(self, start, count, value);
        }

        private static MutableString/*!*/ ReplaceClrRange(MutableString/*!*/ self, int start, int count, MutableString/*!*/ value) {
            self.Replace(start, count, value);
            return value;
        }

        [RubyMethod("[]=")]
        public static MutableString/*!*/ ReplaceSubstring(ConversionStorage<int>/*!*/ fixnumCast, MutableString/*!*/ self, 
            [NotNull]Range/*!*/ range, [DefaultProtocol, NotNull]MutableString/*!*/ value) {

            int start, count;
            NormalizeReplacedRange(fixnumCast, range, GetCharacterLength(self), out start, out count);
            return ReplaceSubstring(self, start, count, value);
        }

        /// <summary>
        /// The characters String#[]= with a Range replaces in a string of <paramref name="length"/> characters.
        /// </summary>
        private static void NormalizeReplacedRange(ConversionStorage<int>/*!*/ fixnumCast, Range/*!*/ range, int length,
            out int start, out int count) {

            int begin = (range.Begin == null) ? 0 : Protocols.CastToFixnum(fixnumCast, range.Begin);
            int end = (range.End == null) ? length : IListOps.CastToRangeComponent(fixnumCast, range.End);

            int normalizedBegin = begin < 0 ? begin + length : begin;

            if (normalizedBegin < 0 || normalizedBegin > length) {
                // MRI quotes the range as it was written, not as it was normalized - and an
                // endless one without its missing end.
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateRangeError("{0}{1}{2} out of range", begin,
                    range.ExcludeEnd ? "..." : "..", range.End ?? ""));
            }

            end = end < 0 ? end + length : end;

            count = range.ExcludeEnd ? end - normalizedBegin : end - normalizedBegin + 1;
            // An end before the beginning is an insertion, not a negative-length error.
            if (count < 0) {
                count = 0;
            }
            start = normalizedBegin;
        }

        [RubyMethod("[]=")]
        public static MutableString ReplaceSubstring(MutableString/*!*/ self,
            [NotNull]MutableString/*!*/ substring, [DefaultProtocol, NotNull]MutableString/*!*/ value) {

            // see RemoveSubstringInPlace(self, searchStr)
            self.RequireCompatibleEncoding(substring);
            self.PrepareForCharacterRead();
            substring.PrepareForCharacterRead();
            int index = IsBrokenNeedle(substring) ? -1 : self.IndexOf(substring);
            if (index == -1) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateIndexError("string not matched"));
            }

            return ReplaceClrRange(self, index, substring.Length, value);
        }

        [RubyMethod("[]=")]
        public static MutableString ReplaceSubstring(ConversionStorage<MutableString>/*!*/ stringCast, RubyScope/*!*/ scope,
            MutableString/*!*/ self, [NotNull]RubyRegex/*!*/ regex, [NotNull]object/*!*/ value) {
            return ReplaceSubstring(stringCast, scope, self, regex, 0, value);
        }

        // A String replacement gets its own three-argument overload so that the binder still
        // has a better match than "[]=(Fixnum, Fixnum, String)" for "str[/re/, n] = s".
        [RubyMethod("[]=")]
        public static MutableString ReplaceSubstring(ConversionStorage<MutableString>/*!*/ stringCast, RubyScope/*!*/ scope,
            MutableString/*!*/ self, [NotNull]RubyRegex/*!*/ regex, [DefaultProtocol]int groupIndex,
            [NotNull]MutableString/*!*/ value) {
            return ReplaceSubstring(stringCast, scope, self, regex, groupIndex, (object)value);
        }

        // str[/re/, "name"] = s and str[/re/, :name] = s: the capture named in the pattern.
        [RubyMethod("[]=")]
        public static MutableString ReplaceSubstring(ConversionStorage<MutableString>/*!*/ stringCast, RubyScope/*!*/ scope,
            MutableString/*!*/ self, [NotNull]RubyRegex/*!*/ regex, [NotNull]RubySymbol/*!*/ groupName, [NotNull]object/*!*/ value) {
            return ReplaceSubstring(stringCast, scope, self, regex, groupName.ToString(), value);
        }

        [RubyMethod("[]=")]
        public static MutableString ReplaceSubstring(ConversionStorage<MutableString>/*!*/ stringCast, RubyScope/*!*/ scope,
            MutableString/*!*/ self, [NotNull]RubyRegex/*!*/ regex, [NotNull]MutableString/*!*/ groupName, [NotNull]object/*!*/ value) {
            return ReplaceSubstring(stringCast, scope, self, regex, groupName.ToString(), value);
        }

        private static MutableString ReplaceSubstring(ConversionStorage<MutableString>/*!*/ stringCast, RubyScope/*!*/ scope,
            MutableString/*!*/ self, RubyRegex/*!*/ regex, string/*!*/ groupName, object/*!*/ value) {

            MatchData match = MatchForReplacement(scope, regex, self);
            if (!match.HasNamedGroup(groupName)) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateIndexError("undefined group name reference: {0}", groupName));
            }
            if (!match.NamedGroupSuccess(groupName)) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateIndexError("regexp group {0} not matched", groupName));
            }

            var replacement = value as MutableString ?? Protocols.CastToString(stringCast, value);
            return ReplaceMatchedRange(self, match.GetNamedGroupStart(groupName), match.GetNamedGroupLength(groupName), replacement);
        }

        // The match of str[/re/] = s is a match like any other: it sets $~ (and its failure too).
        private static MatchData/*!*/ MatchForReplacement(RubyScope/*!*/ scope, RubyRegex/*!*/ regex, MutableString/*!*/ self) {
            MatchData match = RegexpOps.Match(scope, regex, self);
            scope.GetInnerMostClosureScope().CurrentMatch = match;
            if (match == null) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateIndexError("regexp not matched"));
            }
            return match;
        }

        [RubyMethod("[]=")]
        public static MutableString ReplaceSubstring(ConversionStorage<MutableString>/*!*/ stringCast, RubyScope/*!*/ scope,
            MutableString/*!*/ self, [NotNull]RubyRegex/*!*/ regex, [DefaultProtocol]int groupIndex, [NotNull]object/*!*/ value) {

            // MRI checks the match, and the capture index, before it asks the replacement for
            // #to_str - so the conversion is done by hand rather than by the binder.
            MatchData match = MatchForReplacement(scope, regex, self);

            if (groupIndex <= -match.GroupCount || groupIndex >= match.GroupCount) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateIndexError("index {0} out of regexp", groupIndex));
            }

            if (groupIndex < 0) {
                groupIndex += match.GroupCount;
            }

            if (!match.GroupSuccess(groupIndex)) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateIndexError("regexp group {0} not matched", groupIndex));
            }

            var replacement = value as MutableString ?? Protocols.CastToString(stringCast, value);

            return ReplaceMatchedRange(self, match.GetGroupStart(groupIndex), match.GetGroupLength(groupIndex), replacement);
        }

        #endregion

        #region casecmp, capitalize, capitalize!, downcase, downcase!, swapcase, swapcase!, upcase, upcase!

        /// <summary>
        /// MRI's check_case_options (string.c). The distinctions are MRI's: an unrecognised
        /// option is "invalid option", an option that cannot follow the first is "invalid second
        /// option", and a second option after one that takes no partner is "too many options".
        /// Verified against CRuby 4.0.6:
        ///   "a".upcase(:foo)             -> invalid option
        ///   "a".upcase(:turkic, :ascii)  -> invalid second option
        ///   "a".upcase(:ascii, :ascii)   -> too many options
        ///   "a".upcase(:fold)            -> option :fold only allowed for downcasing
        /// </summary>
        private static CaseMappingOptions ParseCaseOptions(object[]/*!*/ options, bool foldingAllowed) {
            if (options.Length == 0) {
                return CaseMappingOptions.None;
            }
            if (options.Length > 2) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("too many options"));
            }

            CaseMappingOptions first, partner;
            switch (OptionName(options[0])) {
                case "ascii": first = CaseMappingOptions.Ascii; partner = CaseMappingOptions.None; break;
                case "turkic": first = CaseMappingOptions.Turkic; partner = CaseMappingOptions.Lithuanian; break;
                case "lithuanian": first = CaseMappingOptions.Lithuanian; partner = CaseMappingOptions.Turkic; break;
                case "fold":
                    if (!foldingAllowed) {
                        throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("option :fold only allowed for downcasing"));
                    }
                    first = CaseMappingOptions.Fold;
                    partner = CaseMappingOptions.None;
                    break;
                default:
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("invalid option"));
            }

            if (options.Length == 1) {
                return first;
            }
            if (partner == CaseMappingOptions.None) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("too many options"));
            }
            if (OptionName(options[1]) != (partner == CaseMappingOptions.Turkic ? "turkic" : "lithuanian")) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("invalid second option"));
            }
            return first | partner;
        }

        // Anything that is not a Symbol is simply not one of the four names, and MRI reports it
        // as an invalid option rather than a type error: "a".upcase(1) is an ArgumentError.
        private static string OptionName(object option) {
            return (option as RubySymbol)?.ToString();
        }

        /// <summary>
        /// The text a case mapping should run over, or null when the string has to be treated as
        /// opaque bytes. ASCII-8BIT is the case that matters: MRI maps only a-z/A-Z in it, so
        /// "\xE4".b.upcase is "\xE4" and not "\xC4" the way the same bytes in ISO-8859-1 would be.
        /// Bytes that are invalid in the string's own encoding are not a problem here - they
        /// decode to lone surrogates (see EscapingEncoding), which no mapping touches, so they
        /// survive the round trip untouched.
        /// </summary>
        private static string TryDecodeForCaseMapping(MutableString/*!*/ self) {
            RubyEncoding encoding = self.Encoding;
            if (ReferenceEquals(encoding, RubyEncoding.Binary)) {
                return null;
            }
            return self.ToString();
        }

        /// <summary>
        /// ASCII-only mapping of opaque bytes, each byte standing for itself. Answers null when
        /// nothing moved. Length never changes, since no a-z/A-Z has a multi-character mapping.
        /// </summary>
        private static byte[] MapAsciiBytes(byte[]/*!*/ bytes, CaseMappingKind kind) {
            var chars = new char[bytes.Length];
            for (int i = 0; i < bytes.Length; i++) {
                chars[i] = (char)bytes[i];
            }

            string source = new String(chars);
            string mapped = UnicodeCaseMapping.Apply(source, kind, CaseMappingOptions.Ascii);
            if (ReferenceEquals(mapped, source)) {
                return null;
            }

            var result = new byte[mapped.Length];
            for (int i = 0; i < mapped.Length; i++) {
                result[i] = (byte)mapped[i];
            }
            return result;
        }

        /// <summary>
        /// MRI refuses to case map a dummy encoding at all - it has no characters to map, not
        /// even ASCII ones - and, except for the ASCII-only mapping, bytes that are not valid in
        /// the string's encoding. The copying and the in-place forms alike.
        /// </summary>
        private static void RequireCaseMappable(MutableString/*!*/ self, CaseMappingOptions flags) {
            if (self.Encoding.IsDummy) {
                throw new EncodingCompatibilityError("incompatible encoding with this operation: " + self.Encoding.Name);
            }
            if ((flags & CaseMappingOptions.Ascii) == 0 && !ReferenceEquals(self.Encoding, RubyEncoding.Binary)
                && self.ContainsInvalidCharacters()) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("input string invalid"));
            }
        }

        /// <summary>
        /// The mapping MRI gives the string's characters. Unicode encodings map by Unicode's
        /// rules; the ISO-8859 and Windows-125x encodings map one character at a time, and only
        /// to characters they have ("\xFF" in ISO-8859-1, ÿ, stays: Ÿ is not in it); every other
        /// encoding maps ASCII letters only.
        /// </summary>
        private static string/*!*/ MapCase(MutableString/*!*/ self, string/*!*/ source, CaseMappingKind kind, CaseMappingOptions flags) {
            RubyEncoding encoding = self.Encoding;
            if (encoding.HasUnicodeCaseMapping || (flags & CaseMappingOptions.Ascii) != 0) {
                return UnicodeCaseMapping.Apply(source, kind, flags);
            }
            if (!encoding.HasSingleByteCaseMapping) {
                return UnicodeCaseMapping.Apply(source, kind, flags | CaseMappingOptions.Ascii);
            }

            StringBuilder result = null;
            for (int i = 0; i < source.Length; i++) {
                string c = source.Substring(i, 1);
                CaseMappingKind charKind = (kind == CaseMappingKind.Capitalize && i > 0) ? CaseMappingKind.DownCase : kind;
                string mapped = UnicodeCaseMapping.Apply(c, charKind, flags);
                if (mapped != c && !CanEncode(encoding, mapped)) {
                    // A mapping the encoding cannot spell leaves the character as it is: ÿ upcased
                    // in ISO-8859-1, ΐ in ISO-8859-7. Onigmo's tables make one exception, the
                    // Turkish İ, which lowercases to a plain "i" rather than to "i̇".
                    mapped = (c[0] == 'İ') ? "i" : c;
                }
                if (result == null && mapped != c) {
                    result = new StringBuilder(source, 0, i, source.Length + 1);
                }
                result?.Append(mapped);
            }
            return (result != null) ? result.ToString() : source;
        }

        private static MutableString/*!*/ CaseMap(MutableString/*!*/ self, CaseMappingKind kind,
            object[]/*!*/ options, bool foldingAllowed) {

            CaseMappingOptions flags = ParseCaseOptions(options, foldingAllowed);
            RequireCaseMappable(self, flags);

            string source = TryDecodeForCaseMapping(self);
            if (source != null) {
                return MutableString.Create(MapCase(self, source, kind, flags), self.Encoding);
            }

            byte[] bytes = self.ToByteArray();
            return MutableString.CreateBinary(MapAsciiBytes(bytes, kind) ?? bytes, self.Encoding);
        }

        private static MutableString CaseMapInPlace(MutableString/*!*/ self, CaseMappingKind kind,
            object[]/*!*/ options, bool foldingAllowed) {

            // The options are checked before the receiver is: "abc".freeze.upcase!(:bogus) is an
            // ArgumentError in MRI, not a FrozenError.
            CaseMappingOptions flags = ParseCaseOptions(options, foldingAllowed);
            self.RequireNotFrozen();
            RequireCaseMappable(self, flags);

            string source = TryDecodeForCaseMapping(self);
            if (source != null) {
                string mapped = MapCase(self, source, kind, flags);
                if (ReferenceEquals(mapped, source)) {
                    return null;
                }
                self.Clear();
                self.Append(mapped);
                return self;
            }

            byte[] mappedBytes = MapAsciiBytes(self.ToByteArray(), kind);
            if (mappedBytes == null) {
                return null;
            }
            self.Clear();
            self.Append(mappedBytes);
            return self;
        }

        // Ruby 3.4: a chilled literal counts as frozen here, so +"str" answers a copy that
        // can be mutated without the warning.
        [RubyMethod("+@")]
        public static MutableString/*!*/ Unchill(MutableString/*!*/ self) {
            return (self.IsFrozen || self.IsChilled) ? self.Clone() : self;
        }

        /// <summary>
        /// MRI's str_modifiable, for the prelude's String methods (#prepend, #delete_prefix!, #delete_suffix!): a frozen
        /// String refuses, and a chilled one warns, before the method looks at its arguments.
        /// </summary>
        [RubyMethod("__ir_require_unfrozen__", RubyMethodAttributes.PrivateInstance)]
        public static void RequireUnfrozen(MutableString/*!*/ self) {
            self.RequireNotFrozen();
        }

        // String#-@ (ruby4.rb) interns a bare String here: MRI's fstring table is the one that
        // frozen string literals and "literal".freeze come from, so -str can answer the very
        // object a literal evaluates to.
        [RubyMethod("__ir_fstring__", RubyMethodAttributes.PrivateInstance)]
        public static MutableString/*!*/ InternFrozen(RubyContext/*!*/ context, MutableString/*!*/ self) {
            // A frozen string with a singleton class is not bare: MRI's rb_fstring answers it
            // as it is, without putting it in the table (where it would be refused one).
            if (self.IsFrozen && context.GetImmediateClassOf(self).IsSingletonClass) {
                return self;
            }
            return RubyOps.InternFrozenString(self.IsFrozen ? self : self.Clone());
        }

        // String#scrub (ruby4.rb): the runs of bytes to replace, as a flat array of offset and
        // length pairs, or nil where ruby4.rb works them out itself (see MutableString.GetScrubRuns).
        [RubyMethod("__ir_scrub_runs__", RubyMethodAttributes.PrivateInstance)]
        public static RubyArray GetScrubRuns(MutableString/*!*/ self) {
            var runs = self.GetScrubRuns();
            if (runs == null) {
                return null;
            }
            var result = new RubyArray(runs.Count);
            foreach (int value in runs) {
                result.Add(ScriptingRuntimeHelpers.Int32ToObject(value));
            }
            return result;
        }

        // String#scrub (ruby4.rb) with a block: MRI's str_mod_check raises "string modified" when
        // the block changed the receiver, as #gsub with a block does here.
        [RubyMethod("__ir_change_count__", RubyMethodAttributes.PrivateInstance)]
        public static int GetChangeCount(MutableString/*!*/ self) {
            return self.ChangeCount;
        }

        [RubyMethod("__ir_require_unchanged__", RubyMethodAttributes.PrivateInstance)]
        public static void RequireUnchanged(MutableString/*!*/ self, int changeCount) {
            RequireNoVersionChange(self, changeCount);
        }

        /// <summary>
        /// #casecmp folds a-z/A-Z and nothing else - it is not the Unicode comparison #casecmp?
        /// is. Confirmed against CRuby 4.0.6: "ä".casecmp("Ä") is 1, and "ss".casecmp("ß") is -1.
        /// </summary>
        public static int Casecmp(MutableString/*!*/ self, MutableString/*!*/ other) {
            return Compare(DownCaseAscii(self), DownCaseAscii(other));
        }

        private static MutableString/*!*/ DownCaseAscii(MutableString/*!*/ str) {
            byte[] bytes = str.ToByteArray();
            var encoding = str.Encoding;
            if (encoding.MaxBytesPerChar > 1 && encoding.IsAsciiIdentity && !encoding.IsUnicodeEncoding) {
                // MRI's str_casecmp folds ASCII characters only: the trail byte of a Shift_JIS
                // character ("\x81\x41") is not an "A" to fold.
                var strict = encoding.StrictEncoding;
                byte[] folded = (byte[])bytes.Clone();
                int pos = 0;
                while (pos < folded.Length) {
                    int l = PreciseCharLength(strict, folded, pos, folded.Length - pos);
                    if (l <= 1) {
                        if (folded[pos] >= (byte)'A' && folded[pos] <= (byte)'Z') {
                            folded[pos] += 0x20;
                        }
                        pos++;
                    } else {
                        pos += l;
                    }
                }
                return MutableString.CreateBinary(folded, encoding);
            }
            return MutableString.CreateBinary(MapAsciiBytes(bytes, CaseMappingKind.DownCase) ?? bytes, str.Encoding);
        }

        /// <summary>
        /// The key #casecmp? compares by: full case folding, which is why "ß".casecmp?("ss") is
        /// true where #casecmp says they differ.
        /// </summary>
        private static string/*!*/ FoldForComparison(MutableString/*!*/ str) {
            if (str.Encoding.IsDummy) {
                throw new EncodingCompatibilityError("incompatible encoding with this operation: " + str.Encoding.Name);
            }
            string source = TryDecodeForCaseMapping(str);
            if (source != null) {
                return MapCase(str, source, CaseMappingKind.DownCase, CaseMappingOptions.Fold);
            }
            byte[] bytes = str.ToByteArray();
            byte[] mapped = MapAsciiBytes(bytes, CaseMappingKind.DownCase) ?? bytes;
            var chars = new char[mapped.Length];
            for (int i = 0; i < mapped.Length; i++) {
                chars[i] = (char)mapped[i];
            }
            return new String(chars);
        }

        // MRI answers nil rather than raising when the argument is not a String, and also when
        // the two encodings are not compatible.
        // casecmp answers nil for strings whose encodings are not compatible: different
        // encodings are fine while one side is ASCII-only, but only in ASCII-compatible encodings.
        private static bool AreComparableEncodings(MutableString/*!*/ self, MutableString/*!*/ other) {
            if (self.Encoding.Equals(other.Encoding) || self.IsEmpty || other.IsEmpty) {
                return true;
            }
            return self.Encoding.IsAsciiIdentity && other.Encoding.IsAsciiIdentity && (self.IsAscii() || other.IsAscii());
        }

        [RubyMethod("casecmp")]
        public static object Casecmp(ConversionStorage<MutableString>/*!*/ stringTryCast, MutableString/*!*/ self, object other) {
            MutableString str = (other is RubySymbol) ? null : Protocols.TryCastToString(stringTryCast, other);
            if (str == null || !AreComparableEncodings(self, str)) {
                return null;
            }
            return ScriptingRuntimeHelpers.Int32ToObject(Casecmp(self, str));
        }

        [RubyMethod("casecmp?")]
        public static object CasecmpQ(ConversionStorage<MutableString>/*!*/ stringTryCast, MutableString/*!*/ self, object other) {
            MutableString str = (other is RubySymbol) ? null : Protocols.TryCastToString(stringTryCast, other);
            if (str == null || !AreComparableEncodings(self, str)) {
                return null;
            }
            // MRI folds both with String#downcase(:fold), which refuses a broken string
            if (self.ContainsInvalidCharacters() || str.ContainsInvalidCharacters()) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("input string invalid"));
            }
            return ScriptingRuntimeHelpers.BooleanToObject(FoldForComparison(self) == FoldForComparison(str));
        }

        [RubyMethod("capitalize")]
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static MutableString/*!*/ Capitalize(MutableString/*!*/ self, params object[]/*!*/ options) {
            // (not a tail call, which optimized code made of it, taking this frame with it: see RangeOps.Each)
            MutableString kept = CaseMap(self, CaseMappingKind.Capitalize, options, false);
            GC.KeepAlive(self);
            return kept;
        }

        [RubyMethod("capitalize!")]
        public static MutableString CapitalizeInPlace(MutableString/*!*/ self, params object[]/*!*/ options) {
            return CaseMapInPlace(self, CaseMappingKind.Capitalize, options, false);
        }

        [RubyMethod("downcase")]
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static MutableString/*!*/ DownCase(MutableString/*!*/ self, params object[]/*!*/ options) {
            // (not a tail call, which optimized code made of it, taking this frame with it: see RangeOps.Each)
            MutableString kept = CaseMap(self, CaseMappingKind.DownCase, options, true);
            GC.KeepAlive(self);
            return kept;
        }

        [RubyMethod("downcase!")]
        public static MutableString DownCaseInPlace(MutableString/*!*/ self, params object[]/*!*/ options) {
            return CaseMapInPlace(self, CaseMappingKind.DownCase, options, true);
        }

        [RubyMethod("swapcase")]
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static MutableString/*!*/ SwapCase(MutableString/*!*/ self, params object[]/*!*/ options) {
            // (not a tail call, which optimized code made of it, taking this frame with it: see RangeOps.Each)
            MutableString kept = CaseMap(self, CaseMappingKind.SwapCase, options, false);
            GC.KeepAlive(self);
            return kept;
        }

        [RubyMethod("swapcase!")]
        public static MutableString SwapCaseInPlace(MutableString/*!*/ self, params object[]/*!*/ options) {
            return CaseMapInPlace(self, CaseMappingKind.SwapCase, options, false);
        }

        [RubyMethod("upcase")]
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static MutableString/*!*/ UpCase(MutableString/*!*/ self, params object[]/*!*/ options) {
            // (not a tail call, which optimized code made of it, taking this frame with it: see RangeOps.Each)
            MutableString kept = CaseMap(self, CaseMappingKind.UpCase, options, false);
            GC.KeepAlive(self);
            return kept;
        }

        [RubyMethod("upcase!")]
        public static MutableString UpCaseInPlace(MutableString/*!*/ self, params object[]/*!*/ options) {
            return CaseMapInPlace(self, CaseMappingKind.UpCase, options, false);
        }

        #endregion


        #region center

        private static readonly MutableString _DefaultPadding = MutableString.CreateAscii(" ").Freeze();

        [RubyMethod("center")]
        public static MutableString/*!*/ Center(MutableString/*!*/ self, 
            [DefaultProtocol]int length,
            [Optional, DefaultProtocol]MutableString padding) {

            padding ??= _DefaultPadding;
            int count = JustifyCount(self, length, padding);
            if (count <= 0) {
                return self.CloneDerived();
            }

            int left = count / 2;
            int right = count - left;

            if (padding == _DefaultPadding && !self.Encoding.IsAsciiIdentity) {
                return PadWithSpaceBytes(self, left, right);
            }

            // Built by appending strings rather than characters, so that padding of another
            // encoding decides the result's along with the receiver's: "abc" in IBM437 centred
            // with a UTF-8 pad comes back UTF-8, the way #ljust already did it.
            MutableString result = self.CreateDerived();
            AppendPadding(result, padding, left);
            result.Append(self);
            AppendPadding(result, padding, right);
            return result;
        }

        /// <summary>
        /// How many characters of padding #center, #ljust or #rjust add, checking the padding the
        /// way MRI's rb_str_justify does: its encoding first, so that the error names the
        /// receiver's encoding first, then its width.
        /// </summary>
        private static int JustifyCount(MutableString/*!*/ self, int width, MutableString/*!*/ padding) {
            if (padding != _DefaultPadding) {
                self.RequireCompatibleEncoding(padding);
                if (padding.IsEmpty) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("zero width padding"));
                }
            }
            return width - GetCharacterLength(self);
        }

        /// <summary>
        /// MRI's rb_str_justify without a pad argument writes its default pad, " ", as the one
        /// byte 0x20 whatever the receiver's encoding, and never checks the two are compatible:
        /// "abc".encode("UTF-16LE").ljust(5) is the six bytes of "abc" and then two 0x20 bytes.
        /// </summary>
        private static MutableString/*!*/ PadWithSpaceBytes(MutableString/*!*/ self, int left, int right) {
            byte[] bytes = self.ToByteArray();
            var result = new byte[left + bytes.Length + right];
            result.AsSpan().Fill((byte)' ');
            bytes.CopyTo(result, left);
            return MutableString.CreateBinary(result, self.Encoding);
        }

        /// <summary>Appends the padding, repeated and then cut short, until count characters are added.</summary>
        private static void AppendPadding(MutableString/*!*/ result, MutableString/*!*/ padding, int count) {
            int paddingLength = GetCharacterLength(padding);
            int repeat = count / paddingLength;
            if (repeat > 0) {
                // The first copy is appended on its own: appending to an empty string takes on the
                // padding's encoding, and the second append is what checks the two are compatible.
                result.Append(padding);
                if (repeat > 1) {
                    result.AppendMultiple(padding, repeat - 1);
                }
            }

            int remainder = count % paddingLength;
            if (remainder > 0) {
                result.Append(GetCharacterSlice(padding, 0, remainder));
            }
        }

        #endregion


        #region chomp, chomp!, chop, chop!

        private static MutableString/*!*/ ChompTrailingCarriageReturns(MutableString/*!*/ str, bool removeCarriageReturnsToo) {
            int end = str.GetCharCount();
            while (true) {
                if (end > 1) {
                    if (str.GetChar(end - 1) == '\n') {
                        end -= str.GetChar(end - 2) == '\r' ? 2 : 1;
                    } else if (removeCarriageReturnsToo && str.GetChar(end - 1) == '\r') {
                        end -= 1;
                    }
                    else {
                        break;
                    }
                } else if (end > 0) {
                    if (str.GetChar(end - 1) == '\n' || str.GetChar(end - 1) == '\r') {
                        end -= 1;
                    }
                    break;
                } else {
                    break;
                }
            }
            return str.GetSlice(0, end);
        }

        /// <summary>
        /// <paramref name="defaultSeparator"/> is set when the separator is $/ rather than an
        /// argument. MRI's chompped_length chomps a trailing newline (and a CR before it, or a
        /// lone CR) in the receiver's own encoding when the separator is $/, or when it is one
        /// "\n" judged in the separator's OWN encoding: a single unit of that encoding, so a UTF-8
        /// "\n" chomps a UTF-16 receiver and a UTF-16 "\n" a UTF-32 one, without the two being
        /// compatible. Any other separator has to be compatible with the receiver.
        /// </summary>
        private static byte[]/*!*/ Slice(byte[]/*!*/ bytes, int count) {
            var result = new byte[count];
            Array.Copy(bytes, result, count);
            return result;
        }

        private static bool IsWideUnicode(RubyEncoding/*!*/ encoding) {
            switch (encoding.CodePage) {
                case RubyEncoding.CodePageUTF16LE:
                case RubyEncoding.CodePageUTF16BE:
                case RubyEncoding.CodePageUTF32LE:
                case RubyEncoding.CodePageUTF32BE:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// MRI's smart_chomp (and, with <paramref name="paragraph"/>, the loop chompped_length runs
        /// for an empty separator) in UTF-16 and UTF-32, done on the bytes: a string of a broken
        /// length is not a whole number of characters, and the newline MRI finds is the one at the
        /// head of the character the last code unit's worth of bytes falls in. So "A" in UTF-16BE
        /// is left as it is, and "\n\0x" in UTF-16LE (a newline and a stray byte) chomps to "".
        /// </summary>
        private static MutableString/*!*/ WideChomp(MutableString/*!*/ self, bool paragraph) {
            byte[] bytes = self.ToByteArray();
            RubyEncoding encoding = self.Encoding;
            int unit = encoding.MinBytesPerChar;
            int end = bytes.Length;
            while (end >= unit) {
                int head = WideLeftCharHead(bytes, end - unit, encoding);
                bool newline = WideCodeAt(bytes, head, end, encoding) == '\n';
                if (newline) {
                    end = head;
                } else if (paragraph) {
                    break;
                }
                int previous = end - unit;
                if (previous >= 0) {
                    previous = WideLeftCharHead(bytes, previous, encoding);
                    if (WideCodeAt(bytes, previous, end, encoding) == '\r' && (newline || !paragraph)) {
                        end = previous;
                    }
                }
                if (!paragraph) {
                    break;
                }
            }

            var result = self.CreateDerived();
            result.Append(bytes, 0, end);
            return result;
        }

        // Onigmo's left_adjust_char_head for UTF-16 and UTF-32: back to a code unit boundary, and
        // in UTF-16 back over a high surrogate the unit there is the second half of.
        private static int WideLeftCharHead(byte[]/*!*/ bytes, int position, RubyEncoding/*!*/ encoding) {
            int unit = encoding.MinBytesPerChar;
            position -= position % unit;
            if (unit == 2 && position >= 2 && WideUnitAt(bytes, position, encoding) is int low && low >= 0xDC00 && low <= 0xDFFF) {
                int high = WideUnitAt(bytes, position - 2, encoding);
                if (high >= 0xD800 && high <= 0xDBFF) {
                    position -= 2;
                }
            }
            return position;
        }

        private static int WideUnitAt(byte[]/*!*/ bytes, int position, RubyEncoding/*!*/ encoding) {
            bool bigEndian = encoding.IsBigEndianUnicode;
            if (encoding.MinBytesPerChar == 2) {
                return bigEndian ? (bytes[position] << 8) | bytes[position + 1] : (bytes[position + 1] << 8) | bytes[position];
            }
            return bigEndian
                ? (bytes[position] << 24) | (bytes[position + 1] << 16) | (bytes[position + 2] << 8) | bytes[position + 3]
                : (bytes[position + 3] << 24) | (bytes[position + 2] << 16) | (bytes[position + 1] << 8) | bytes[position];
        }

        // The code unit at position if a whole one fits before end, -1 if not.
        private static int WideCodeAt(byte[]/*!*/ bytes, int position, int end, RubyEncoding/*!*/ encoding) {
            return position + encoding.MinBytesPerChar <= end ? WideUnitAt(bytes, position, encoding) : -1;
        }

        private static MutableString InternalChomp(MutableString/*!*/ self, MutableString separator, bool defaultSeparator) {
            if (separator == null) {
                return self.CloneDerived();
            }

            // Remove multiple trailing CR/LFs
            if (separator.IsEmpty) {
                return IsWideUnicode(self.Encoding) ? WideChomp(self, true) : ChompTrailingCarriageReturns(self, false);
            }

            // Remove single trailing CR/LFs
            MutableString result = self.CloneDerived();

            // MRI's chompped_length: an explicit separator longer than the string leaves it alone,
            // before the separator is even looked at for a newline (a UTF-32 "\n" does not chomp
            // the two bytes of a UTF-16 one)
            if (!defaultSeparator && separator.GetByteCount() > self.GetByteCount()) {
                return result;
            }

            int length = result.GetCharCount();
            bool newline = defaultSeparator && separator.StartsWith('\n') && separator.GetLength() == 1 ||
                separator.GetByteCount() == separator.Encoding.MinBytesPerChar &&
                separator.GetCharCount() == 1 && separator.GetChar(0) == '\n';
            if (!newline) {
                self.RequireCompatibleEncoding(separator);
            }
            if (newline && IsWideUnicode(self.Encoding)) {
                return WideChomp(self, false);
            }
            if (newline) {
                if (length > 1 && result.GetChar(length - 2) == '\r' && result.GetChar(length - 1) == '\n') {
                    result.Remove(length - 2, 2);
                } else if (length > 0 && (self.GetChar(length - 1) == '\n' || result.GetChar(length - 1) == '\r')) {
                    result.Remove(length - 1, 1);
                }
            } else if (result.EndsWith(separator)) {
                // MRI's chompped_length compares bytes and then requires the separator to start
                // on a character boundary (at_char_boundary): "\x8F\xA1\xA1" in EUC-JP is one
                // character and does not end with the character "\xA1\xA1".
                byte[] bytes = self.ToByteArray();
                int keep = bytes.Length - separator.GetByteCount();
                var prefix = MutableString.CreateBinary(Slice(bytes, keep), self.Encoding);
                var whole = MutableString.CreateBinary(bytes, self.Encoding);
                var tail = MutableString.CreateBinary(separator.ToByteArray(), self.Encoding);
                // a valid string splits into two valid ones exactly at a character boundary
                bool boundary = whole.ContainsInvalidCharacters()
                    ? prefix.GetCharCount() + tail.GetCharCount() == whole.GetCharCount()
                    : !prefix.ContainsInvalidCharacters();
                if (boundary) {
                    result = self.CreateDerived();
                    result.Append(bytes, 0, keep);
                }
            }

            return result;
        }

        [RubyMethod("chomp")]
        public static MutableString/*!*/ Chomp(RubyContext/*!*/ context, MutableString/*!*/ self) {
            return InternalChomp(self, context.InputSeparator, true);
        }

        [RubyMethod("chomp")]
        public static MutableString/*!*/ Chomp(MutableString/*!*/ self, [DefaultProtocol]MutableString separator) {
            return InternalChomp(self, separator, false);
        }

        [RubyMethod("chomp!")]
        public static MutableString/*!*/ ChompInPlace(RubyContext/*!*/ context, MutableString/*!*/ self) {
            return ChompInPlace(self, context.InputSeparator, true);
        }

        [RubyMethod("chomp!")]
        public static MutableString ChompInPlace(MutableString/*!*/ self, [DefaultProtocol]MutableString separator) {
            return ChompInPlace(self, separator, false);
        }

        private static MutableString ChompInPlace(MutableString/*!*/ self, MutableString separator, bool defaultSeparator) {
            // URI.decode_www_form chomps "&" off every pair: an ASCII separator other than "\n" on an
            // ASCII receiver needs no character-boundary check and no copy, so the bytes come off in
            // place (the general path below builds the chomped copy and compares it with self).
            if (separator != null && !defaultSeparator && separator.IsAscii() && self.IsAscii()) {
                int sepLength = separator.GetByteCount();
                if (sepLength > 0 && !(sepLength == 1 && separator.GetChar(0) == '\n')) {
                    self.RequireNotFrozen();
                    if (!self.EndsWith(separator)) {
                        return null;
                    }
                    self.Remove(self.GetByteCount() - sepLength, sepLength);
                    return self;
                }
            }

            MutableString result = InternalChomp(self, separator, defaultSeparator);

            if (result.Equals(self) || result == null) {
                self.RequireNotFrozen();
                return null;
            }

            self.Clear();
            self.Append(result);
            return self;
        }

        private static MutableString/*!*/ ChopInteral(MutableString/*!*/ self) {
            int length = self.GetCharCount();
            if (length == 1 || self.GetChar(length - 2) != '\r' || self.GetChar(length - 1) != '\n') {
                // the last character, which is two CLR chars if it is a surrogate pair
                int last = (length > 1 && !self.IsBinary && Char.IsSurrogatePair(self.GetChar(length - 2), self.GetChar(length - 1))) ? 2 : 1;
                self.Remove(length - last, last);
            } else {
                self.Remove(length - 2, 2);
            }
            return self;
        }

        [RubyMethod("chop!")]
        public static MutableString ChopInPlace(MutableString/*!*/ self) {
            self.RequireNotFrozen();
            return self.IsEmpty ? null : ChopInteral(self);
        }

        [RubyMethod("chop")]
        public static MutableString/*!*/ Chop(MutableString/*!*/ self) {
            return self.IsEmpty ? self.CreateDerived() : ChopInteral(self.CloneDerived());
        }

        #endregion


        #region dump, inspect

        public static string/*!*/ GetQuotedStringRepresentation(MutableString/*!*/ self, bool isDump, char quote) {
            // #dump always escapes non-ASCII. #inspect only does so when the characters
            // cannot be represented in the output encoding; for a UTF-8 string it prints
            // them as they are, which is what Ruby has done since 1.9 became 2.0.
            // AppendRepresentation still forces escaping for binary strings.
            // Only a UTF-8 string can be printed as-is: anything else has to stay escaped,
            // or rendering it would try to encode characters the target code page cannot
            // represent and throw.
            var escape = MutableString.Escape.Special;
            if (isDump || self.Encoding != RubyEncoding.UTF8) {
                escape |= MutableString.Escape.NonAscii;
            }

            return self.AppendRepresentation(
                new StringBuilder().Append(quote), null, escape, quote
            ).Append(quote).ToString();
        }

        // encoding aware
        [RubyMethod("dump")]
        public static MutableString/*!*/ Dump(MutableString/*!*/ self) {
            // Note that "self" could be a subclass of MutableString, and the return value should be
            // of the same type
            if (!self.Encoding.IsAsciiIdentity) {
                // A string whose encoding is not ASCII-compatible cannot be dumped as text:
                // MRI escapes its *bytes* and appends the call that puts the encoding back.
                var bytes = MutableString.CreateBinary(self.ToByteArray());
                string quoted = GetQuotedStringRepresentation(bytes, true, '"')
                    + ".dup.force_encoding(\"" + self.Encoding.Name + "\")";
                return MutableString.Create(quoted, RubyEncoding.Ascii);
            }

            if (self.Encoding != RubyEncoding.UTF8 && !self.IsAscii()) {
                // Outside UTF-8, rb_str_dump writes every non-ASCII byte as \xHH, a multibyte
                // character as much as an invalid byte. The character representation, which a
                // string switches to once it is read by character (#length, #inspect), wrote
                // the character inspect's way ("\x{A4A2}") or, for an invalid byte, the byte
                // itself.
                var dumped = MutableString.AppendBinaryRepresentation(new StringBuilder().Append('"'), self.ToByteArray(),
                    MutableString.Escape.Special | MutableString.Escape.NonAscii, '"').Append('"').ToString();
                return self.CreateDerived().Append(dumped);
            }

            return self.CreateDerived().Append(GetQuotedStringRepresentation(self, true, '"'));
        }

        // encoding aware
        [RubyMethod("inspect")]
        public static MutableString/*!*/ Inspect(RubyContext/*!*/ context, MutableString/*!*/ self) {
            // The result is written in the default internal encoding, or the default external one
            // when there is none (rb_str_inspect) - or in US-ASCII, when that one does not read an
            // ASCII byte as itself - and a character it cannot write is escaped rather than
            // emitted. So the same string inspects differently depending on where the answer is
            // going: "\u3042" where the terminal is EUC-JP, the character itself where it is UTF-8.
            RubyEncoding resultEncoding = context.DefaultInternalEncoding ?? context.DefaultExternalEncoding;
            if (resultEncoding == null || !resultEncoding.IsAsciiIdentity) {
                resultEncoding = RubyEncoding.Ascii;
            }

            // CESU-8 and UTF-8's carrier variants spell even their ASCII control characters as
            // Unicode's, as UTF-8 does: "\x7F".force_encoding("CESU-8").inspect is "\u007F".
            // Where the result is in the string's own encoding, its printable characters pass
            // through as UTF-8's do.
            if (self.Encoding.HasUnicodeCodePoints && self.Encoding != RubyEncoding.UTF8 && self.Encoding.IsAsciiIdentity) {
                if (self.Encoding != resultEncoding) {
                    return InspectForeignEncoding(self, resultEncoding);
                }
                // Read as characters first: an invalid byte is then an escape of its own (see
                // EscapingEncoding). From the bytes, AppendRepresentation marks one with U+FFFF,
                // and a valid U+FFFF in the string ("\xEF\xBF\xBF") came out as a backslash.
                self.PrepareForCharacterRead();
                return MutableString.Create(self.AppendRepresentation(new StringBuilder().Append('"'), null,
                    MutableString.Escape.Special, '"').Append('"').ToString(), resultEncoding);
            }

            if (!self.IsAscii() && self.Encoding != resultEncoding) {
                return InspectForeignEncoding(self, resultEncoding);
            }

            // In the encoding the result is in, one of the ASCII compatible encodings without
            // Unicode's tables (EUC-JP, Shift_JIS, Windows-1252...), MRI writes a character it
            // calls printable as itself: "\xA4\xA2" in EUC-JP inspects as its own two bytes.
            if (!self.IsAscii() && resultEncoding != RubyEncoding.UTF8 && resultEncoding != RubyEncoding.Binary &&
                !resultEncoding.IsDummy && !resultEncoding.HasUnicodeCodePoints) {
                return InspectInOwnEncoding(self, resultEncoding);
            }

            // Note that "self" could be a subclass of MutableString, but the return value should
            // always be just a MutableString
            return MutableString.Create(GetQuotedStringRepresentation(self, false, '"'), resultEncoding);
        }

        /// <summary>
        /// rb_str_inspect for a string in the encoding of the result, an ASCII compatible one
        /// without Unicode's tables: ASCII as everywhere else, a printable character
        /// (RubyEncoding.IsInspectPrintable) as its own bytes, an invalid byte as \xNN, and a
        /// character that is valid but not printable as \xNN (one byte) or \x{NNNN}.
        /// </summary>
        private static MutableString/*!*/ InspectInOwnEncoding(MutableString/*!*/ self, RubyEncoding/*!*/ encoding) {
            var output = new List<byte>(self.GetByteCount() + 8);
            var text = new StringBuilder();
            text.Append('"');

            // '#' is escaped only when what follows it would start an interpolation (see
            // InspectForeignEncoding), so it waits for the next character.
            bool pendingHash = false;
            var characters = self.GetCharacters();
            while (characters.MoveNext()) {
                var current = characters.Current;
                bool isAscii = current.IsValid && current.Codepoint < 0x80;
                if (pendingHash) {
                    int next = isAscii ? current.Codepoint : -1;
                    if (next == '{' || next == '$' || next == '@') {
                        text.Append('\\');
                    }
                    text.Append('#');
                    pendingHash = false;
                }
                if (isAscii) {
                    if (current.Codepoint == '#') {
                        pendingHash = true;
                        continue;
                    }
                    MutableString.AppendCharRepresentation(text, current.Codepoint, -1, MutableString.Escape.Special, '"', -1);
                    continue;
                }
                byte[] bytes = current.ToMutableString(encoding).ToByteArray();
                // A byte the encoding has a place for but no Unicode character (0xA0 in TIS-620)
                // comes out of the character walk as an escape, though it is a valid character.
                bool valid = current.IsValid || !MutableString.CreateBinary(bytes, encoding).ContainsInvalidCharacters();
                if (valid && encoding.IsInspectPrintable(bytes)) {
                    AppendAscii(output, text);
                    output.AddRange(bytes);
                    continue;
                }
                if (!valid || bytes.Length == 1) {
                    foreach (byte b in bytes) {
                        AppendByteEscape(text, b);
                    }
                    continue;
                }
                text.Append("\\x{");
                foreach (byte b in bytes) {
                    text.Append(((int)b).ToString("X2", CultureInfo.InvariantCulture));
                }
                text.Append('}');
            }
            if (pendingHash) {
                text.Append('#');
            }
            text.Append('"');
            AppendAscii(output, text);
            return MutableString.CreateBinary(output.ToArray(), encoding);
        }

        private static void AppendAscii(List<byte>/*!*/ output, StringBuilder/*!*/ text) {
            for (int i = 0; i < text.Length; i++) {
                output.Add((byte)text[i]);
            }
            text.Clear();
        }

        /// <summary>
        /// A string in an encoding the result cannot be written in gets its non-ASCII characters
        /// escaped rather than emitted raw, and the result is plain ASCII. Which escape depends
        /// on what is known about the character. Verified against CRuby 4.0.6:
        ///   "hello привет".encode("utf-16le").inspect   == "\"hello \\u043F\\u0440\\u0438\\u0432\\u0435\\u0442\""
        ///     - a Unicode encoding still names codepoints, so \uXXXX;
        ///   "\u{3042}".encode("EUC-JP").inspect         == "\"\\x{A4A2}\""
        ///     - a non-Unicode one does not, so the character's own bytes;
        ///   "abcd".dup.force_encoding("UTF-16").inspect == "\"\\x61\\x62\\x63\\x64\""
        ///     - a dummy encoding has no characters at all, so every byte on its own.
        /// </summary>
        private static MutableString/*!*/ InspectForeignEncoding(MutableString/*!*/ self, RubyEncoding/*!*/ resultEncoding) {
            var result = new StringBuilder();
            result.Append('"');

            RubyEncoding encoding = self.Encoding;
            if (encoding.IsDummy) {
                // rb_str_inspect still gives the C escapes of the control characters their short
                // form ("\e", not "\x1B"); '"', '\\' and '#' are bytes like any other here.
                foreach (byte b in self.ToByteArray()) {
                    char shortEscape;
                    switch (b) {
                        case (byte)'\n': shortEscape = 'n'; break;
                        case (byte)'\r': shortEscape = 'r'; break;
                        case (byte)'\t': shortEscape = 't'; break;
                        case (byte)'\f': shortEscape = 'f'; break;
                        case 0x0B: shortEscape = 'v'; break;
                        case 0x08: shortEscape = 'b'; break;
                        case 0x07: shortEscape = 'a'; break;
                        case 0x1B: shortEscape = 'e'; break;
                        default: shortEscape = '\0'; break;
                    }
                    if (shortEscape != '\0') {
                        result.Append('\\').Append(shortEscape);
                    } else {
                        AppendByteEscape(result, b);
                    }
                }
            } else if (encoding.HasUnicodeCodePoints) {
                // CESU-8 and UTF-8's carrier variants too: their characters are Unicode's, and
                // rb_str_inspect spells them \uXXXX as it does UTF-8's.
                string str = self.ToString();
                int i = 0;
                while (i < str.Length) {
                    int next = (i < str.Length - 1) ? (int)str[i + 1] : -1;
                    // Escape.NonAscii would also spell an ASCII control character \xNN, where
                    // #inspect wants \uXXXX, so only the non-ASCII characters are asked for it.
                    i += MutableString.AppendUnicodeCharRepresentation(result, str[i], next,
                        str[i] < 0x80 ? MutableString.Escape.Special : MutableString.Escape.NonAscii, '"', -1);
                }
            } else {
                var characters = self.GetCharacters();
                // '#' is escaped only when what follows it would start an interpolation, so it
                // cannot be written until the next character is known. The enumerator does not
                // look ahead, so the '#' is held back for one round instead.
                bool pendingHash = false;
                while (characters.MoveNext()) {
                    MutableString character = characters.Current.ToMutableString(encoding);
                    bool isAscii = characters.Current.IsValid && characters.Current.Codepoint < 0x80;
                    if (pendingHash) {
                        int next = isAscii ? characters.Current.Codepoint : -1;
                        if (next == '{' || next == '$' || next == '@') {
                            result.Append('\\');
                        }
                        result.Append('#');
                        pendingHash = false;
                    }
                    if (isAscii) {
                        if (characters.Current.Codepoint == '#') {
                            pendingHash = true;
                            continue;
                        }
                        MutableString.AppendCharRepresentation(result, characters.Current.Codepoint, -1,
                            MutableString.Escape.Special, '"', -1);
                        continue;
                    }
                    byte[] bytes = character.ToByteArray();
                    if (!characters.Current.IsValid) {
                        foreach (byte b in bytes) {
                            AppendByteEscape(result, b);
                        }
                        continue;
                    }
                    // A single byte is written \xNN; only a multi-byte character gets braces.
                    if (bytes.Length == 1) {
                        AppendByteEscape(result, bytes[0]);
                        continue;
                    }
                    result.Append("\\x{");
                    foreach (byte b in bytes) {
                        result.Append(((int)b).ToString("X2", CultureInfo.InvariantCulture));
                    }
                    result.Append('}');
                }
                if (pendingHash) {
                    result.Append('#');
                }
            }

            result.Append('"');
            return MutableString.Create(result.ToString(), resultEncoding);
        }

        private static void AppendByteEscape(StringBuilder/*!*/ result, byte b) {
            result.Append("\\x");
            result.Append(((int)b).ToString("X2", CultureInfo.InvariantCulture));
        }

        #endregion

        #region each_byte/bytes, chars, chr, each_codepoint/codepoints, each_line/lines

        [RubyMethod("each_byte")]
        public static Enumerator/*!*/ EachByte(MutableString/*!*/ self) {
            // It counts bytes, so its #size is the byte count. Without saying so the enumerator
            // falls back on the string's own #size, which is characters - the same number only
            // while the string is ASCII.
            return new Enumerator(self, "each_byte") { SizeSource = self, SizeOp = "bytesize" };
        }

        /// <summary>
        /// #bytes and #chars answer an Array directly rather than an Enumerator that is then
        /// drained by #to_a: the enumerator costs a fiber-free but still generic yield per element.
        /// </summary>
        [RubyMethod("bytes")]
        public static RubyArray/*!*/ GetBytes(MutableString/*!*/ self) {
            int count = self.GetByteCount();
            var result = new RubyArray(count);
            for (int i = 0; i < count; i++) {
                result.Add(ScriptingRuntimeHelpers.Int32ToObject((int)self.GetByte(i)));
            }
            return result;
        }

        [RubyMethod("chars")]
        public static RubyArray/*!*/ GetChars(MutableString/*!*/ self) {
            var result = new RubyArray();
            var enumerator = self.GetCharacters();
            while (enumerator.MoveNext()) {
                result.Add(enumerator.Current.ToMutableString(self.Encoding));
            }
            return result;
        }

        // #bytes, #chars and #codepoints with a block are #each_byte, #each_char and #each_codepoint, but
        // methods of their own, which a backtrace names by the name called (see IListOps.Map)
        [RubyMethod("bytes")]
        [MethodImpl(MethodImplOptions.NoInlining)]
        [SameRubyMethod("EachByte")]
        public static object Bytes([NotNull]BlockParam/*!*/ block, MutableString/*!*/ self) {
            return EachByte(block, self);
        }

        [RubyMethod("each_byte")]
        public static object EachByte([NotNull]BlockParam/*!*/ block, MutableString/*!*/ self) {
            // MRI re-reads the length and the bytes on every step, so a block that changes the
            // string sees the iteration carry on from the same index into the new content.
            for (int i = 0; i < self.GetByteCount(); i++) {
                object result;
                if (block.Yield(ScriptingRuntimeHelpers.Int32ToObject((int)self.GetByte(i)), out result)) {
                    return result;
                }
            }

            return self;
        }

        [RubyMethod("each_char")]
        public static Enumerator/*!*/ EachChar(MutableString/*!*/ self) {
            return new Enumerator(self, "each_char");
        }

        [RubyMethod("chars")]
        [MethodImpl(MethodImplOptions.NoInlining)]
        [SameRubyMethod("EachChar")]
        public static object Chars([NotNull]BlockParam/*!*/ block, MutableString/*!*/ self) {
            return EachChar(block, self);
        }

        [RubyMethod("each_char")]
        public static object EachChar([NotNull]BlockParam/*!*/ block, MutableString/*!*/ self) {
            var enumerator = self.GetCharacters();
            while (enumerator.MoveNext()) {
                object result;
                if (block.Yield(enumerator.Current.ToMutableString(self.Encoding), out result)) {
                    return result;
                }
            }

            return self;
        }

        [RubyMethod("chr")]
        public static MutableString/*!*/ FirstChar(MutableString/*!*/ self) {
            if (self.IsEmpty) {
                return self.CloneDerived();
            }

            // TODO: optimize
            var enumerator = self.GetCharacters();
            enumerator.MoveNext();
            return enumerator.Current.ToMutableString(self.Encoding);
        }

        [RubyMethod("each_codepoint")]
        public static Enumerator/*!*/ EachCodePoint(MutableString/*!*/ self) {
            return new Enumerator(self, "each_codepoint");
        }

        // Ruby 1.9: #codepoints is the array, #each_codepoint the enumerator. The array form
        // walks the string straight away, so a broken byte sequence is reported there and not
        // at the first #next.
        [RubyMethod("codepoints")]
        public static RubyArray/*!*/ GetCodePoints(MutableString/*!*/ self) {
            var result = new RubyArray();
            var enumerator = self.GetCharacters();
            while (enumerator.MoveNext()) {
                if (!enumerator.Current.IsValid) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("invalid byte sequence in {0}", self.Encoding.Name));
                }
                result.Add(CodeToObject(NativeCode(self.Encoding, enumerator.Current)));
            }
            return result;
        }

        [RubyMethod("codepoints")]
        [MethodImpl(MethodImplOptions.NoInlining)]
        [SameRubyMethod("EachCodePoint")]
        public static object Codepoints([NotNull]BlockParam/*!*/ block, MutableString/*!*/ self) {
            return EachCodePoint(block, self);
        }

        [RubyMethod("each_codepoint")]
        public static object EachCodePoint([NotNull]BlockParam/*!*/ block, MutableString/*!*/ self) {
            // The encoding the characters were walked in, which the block may change under the
            // walk (force_encoding): MRI takes the bytes and the encoding together, once.
            var encoding = self.Encoding;
            var enumerator = self.GetCharacters();
            while (enumerator.MoveNext()) {
                if (!enumerator.Current.IsValid) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("invalid byte sequence in {0}", encoding.Name));
                }

                object result;
                if (block.Yield(CodeToObject(NativeCode(encoding, enumerator.Current)), out result)) {
                    return result;
                }
            }

            return self;
        }

        internal static readonly MutableString DefaultLineSeparator = MutableString.CreateAscii("\n").Freeze();
        internal static readonly MutableString DefaultParagraphSeparator = MutableString.CreateAscii("\n\n").Freeze();

        [RubyMethod("lines")]
        [RubyMethod("each_line")]
        public static Enumerator/*!*/ EachLine(RubyContext/*!*/ context, MutableString/*!*/ self) {
            return new Enumerator((_, block) => EachLine(block, self, context.InputSeparator));
        }

        [RubyMethod("lines")]
        [RubyMethod("each_line")]
        public static object EachLine(RubyContext/*!*/ context, [NotNull]BlockParam/*!*/ block, MutableString/*!*/ self) {
            return EachLine(block, self, context.InputSeparator);
        }

        [RubyMethod("lines")]
        [RubyMethod("each_line")]
        public static Enumerator/*!*/ EachLine(MutableString/*!*/ self, [DefaultProtocol]MutableString separator) {
            return new Enumerator((_, block) => EachLine(block, self, separator, 0));
        }

        [RubyMethod("lines")]
        [RubyMethod("each_line")]
        public static object EachLine([NotNull]BlockParam/*!*/ block, MutableString/*!*/ self, [DefaultProtocol]MutableString separator) {
            return EachLine(block, self, separator, 0);
        }

        /// <summary>
        /// The lines of the string split after each <paramref name="separator"/> (not empty), as
        /// the C# #each_line yields them, collected without a block: what String#lines and
        /// #each_line in ruby4.rb build on, which otherwise paid a Ruby block call per line.
        /// </summary>
        [RubyMethod("__ir_lines__", RubyMethodAttributes.PrivateInstance)]
        public static RubyArray/*!*/ GetLines(MutableString/*!*/ self, [NotNull]MutableString/*!*/ separator) {
            return GetLines(self, separator, false);
        }

        /// <summary>
        /// With <paramref name="chompNewline"/> each line loses a trailing "\n" and a "\r" before it,
        /// as chomp: true does for the default separator (rb_str_enumerate_lines): a "\r" with no
        /// "\n" after it stays. Only for "\n" in an ASCII-compatible receiver; ruby4.rb checks that.
        /// </summary>
        [RubyMethod("__ir_lines__", RubyMethodAttributes.PrivateInstance)]
        public static RubyArray/*!*/ GetLines(MutableString/*!*/ self, [NotNull]MutableString/*!*/ separator, bool chompNewline) {
            int codePage = self.Encoding.CodePage;
            if (!separator.IsEmpty && (codePage == RubyEncoding.CodePageUTF16LE || codePage == RubyEncoding.CodePageUTF16BE ||
                codePage == RubyEncoding.CodePageUTF32LE || codePage == RubyEncoding.CodePageUTF32BE)) {
                return GetWideLines(self, separator, codePage);
            }

            var result = new RubyArray();
            int start = 0;
            // Length counts in the representation the receiver is held in, and the search switches a
            // receiver held as bytes to characters when the separator is: the length is read after
            // each search, as EachLine reads it, and never kept from before the first
            // (`s = "\u00E9\n"; s.bytesize; s.lines("\n")` kept 3 for a string of 2).
            while (start < self.Length) {
                int end = self.IndexOf(separator, start);
                end = (end >= 0) ? end + separator.Length : self.Length;
                int stop = end;
                if (chompNewline && stop > start && GetLineUnit(self, stop - 1) == '\n') {
                    stop--;
                    if (stop > start && GetLineUnit(self, stop - 1) == '\r') {
                        stop--;
                    }
                }
                result.Add(self.CreateDerived().Append(self, start, stop - start));
                start = end;
            }
            return result;
        }

        /// <summary>
        /// The lines of a UTF-16 or UTF-32 string, split the way MRI's rb_str_enumerate_lines splits them, in
        /// bytes: rb_memsearch looks for the separator a character's width at a time from the start of the
        /// line (a one-byte separator at any byte), and a hit that is not at a character's head moves the
        /// start of the line to the next head (rb_enc_right_char_head) - past the end of the string for a
        /// broken UTF-32 tail, which leaves nothing more. A separator that is itself a broken character
        /// ("B" in UTF-32LE) finds such hits; any other one finds the same lines a character search does.
        /// </summary>
        private static RubyArray/*!*/ GetWideLines(MutableString/*!*/ self, MutableString/*!*/ separator, int codePage) {
            byte[] bytes = self.ToByteArray();
            byte[] sep = separator.ToByteArray();
            int unit = (codePage == RubyEncoding.CodePageUTF32LE || codePage == RubyEncoding.CodePageUTF32BE) ? 4 : 2;
            var result = new RubyArray();
            int start = 0;
            while (start < bytes.Length) {
                int hit = WideMemsearch(bytes, start, sep, unit);
                if (hit < 0) {
                    break;
                }
                int adjusted = WideRightCharHead(bytes, start, hit, codePage);
                if (adjusted != hit) {
                    start = adjusted;
                    continue;
                }
                int end = hit + sep.Length;
                result.Add(self.CreateDerived(bytes.AsSpan(start, end - start).ToArray(), end - start));
                start = end;
            }
            if (start < bytes.Length) {
                result.Add(self.CreateDerived(bytes.AsSpan(start).ToArray(), bytes.Length - start));
            }
            return result;
        }

        // rb_memsearch for an encoding whose characters are at least 2 or 4 bytes long
        private static int WideMemsearch(byte[]/*!*/ y, int start, byte[]/*!*/ x, int unit) {
            int n = y.Length - start, m = x.Length;
            if (m > n) {
                return -1;
            }
            if (m == n) {
                return y.AsSpan(start).SequenceEqual(x) ? start : -1;
            }
            if (m == 1) {
                return Array.IndexOf(y, x[0], start);
            }
            for (int p = start; p + m <= y.Length; p += unit) {
                if (y.AsSpan(p, m).SequenceEqual(x)) {
                    return p;
                }
            }
            return -1;
        }

        // onigenc_get_right_adjust_char_head with UTF-16's and UTF-32's left_adjust_char_head and enclen
        private static int WideRightCharHead(byte[]/*!*/ s, int start, int p, int codePage) {
            if (p <= start) {
                return p;
            }
            int end = s.Length;
            int q = p;
            if (codePage == RubyEncoding.CodePageUTF32LE || codePage == RubyEncoding.CodePageUTF32BE) {
                q -= (q - start) % 4;
                // a fixed-width encoding's enclen is the width, whatever is left
                return (q < p) ? q + 4 : q;
            }
            bool le = codePage == RubyEncoding.CodePageUTF16LE;
            if ((q - start) % 2 == 1) {
                q--;
            }
            int low = le ? q + 1 : q;
            if (low < end && (s[low] & 0xfc) == 0xdc && q > start + 1) {
                q -= 2;
            }
            if (q < p) {
                q += Utf16CharLength(s, q, end, le);
            }
            return q;
        }

        // onigenc_mbclen for UTF-16: a character's length, what is left of a character cut short, or 1
        private static int Utf16CharLength(byte[]/*!*/ s, int p, int end, bool le) {
            int len = end - p;
            if (len < 2) {
                return len;
            }
            int high = le ? s[p + 1] : s[p];
            if ((high & 0xf8) != 0xd8) {
                return 2;
            }
            if ((high & 0xfc) == 0xd8) {
                if (len < 4) {
                    // UTF-16BE looks at a third byte when it has one
                    return (le || len == 2 || (s[p + 2] & 0xfc) == 0xdc) ? len : 1;
                }
                if ((s[le ? p + 3 : p + 2] & 0xfc) == 0xdc) {
                    return 4;
                }
            }
            return 1;
        }

        /// <summary>
        /// The byte or the character at <paramref name="index"/>, whichever the string is held as:
        /// GetChar would switch a string held as bytes to characters, and the indices GetLines works
        /// with would then count the wrong unit. "\n" and "\r" are the same in both where GetLines
        /// looks for them (an ASCII-compatible encoding).
        /// </summary>
        private static int GetLineUnit(MutableString/*!*/ self, int index) {
            return self.IsBinary ? self.GetByte(index) : self.GetChar(index);
        }

        public static object EachLine(BlockParam/*!*/ block, MutableString/*!*/ self, [DefaultProtocol]MutableString separator, int start) {
            int changeCount = self.ChangeCount;

            MutableString paragraphSeparator;
            if (separator == null || separator.IsEmpty) {
                separator = DefaultLineSeparator;
                paragraphSeparator = DefaultParagraphSeparator;
            } else {
                paragraphSeparator = null;
            }

            // TODO: this is slow, refactor when we redo MutableString
            MutableString str = self;

            // In "normal" mode just split the string at the end of each seperator occurrance.
            // In "paragraph" mode, split the string at the end of each occurrance of two or more
            // successive seperators.
            while (start < self.Length) {
                int end;
                if (paragraphSeparator == null) {
                    end = str.IndexOf(separator, start);
                    if (end >= 0) {
                        end += separator.Length;
                    } else {
                        end = str.Length;
                    }
                } else {
                    end = str.IndexOf(paragraphSeparator, start);
                    if (end >= 0) {
                        end += (2 * separator.Length);
                        while (str.IndexOf(separator, end) == end) {
                            end += separator.Length;
                        }
                    } else {
                        end = str.Length;
                    }
                }

                object result;
                MutableString line = self.CreateDerived().Append(str, start, end - start);
                if (block.Yield(line, out result)) {
                    return result;
                }

                start = end;
            }

            // MRI 1.8: this is checked after each line
            // MRI 1.9: not checked at all
            // Ensure that the underlying string has not been mutated during the iteration
            RequireNoVersionChange(self, changeCount);
            return self;
        }

        #endregion


        #region empty?, size, bytesize, length, ascii_only?, encoding, force_encoding, encode, encode!

        // encoding aware
        [RubyMethod("empty?")]
        public static bool IsEmpty(MutableString/*!*/ self) {
            return self.IsEmpty;
        }

        // encoding aware
        [RubyMethod("size")]
        [RubyMethod("length")]
        public static int GetCharacterCount(MutableString/*!*/ self) {
            return self.GetCharacterCount();
        }

        // encoding aware
        [RubyMethod("bytesize")]
        public static int GetByteCount(MutableString/*!*/ self) {
            return self.GetByteCount();
        }

        /// <summary>
        /// rb_str_locktmp / rb_str_unlocktmp. IO::Buffer.for hands a window onto a string's
        /// bytes to Ruby code for the duration of a block and locks the string meanwhile, so
        /// that nothing can move the bytes the window points at. MRI has no public name for
        /// this, hence the internal one.
        /// </summary>
        [RubyMethod("__locktmp__")]
        public static MutableString/*!*/ LockTemporarily(MutableString/*!*/ self) {
            return self.LockTemporarily();
        }

        [RubyMethod("__unlocktmp__")]
        public static MutableString/*!*/ UnlockTemporarily(MutableString/*!*/ self) {
            return self.UnlockTemporarily();
        }

        // encoding aware
        [RubyMethod("ascii_only?")]
        public static bool IsAscii(MutableString/*!*/ self) {
            return self.IsAscii();
        }

        // encoding aware
        [RubyMethod("encoding")]
        public static RubyEncoding/*!*/ GetEncoding(MutableString/*!*/ self) {
            return self.Encoding;
        }

        // encoding aware
        [RubyMethod("valid_encoding?")]
        public static bool ValidEncoding(MutableString/*!*/ self) {
            return !self.ContainsInvalidCharacters();
        }

        // A plain String (not the receiver's class, Ruby 3.0 and later) with the receiver's bytes in
        // ASCII-8BIT. URI.decode_www_form calls it on every query; the prelude's version made a
        // copy and then two force_encoding calls.
        [RubyMethod("b")]
        public static MutableString/*!*/ ToBinary(MutableString/*!*/ self) {
            return MutableString.CreateBinary(self.ToByteArray(), RubyEncoding.Binary);
        }

        // encoding aware
        [RubyMethod("force_encoding")]
        public static MutableString/*!*/ ForceEncoding(MutableString/*!*/ self, [NotNull]RubyEncoding/*!*/ encoding) {
            // Retagging is a mutation as far as frozen-ness is concerned.
            self.RequireNotFrozen();
            self.ForceEncoding(encoding);
            return self;
        }

        // encoding aware
        [RubyMethod("force_encoding")]
        public static MutableString/*!*/ ForceEncoding(RubyContext/*!*/ context, MutableString/*!*/ self, [DefaultProtocol, NotNull]MutableString/*!*/ encodingName) {
            return ForceEncoding(self, ResolveEncodingName(context, encodingName));
        }

        /// <summary>
        /// "internal", "external", "locale" and "filesystem" name the current defaults rather
        /// than an encoding of their own; an unset default_internal means BINARY here.
        /// </summary>
        private static RubyEncoding/*!*/ ResolveEncodingName(RubyContext/*!*/ context, MutableString/*!*/ name) {
            switch (name.ConvertToString().ToLowerInvariant()) {
                case "internal": return context.DefaultInternalEncoding ?? RubyEncoding.Binary;
                case "external": return context.DefaultExternalEncoding;
                case "locale":
                case "filesystem": return context.DefaultExternalEncoding;
                default: return context.GetRubyEncoding(name);
            }
        }

        [RubyMethod("encode")]
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static MutableString/*!*/ Encode(
            CallSiteStorage<Func<CallSite, object, object, object>>/*!*/ fallbackStorage,
            ConversionStorage<IDictionary<object, object>>/*!*/ toHash,
            ConversionStorage<MutableString>/*!*/ toStr,
            MutableString/*!*/ self,
            [Optional]object toEncoding,
            [Optional]object fromEncoding,
            [Keywords, DefaultParameterValue(null), DefaultProtocol]IDictionary<object, object> options) {

            // TODO: optimize
            // (not a tail call, which optimized code made of it, taking this frame with it: see RangeOps.Each)
            MutableString kept = Encode(fallbackStorage, toHash, toStr, self.Clone(), self, toEncoding, fromEncoding, options);
            GC.KeepAlive(fallbackStorage);
            return kept;
        }

        [RubyMethod("encode!")]
        public static MutableString/*!*/ EncodeInPlace(
            CallSiteStorage<Func<CallSite, object, object, object>>/*!*/ fallbackStorage,
            ConversionStorage<IDictionary<object, object>>/*!*/ toHash,
            ConversionStorage<MutableString>/*!*/ toStr,
            MutableString/*!*/ self,
            [Optional]object toEncoding,
            [Optional]object fromEncoding,
            [Keywords, DefaultParameterValue(null), DefaultProtocol]IDictionary<object, object> options) {
            return Encode(fallbackStorage, toHash, toStr, self, self, toEncoding, fromEncoding, options);
        }

        /// <summary>
        /// <paramref name="self"/> is converted in place; <paramref name="source"/> is the string the
        /// program asked to convert (#encode converts a copy of it), which a :fallback must leave as it is.
        /// </summary>
        private static MutableString/*!*/ Encode(
            CallSiteStorage<Func<CallSite, object, object, object>>/*!*/ fallbackStorage,
            ConversionStorage<IDictionary<object, object>>/*!*/ toHash,
            ConversionStorage<MutableString>/*!*/ toStr,
            MutableString/*!*/ self, MutableString/*!*/ source,
            object toEncoding, object fromEncoding, IDictionary<object, object> options) {

            // The options are keywords only (Ruby 3.0's separation): a trailing positional Hash, or an object with
            // #to_hash, is an encoding to CRuby 4.0 and so "no implicit conversion of Hash into String". A keyword hash
            // that arrived as the last positional argument (**obj) is still the options.
            if (options == null) {
                if (fromEncoding is Hash lastHash && lastHash.IsKeywordArguments) {
                    options = lastHash;
                    fromEncoding = Missing.Value;
                } else if (fromEncoding == Missing.Value && toEncoding is Hash onlyHash && onlyHash.IsKeywordArguments) {
                    options = onlyHash;
                    toEncoding = Missing.Value;
                }
            }

            // encodings:
            RubyEncoding to, from;
            MutableString toEncodingName = null, fromEncodingName = null;
            if (toEncoding == Missing.Value) {
                // Without a target and without a default_internal the encoding does not change,
                // but the newline decorators still have to run.
                to = toStr.Context.DefaultInternalEncoding ?? self.Encoding;
            } else {
                to = toEncoding as RubyEncoding;
                if (to == null) {
                    toEncodingName = Protocols.CastToString(toStr, toEncoding);
                }
            }

            if (fromEncoding == Missing.Value || fromEncoding == null) {
                // encode(to, nil): a nil source encoding is no source encoding
                from = self.Encoding;
            } else {
                from = fromEncoding as RubyEncoding;
                if (from == null) {
                    fromEncodingName = Protocols.CastToString(toStr, fromEncoding);
                }
            }

            try {
                if (fromEncodingName != null) {
                    from = toStr.Context.GetRubyEncoding(fromEncodingName);
                }
                if (toEncodingName != null) {
                    to = toStr.Context.GetRubyEncoding(toEncodingName);
                }
            } catch (ArgumentException) {
                string fromName = (fromEncodingName != null) ? fromEncodingName.ToAsciiString() : from.Name;
                string toName = (toEncodingName != null) ? toEncodingName.ToAsciiString() : to?.Name ?? "";
                if (fromName.Length != 0 && toName.Length != 0) {
                    throw new ConverterNotFoundError(RubyExceptions.FormatMessage("code converter not found ({0} to {1})", fromName, toName));
                }
                if (fromName.Length != 0 || toName.Length != 0) {
                    // MRI names only the encoding that is there, and the decorators it was to run
                    var decorators = TranscodeSettings.Parse(toStr.Context, toHash, options, self.Encoding).DecoratorNames();
                    throw new ConverterNotFoundError("code converter not found (" + (fromName.Length != 0 ? fromName : toName) +
                        (decorators.Length != 0 ? " with " + decorators : "") + ")");
                }
                // "" to "" converts nothing
                from = to = self.Encoding;
            }

            self.RequireNotFrozen();

            var settings = TranscodeSettings.Parse(toStr.Context, toHash, options, to);

            if (toEncoding == Missing.Value && from != to) {
                // MRI's str_transcode0: #encode without a target converts to default_internal and
                // replaces what does not convert rather than raising
                settings.ReplaceInvalid = settings.ReplaceUndefined = true;
            }

            if (from == to && !settings.ReplaceInvalid && settings.XmlMode == 0 && settings.Newline == 0) {
                // Nothing to do, and in particular nothing to validate: MRI does not check the
                // bytes when the source and target encodings are the same.
                self.ForceEncoding(to);
                return self;
            }

            MutableString transcoded;
            if (from == to && !settings.ReplaceInvalid && !from.IsDummy && self.ContainsInvalidCharacters()) {
                // Only decorators to run, and MRI runs them over the bytes, which is why bytes that
                // are not valid in the encoding go through untouched rather than raising.
                transcoded = Decorate(self, to, settings);
            } else {
                transcoded = Transcode(fallbackStorage, toStr, self, source, from, to, settings);
            }

            if (settings.XmlMode == 'a') {
                // xml: :attr produces a quoted attribute value, quotes included.
                var quoted = MutableString.CreateMutable(to);
                quoted.Append('"').Append(transcoded).Append('"');
                transcoded = quoted;
            }

            // The content is replaced wholesale rather than through Replace: the receiver still
            // carries the source encoding at this point, and Replace would refuse to splice text
            // in the target encoding into it.
            self.Clear();
            self.ForceEncoding(to);
            self.Append(transcoded);
            return self;
        }

        #region Transcoding with options

        /// <summary>
        /// The options #encode accepts, resolved once so the conversion loop does not have to
        /// re-read the hash per character.
        /// </summary>
        private struct TranscodeSettings {
            internal bool ReplaceInvalid;
            internal bool ReplaceUndefined;
            internal MutableString Replacement;
            internal object Fallback;
            internal int XmlMode;           // 0 none, 't' text, 'a' attr
            internal int Newline;           // 0 none, 'u' universal, 'l' lf, 'r' cr, 'c' crlf

            /// <summary>The decorators, named and ordered as MRI's error messages list them.</summary>
            internal string/*!*/ DecoratorNames() {
                var names = new List<string>();
                switch (Newline) {
                    case 'u': names.Add("universal_newline"); break;
                    case 'l': names.Add("lf_newline"); break;
                    case 'c': names.Add("crlf_newline"); break;
                    case 'r': names.Add("cr_newline"); break;
                }
                if (XmlMode == 't') {
                    names.Add("xml_text");
                } else if (XmlMode == 'a') {
                    names.Add("xml_attr_content");
                    names.Add("xml_attr_quote");
                }
                return String.Join(",", names);
            }

            /// <summary>
            /// MRI's default replacement: U+FFFD or "?", as the conversion's last converter
            /// inserts output in UTF-8 or not (RubyExceptions.ReplacesWithUnicode).
            /// </summary>
            internal MutableString/*!*/ GetReplacement(RubyEncoding/*!*/ from, RubyEncoding/*!*/ to) {
                if (Replacement != null) {
                    return Replacement;
                }
                return RubyExceptions.ReplacesWithUnicode(from, to)
                    ? MutableString.Create("�", to)
                    : MutableString.CreateAscii("?");
            }

            internal static TranscodeSettings Parse(RubyContext/*!*/ context,
                ConversionStorage<IDictionary<object, object>>/*!*/ toHash,
                IDictionary<object, object> options, RubyEncoding/*!*/ to) {

                var result = new TranscodeSettings();
                if (options == null) {
                    return result;
                }

                foreach (var entry in options) {
                    var key = entry.Key as RubySymbol;
                    if (key == null) {
                        continue;
                    }

                    switch (key.ToString()) {
                        case "invalid":
                            result.ReplaceInvalid = CheckReplaceOption(entry.Value, "invalid");
                            break;

                        case "undef":
                            result.ReplaceUndefined = CheckReplaceOption(entry.Value, "undefined");
                            break;

                        case "replace":
                            result.Replacement = entry.Value as MutableString;
                            // MRI's rb_econv_prepare_options refuses a broken replacement up
                            // front, whether or not anything will need replacing
                            if (result.Replacement != null && result.Replacement.ContainsInvalidCharacters()) {
                                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("replacement string is broken: {0} as {1}",
                                    context.Inspect(result.Replacement).ToString(), result.Replacement.Encoding.Name));
                            }
                            break;

                        case "fallback":
                            result.Fallback = entry.Value;
                            break;

                        case "xml":
                            var xml = entry.Value as RubySymbol;
                            if (xml != null && xml.ToString() == "text") {
                                result.XmlMode = 't';
                            } else if (xml != null && xml.ToString() == "attr") {
                                result.XmlMode = 'a';
                            } else {
                                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("unexpected value for xml option: {0}",
                                    xml != null ? (object)xml.ToString() : context.Inspect(entry.Value)));
                            }
                            // :xml implies escaping anything the target cannot hold.
                            result.ReplaceUndefined = true;
                            break;

                        case "newline":
                            var nl = entry.Value as RubySymbol;
                            string nlName = nl != null ? nl.ToString() : null;
                            if (nlName == "universal") {
                                result.Newline = 'u';
                            } else if (nlName == "cr") {
                                result.Newline = 'r';
                            } else if (nlName == "crlf") {
                                result.Newline = 'c';
                            } else if (nlName == "lf") {
                                result.Newline = 'l';
                            } else {
                                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("unexpected value for newline option: {0}",
                                    (object)nlName ?? context.Inspect(entry.Value)));
                            }
                            break;

                        case "universal_newline":
                            if (RubyOps.IsTrue(entry.Value)) { result.Newline = 'u'; }
                            break;

                        case "cr_newline":
                            if (RubyOps.IsTrue(entry.Value)) { result.Newline = 'r'; }
                            break;

                        case "crlf_newline":
                            if (RubyOps.IsTrue(entry.Value)) { result.Newline = 'c'; }
                            break;

                        // MRI's lf_newline decorator: CRLF and CR become LF, as with
                        // universal_newline, under a name of its own
                        case "lf_newline":
                            if (RubyOps.IsTrue(entry.Value)) { result.Newline = 'l'; }
                            break;
                    }
                }

                return result;
            }

            /// <summary>
            /// :invalid and :undef take :replace or nil and nothing else.
            /// </summary>
            private static bool CheckReplaceOption(object value, string/*!*/ name) {
                if (value == null) {
                    return false;
                }
                var symbol = value as RubySymbol;
                if (symbol != null && symbol.ToString() == "replace") {
                    return true;
                }
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("unknown value for {0} character option", name));
            }
        }

        /// <summary>
        /// The body of #encode once the encodings and options are known.
        ///
        /// This is deliberately a character at a time rather than a single Encoding.Convert: the
        /// options are all about what to do with the characters that cannot be converted, and .NET's
        /// fallbacks cannot express "ask this Ruby object what to substitute".
        /// </summary>
        private static MutableString/*!*/ Transcode(
            CallSiteStorage<Func<CallSite, object, object, object>>/*!*/ fallbackStorage,
            ConversionStorage<MutableString>/*!*/ toStr,
            MutableString/*!*/ self, MutableString/*!*/ source, RubyEncoding/*!*/ from, RubyEncoding/*!*/ to, TranscodeSettings settings) {

            // MRI has no converter between a byte string and a character encoding in either
            // direction, so a byte above 0x7F coming out of ASCII-8BIT, and a character above
            // 0x7F going into it, are undefined conversions however well the code point would
            // otherwise fit.  Between ASCII-8BIT and itself nothing is converted, so nothing is
            // undefined either.
            bool binarySource = from == RubyEncoding.Binary && to != RubyEncoding.Binary;
            bool binaryTarget = to == RubyEncoding.Binary && from != RubyEncoding.Binary;

            // Some encodings have no converter at all. A string that is all ASCII still crosses,
            // as long as both sides read an ASCII byte as itself; anything else is not a
            // conversion MRI can name, which it reports as the converter being missing.
            if (from != to && (from.HasNoTranscoder || to.HasNoTranscoder) &&
                !(self.IsAscii() && from.IsAsciiIdentity && to.IsAsciiIdentity)) {
                throw new ConverterNotFoundError(RubyExceptions.FormatMessage(
                    "code converter not found ({0} to {1})", from.Name, to.Name));
            }

            string text = DecodeForTranscoding(self, from, to, settings);

            if (settings.Newline != 0) {
                text = NormalizeNewlines(text, settings.Newline);
            }

            // A dummy encoding keeps whatever bytes it is given, so a string tagged with one
            // cannot hold the characters while they are being collected. Gather them as UTF-8
            // and let the real encoder spell them out at the end. So do the encodings whose
            // strings are held otherwise than they transcode (stateless-ISO-2022-JP).
            bool spellAtEnd = to.IsDummy || to.TranscodingEncoding != to.StrictEncoding;
            var result = MutableString.CreateMutable(spellAtEnd ? RubyEncoding.UTF8 : to);
            // ASCII-8BIT as a *target* takes only ASCII: MRI has no converter from a character
            // encoding to a byte string, so "\u00e9".encode("BINARY") is an undefined conversion
            // even though the code point would fit in one byte.
            var encoder = to.TranscodingEncoding;

            // The common case, every character fits: append the text whole instead of a piece per
            // character with an encoder probe each. Decided without trying the encoder (whose
            // refusal is an exception): ASCII text into an encoding that reads ASCII as itself,
            // or text without surrogates into a Unicode encoding (UTF-7 aside, it is a dummy).
            if (settings.XmlMode == 0 && CanTakeWhole(text, to, binarySource || binaryTarget)) {
                result.Append(text);
            } else {
                TranscodeByCharacter(fallbackStorage, toStr, source, text, result, encoder, from, to, settings, binarySource, binaryTarget);
            }

            if (spellAtEnd) {
                // an empty string gets no byte order mark
                if (result.IsEmpty) {
                    return MutableString.CreateBinary(to);
                }
                return MutableString.CreateBinary(to.TranscodingEncoding.GetBytes(result.ConvertToString()), to);
            }

            return result;
        }

        private static bool CanTakeWhole(string/*!*/ text, RubyEncoding/*!*/ to, bool binarySide) {
            var span = text.AsSpan();
            if (span.IndexOfAnyExceptInRange('\0', '\x7f') < 0) {
                return to.IsAsciiIdentity || (to.IsUnicodeEncoding && to.CodePage != 65000);
            }
            return !binarySide && to.IsUnicodeEncoding && to.CodePage != 65000
                && span.IndexOfAnyInRange('\uD800', '\uDFFF') < 0;
        }

        private static void TranscodeByCharacter(
            CallSiteStorage<Func<CallSite, object, object, object>>/*!*/ fallbackStorage,
            ConversionStorage<MutableString>/*!*/ toStr, MutableString/*!*/ source, string/*!*/ text, MutableString/*!*/ result,
            Encoding/*!*/ encoder, RubyEncoding/*!*/ from, RubyEncoding/*!*/ to, TranscodeSettings settings,
            bool binarySource, bool binaryTarget) {

            int sourceLength = source.GetByteCount();

            var buffer = new char[2];
            for (int i = 0; i < text.Length; i++) {
                int charCount = 1;
                if (Char.IsHighSurrogate(text[i]) && i + 1 < text.Length && Char.IsLowSurrogate(text[i + 1])) {
                    charCount = 2;
                }
                buffer[0] = text[i];
                if (charCount == 2) {
                    buffer[1] = text[i + 1];
                }
                string piece = new string(buffer, 0, charCount);
                i += charCount - 1;

                string escaped = EscapeForXml(piece, settings.XmlMode);
                if (escaped != null) {
                    result.Append(escaped);
                    continue;
                }

                bool oversized = (binarySource || binaryTarget) && buffer[0] > 0x7f;
                bool viaEucJP = !binarySource && buffer[0] > 0x7f && IsIso2022JP(to);
                if (viaEucJP) {
                    string jis = Iso2022JPCharacter(piece, to);
                    if (jis != null) {
                        result.Append(jis);
                        continue;
                    }
                }
                if (!oversized && !viaEucJP && CanEncode(encoder, buffer, charCount) && !EncodesToUndefined(to, encoder, buffer, charCount)) {
                    result.Append(piece);
                    continue;
                }

                // A character the target has no room for. :fallback gets first refusal, then
                // :undef => :replace, and otherwise it is an error.
                // An explicit :replace with undef: :replace wins over :fallback.
                MutableString substitute = (settings.ReplaceUndefined && settings.Replacement != null)
                    ? null
                    : CallFallback(fallbackStorage, toStr, settings.Fallback, piece, from);
                // MRI's transcoder reads on in the string it is converting, so a :fallback that
                // changes its length is an error (Bug #22330, TestTranscode#test_fallback_modify_source_string).
                if (settings.Fallback != null && source.GetByteCount() != sourceLength) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateRuntimeError("string modified"));
                }
                if (substitute != null) {
                    string replacementText = substitute.ConvertToString();
                    // The substitute has to fit in the target encoding too.
                    if (!CanEncode(encoder, replacementText.ToCharArray(), replacementText.Length)) {
                        throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("too big fallback string"));
                    }
                    result.Append(replacementText);
                    continue;
                }

                if (settings.XmlMode != 0) {
                    // xml: escapes anything left over as a numeric character reference.
                    result.Append(CharacterReference(piece));
                    continue;
                }

                if (!settings.ReplaceUndefined) {
                    throw CreateUndefinedConversionError(piece, from, to, binarySource);
                }

                result.Append(settings.GetReplacement(from, to).ConvertToString());
            }
        }

        /// <summary>
        /// The error MRI raises for a character no leg of the conversion can represent.
        ///
        /// A byte leaving ASCII-8BIT fails on the first leg, the one into UTF-8, so it is named by
        /// its byte rather than by a code point and the error reports UTF-8 as its destination
        /// however the conversion was asked for; everything else fails on the last leg, the one
        /// into the target encoding.
        /// </summary>
        private static Exception/*!*/ CreateUndefinedConversionError(string/*!*/ piece,
            RubyEncoding/*!*/ from, RubyEncoding/*!*/ to, bool binarySource) {

            var path = RubyExceptions.ConversionPath(from, to);

            // MRI writes ISO-2022-JP from UTF-8 by way of EUC-JP and stateless-ISO-2022-JP. A
            // character fails on the leg into EUC-JP, named by its code point, or on the one out of
            // it, named by its EUC-JP bytes: a JIS X 0212 one, a half-width katakana.
            if (!binarySource && IsIso2022JP(to) && path.Length >= 2 && path[path.Length - 2] == RubyEncoding.UTF8) {
                var longer = new List<RubyEncoding>(path);
                longer.Insert(longer.Count - 1, RubyEncoding.EUCJP);
                longer.Insert(longer.Count - 1, RubyEncoding.GetRubyEncoding(RubyEncoding.CodePageStatelessISO2022JP));
                path = longer.ToArray();
                int eucStage = path.Length - 3;
                try {
                    byte[] euc = RubyEncoding.EUCJP.TranscodingEncoding.GetBytes(piece);
                    return RubyExceptions.CreateUndefinedConversionError(RubyExceptions.InspectTranscodingBytes(euc), euc, path, eucStage);
                } catch (EncoderFallbackException) {
                    int point = Char.ConvertToUtf32(piece, 0);
                    return RubyExceptions.CreateUndefinedConversionError(
                        "U+" + point.ToString(point > 0xffff ? "X" : "X4", CultureInfo.InvariantCulture),
                        Encoding.UTF8.GetBytes(piece), path, eucStage - 1);
                }
            }

            if (binarySource) {
                var raw = new byte[] { (byte)piece[0] };
                return RubyExceptions.CreateUndefinedConversionError(
                    RubyExceptions.InspectTranscodingBytes(raw), raw, path, 0);
            }

            int stage = path.Length - 2;
            if (path[stage] != RubyEncoding.UTF8 && !path[stage].IsUnicodeEncoding) {
                // a leg out of an encoding other than UTF-8 on the way (EUC-JP, on the way to
                // stateless-ISO-2022-JP): the character fails there if it got that far, and MRI
                // names it by its bytes in that encoding; otherwise the leg into it failed
                try {
                    byte[] bytes = path[stage].TranscodingEncoding.GetBytes(piece);
                    return RubyExceptions.CreateUndefinedConversionError(
                        RubyExceptions.InspectTranscodingBytes(bytes), bytes, path, stage);
                } catch (EncoderFallbackException) {
                    stage = Math.Max(stage - 1, 0);
                }
            }

            // #error_char is the character as the failing leg read it: UTF-8 on the way from
            // EUC-JP to ISO-8859-1, not EUC-JP
            byte[] charBytes = null;
            try {
                charBytes = path[stage].TranscodingEncoding.GetBytes(piece);
            } catch (EncoderFallbackException) {
                // The character came out of the receiver's own bytes, so this should not happen;
                // if the source encoding cannot spell it again, #error_char has nothing to show.
            }

            int codepoint = Char.ConvertToUtf32(piece, 0);
            return RubyExceptions.CreateUndefinedConversionError(
                "U+" + codepoint.ToString(codepoint > 0xffff ? "X" : "X4", CultureInfo.InvariantCulture),
                charBytes, path, stage);
        }

        /// <summary>
        /// Reads the receiver's bytes as characters of the source encoding, honouring
        /// :invalid => :replace.
        ///
        /// The bytes go through a stateful decoder one at a time so that the error units come out
        /// the shape MRI reports them: an error covers the longest prefix that could still have
        /// grown into a character, the byte that proved it could not is read again rather than
        /// swallowed with it, and a prefix left over at the end of the input is one incomplete
        /// character rather than a run of stray bytes.
        /// </summary>
        private static string/*!*/ DecodeForTranscoding(MutableString/*!*/ self, RubyEncoding/*!*/ from,
            RubyEncoding/*!*/ to, TranscodeSettings settings) {

            byte[] bytes = self.ToByteArray();
            var strict = from.TranscodingEncoding;

            // ASCII-8BIT has no invalid bytes at all - every byte is a character of it - so the
            // decoder dance below would be both pointless and wrong for it.
            if (from == RubyEncoding.Binary) {
                var raw = new StringBuilder(bytes.Length);
                foreach (byte b in bytes) {
                    raw.Append((char)b);
                }
                return raw.ToString();
            }

            string replacement = settings.ReplaceInvalid ? settings.GetReplacement(from, to).ConvertToString() : null;

            if (from.CodePage == 50220 && from.Name == "ISO-2022-JP") {
                // undef: :replace is honoured here only on its own (a :fallback or xml: is the old way's)
                string undefReplacement = (settings.ReplaceUndefined && settings.Fallback == null && settings.XmlMode == 0)
                    ? settings.GetReplacement(from, to).ConvertToString() : null;
                string decoded = DecodeIso2022JP(bytes, from, to, strict, replacement, settings.ReplaceUndefined, undefReplacement);
                if (decoded != null) {
                    return decoded;
                }
            }

            // A dummy encoding is stateful or BOM-led: an escape sequence or a byte order mark
            // decides how the bytes after it are read, and .NET's stock decoder loses that when it
            // is handed one byte at a time the way the loop below does. Read the whole string in
            // one go, and only fall back on the loop when something has to be replaced.
            if (from.IsDummy) {
                try {
                    return strict.GetString(bytes);
                } catch (DecoderFallbackException e) {
                    if (replacement == null) {
                        byte[] errorBytes = (e.BytesUnknown != null && e.BytesUnknown.Length > 0)
                            ? e.BytesUnknown
                            : new byte[] { bytes[Math.Min(Math.Max(e.Index, 0), bytes.Length - 1)] };
                        throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateInvalidByteSequenceError(from, FirstLegDestination(from, to), errorBytes, null, false));
                    }
                }
            }

            // Most strings are valid, and a strict decoder reads those in one go; only one that is
            // not needs the byte by byte walk below, which finds out where and how it went wrong.
            // An encoding with characters .NET's table has and CRuby leaves undefined is walked
            // always (UndefinedConversions).
            bool checkUndefined = UndefinedConversions.HasAny(from);
            if (!checkUndefined) {
                try {
                    return strict.GetString(bytes);
                } catch (DecoderFallbackException) {
                    // fall through
                }
            }

            if (from.MinBytesPerChar > 1) {
                return DecodeWideForTranscoding(bytes, from, to, replacement);
            }

            var result = new StringBuilder(bytes.Length);
            var decoder = strict.GetDecoder();
            var chars = new char[8];
            int pending = 0;    // bytes seen so far that have not produced a character yet
            int i = 0;

            while (i < bytes.Length) {
                int produced;
                try {
                    produced = decoder.GetChars(bytes, i, 1, chars, 0, false);
                } catch (DecoderFallbackException) {
                    // A character of the right shape that the table leaves out (0xDB in TIS-620,
                    // 0xA2AF in EUC-JP) is still a character: it has no counterpart, which is an
                    // undefined conversion on the first leg, not an invalid byte sequence.
                    var character = new byte[pending + 1];
                    Array.Copy(bytes, i - pending, character, 0, character.Length);
                    if (!MutableString.CreateBinary(character, from).ContainsInvalidCharacters()) {
                        i++;
                        pending = 0;
                        decoder = strict.GetDecoder();
                        if (!settings.ReplaceUndefined) {
                            throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateUndefinedConversionError(
                                RubyExceptions.InspectTranscodingBytes(character), character, RubyExceptions.ConversionPath(from, to), 0));
                        }
                        result.Append(settings.GetReplacement(from, to).ConvertToString());
                        continue;
                    }

                    // bytes[i] cannot continue what the decoder is holding.
                    byte[] errorBytes, readAgain;
                    if (pending != 0) {
                        errorBytes = new byte[pending];
                        Array.Copy(bytes, i - pending, errorBytes, 0, pending);
                        // bytes[i] is left for the next round: it may start a character of its own.
                        readAgain = new byte[] { bytes[i] };
                    } else {
                        errorBytes = new byte[] { bytes[i] };
                        readAgain = null;
                        i++;
                    }
                    pending = 0;
                    decoder = strict.GetDecoder();


                    if (replacement == null) {
                        throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateInvalidByteSequenceError(from, FirstLegDestination(from, to), errorBytes, readAgain, false));
                    }
                    result.Append(replacement);
                    continue;
                }

                i++;
                if (produced == 0) {
                    pending++;
                    continue;
                }
                int length = pending + 1;
                pending = 0;
                if (checkUndefined && UndefinedConversions.IsUndefined(from, bytes, i - length, length)) {
                    // as a character the table lacks, above
                    var character = new byte[length];
                    Array.Copy(bytes, i - length, character, 0, length);
                    decoder = strict.GetDecoder();
                    if (!settings.ReplaceUndefined) {
                        throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateUndefinedConversionError(
                            RubyExceptions.InspectTranscodingBytes(character), character, RubyExceptions.ConversionPath(from, to), 0));
                    }
                    result.Append(settings.GetReplacement(from, to).ConvertToString());
                    continue;
                }
                result.Append(chars, 0, produced);
            }

            if (pending != 0) {
                var errorBytes = new byte[pending];
                Array.Copy(bytes, bytes.Length - pending, errorBytes, 0, pending);
                if (replacement == null) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateInvalidByteSequenceError(from, FirstLegDestination(from, to), errorBytes, null, true));
                }
                result.Append(replacement);
            }

            return from.FinishTranscodingDecode(result.ToString());
        }

        /// <summary>
        /// UTF-16 and UTF-32 bytes that do not all decode, the way MRI's from_UTF_16BE/LE and
        /// from_UTF_32BE/LE transcoders read them (Encoding::Converter's DecodeWideByte does the
        /// same a byte at a time): a lone low surrogate is one invalid unit; a high surrogate
        /// followed by anything but a low one is an invalid unit too, and what follows it is read
        /// again (UTF-16BE knows it from the first byte after the surrogate, UTF-16LE from the
        /// unit); a UTF-32 unit that is a surrogate or past U+10FFFF is invalid as a whole; and a
        /// unit cut short by the end of the string is incomplete. .NET's decoder, fed a byte at a
        /// time, takes the bytes after a bad surrogate into the error instead.
        /// </summary>
        private static string/*!*/ DecodeWideForTranscoding(byte[]/*!*/ bytes, RubyEncoding/*!*/ from, RubyEncoding/*!*/ to,
            string replacement) {

            bool big = from.IsBigEndianUnicode;
            int unitSize = from.MinBytesPerChar;
            var result = new StringBuilder(bytes.Length / unitSize);
            int i = 0;
            while (i < bytes.Length) {
                byte[] errorBytes = null, readAgain = null;
                int length = 0;
                bool incomplete = false;

                if (i + unitSize > bytes.Length) {
                    length = bytes.Length - i;
                    incomplete = true;
                } else if (unitSize == 4) {
                    long value = big
                        ? ((long)bytes[i] << 24) | ((long)bytes[i + 1] << 16) | ((long)bytes[i + 2] << 8) | bytes[i + 3]
                        : ((long)bytes[i + 3] << 24) | ((long)bytes[i + 2] << 16) | ((long)bytes[i + 1] << 8) | bytes[i];
                    if (value > 0x10ffff || value >= 0xd800 && value <= 0xdfff) {
                        length = 4;
                    } else {
                        result.Append(Char.ConvertFromUtf32((int)value));
                        i += 4;
                        continue;
                    }
                } else {
                    int unit = big ? (bytes[i] << 8) | bytes[i + 1] : (bytes[i + 1] << 8) | bytes[i];
                    if (unit >= 0xdc00 && unit <= 0xdfff) {
                        length = 2;
                    } else if (unit < 0xd800 || unit > 0xdbff) {
                        result.Append((char)unit);
                        i += 2;
                        continue;
                    } else if (i + 2 >= bytes.Length) {
                        length = bytes.Length - i;
                        incomplete = true;
                    } else if (big && (bytes[i + 2] < 0xdc || bytes[i + 2] > 0xdf)) {
                        length = 2;
                        readAgain = new[] { bytes[i + 2] };
                    } else if (i + 3 >= bytes.Length) {
                        length = bytes.Length - i;
                        incomplete = true;
                    } else {
                        int low = big ? (bytes[i + 2] << 8) | bytes[i + 3] : (bytes[i + 3] << 8) | bytes[i + 2];
                        if (low < 0xdc00 || low > 0xdfff) {
                            length = 2;
                            readAgain = new[] { bytes[i + 2], bytes[i + 3] };
                        } else {
                            result.Append((char)unit).Append((char)low);
                            i += 4;
                            continue;
                        }
                    }
                }

                errorBytes = new byte[length];
                Array.Copy(bytes, i, errorBytes, 0, length);
                if (replacement == null) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateInvalidByteSequenceError(from, FirstLegDestination(from, to), errorBytes, readAgain, incomplete));
                }
                result.Append(replacement);
                i += length;
            }
            return result.ToString();
        }

        /// <summary>
        /// ISO-2022-JP read as MRI's iso2022jp_decoder reads it: ESC ( B, ESC ( J, ESC $ @ and ESC $ B
        /// are the only escapes, SO, SI and bytes from 0x80 up are invalid anywhere, and between ESC $ B
        /// and the next ESC ( only pairs of 0x21..0x7E are characters. .NET's decoder takes all of
        /// that without a word (TestTranscode#test_iso_2022_jp). An invalid sequence is the error, or
        /// the replacement, and what it reads again is read in the state it was found in. The valid
        /// runs are decoded by the stock decoder, each after the escape that was in force; null when
        /// that refuses one (a JIS row it has no character for), so that the caller reports it,
        /// unless undef: :replace replaces each such pair (ReplaceUndefinedIso2022JPRun).
        /// </summary>
        private static string DecodeIso2022JP(byte[]/*!*/ bytes, RubyEncoding/*!*/ from, RubyEncoding/*!*/ to,
            Encoding/*!*/ strict, string replacement, bool replaceUndefined, string undefReplacement) {

            var result = new StringBuilder(bytes.Length);
            byte[] escape = null;   // the designation in force: null for ASCII
            bool doubleByte = false;
            int runStart = 0;
            byte[] runEscape = null;
            int i = 0;

            while (true) {
                byte[] errorBytes = null, readAgain = null;
                bool incomplete = false;
                int next = i;
                if (i < bytes.Length) {
                    byte c = bytes[i];
                    if (c == 0x1B) {
                        if (i + 1 >= bytes.Length) {
                            errorBytes = new byte[] { c };
                            incomplete = true;
                        } else if (bytes[i + 1] != (byte)'(' && bytes[i + 1] != (byte)'$') {
                            errorBytes = new byte[] { c };
                            readAgain = new byte[] { bytes[i + 1] };
                            next = i + 1;
                        } else if (i + 2 >= bytes.Length) {
                            errorBytes = new byte[] { c, bytes[i + 1] };
                            incomplete = true;
                        } else {
                            byte kind = bytes[i + 1], final = bytes[i + 2];
                            bool ascii = kind == (byte)'(' && (final == (byte)'B' || final == (byte)'J');
                            bool jis = kind == (byte)'$' && (final == (byte)'@' || final == (byte)'B');
                            if (ascii || jis) {
                                // the run so far ends here; the next one starts after the escape
                                if (!AppendIso2022JPRun(result, strict, runEscape, bytes, runStart, i) &&
                                    !ReplaceUndefinedIso2022JPRun(result, to, strict, runEscape, bytes, runStart, i, undefReplacement)) {
                                    return UndefinedIso2022JPRun(from, to, strict, runEscape, bytes, runStart, i, replacement, replaceUndefined);
                                }
                                escape = new byte[] { c, kind, final };
                                doubleByte = jis;
                                i += 3;
                                runStart = i;
                                runEscape = escape;
                                continue;
                            }
                            errorBytes = new byte[] { c, kind };
                            readAgain = new byte[] { final };
                            next = i + 2;
                        }
                    } else if (c == 0x0E || c == 0x0F || c >= 0x80 || (doubleByte && (c < 0x21 || c > 0x7E))) {
                        errorBytes = new byte[] { c };
                        next = i + 1;
                    } else if (!doubleByte) {
                        i++;
                        continue;
                    } else if (i + 1 >= bytes.Length) {
                        errorBytes = new byte[] { c };
                        incomplete = true;
                    } else if (bytes[i + 1] < 0x21 || bytes[i + 1] > 0x7E) {
                        errorBytes = new byte[] { c };
                        readAgain = new byte[] { bytes[i + 1] };
                        next = i + 1;
                    } else {
                        i += 2;
                        continue;
                    }
                }

                if (!AppendIso2022JPRun(result, strict, runEscape, bytes, runStart, i) &&
                    !ReplaceUndefinedIso2022JPRun(result, to, strict, runEscape, bytes, runStart, i, undefReplacement)) {
                    return UndefinedIso2022JPRun(from, to, strict, runEscape, bytes, runStart, i, replacement, replaceUndefined);
                }
                if (errorBytes == null) {
                    return result.ToString();
                }
                if (replacement == null) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateInvalidByteSequenceError(
                        from, FirstLegDestination(from, to), errorBytes, readAgain, incomplete));
                }
                result.Append(replacement);
                if (incomplete) {
                    return result.ToString();
                }
                i = next;
                runStart = i;
                runEscape = escape;
            }
        }

        /// <summary>
        /// MRI reads ISO-2022-JP by way of stateless-ISO-2022-JP and EUC-JP: a JIS pair with no
        /// character is undefined on the leg out of EUC-JP, named by its EUC-JP bytes. Null (the
        /// caller's old way) when the error is to be replaced and was not (into a Unicode encoding, undef: :replace with a
        /// :fallback or xml:; into another, :invalid => :replace), or the run is not a JIS one.
        /// </summary>
        private static string UndefinedIso2022JPRun(RubyEncoding/*!*/ from, RubyEncoding/*!*/ to, Encoding/*!*/ strict,
            byte[] escape, byte[]/*!*/ bytes, int start, int end, string replacement, bool replaceUndefined) {
            var path = RubyExceptions.ConversionPath(from, to);
            if ((to.IsUnicodeEncoding ? replaceUndefined : replacement != null) || escape == null || escape[1] != (byte)'$' || path.Length < 2 || path[1] != RubyEncoding.UTF8) {
                return null;
            }
            for (int i = start; i + 1 < end; i += 2) {
                if (!AppendIso2022JPRun(new StringBuilder(), strict, escape, bytes, i, i + 2)) {
                    var longer = new List<RubyEncoding>(path);
                    longer.Insert(1, RubyEncoding.EUCJP);
                    longer.Insert(1, RubyEncoding.GetRubyEncoding(RubyEncoding.CodePageStatelessISO2022JP));
                    byte[] euc = new byte[] { (byte)(bytes[i] | 0x80), (byte)(bytes[i + 1] | 0x80) };
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateUndefinedConversionError(
                        RubyExceptions.InspectTranscodingBytes(euc), euc, longer.ToArray(), 2));
                }
            }
            return null;
        }

        /// <summary>
        /// undef: :replace for a JIS run with a pair no character stands for: MRI replaces each such pair on the leg out of
        /// EUC-JP and reads on, "a\e$B~~\e(Bb" is "a\uFFFDb" in UTF-8. Only into a Unicode encoding, which MRI reaches
        /// by way of UTF-8 (into EUC-JP or Shift_JIS it writes the pair's bytes, which a .NET string cannot carry).
        /// False if nothing was done.
        /// </summary>
        private static bool ReplaceUndefinedIso2022JPRun(StringBuilder/*!*/ result, RubyEncoding/*!*/ to, Encoding/*!*/ strict,
            byte[] escape, byte[]/*!*/ bytes, int start, int end, string undefReplacement) {
            if (undefReplacement == null || escape == null || escape[1] != (byte)'$' || !to.IsUnicodeEncoding) {
                return false;
            }
            for (int i = start; i + 1 < end; i += 2) {
                if (!AppendIso2022JPRun(result, strict, escape, bytes, i, i + 2)) {
                    result.Append(undefReplacement);
                }
            }
            return true;
        }

        private static bool AppendIso2022JPRun(StringBuilder/*!*/ result, Encoding/*!*/ strict, byte[] escape,
            byte[]/*!*/ bytes, int start, int end) {
            if (end <= start) {
                return true;
            }
            if (escape != null && escape[1] == (byte)'$') {
                // A JIS X 0208 run is read as MRI reads it, as EUC-JP (each byte | 0x80): its table
                // has JIS 0x2171 as U+00A2 and 0x2141 as U+301C where .NET's ISO-2022-JP has the
                // full-width U+FFE0 and U+FF5E.
                var euc = new byte[end - start];
                for (int i = 0; i < euc.Length; i++) {
                    euc[i] = (byte)(bytes[start + i] | 0x80);
                }
                try {
                    result.Append(RubyEncoding.EUCJP.StrictEncoding.GetString(euc));
                    return true;
                } catch (DecoderFallbackException) {
                    return false;
                }
            }
            int prefix = (escape != null) ? escape.Length : 0;
            var run = new byte[prefix + end - start];
            if (escape != null) {
                Array.Copy(escape, run, prefix);
            }
            Array.Copy(bytes, start, run, prefix, end - start);
            try {
                result.Append(strict.GetString(run));
                return true;
            } catch (DecoderFallbackException) {
                return false;
            }
        }

        /// <summary>
        /// Invalid bytes fail on the first leg of the conversion, and MRI's error names that leg:
        /// EUC-JP to UTF-8 when the conversion was asked for from EUC-JP to ISO-8859-1.
        /// </summary>
        private static RubyEncoding/*!*/ FirstLegDestination(RubyEncoding/*!*/ from, RubyEncoding/*!*/ to) {
            return RubyExceptions.ConversionPath(from, to)[1];
        }

        private static bool CanEncode(RubyEncoding/*!*/ encoding, string/*!*/ str) {
            return CanEncode(encoding.StrictEncoding, str.ToCharArray(), str.Length);
        }

        /// <summary>
        /// MRI writes ISO-2022-JP by way of EUC-JP: a character is written if EUC-JP's table has
        /// it as a JIS X 0208 pair (U+00A2 as 0x2171, where .NET's ISO-2022-JP takes U+FFE0 for
        /// it). The character .NET's encoder writes as that pair, or null for one MRI leaves undefined.
        /// </summary>
        internal static string Iso2022JPCharacter(string/*!*/ piece, RubyEncoding/*!*/ to) {
            byte[] euc;
            try {
                euc = RubyEncoding.EUCJP.StrictEncoding.GetBytes(piece);
            } catch (EncoderFallbackException) {
                return null;
            }
            if (euc.Length != 2 || euc[0] < 0xA1 || euc[0] > 0xFE || euc[1] < 0xA1 || euc[1] > 0xFE) {
                return null;
            }
            try {
                return to.StrictEncoding.GetString(new byte[] { 0x1B, (byte)'$', (byte)'B', (byte)(euc[0] & 0x7F), (byte)(euc[1] & 0x7F) });
            } catch (DecoderFallbackException) {
                return null;
            }
        }

        private static bool IsIso2022JP(RubyEncoding/*!*/ encoding) {
            return encoding.CodePage == 50220 && encoding.Name == "ISO-2022-JP";
        }

        /// <summary>
        /// Whether .NET's table writes the character as one CRuby's converter leaves undefined in <paramref name="to"/>,
        /// and CRuby's converter from UTF-8 does not write this character so (UndefinedConversions.IsUndefinedTarget).
        /// </summary>
        private static bool EncodesToUndefined(RubyEncoding/*!*/ to, Encoding/*!*/ encoder, char[]/*!*/ buffer, int charCount) {
            // MRI's ISO-2022-JP has no half-width katakana, which .NET's encoder writes as the
            // full-width ones (TestTranscode#test_iso_2022_jp)
            if (charCount == 1 && buffer[0] >= '\uFF61' && buffer[0] <= '\uFF9F' && IsIso2022JP(to)) {
                return true;
            }
            if (!UndefinedConversions.HasAny(to)) {
                return false;
            }
            byte[] bytes;
            try {
                bytes = encoder.GetBytes(buffer, 0, charCount);
            } catch (EncoderFallbackException) {
                return false;
            }
            int codepoint = (charCount == 2 && Char.IsSurrogatePair(buffer[0], buffer[1])) ? Char.ConvertToUtf32(buffer[0], buffer[1]) : buffer[0];
            return UndefinedConversions.IsUndefinedTarget(to, bytes, 0, bytes.Length, codepoint);
        }

        private static bool CanEncode(Encoding/*!*/ encoder, char[]/*!*/ buffer, int charCount) {
            try {
                encoder.GetByteCount(buffer, 0, charCount);
                return true;
            } catch (EncoderFallbackException) {
                return false;
            }
        }

        /// <summary>xml: :text escapes &amp;, &lt; and &gt;; xml: :attr also escapes the quote.</summary>
        /// <summary>The newline and XML decorators without a conversion, over the string as it is.</summary>
        private static MutableString/*!*/ Decorate(MutableString/*!*/ self, RubyEncoding/*!*/ encoding, TranscodeSettings settings) {
            // invalid bytes are held as escapes, which neither decorator touches
            string text = self.ToString();
            if (settings.Newline != 0) {
                text = NormalizeNewlines(text, settings.Newline);
            }
            if (settings.XmlMode != 0) {
                var escaped = new StringBuilder(text.Length);
                foreach (char c in text) {
                    escaped.Append(EscapeForXml(c.ToString(), settings.XmlMode) ?? c.ToString());
                }
                text = escaped.ToString();
            }
            return MutableString.Create(text, encoding);
        }

        private static string EscapeForXml(string/*!*/ piece, int mode) {
            if (mode == 0 || piece.Length != 1) {
                return null;
            }
            switch (piece[0]) {
                case '&': return "&amp;";
                case '<': return "&lt;";
                case '>': return "&gt;";
                case '"': return mode == 'a' ? "&quot;" : null;
                case '\'': return mode == 'a' ? "&apos;" : null;
                default: return null;
            }
        }

        private static string/*!*/ CharacterReference(string/*!*/ piece) {
            return "&#x" + Char.ConvertToUtf32(piece, 0).ToString("X") + ";";
        }

        /// <summary>
        /// The three decorators are not variations on one normalisation: :universal_newline folds
        /// CRLF and CR down to LF, while :cr_newline and :crlf_newline only expand an LF and leave
        /// a CR that was already there alone. Chaining them turns "\r\n" into "\r\r".
        /// </summary>
        private static string/*!*/ NormalizeNewlines(string/*!*/ text, int mode) {
            switch (mode) {
                case 'r': return text.Replace("\n", "\r");
                case 'c': return text.Replace("\n", "\r\n");
                default: return text.Replace("\r\n", "\n").Replace("\r", "\n");
            }
        }

        /// <summary>
        /// :fallback may be a Hash, a Proc, a Method or anything else answering to #[]. A nil
        /// answer means "no substitute", which falls through to :undef.
        /// </summary>
        private static MutableString CallFallback(
            CallSiteStorage<Func<CallSite, object, object, object>>/*!*/ fallbackStorage,
            ConversionStorage<MutableString>/*!*/ toStr, object fallback, string/*!*/ piece, RubyEncoding/*!*/ from) {

            if (fallback == null) {
                return null;
            }

            // MRI ignores a :fallback that cannot be indexed rather than calling it.
            if (!fallbackStorage.Context.RespondTo(fallback, "[]")) {
                return null;
            }

            var key = MutableString.Create(piece, from);
            var site = fallbackStorage.GetCallSite("[]", 1);
            object answer = site.Target(site, fallback, key);
            if (answer == null) {
                return null;
            }
            return Protocols.CastToString(toStr, answer);
        }

        #endregion


        #endregion


        #region sub, gsub

        // MRI builds the result piece by piece, so only the part of the input that is copied has to be
        // compatible with a replacement that already changed the result's encoding - an ASCII-only
        // stretch of the input is fine even when elsewhere the input is not.
        private static void AppendInputPiece(MutableString/*!*/ result, MutableString/*!*/ input, int start, int count) {
            if (count == 0) {
                return;
            }
            if (result.Encoding == input.Encoding) {
                result.Append(input, start, count);
            } else {
                result.Append(input.GetSlice(start, count));
            }
        }

        // MRI's rb_str_sub runs sub! on str_duplicate(rb_cString, str), so the $~ that #sub leaves
        // is for a String copy: of class String for a subclass receiver, and not the receiver itself
        // when that is frozen. (A mutable plain String's match already holds a String snapshot.)
        private static void DetachSubMatchString(MutableString/*!*/ input, MatchData/*!*/ match) {
            if (input.IsFrozen || input.GetType() != typeof(MutableString)) {
                match.DetachString();
            }
        }

        // returns true if block jumped
        // "result" will be null if there is no successful match
        private static bool BlockReplaceFirst(ConversionStorage<MutableString>/*!*/ tosConversion, 
            RubyScope/*!*/ scope, MutableString/*!*/ input, BlockParam/*!*/ block,
            RubyRegex/*!*/ pattern, bool nonBang, out object blockResult, out MutableString result) {

            var matchScope = scope.GetInnerMostClosureScope();
            MatchData match = RegexpOps.Match(scope, pattern, input);
            if (match == null) {
                result = null;
                blockResult = null;
                matchScope.CurrentMatch = null;
                return false;
            }
            if (nonBang) {
                DetachSubMatchString(input, match);
            }

            // copy upfront so that no modifications to the input string are included in the result:
            var snapshot = input.CloneDerived();
            matchScope.CurrentMatch = match;

            if (block.Yield(match.GetValue(), out blockResult)) {
                result = snapshot;
                return true;
            }

            // $~ stays what the block left it (rb_str_sub_bang does not set it again; a match in the
            // block shows after #sub, a failed one leaves nil) - unlike #gsub, which resets it to its
            // own last match.

            MutableString replacement = Protocols.ConvertToString(tosConversion, blockResult);

            // Note - we don't interpolate special sequences like \1 in block return value.
            // The result is built piece by piece, as for a replacement string, so that only the
            // parts of the input that survive have to be compatible with the replacement:
            // "\x80".b.sub(/\x80/n) { "\u0080" } is "\u0080".
            result = snapshot.CreateDerived();
            AppendInputPiece(result, snapshot, 0, match.Index);
            result.Append(replacement);
            int offset = match.Index + match.Length;
            AppendInputPiece(result, snapshot, offset, snapshot.Length - offset);

            blockResult = null;
            return false;
        }
        
        // returns true if block jumped
        // "result" will be null if there is no successful match
        private static bool BlockReplaceAll(ConversionStorage<MutableString>/*!*/ tosConversion, 
            RubyScope/*!*/ scope, MutableString/*!*/ input, BlockParam/*!*/ block,
            RubyRegex/*!*/ regex, out object blockResult, out MutableString result) {

            var matchScope = scope.GetInnerMostClosureScope();

            var matches = regex.Matches(input);
            if (matches.Count == 0) {
                result = null;
                blockResult = null;
                matchScope.CurrentMatch = null;
                return false;
            }

            // create an empty result:
            result = input.CreateDerived();
            
            int offset = 0;
            int changeCount = input.ChangeCount;
            foreach (MatchData match in matches) {
                matchScope.CurrentMatch = match;

                if (block.Yield(match.GetValue(), out blockResult)) {
                    return true;
                }
                // the caller raises "string modified"
                if (input.ChangeCount != changeCount) {
                    return false;
                }

                // resets the $~ scope variable to the last match (skipd if block jumped):
                matchScope.CurrentMatch = match;

                MutableString replacement = Protocols.ConvertToString(tosConversion, blockResult);

                // prematch:
                AppendInputPiece(result, input, offset, match.Index - offset);

                // replacement (unlike ReplaceAll, don't interpolate special sequences like \1 in block return value):
                result.Append(replacement);

                offset = match.Index + match.Length;
            }

            // post-last-match:
            AppendInputPiece(result, input, offset, input.Length - offset);

            blockResult = null;
            return false;
        }

        private static void AppendBackslashes(int backslashCount, MutableString/*!*/ result, int minBackslashes) {
            for (int j = 0; j < ((backslashCount - 1) >> 1) + minBackslashes; j++) {
                result.Append('\\');
            }
        }

        private static void AppendReplacementExpression(ConversionStorage<MutableString> toS, BinaryOpStorage hashDefault,
            MutableString/*!*/ input, MatchData/*!*/ match, MutableString/*!*/ result, Union<IDictionary<object, object>, MutableString>/*!*/ replacement) {

            if (replacement.Second != null) {
                AppendReplacementExpression(input, match, result, replacement.Second);
            } else {
                Debug.Assert(toS != null && hashDefault != null);

                object replacementObj = HashOps.GetElement(hashDefault, replacement.First, match.GetValue());
                if (replacementObj != null) {
                    var replacementStr = Protocols.ConvertToString(toS, replacementObj);
                    result.Append(replacementStr);
                }
            }
        }

        // A run of literal text from a replacement string. Char by char where that is the same as
        // appending the piece - the replacement is in the result's encoding, or ASCII-only and the
        // result's encoding agrees with ASCII - which is cheaper for the usual short replacement.
        private static void AppendReplacementPiece(MutableString/*!*/ result, MutableString/*!*/ replacement, int start, int count) {
            if (count == 0) {
                return;
            }
            if (result.Encoding == replacement.Encoding || (result.Encoding.IsAsciiIdentity && replacement.IsAscii())) {
                for (int i = start; i < start + count; i++) {
                    result.Append(replacement.GetChar(i));
                }
            } else {
                AppendInputPiece(result, replacement, start, count);
            }
        }

        private static void AppendReplacementExpression(MutableString/*!*/ input, MatchData/*!*/ match, MutableString/*!*/ result, 
            MutableString/*!*/ replacement) {

            // Literal text is appended in runs, as pieces of the replacement string, so that the
            // result's encoding follows String#<<'s rules as in MRI's str_gsub: an ASCII-only
            // receiver takes on the replacement's encoding, and an incompatible pair raises.
            // Appending it a char at a time would encode the chars in the receiver's encoding
            // ("ab".b.sub("a", "\u00e9") was "\xE9b").
            // Read as characters throughout: Length counts bytes while the content is binary - a
            // UTF-16 or UTF-32 replacement, say - but GetChar indexes characters.
            replacement.PrepareForCharacterRead();
            int replacementLength = replacement.GetCharCount();
            int backslashCount = 0;
            int runStart = 0;
            for (int i = 0; i < replacementLength; i++) {
                char c = replacement.GetChar(i);
                if (c == '\\') {
                    if (backslashCount == 0) {
                        AppendReplacementPiece(result, replacement, runStart, i - runStart);
                    }
                    backslashCount++;
                } else if (backslashCount == 0) {
                    // part of the current literal run
                } else {
                    runStart = i + 1;
                    AppendBackslashes(backslashCount, result, 0);
                    // Odd number of \'s + digit means insert replacement expression
                    if ((backslashCount & 1) == 1) {
                        if (Char.IsDigit(c)) {
                            AppendGroupByIndex(match, c - '0', result);
                        } else if (c == '&') {
                            AppendGroupByIndex(match, 0, result); // \& is the whole match, \0's other spelling
                        } else if (c == '`') {
                            // Replace with everything in the input string BEFORE the match
                            AppendInputPiece(result, input, 0, match.Index);
                        } else if (c == '\'') {
                            // Replace with everything in the input string AFTER the match
                            int start = match.Index + match.Length;
                            // TODO:
                            AppendInputPiece(result, input, start, input.GetLength() - start);
                        } else if (c == '+') {
                            // Replace last character in last successful match group
                            AppendLastCharOfLastMatchGroup(match, result);
                        } else if (c == 'k' && TryAppendNamedGroup(match, result, replacement, ref i)) {
                            // \k<name> or \k'name': the group the pattern gave that name to
                            runStart = i + 1;
                        } else {
                            // unknown escaped replacement char, go ahead and replace untouched
                            result.Append('\\');
                            runStart = i;
                        }
                    } else {
                        // Any other # of \'s or a non-digit character means insert literal \'s and character
                        AppendBackslashes(backslashCount, result, 1);
                        runStart = i;
                    }
                    backslashCount = 0;
                }
            }
            if (backslashCount == 0) {
                AppendReplacementPiece(result, replacement, runStart, replacementLength - runStart);
            } else {
                AppendBackslashes(backslashCount, result, 1);
            }
        }

        /// <summary>
        /// `\k&lt;name&gt;' in a replacement string names a group of the pattern.
        /// Leaves i where it was and answers false when what follows is not a name, so that a
        /// lone `\k' goes through untouched the way any other unknown escape does.
        /// </summary>
        private static bool TryAppendNamedGroup(MatchData/*!*/ match, MutableString/*!*/ result,
            MutableString/*!*/ replacement, ref int i) {

            if (i + 1 >= replacement.Length) {
                return false;
            }

            // only the angle-bracket form; MRI leaves `\k\'name\'' in a replacement string alone
            // even though the pattern language accepts it
            if (replacement.GetChar(i + 1) != '<') {
                return false;
            }
            const char close = '>';

            int start = i + 2;
            int end = start;
            while (end < replacement.Length && replacement.GetChar(end) != close) {
                end++;
            }
            // rb_reg_regsub: a "\k<" with no closing ">" is a malformed reference, and an empty
            // name is one the pattern does not have
            if (end >= replacement.Length) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateRuntimeError("invalid group name reference format"));
            }

            string name = replacement.GetSlice(start, end - start).ConvertToString();
            if (!match.HasNamedGroup(name)) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateIndexError("undefined group name reference: {0}", name));
            }

            var value = match.GetNamedGroupValue(name);
            if (value != null) {
                result.Append(value);
            }

            i = end;
            return true;
        }

        private static void AppendLastCharOfLastMatchGroup(MatchData/*!*/ match, MutableString/*!*/ result) {
            int i = match.GroupCount - 1;
            // move to last successful match group
            while (i > 0 && !match.GroupSuccess(i)) {
                i--;
            }

            if (i > 0 && match.GroupSuccess(i)) {
                int length = match.GetGroupLength(i);
                if (length > 0) {
                   result.Append(match.OriginalString, match.GetGroupStart(i) + length - 1, 1);
                }
            }
        }

        private static void AppendGroupByIndex(MatchData/*!*/ match, int index, MutableString/*!*/ result) {
            var value = match.GetGroupValue(index);
            if (value != null) {
                result.Append(value);
            }
        }

        private static MutableString ReplaceFirst(ConversionStorage<MutableString> toS, BinaryOpStorage hashDefault,
            RubyScope/*!*/ scope, MutableString/*!*/ input, Union<IDictionary<object, object>, MutableString>/*!*/ replacement, RubyRegex/*!*/ pattern,
            bool nonBang) {

            MatchData match = RegexpOps.Match(scope, pattern, input);
            if (match == null) {
                return null;
            }
            if (nonBang) {
                DetachSubMatchString(input, match);
            }

            MutableString result = input.CreateDerived();
            
            // prematch:
            AppendInputPiece(result, input, 0, match.Index);

            AppendReplacementExpression(toS, hashDefault, input, match, result, replacement);

            // postmatch:
            int offset = match.Index + match.Length;
            AppendInputPiece(result, input, offset, input.Length - offset);

            return result;
        }

        private static MutableString ReplaceAll(ConversionStorage<MutableString> toS, BinaryOpStorage hashDefault, 
            RubyScope/*!*/ scope, MutableString/*!*/ input, Union<IDictionary<object, object>, MutableString>/*!*/ replacement, RubyRegex/*!*/ regex) {
            var matchScope = scope.GetInnerMostClosureScope();
            
            IList<MatchData> matches = regex.Matches(input);
            if (matches.Count == 0) {
                matchScope.CurrentMatch = null;
                return null;
            }

            MutableString result = input.CreateDerived();

            int offset = 0;
            foreach (MatchData match in matches) {
                AppendInputPiece(result, input, offset, match.Index - offset);
                AppendReplacementExpression(toS, hashDefault, input, match, result, replacement);
                offset = match.Index + match.Length;
            }

            AppendInputPiece(result, input, offset, input.Length - offset);

            matchScope.CurrentMatch = matches[matches.Count - 1];
            return result;
        }

        [RubyMethod("sub")]
        public static object BlockReplaceFirst(ConversionStorage<MutableString>/*!*/ tosConversion, 
            RubyScope/*!*/ scope, [NotNull]BlockParam/*!*/ block, MutableString/*!*/ self, 
            [NotNull]RubyRegex/*!*/ pattern) {

            object blockResult;
            MutableString result;
            return BlockReplaceFirst(tosConversion, scope, self, block, pattern, true, out blockResult, out result) ? blockResult : (result ?? self.CloneDerived());
        }
        
        [RubyMethod("gsub")]
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object BlockReplaceAll(ConversionStorage<MutableString>/*!*/ tosConversion, 
            RubyScope/*!*/ scope, [NotNull]BlockParam/*!*/ block, MutableString/*!*/ self, 
            [NotNull]RubyRegex pattern) {

            object blockResult;
            MutableString result;
            int changeCount = self.ChangeCount;
            object r = BlockReplaceAll(tosConversion, scope, self, block, pattern, out blockResult, out result) ? blockResult : (result ?? self.CloneDerived());

            RequireNoVersionChange(self, changeCount);
            return r;
        }

        [RubyMethod("sub")]
        public static object BlockReplaceFirst(ConversionStorage<MutableString>/*!*/ tosConversion, 
            RubyScope/*!*/ scope, [NotNull]BlockParam/*!*/ block, MutableString/*!*/ self, 
            [NotNull]MutableString matchString) {

            object blockResult;
            MutableString result;
            // The same literal pattern the String forms without a block get from the Regexp conversion.
            var regex = RubyRegex.FromLiteralPattern(matchString);

            return BlockReplaceFirst(tosConversion, scope, self, block, regex, true, out blockResult, out result) ? blockResult : (result ?? self.CloneDerived());
        }

        [RubyMethod("gsub")]
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object BlockReplaceAll(ConversionStorage<MutableString>/*!*/ tosConversion, 
            RubyScope/*!*/ scope, [NotNull]BlockParam/*!*/ block, MutableString/*!*/ self, 
            [NotNull]MutableString matchString) {

            object blockResult;
            MutableString result;
            // The same literal pattern the String forms without a block get from the Regexp conversion.
            var regex = RubyRegex.FromLiteralPattern(matchString);

            int changeCount = self.ChangeCount;
            object r = BlockReplaceAll(tosConversion, scope, self, block, regex, out blockResult, out result) ? blockResult : (result ?? self.CloneDerived());
            RequireNoVersionChange(self, changeCount);
            return r;
        }

        [RubyMethod("sub")]
        public static MutableString/*!*/ ReplaceFirst(ConversionStorage<MutableString>/*!*/ toS, BinaryOpStorage/*!*/ hashDefault,
            ConversionStorage<MutableString>/*!*/ toStr, RubyScope/*!*/ scope, MutableString/*!*/ self,
            [DefaultProtocol, NotNull]RubyRegex/*!*/ pattern, [NotNull]object/*!*/ replacement) {

            return ReplaceFirst(toS, hashDefault, scope, self, ToReplacement(toStr, replacement), pattern, true) ?? self.CloneDerived();
        }

        [RubyMethod("gsub")]
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static MutableString/*!*/ ReplaceAll(ConversionStorage<MutableString>/*!*/ toS, BinaryOpStorage/*!*/ hashDefault,
            ConversionStorage<MutableString>/*!*/ toStr, RubyScope/*!*/ scope, MutableString/*!*/ self,
            [DefaultProtocol, NotNull]RubyRegex/*!*/ pattern, [NotNull]object/*!*/ replacement) {

            // (not a tail call, which optimized code made of it, taking this frame with it: see RangeOps.Each)
            MutableString kept = ReplaceAll(toS, hashDefault, scope, self, ToReplacement(toStr, replacement), pattern) ?? self.CloneDerived();
            GC.KeepAlive(toS);
            return kept;
        }

        #endregion


        #region sub!, gsub!

        private static object BlockReplaceInPlace(ConversionStorage<MutableString>/*!*/ tosConversion, 
            RubyScope/*!*/ scope, BlockParam/*!*/ block, MutableString/*!*/ self, 
            RubyRegex/*!*/ pattern, bool replaceAll) {

            object blockResult;

            self.RequireNotFrozen();
            int changeCount = self.ChangeCount;

            // prepare replacement in a builder:
            MutableString builder;
            if (replaceAll ?
                BlockReplaceAll(tosConversion, scope, self, block, pattern, out blockResult, out builder) :
                BlockReplaceFirst(tosConversion, scope, self, block, pattern, false, out blockResult, out builder)) {

                // block jumped:
                return blockResult;
            }

            // unsuccessful match:
            if (builder == null) {
                return null;
            }

            RequireNoVersionChange(self, changeCount);

            // replace content of self with content of the builder - and its encoding, which a
            // replacement may have changed (MRI's rb_str_shared_replace):
            return Replace(self, builder);
        }

        private static MutableString ReplaceInPlace(ConversionStorage<MutableString> toS, BinaryOpStorage hashDefault, 
            RubyScope/*!*/ scope, MutableString/*!*/ self, RubyRegex/*!*/ pattern,
            Union<IDictionary<object, object>, MutableString>/*!*/ replacement, bool replaceAll) {
            
            self.RequireNotFrozen();
            
            MutableString builder = replaceAll ?
                ReplaceAll(toS, hashDefault, scope, self, replacement, pattern) :
                ReplaceFirst(toS, hashDefault, scope, self, replacement, pattern, false);
            
            // unsuccessful match:
            if (builder == null) {
                return null;
            }

            return Replace(self, builder);
        }

        [RubyMethod("sub!")]
        public static object BlockReplaceFirstInPlace(ConversionStorage<MutableString>/*!*/ tosConversion, 
            RubyScope/*!*/ scope, [NotNull]BlockParam/*!*/ block, MutableString/*!*/ self,
            [DefaultProtocol, NotNull]RubyRegex/*!*/ pattern) {

            return BlockReplaceInPlace(tosConversion, scope, block, self, pattern, false);
        }

        [RubyMethod("gsub!")]
        public static object BlockReplaceAllInPlace(ConversionStorage<MutableString>/*!*/ tosConversion, 
            RubyScope/*!*/ scope, [NotNull]BlockParam/*!*/ block, MutableString/*!*/ self,
            [DefaultProtocol, NotNull]RubyRegex/*!*/ pattern) {

            return BlockReplaceInPlace(tosConversion, scope, block, self, pattern, true);
        }

        [RubyMethod("sub!")]
        public static MutableString ReplaceFirstInPlace(ConversionStorage<MutableString>/*!*/ toS, BinaryOpStorage/*!*/ hashDefault,
            ConversionStorage<MutableString>/*!*/ toStr, RubyScope/*!*/ scope, MutableString/*!*/ self,
            [DefaultProtocol, NotNull]RubyRegex/*!*/ pattern, [NotNull]object/*!*/ replacement) {

            return ReplaceInPlace(toS, hashDefault, scope, self, pattern, ToReplacement(toStr, replacement), false);
        }

        [RubyMethod("gsub!")]
        public static MutableString ReplaceAllInPlace(ConversionStorage<MutableString>/*!*/ toS, BinaryOpStorage/*!*/ hashDefault,
            ConversionStorage<MutableString>/*!*/ toStr, RubyScope/*!*/ scope, MutableString/*!*/ self,
            [DefaultProtocol, NotNull]RubyRegex/*!*/ pattern, [NotNull]object/*!*/ replacement) {

            return ReplaceInPlace(toS, hashDefault, scope, self, pattern, ToReplacement(toStr, replacement), true);
        }

        /// <summary>
        /// The replacement argument of #sub/#gsub is a Hash or a String, and the binder cannot
        /// be left to choose between the two: a Union parameter never reaches #to_str, and two
        /// separate overloads make a Hash fail the String conversion before the Hash one is
        /// tried. So it arrives as an object and is sorted out here.
        /// </summary>
        private static Union<IDictionary<object, object>, MutableString> ToReplacement(
            ConversionStorage<MutableString>/*!*/ toStr, object/*!*/ replacement) {
            var hash = replacement as IDictionary<object, object>;
            if (hash != null) {
                return new Union<IDictionary<object, object>, MutableString>(hash, null);
            }
            return new Union<IDictionary<object, object>, MutableString>(null, Protocols.CastToString(toStr, replacement));
        }

        // Ruby 1.9: with neither a replacement nor a block, #sub/#gsub and their in-place
        // forms answer an Enumerator that yields the matched substrings.
        // sub with neither a replacement nor a block is MRI's arity error (gsub answers an enumerator).
        [RubyMethod("sub")]
        public static object ReplaceFirst(RubyScope/*!*/ scope, MutableString/*!*/ self, [NotNull]RubyRegex/*!*/ pattern) {
            throw SubArityError(null, 1);
        }

        [RubyMethod("sub")]
        public static object ReplaceFirst(RubyScope/*!*/ scope, MutableString/*!*/ self, [NotNull]MutableString/*!*/ pattern) {
            throw SubArityError(null, 1);
        }

        // A pattern that is neither a Regexp nor a String (the overloads above take those): MRI's rb_str_sub_bang checks the
        // count first, so without a block one argument of any kind is "given 1, expected 2", and with one the pattern is
        // get_pat_quoted's (ToPattern) - what #to_str makes, or "wrong argument type Odd (expected Regexp)". The binder may
        // pick these for a call with a block too (an object parameter needs no conversion), as it does gsub's.
        [RubyMethod("sub")]
        public static object ReplaceFirst(ConversionStorage<MutableString>/*!*/ tosConversion, ConversionStorage<MutableString>/*!*/ stringTryCast,
            RubyScope/*!*/ scope, BlockParam block, MutableString/*!*/ self, object pattern) {
            if (block == null) {
                throw SubArityError(null, 1);
            }
            return BlockReplaceFirst(tosConversion, scope, block, self, ToPattern(stringTryCast, pattern));
        }

        [RubyMethod("sub!")]
        public static object ReplaceFirstInPlace(ConversionStorage<MutableString>/*!*/ tosConversion, ConversionStorage<MutableString>/*!*/ stringTryCast,
            RubyScope/*!*/ scope, BlockParam block, MutableString/*!*/ self, object pattern) {
            if (block == null) {
                throw SubArityError(null, 1);
            }
            return BlockReplaceInPlace(tosConversion, scope, block, self, ToPattern(stringTryCast, pattern), false);
        }

        // No argument or more than two: MRI's rb_str_sub_bang checks the arity against the block, so
        // the binder's union over all overloads ("expected 1..2") is not what it says. (A catch-all
        // params overload would also be picked for a 2-argument call that fails its conversions.)
        [RubyMethod("sub")]
        [RubyMethod("sub!")]
        public static object ReplaceFirst(BlockParam block, MutableString/*!*/ self) {
            throw SubArityError(block, 0);
        }

        [RubyMethod("sub")]
        [RubyMethod("sub!")]
        public static object ReplaceFirst(BlockParam block, MutableString/*!*/ self, object arg1, object arg2, object arg3,
            params object[]/*!*/ rest) {
            throw SubArityError(block, 3 + rest.Length);
        }

        private static Exception/*!*/ SubArityError(BlockParam block, int given) {
            return block != null ? RubyOps.MakeWrongNumberOfArgumentsErrorN(given, "1..2") : RubyOps.MakeWrongNumberOfArgumentsError(given, 2);
        }

        // The pattern is converted - and a String one checked (RubyRegex.FromLiteralPattern) - when
        // the Enumerator runs, not when it is made: MRI's str_gsub returns the Enumerator before
        // get_pat_quoted, so "abc".gsub("\xFF") is an Enumerator whose #to_a raises.
        [RubyMethod("gsub")]
        //
        // The binder may pick these for a call with a block too (an object parameter needs no
        // conversion), so they do the work at once when there is one, as MRI does.
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object ReplaceAll(ConversionStorage<MutableString>/*!*/ tosConversion, ConversionStorage<MutableString>/*!*/ stringTryCast,
            RubyScope/*!*/ scope, BlockParam block, MutableString/*!*/ self, object pattern) {
            if (block != null) {
                return BlockReplaceAll(tosConversion, scope, block, self, ToPattern(stringTryCast, pattern));
            }
            // named by the call, as MRI's is: #each calls #gsub again, from the frame that called #each,
            // which is where the $~ of each match goes
            return new Enumerator(self, "gsub", pattern);
        }

        [RubyMethod("gsub!")]
        public static object ReplaceAllInPlace(ConversionStorage<MutableString>/*!*/ tosConversion, ConversionStorage<MutableString>/*!*/ stringTryCast,
            RubyScope/*!*/ scope, BlockParam block, MutableString/*!*/ self, object pattern) {
            // rb_str_gsub_bang checks before anything else, the Enumerator included
            self.RequireNotFrozen();
            if (block != null) {
                return BlockReplaceInPlace(tosConversion, scope, block, self, ToPattern(stringTryCast, pattern), true);
            }
            return new Enumerator(self, "gsub!", pattern);
        }

        // MRI's get_pat_quoted: a Regexp as it is, a String (or what #to_str makes one) as a
        // literal pattern, anything else Check_Type's TypeError.
        private static RubyRegex/*!*/ ToPattern(ConversionStorage<MutableString>/*!*/ stringTryCast, object pattern) {
            var regex = pattern as RubyRegex;
            if (regex != null) {
                return regex;
            }
            MutableString str = Protocols.TryCastToString(stringTryCast, pattern);
            if (str == null) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateUnexpectedTypeError(stringTryCast.Context, pattern, "Regexp"));
            }
            return RubyRegex.FromLiteralPattern(str);
        }

        #endregion


        #region index, rindex

        /// <summary>
        /// MRI's rb_strseq_index and rb_str_rindex give up on a needle whose bytes are not valid in
        /// its encoding: not found, rather than a search for the bytes. So do #index, #rindex,
        /// #byteindex, #byterindex, #include?, #[], #slice, #slice!, #[]=, #partition and #rpartition.
        /// </summary>
        private static bool IsBrokenNeedle(MutableString/*!*/ needle) {
            return needle.ContainsInvalidCharacters();
        }

        // encoding aware
        [RubyMethod("index")]
        public static object Index(MutableString/*!*/ self, 
            [DefaultProtocol, NotNull]MutableString/*!*/ substring, [DefaultProtocol, Optional]int start) {

            if (!NormalizeStart(GetCharacterLength(self), ref start)) {
                return null;
            }

            self.RequireCompatibleEncoding(substring);
            if (IsBrokenNeedle(substring)) {
                return null;
            }
            substring.PrepareForCharacterRead();

            int result = self.IndexOf(substring, self.ToClrIndex(start));
            return (result != -1) ? ScriptingRuntimeHelpers.Int32ToObject(self.ToCharacterIndex(result)) : null;
        }

        // encoding aware
        [RubyMethod("index")]
        public static object Index(RubyScope/*!*/ scope, MutableString/*!*/ self, 
            [NotNull]RubyRegex/*!*/ regex, [DefaultProtocol, Optional]int start) {

            // A Regexp has to interpret characters, so unlike #index with a String this one does
            // refuse a receiver whose bytes are not valid in its encoding, the way MRI does - but
            // only once the offset is inside the string: rb_str_index_m answers nil (and clears $~)
            // for one outside it first.
            if (start != 0) {
                int length = GetCharacterLength(self);
                if (start < 0 ? start + length < 0 : start > length) {
                    scope.GetInnerMostClosureScope().CurrentMatch = null;
                    return null;
                }
            }
            RequireValidEncoding(self);
            regex.WarnHistoricalBinaryMatch(scope.RubyContext, self);

            MatchData match = regex.MatchFromCharacter(self, start, true);
            scope.GetInnerMostClosureScope().CurrentMatch = match;
            return (match != null) ? ScriptingRuntimeHelpers.Int32ToObject(match.CharacterIndex) : null;
        }
        
        // encoding aware
        [RubyMethod("rindex")]
        public static object LastIndexOf(MutableString/*!*/ self, [DefaultProtocol, NotNull]MutableString/*!*/ substring) {
            if (substring.IsEmpty) {
                return ScriptingRuntimeHelpers.Int32ToObject(GetCharacterLength(self));
            }
            return LastIndexOf(self, substring, -1);
        }

        // encoding aware
        [RubyMethod("rindex")]
        public static object LastIndexOf(MutableString/*!*/ self,
            [DefaultProtocol, NotNull]MutableString/*!*/ substring, [DefaultProtocol]int start) {

            int charCount = GetCharacterLength(self);

            start = IListOps.NormalizeIndex(charCount, start);
            if (start < 0) {
                return null;
            }

            if (substring.IsEmpty) {
                return ScriptingRuntimeHelpers.Int32ToObject((start >= charCount) ? charCount : start);
            }

            self.RequireCompatibleEncoding(substring);
            if (IsBrokenNeedle(substring)) {
                return null;
            }
            // A substring with a pair cannot occur in a receiver without one, so its CLR length -
            // no scan of a fresh literal needed - is good enough for the checks below then.
            int subCharCount = self.KnowsCharIndexIsClrIndex
                ? substring.PrepareForCharacterRead().GetCharCount()
                : GetCharacterLength(substring);

            // Nothing can match a substring longer than the receiver. Without this the clamp below
            // turns "".rindex("l", 0) into LastIndexOf(.., -1), which is a CLR ArgumentException.
            if (subCharCount > charCount) {
                return null;
            }

            // LastIndexOf has CLR semantics: no characters of the substring are matched beyond start position.
            // Hence we need to increase start by the length of the substring - 1 (in CLR chars).
            int clrStart;
            if (start > charCount - subCharCount) {
                clrStart = self.GetCharCount() - 1;
            } else {
                clrStart = self.ToClrIndex(start) + substring.GetCharCount() - 1;
            }

            int result = self.LastIndexOf(substring, clrStart);
            return (result != -1) ? ScriptingRuntimeHelpers.Int32ToObject(self.ToCharacterIndex(result)) : null;
        }

        // encoding aware
        [RubyMethod("rindex")]
        public static object LastIndexOf(RubyScope/*!*/ scope, MutableString/*!*/ self, 
            [NotNull]RubyRegex/*!*/ regex, [DefaultProtocol, DefaultParameterValue(Int32.MaxValue)]int start) {

            regex.WarnHistoricalBinaryMatch(scope.RubyContext, self);
            MatchData match = regex.LastMatchFromCharacter(self, start);
            scope.GetInnerMostClosureScope().CurrentMatch = match;
            return (match != null) ? ScriptingRuntimeHelpers.Int32ToObject(match.CharacterIndex) : null;
        }

        // #byteindex, #byterindex, #partition and #rpartition do their work in Ruby (ruby4.rb), but a
        // Ruby method cannot set its caller's $~. The helper answers [result, match] and the match is
        // stored here, in the caller's scope - only for a Regexp needle, as in MRI.
        private static object CallMatchingHelper(CallSiteStorage<Func<CallSite, object, object, object>>/*!*/ storage,
            RubyScope/*!*/ scope, MutableString/*!*/ self, string/*!*/ helper, object needle, object arg) {

            var site = storage.GetCallSite(helper, new RubyCallSignature(1, RubyCallFlags.HasImplicitSelf));
            var pair = (IList)site.Target(site, self, arg);
            if (needle is RubyRegex) {
                scope.GetInnerMostClosureScope().CurrentMatch = pair[1] as MatchData;
            }
            return pair[0];
        }

        /// <summary>
        /// IR_FAST_SEARCH=0 turns off the shortcuts searching takes (#byteindex and #byterindex with a
        /// String needle done here rather than in ruby4.rb, Regexp#match? without a MatchData), so
        /// that one build can be timed with and without them.
        /// </summary>
        internal static readonly bool FastSearchEnabled = Environment.GetEnvironmentVariable("IR_FAST_SEARCH") != "0";

        // __ir_byte_search__ (ruby4.rb) for the usual call, a String needle and an Integer offset or
        // none, done here. The helper builds a table of the byte offset of every character on every
        // call, which is a millisecond for 10 KB of UTF-8 (MRI: 150 ns); a receiver whose characters
        // are its bytes needs no table, and a valid UTF-8 one can count the bytes of its characters,
        // which .NET does vectorized. The answers are the helper's, the IndexError for an offset
        // inside a character included. False for any other call (a Regexp, a #to_str needle, an
        // offset that is not a Fixnum, another encoding, a broken string), which the helper makes.
        private static bool TryByteSearch(MutableString/*!*/ self, object[]/*!*/ args, bool reverse, out object result) {
            result = null;
            if (!FastSearchEnabled || args.Length < 1 || args.Length > 2) {
                return false;
            }
            MutableString needle = args[0] as MutableString;
            if (needle == null || (args.Length == 2 && !(args[1] is int))) {
                return false;
            }

            ReadOnlySpan<char> chars = default(ReadOnlySpan<char>);
            Utf8OffsetMap map = null;
            bool singleByte = self.DetectSingleByteCharacters();
            if (!singleByte) {
                if (self.Encoding != RubyEncoding.UTF8 || self.ContainsInvalidCharacters()) {
                    return false;
                }
                self.PrepareForCharacterRead();
                ReadOnlySpan<byte> bytes;
                if (!self.GetCharacterData(out chars, out bytes)) {
                    return false;
                }
            }

            int charOffset;
            if (singleByte) {
                int size = GetCharacterLength(self);
                int offset = (args.Length == 2) ? (int)args[1] : (reverse ? size : 0);
                if (offset < 0) {
                    offset += size;
                    if (offset < 0) {
                        return true;
                    }
                }
                if (offset > size) {
                    // #byteindex gives up past the end, #byterindex clamps to it
                    if (!reverse) {
                        return true;
                    }
                    offset = size;
                }
                charOffset = offset;
            } else {
                // The UTF-8 size of the whole string is counted only for an offset from the end:
                // the walk to a positive offset finds out by itself whether it is past the end.
                // An offset other than 0 is usually the last answer plus one, in a loop over the
                // string: the walk then goes from where the last one stopped, through the map shared
                // by every search of this snapshot of the characters, instead of from the start (93 ms
                // for such a loop over 100 KB of UTF-8, CRuby 0.36). The first call, or one from 0,
                // makes no map.
                int clrOffset;
                if (args.Length < 2) {
                    clrOffset = reverse ? chars.Length : 0;
                } else {
                    int offset = (int)args[1];
                    if (offset != 0) {
                        map = Utf8OffsetMap.For(self.ConvertToString());
                        if (map.Text.Length != chars.Length) {
                            // the string changed under the search (another thread)
                            return false;
                        }
                    }
                    if (offset < 0) {
                        offset += map.ByteLength;
                        if (offset < 0) {
                            return true;
                        }
                    }
                    clrOffset = (map != null) ? map.ClrOf(offset) : Utf8OffsetToClrIndex(chars, offset);
                    if (clrOffset == -2) {
                        if (!reverse) {
                            return true;
                        }
                        clrOffset = chars.Length;
                    } else if (clrOffset < 0) {
                        throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateIndexError("offset {0} does not land on character boundary", offset));
                    }
                }
                charOffset = self.ToCharacterIndex(clrOffset);
            }

            object found = reverse ? LastIndexOf(self, needle, charOffset) : Index(self, needle, charOffset);
            if (found == null || singleByte) {
                result = found;
                return true;
            }
            int foundClr = self.ToClrIndex((int)found);
            if (foundClr > chars.Length) {
                // the string changed under the search (another thread): the helper is the one to ask
                return false;
            }
            int foundByte = (map != null) ? map.ByteOf(foundClr) : -1;
            result = ScriptingRuntimeHelpers.Int32ToObject(foundByte >= 0 ? foundByte : Encoding.UTF8.GetByteCount(chars.Slice(0, foundClr)));
            return true;
        }

        /// <summary>
        /// The CLR index of the character that starts <paramref name="byteOffset"/> bytes into the
        /// UTF-8 form of <paramref name="chars"/> (valid UTF-16): -1 when that offset is inside a
        /// character, -2 when it is past the end.
        /// </summary>
        private static int Utf8OffsetToClrIndex(ReadOnlySpan<char> chars, int byteOffset) {
            int bytes = 0;
            int i = 0;
            while (bytes < byteOffset && i < chars.Length) {
                char c = chars[i];
                if (c < 0x80) {
                    bytes += 1;
                    i += 1;
                } else if (c < 0x800) {
                    bytes += 2;
                    i += 1;
                } else if (Char.IsHighSurrogate(c) && i + 1 < chars.Length && Char.IsLowSurrogate(chars[i + 1])) {
                    bytes += 4;
                    i += 2;
                } else {
                    bytes += 3;
                    i += 1;
                }
            }
            return (bytes == byteOffset) ? i : (bytes < byteOffset) ? -2 : -1;
        }

        [RubyMethod("byteindex")]
        public static object ByteIndex(CallSiteStorage<Func<CallSite, object, object, object>>/*!*/ storage,
            RubyScope/*!*/ scope, MutableString/*!*/ self, params object[]/*!*/ args) {
            object result;
            if (TryByteSearch(self, args, false, out result)) {
                return result;
            }
            return CallMatchingHelper(storage, scope, self, "__ir_byteindex__", args.Length > 0 ? args[0] : null, new RubyArray(args));
        }

        [RubyMethod("byterindex")]
        public static object ByteLastIndex(CallSiteStorage<Func<CallSite, object, object, object>>/*!*/ storage,
            RubyScope/*!*/ scope, MutableString/*!*/ self, params object[]/*!*/ args) {
            object result;
            if (TryByteSearch(self, args, true, out result)) {
                return result;
            }
            return CallMatchingHelper(storage, scope, self, "__ir_byterindex__", args.Length > 0 ? args[0] : null, new RubyArray(args));
        }

        [RubyMethod("partition")]
        public static object Partition(CallSiteStorage<Func<CallSite, object, object, object>>/*!*/ storage,
            RubyScope/*!*/ scope, MutableString/*!*/ self, object pattern) {
            // (not a tail call, which optimized code made of it, taking this frame with it: see RangeOps.Each)
            object kept = CallMatchingHelper(storage, scope, self, "__ir_partition__", pattern, pattern);
            GC.KeepAlive(storage);
            return kept;
        }

        [RubyMethod("rpartition")]
        public static object LastPartition(CallSiteStorage<Func<CallSite, object, object, object>>/*!*/ storage,
            RubyScope/*!*/ scope, MutableString/*!*/ self, object pattern) {
            // (not a tail call, which optimized code made of it, taking this frame with it: see RangeOps.Each)
            object kept = CallMatchingHelper(storage, scope, self, "__ir_rpartition__", pattern, pattern);
            GC.KeepAlive(storage);
            return kept;
        }

        // The usual call, a String separator, done here: rb_str_partition's rb_str_index and three
        // rb_str_subseq. The helper in ruby4.rb cost a call through a site, a Ruby frame, an Array for
        // its two answers and the caller's scope, which a light frame had to make for it (451 ns for
        // a 63 character line against CRuby's 258, #rpartition 573 against 186:
        // Util/bench/strsearch2-shapes.rb part_a, rpart_a). The separator in the answer is the
        // argument itself, as in MRI, where the helper answered a copy; and a redefined String#index
        // is not called. A Regexp or a #to_str separator still goes to the helper, which sets $~.
        [RubyMethod("partition")]
        public static RubyArray/*!*/ Partition(MutableString/*!*/ self, [NotNull]MutableString/*!*/ separator) {
            object index = Index(self, separator, 0);
            int length = GetCharacterLength(self);
            var result = new RubyArray(3);
            if (index == null) {
                // str_duplicate(rb_cString, str) and two str_new_empty_String(str)
                result.Add(GetSubstring(self, 0, length));
                result.Add(GetSubstring(self, 0, 0));
                result.Add(GetSubstring(self, 0, 0));
                return result;
            }
            int start = (int)index;
            int end = start + GetCharacterLength(separator);
            result.Add(GetSubstring(self, 0, start));
            result.Add(separator);
            result.Add(GetSubstring(self, end, length - end));
            return result;
        }

        // rb_str_rpartition with a String separator: #rindex from the end, see Partition above.
        [RubyMethod("rpartition")]
        public static RubyArray/*!*/ LastPartition(MutableString/*!*/ self, [NotNull]MutableString/*!*/ separator) {
            object index = LastIndexOf(self, separator);
            int length = GetCharacterLength(self);
            var result = new RubyArray(3);
            if (index == null) {
                result.Add(GetSubstring(self, 0, 0));
                result.Add(GetSubstring(self, 0, 0));
                result.Add(GetSubstring(self, 0, length));
                return result;
            }
            int start = (int)index;
            int end = start + GetCharacterLength(separator);
            result.Add(GetSubstring(self, 0, start));
            result.Add(separator);
            result.Add(GetSubstring(self, end, length - end));
            return result;
        }

        // Start in range ==> search range from the first character towards the end.
        //
        // [-length, 0)     ==> [0, length + start]
        // start < -length  ==> false
        // [0, length)      ==> [start, length)
        // start > length   ==> false
        //
        private static bool NormalizeStart(int length, ref int start) {
            start = IListOps.NormalizeIndex(length, start);
            if (start < 0 || start > length) {
                return false;
            }
            return true;
        }

        // Ruby 1.9 takes any number of prefixes and answers true as soon as one matches,
        // which is why the arguments are converted one at a time: MRI never asks the ones
        // it did not need for #to_str. A Regexp prefix (Ruby 2.5) has to match at position 0.
        [RubyMethod("start_with?")]
        public static bool StartsWith(ConversionStorage<MutableString>/*!*/ stringCast, RubyScope/*!*/ scope,
            MutableString/*!*/ self, [NotNull]params object/*!*/[]/*!*/ prefixes) {

            for (int i = 0; i < prefixes.Length; i++) {
                RubyRegex regex = prefixes[i] as RubyRegex;
                if (regex != null) {
                    MatchData match = RegexpOps.Match(scope, regex, self);
                    if (match != null && match.Index == 0) {
                        return true;
                    }
                    // MRI matches at the start only (rb_reg_start_with_p), so a match further on is no
                    // match, and $~ is nil after it rather than that match.
                    if (match != null) {
                        scope.GetInnerMostClosureScope().CurrentMatch = null;
                    }
                    continue;
                }

                // rb_str_start_with: an incompatible prefix raises, as it does for end_with?
                MutableString prefix = Protocols.CastToString(stringCast, prefixes[i]);
                self.RequireCompatibleEncoding(prefix);
                if (StartsWith(self, prefix)) {
                    return true;
                }
            }
            return false;
        }

        // The usual call, one String prefix, without the scope: the overload above takes it for a Regexp
        // prefix's $~, so a light frame calling it with a String made its scope on the call
        // (RubyOps.LightScopeRequired) and called again - 70 ns of the 120 that "abc...".start_with?("a")
        // took (Util/bench/strsearch-shapes.rb sw1_a; CRuby 55). The binder picks this one for a
        // MutableString argument; a Regexp, a #to_str object or several prefixes still go above.
        [RubyMethod("start_with?")]
        public static bool StartsWithString(MutableString/*!*/ self, [NotNull]MutableString/*!*/ prefix) {
            self.RequireCompatibleEncoding(prefix);
            return StartsWith(self, prefix);
        }

        private static bool StartsWith(MutableString/*!*/ self, MutableString/*!*/ subString) {
            // An ASCII prefix is compared where both strings are, without switching either to bytes. It
            // costs the same whatever the prefix's length, which the byte loop below beats only for one
            // byte (2,645 instructions a call against 2,789; three bytes 3,863 against 2,828: sw1_a, sw3_a).
            if (FastSearchEnabled && self.Encoding.IsAsciiIdentity && subString.IsAscii() && subString.GetCharCount() > 1) {
                return self.StartsWithAscii(subString);
            }

            int prefix = subString.GetByteCount();
            if (self.GetByteCount() < prefix) {
                return false;
            }
            for (int i = 0; i < prefix; i++) {
                if (self.GetByte(i) != subString.GetByte(i)) {
                    return false;
                }
            }

            // The bytes match, but MRI also insists that they end on a character boundary:
            // "\xC3\xA9" does not start with "\xC3" even though its first byte is one.
            return EndsOnCharacterBoundary(self, prefix, true);
        }

        /// <summary>
        /// True when <paramref name="byteOffset"/> is the start of a character of
        /// <paramref name="self"/> (or its very end). <paramref name="rightBoundary"/> asks it the way
        /// #start_with? does - is the offset the end of the character before it - rather than the way
        /// #end_with? does; the two differ on bytes that are invalid in the encoding.
        /// </summary>
        private static bool EndsOnCharacterBoundary(MutableString/*!*/ self, int byteOffset, bool rightBoundary) {
            if (byteOffset == 0) {
                return true;
            }

            // Every byte of a single byte encoding is a character of its own, so every offset
            // is a boundary. Walking the characters below would allocate once per character.
            RubyEncoding encoding = self.Encoding;
            if (encoding.CodePage == RubyEncoding.CodePageBinary || encoding.CodePage == RubyEncoding.CodePageAscii ||
                encoding.CodePage == 28591 || encoding.IsSingleByteCharacterSet) {
                return true;
            }

            // UTF-8 is read on its bytes, and only around the offset: enumerating the characters
            // switches the whole string to characters (and walking it from the start made
            // #end_with? linear in its length). The two tests are CRuby's, which differ:
            if (encoding == RubyEncoding.UTF8) {
                int length = self.GetByteCount();
                if (byteOffset >= length || !IsUtf8ContinuationByte(self.GetByte(byteOffset))) {
                    return true;
                }
                if (!rightBoundary) {
                    // #end_with? (at_char_boundary): the suffix has to start on a lead byte.
                    return false;
                }

                // #start_with? (at_char_right_boundary): back up to the lead byte of the character
                // the offset is inside of, and step over that character, as Onigmo's
                // right_adjust_char_head does - a sequence the string ends in the middle of counts
                // with the length its lead byte announces, and an invalid byte as one byte. A lead
                // byte more than 4 bytes back cannot reach the offset at all.
                int lead = byteOffset - 1;
                while (lead > 0 && IsUtf8ContinuationByte(self.GetByte(lead))) {
                    if (byteOffset - lead >= 4) {
                        return false;
                    }
                    lead--;
                }

                int n = Math.Min(length - lead, 4);
                byte[] head = self.GetBinarySlice(lead, n);
                System.Text.Rune rune;
                int consumed;
                int characterLength;
                switch (System.Text.Rune.DecodeFromUtf8(head, out rune, out consumed)) {
                    case System.Buffers.OperationStatus.Done:
                        characterLength = consumed;
                        break;
                    case System.Buffers.OperationStatus.NeedMoreData:
                        characterLength = head[0] >= 0xF0 ? 4 : head[0] >= 0xE0 ? 3 : 2;
                        break;
                    default:
                        characterLength = 1;
                        break;
                }
                return lead + characterLength == byteOffset;
            }

            int at = 0;
            var characters = self.GetCharacters();
            while (characters.MoveNext()) {
                at += characters.Current.ToMutableString(self.Encoding).GetByteCount();
                if (at >= byteOffset) {
                    return at == byteOffset;
                }
            }
            return at == byteOffset;
        }

        private static bool IsUtf8ContinuationByte(byte b) {
            return (b & 0xC0) == 0x80;
        }

        [RubyMethod("end_with?")]
        public static bool EndsWith(ConversionStorage<MutableString>/*!*/ stringCast, RubyScope/*!*/ scope,
            MutableString/*!*/ self, [NotNull]params object/*!*/[]/*!*/ suffixes) {

            for (int i = 0; i < suffixes.Length; i++) {
                MutableString suffix = Protocols.CastToString(stringCast, suffixes[i]);
                self.RequireCompatibleEncoding(suffix);
                if (EndsWith(self, suffix)) {
                    return true;
                }
            }
            return false;
        }

        // The usual call, one String suffix, without the scope and the array of suffixes: see
        // StartsWithString. The overload above does not use its scope, but a light frame calling it
        // made one for it all the same (134 ns against CRuby's 47: Util/bench/strsearch2-shapes.rb
        // ew_a). A #to_str object or several suffixes still go above.
        [RubyMethod("end_with?")]
        public static bool EndsWithString(MutableString/*!*/ self, [NotNull]MutableString/*!*/ suffix) {
            self.RequireCompatibleEncoding(suffix);
            return EndsWith(self, suffix);
        }

        private static bool EndsWith(MutableString/*!*/ self, MutableString/*!*/ subString) {
            // An ASCII suffix is compared where both strings are: counting the receiver's bytes and
            // reading them one by one switches a non-ASCII receiver held as characters to bytes. Only
            // in UTF-8 and the single byte encodings is an ASCII byte never part of another
            // character (in Shift_JIS "\x83A" does not end with "A"), which is what the test of
            // the boundary below comes to for such a suffix.
            if (FastSearchEnabled && subString.IsAscii()) {
                RubyEncoding encoding = self.Encoding;
                if (encoding == RubyEncoding.UTF8 || encoding.CodePage == RubyEncoding.CodePageBinary ||
                    encoding.CodePage == RubyEncoding.CodePageAscii) {
                    return self.EndsWithAscii(subString);
                }
            }

            int suffix = subString.GetByteCount();
            if (self.GetByteCount() < suffix) {
                return false;
            }

            // Comparing the strings rather than converting the argument to a CLR string keeps
            // this working for a string holding bytes that are invalid in its encoding, which
            // MRI answers from the trailing bytes.
            if (!self.EndsWith(subString)) {
                return false;
            }

            // ... and the suffix has to begin on a character boundary: "\xC3\xA9" does not end
            // with "\xA9".
            return EndsOnCharacterBoundary(self, self.GetByteCount() - suffix, false);
        }

        #endregion


        #region delete, delete!, clear

        /// <summary>
        /// Like #count, #squeeze and #tr, #delete reads characters, so MRI refuses a receiver or a
        /// character set with bytes that are not valid in its encoding - the sets first, and for
        /// #delete! a frozen receiver after the sets (rb_str_delete_bang). An empty receiver has
        /// nothing to read and is not even looked at (the callers answer for it). The characters
        /// left, or null when none is deleted.
        /// </summary>
        private static MutableString InternalDelete(MutableString/*!*/ self, MutableString[]/*!*/ ranges, bool inPlace) {
            var map = CharacterSelectorSet.Parse(self, ranges);
            if (inPlace) {
                self.RequireNotFrozen();
            }
            RequireValidEncoding(self);
            self.PrepareForCharacterRead();
            if (self.HasSurrogatePairs()) {
                MutableString result = self.CreateDerived();
                bool deleted = false;
                for (int i = 0; i < self.Length; ) {
                    int start = i;
                    if (!map.Contains(CodePointAt(self, ref i))) {
                        result.Append(self, start, i - start);
                    } else {
                        deleted = true;
                    }
                }
                return deleted ? result : null;
            }
            // the characters read in place, the kept ones copied once, into the result's own array
            ReadOnlySpan<char> chars;
            ReadOnlySpan<byte> bytes;
            if (self.GetCharacterData(out chars, out bytes)) {
                char[] kept = new char[chars.Length];
                int count = map.CopyUnselected(chars, kept);
                return count < chars.Length ? self.CreateDerived(kept, count) : null;
            } else {
                byte[] kept = new byte[bytes.Length];
                int count = map.CopyUnselected(bytes, kept);
                return count < bytes.Length ? self.CreateDerived(kept, count) : null;
            }
        }

        /// <summary>
        /// Most operations get along fine with bytes that are not valid in the string's encoding -
        /// see EscapingEncoding - but the ones that have to interpret characters do not, and MRI
        /// refuses those up front rather than producing nonsense.
        /// </summary>
        private static void RequireValidEncoding(MutableString/*!*/ self) {
            if (self.ContainsInvalidCharacters()) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("invalid byte sequence in {0}", self.Encoding.Name));
            }
        }

        // MRI's rb_str_delete_bang answers nil for an empty receiver before it checks anything -
        // the argument count, the sets, frozenness - and rb_str_delete is #delete! on a copy.
        [RubyMethod("delete")]
        public static MutableString/*!*/ Delete(MutableString/*!*/ self,
            [DefaultProtocol, NotNullItems]params MutableString/*!*/[]/*!*/ strs) {
            if (self.IsEmpty) {
                return self.CreateDerived();
            }
            if (strs.Length == 0) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("wrong number of arguments (given 0, expected 1+)"));
            }
            return InternalDelete(self, strs, false) ?? self.CloneDerived();
        }

        [RubyMethod("delete!")]
        public static MutableString DeleteInPlace(MutableString/*!*/ self,
            [DefaultProtocol, NotNullItems]params MutableString/*!*/[]/*!*/ strs) {
            if (self.IsEmpty) {
                return null;
            }
            if (strs.Length == 0) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("wrong number of arguments (given 0, expected 1+)"));
            }
            MutableString result = InternalDelete(self, strs, true);
            if (result == null) {
                return null;
            }
            self.Clear();
            self.Append(result);
            return self;
        }

        [RubyMethod("clear")]
        public static MutableString/*!*/ Clear(MutableString/*!*/ self) {
            return self.Clear();
        }

        #endregion

        #region count
        
        private static object InternalCount(MutableString/*!*/ self, MutableString[]/*!*/ ranges) {
            var map = CharacterSelectorSet.Parse(self, ranges);
            RequireValidEncoding(self);
            self.PrepareForCharacterRead();
            int count = 0;
            if (self.HasSurrogatePairs()) {
                // by code point: a character above U+FFFF is a pair
                for (int i = 0; i < self.Length; ) {
                    if (map.Contains(CodePointAt(self, ref i))) {
                        count++;
                    }
                }
                return ScriptingRuntimeHelpers.Int32ToObject(count);
            }
            // the characters read in place, rather than copied out or one GetChar call each
            ReadOnlySpan<char> chars;
            ReadOnlySpan<byte> bytes;
            count = self.GetCharacterData(out chars, out bytes) ? map.Count(chars) : map.Count(bytes);
            return ScriptingRuntimeHelpers.Int32ToObject(count);
        }

        [RubyMethod("count")]
        public static object Count(RubyContext/*!*/ context, MutableString/*!*/ self, 
            [DefaultProtocol, NotNullItems]params MutableString/*!*/[]/*!*/ strs) {
            if (strs.Length == 0) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("wrong number of arguments (given 0, expected 1+)"));
            }
            return InternalCount(self, strs);
        }

        // The usual call, one set, without the array of sets; and rb_str_count's own shortcut for a
        // set that is one ASCII character, which is counted without building the selectors
        // (CharacterSelectorSet.Parse: 143 ns for s.count("a") on a 63 character line against
        // CRuby's 62, Util/bench/strsearch2-shapes.rb count1_a). One character is itself whichever
        // it is: "^", "-" and "\\" mean something only next to another. The receiver is checked
        // and read as InternalCount does.
        [RubyMethod("count")]
        public static object Count(MutableString/*!*/ self, [NotNull]MutableString/*!*/ set) {
            if (FastSearchEnabled && set.GetCharCount() == 1 && set.IsAscii() && self.Encoding.IsAsciiIdentity) {
                int c = set.GetChar(0);
                RequireValidEncoding(self);
                self.PrepareForCharacterRead();
                ReadOnlySpan<char> chars;
                ReadOnlySpan<byte> bytes;
                int count = self.GetCharacterData(out chars, out bytes) ? chars.Count((char)c) : bytes.Count((byte)c);
                return ScriptingRuntimeHelpers.Int32ToObject(count);
            }
            return InternalCount(self, new[] { set });
        }

        #endregion

        #region include?

        [RubyMethod("include?")]
        public static bool Include(MutableString/*!*/ str, [DefaultProtocol, NotNull]MutableString/*!*/ subString) {
            str.RequireCompatibleEncoding(subString);

            // MRI looks for the byte sequence, so it answers this even for a string holding
            // bytes that are invalid in its encoding. Reading such a string as characters -
            // which is what the path below does - raises instead, and that is not a theoretical
            // concern: mspec asks `description.include?(pattern)` about every example it runs,
            // so one spec description with a stray byte in it used to take down the whole run
            // before any tally was printed.
            if (subString.ContainsInvalidCharacters()) {
                // rb_str_index gives up on a broken needle rather than searching for it.
                return false;
            }
            if (str.ContainsInvalidCharacters()) {
                return str.IndexOf(subString.ToByteArray()) != -1;
            }

            str.PrepareForCharacterRead();
            subString.PrepareForCharacterRead();
            return str.IndexOf(subString) != -1;
        }

        // Ruby 1.9 dropped String#include? of a code point: an Integer is no longer something a
        // string can be asked about, so it goes the way of any other object that is not a string
        // and raises TypeError.

        #endregion


        #region insert

        [RubyMethod("insert")]
        public static MutableString Insert(MutableString/*!*/ self, [DefaultProtocol]int start, [DefaultProtocol, NotNull]MutableString/*!*/ value) {
            // rb_str_update, like #[]=, checks the encodings before the index
            self.RequireCompatibleEncoding(value);
            return self.Insert(self.ToClrIndex(NormalizeInsertIndex(start, GetCharacterLength(self))), value);
        }

        #endregion


        #region =~, match

        // String#match? (rb_str_match_m_p): Regexp#match? without a Ruby-level frame in between.
        // A String pattern is a regexp source; $~ is left alone.
        [RubyMethod("match?")]
        public static bool IsMatch(MutableString/*!*/ self, [NotNull]RubyRegex/*!*/ pattern,
            [DefaultProtocol, DefaultParameterValue(0)]int start) {
            return RegexpOps.IsMatch(pattern, self, start);
        }

        [RubyMethod("match?")]
        public static bool IsMatch(MutableString/*!*/ self, [NotNull]MutableString/*!*/ pattern,
            [DefaultProtocol, DefaultParameterValue(0)]int start) {
            return RegexpOps.IsMatch(new RubyRegex(pattern), self, start);
        }

        [RubyMethod("match?")]
        public static bool IsMatch(RubyContext/*!*/ context, MutableString/*!*/ self, object pattern,
            [DefaultProtocol, DefaultParameterValue(0)]int start) {
            throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("wrong argument type {0} (expected Regexp)",
                pattern == null ? "nil" : context.GetClassDisplayName(pattern)));
        }

        [RubyMethod("=~")]
        public static object Match(RubyScope/*!*/ scope, MutableString/*!*/ self, [NotNull]RubyRegex/*!*/ regex) {
            return RegexpOps.MatchIndex(scope, regex, self);
        }

        [RubyMethod("=~")]
        public static object Match(MutableString/*!*/ self, [NotNull]MutableString/*!*/ str) {
            throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("type mismatch: String given"));
        }

        [RubyMethod("=~")]
        public static object Match(BinaryOpStorageWithScope/*!*/ storage, RubyScope/*!*/ scope, MutableString/*!*/ self, object obj) {
            var site = storage.GetCallSite("=~", new RubyCallSignature(1, RubyCallFlags.HasScope | RubyCallFlags.HasImplicitSelf));
            return site.Target(site, scope, obj, self);
        }

        public static object Match(BinaryOpStorageWithScope/*!*/ storage, RubyScope/*!*/ scope, MutableString/*!*/ self, [NotNull]RubyRegex/*!*/ regex) {
            var site = storage.GetCallSite("match", new RubyCallSignature(1, RubyCallFlags.HasImplicitSelf | RubyCallFlags.HasScope));
            return site.Target(site, scope, regex, self);
        }

        public static object Match(BinaryOpStorageWithScope/*!*/ storage, RubyScope/*!*/ scope, MutableString/*!*/ self, [DefaultProtocol, NotNull]MutableString/*!*/ pattern) {
            var site = storage.GetCallSite("match", new RubyCallSignature(1, RubyCallFlags.HasImplicitSelf | RubyCallFlags.HasScope));
            return site.Target(site, scope, new RubyRegex(pattern, RubyRegexOptions.NONE), self);
        }

        // Ruby 1.9 gave #match a block that receives the MatchData, and an optional start
        // offset. Without an offset the call still goes through Regexp#match dynamically, so
        // a Regexp subclass that overrides it is honoured; with one it goes straight to the
        // implementation, which already knows about offsets. The pattern must be a Regexp or
        // a String - unlike most String arguments a Symbol is not accepted.
        [RubyMethod("match")]
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object Match(BinaryOpStorageWithScope/*!*/ storage, RubyScope/*!*/ scope, [Optional]BlockParam block,
            MutableString/*!*/ self, [NotNull]RubyRegex/*!*/ regex) {
            // (not a tail call, which optimized code made of it, taking this frame with it: see RangeOps.Each)
            object kept = YieldMatch(block, Match(storage, scope, self, regex));
            GC.KeepAlive(storage);
            return kept;
        }

        [RubyMethod("match")]
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object Match(BinaryOpStorageWithScope/*!*/ storage, RubyScope/*!*/ scope, [Optional]BlockParam block,
            MutableString/*!*/ self, [NotNull]MutableString/*!*/ pattern) {
            // (not a tail call, which optimized code made of it, taking this frame with it: see RangeOps.Each)
            object kept = YieldMatch(block, Match(storage, scope, self, pattern));
            GC.KeepAlive(storage);
            return kept;
        }

        [RubyMethod("match")]
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object Match(RubyScope/*!*/ scope, [Optional]BlockParam block, MutableString/*!*/ self,
            [NotNull]RubyRegex/*!*/ regex, [DefaultProtocol]int start) {
            // (not a tail call, which optimized code made of it, taking this frame with it: see RangeOps.Each)
            object kept = RegexpOps.Match(scope, block, regex, self, start);
            GC.KeepAlive(scope);
            return kept;
        }

        [RubyMethod("match")]
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object Match(RubyScope/*!*/ scope, [Optional]BlockParam block, MutableString/*!*/ self,
            [NotNull]MutableString/*!*/ pattern, [DefaultProtocol]int start) {
            // (not a tail call, which optimized code made of it, taking this frame with it: see RangeOps.Each)
            object kept = RegexpOps.Match(scope, block, new RubyRegex(pattern, RubyRegexOptions.NONE), self, start);
            GC.KeepAlive(scope);
            return kept;
        }

        [RubyMethod("match")]
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object Match(ConversionStorage<MutableString>/*!*/ stringTryCast, RubyScope/*!*/ scope,
            [Optional]BlockParam block, MutableString/*!*/ self, object pattern, [DefaultProtocol, Optional]int start) {
            // A Symbol converts to a String elsewhere in IronRuby, but MRI's #match takes only
            // a Regexp or a String.
            MutableString converted = (pattern is RubySymbol) ? null : Protocols.TryCastToString(stringTryCast, pattern);
            if (converted == null) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateUnexpectedTypeError(scope.RubyContext, pattern, "Regexp"));
            }
            return RegexpOps.Match(scope, block, new RubyRegex(converted, RubyRegexOptions.NONE), self, start);
        }

        // rb_str_match_m hands any further arguments on to the pattern's own #match, so a Regexp
        // whose #match takes more than (str, pos) gets them; a plain Regexp raises ArgumentError.
        [RubyMethod("match")]
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object Match(CallSiteStorage<Func<CallSite, object, RubyArray, object>>/*!*/ storage,
            ConversionStorage<MutableString>/*!*/ stringTryCast, RubyScope/*!*/ scope, [Optional]BlockParam block,
            MutableString/*!*/ self, object pattern, object arg1, object arg2, [NotNull]params object[]/*!*/ rest) {
            RubyRegex regex = pattern as RubyRegex;
            if (regex == null) {
                MutableString converted = (pattern is RubySymbol) ? null : Protocols.TryCastToString(stringTryCast, pattern);
                if (converted == null) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateUnexpectedTypeError(scope.RubyContext, pattern, "Regexp"));
                }
                regex = new RubyRegex(converted, RubyRegexOptions.NONE);
            }
            var args = new RubyArray(3 + rest.Length) { self, arg1, arg2 };
            args.AddRange(rest);
            var site = storage.GetCallSite("match", new RubyCallSignature(0, RubyCallFlags.HasImplicitSelf | RubyCallFlags.HasSplattedArgument));
            return YieldMatch(block, site.Target(site, regex, args));
        }

        private static object YieldMatch(BlockParam block, object match) {
            if (block == null || match == null) {
                return match;
            }
            object blockResult;
            block.Yield(match, out blockResult);
            return blockResult;
        }
       
        #endregion


        #region scan

        [RubyMethod("scan")]
        public static RubyArray/*!*/ Scan(RubyScope/*!*/ scope, MutableString/*!*/ self, [DefaultProtocol, NotNull]RubyRegex/*!*/ regex) {
            // Unlike #sub and #gsub, MRI's #scan refuses a broken receiver even for a String pattern.
            RequireValidEncoding(self);
            regex.WarnHistoricalBinaryMatch(scope.RubyContext, self);
            // $~ is left at the last match, which has to keep the subject as it was
            IList<MatchData> matches = regex.Matches(self);

            var matchScope = scope.GetInnerMostClosureScope();
            
            RubyArray result = new RubyArray(matches.Count);
            if (matches.Count == 0) {
                matchScope.CurrentMatch = null;
                return result;
            } 

            foreach (MatchData match in matches) {
                result.Add(MatchToScanResult(scope, self, regex, match));
            }

            matchScope.CurrentMatch = matches[matches.Count - 1];
            return result;
        }

        [RubyMethod("scan")]
        public static object/*!*/ Scan(RubyScope/*!*/ scope, [NotNull]BlockParam/*!*/ block, MutableString/*!*/ self, [DefaultProtocol, NotNull]RubyRegex regex) {
            RequireValidEncoding(self);
            regex.WarnHistoricalBinaryMatch(scope.RubyContext, self);
            var matchScope = scope.GetInnerMostClosureScope();

            IList<MatchData> matches = regex.Matches(self);
            if (matches.Count == 0) {
                matchScope.CurrentMatch = null;
                return self;
            } 

            foreach (MatchData match in matches) {
                matchScope.CurrentMatch = match;

                object blockResult;
                if (block.Yield(MatchToScanResult(scope, self, regex, match), out blockResult)) {
                    return blockResult;
                }

                // resets the $~ scope variable to the last match (skipped if block jumped):
                matchScope.CurrentMatch = match;
            }
            return self;
        }

        private static object MatchToScanResult(RubyScope/*!*/ scope, MutableString/*!*/ self, RubyRegex/*!*/ regex, MatchData/*!*/ match) {
            if (match.GroupCount == 1) {
                return match.GetValue();
            } else {
                var result = new RubyArray(match.GroupCount - 1);
                for (int i = 1; i < match.GroupCount; i++) {
                    MutableString value = match.GetGroupValue(i);
                    result.Add(value);
                }
                return result;
            }
        }

        #endregion


        #region succ, succ!

        public static int GetIndexOfRightmostAlphaNumericCharacter(MutableString/*!*/ str, int index) {
            bool unicode = str.Encoding.HasUnicodeCodePoints;
            // A binary string has no letters outside ASCII: "a\xFF".succ is "b\xFF", the
            // 0xFF byte is not a (Latin-1 letter) to be stepped.
            // Nor has a multibyte encoding other than Unicode: Onigmo's EUC-JP, Shift_JIS, GBK,
            // Big5... answer ALNUM for ASCII only, so "\xA1\xB4" in EUC-JP steps its bytes
            // rather than its (Lm) code point.
            bool binary = str.Encoding == RubyEncoding.Binary || (!unicode && str.Encoding.MaxBytesPerChar > 1);
            bool mule = IsEmacsMuleShaped(str.Encoding);
            for (int i = index; i >= 0; --i) {
                char c = str.GetChar(i);
                if (mule && IsEmacsMuleMultibyte(str, i)) {
                    return i;
                }
                // a character outside the BMP is a surrogate pair, classified as one code point
                if (unicode && Char.IsLowSurrogate(c) && i > 0 && Char.IsHighSurrogate(str.GetChar(i - 1))) {
                    int codepoint = Char.ConvertToUtf32(str.GetChar(i - 1), c);
                    if (IsSuccDigit(codepoint) || IsSuccAlpha(codepoint)) {
                        return i;
                    }
                    i--;
                    continue;
                }
                if (unicode ? IsSuccDigit(c) || IsSuccAlpha(c) : (!binary || c < 0x80) && Char.IsLetterOrDigit(c))
                    return i;
            }

            return -1;
        }

        private static bool IsSuccDigit(int codepoint) {
            return Rune.IsValid(codepoint) && Rune.IsDigit(new Rune(codepoint));
        }

        // Onigmo's ALPHA is Unicode's Alphabetic property: letters, letter numbers (Roman
        // numerals) and most spacing vowel signs.
        private static bool IsSuccAlpha(int codepoint) {
            if (!Rune.IsValid(codepoint)) {
                return false;
            }
            var rune = new Rune(codepoint);
            switch (Rune.GetUnicodeCategory(rune)) {
                case UnicodeCategory.LetterNumber:
                case UnicodeCategory.SpacingCombiningMark:
                    return codepoint >= 0x80;
                default:
                    return Rune.IsLetter(rune);
            }
        }

        // Puts the character newCodepoint where the one at start (one char, or a surrogate pair)
        // was.
        private static void ReplaceCodePoint(MutableString/*!*/ str, int start, int oldCodepoint, int newCodepoint) {
            int oldLength = oldCodepoint > 0xffff ? 2 : 1;
            string replacement = Char.ConvertFromUtf32(newCodepoint);
            if (replacement.Length == oldLength) {
                for (int i = 0; i < oldLength; i++) {
                    str.SetChar(start + i, replacement[i]);
                }
            } else {
                str.Remove(start, oldLength);
                str.Insert(start, replacement);
            }
        }

        /// <summary>
        /// MRI's enc_succ_alnum_char for a character outside ASCII: the next code point of the
        /// same kind (a letter or a digit) at most two steps up is the successor; otherwise the
        /// character wraps round to the first of the run of its kind it sits in and carries
        /// into the next alphanumeric character to the left (or, if there is none, puts that
        /// first character - for a digit the one after it - in front). So U+09B9.succ is
        /// U+09B6 U+09B6 and U+0669.succ is U+0661 U+0660, just as "z".succ is "aa" and
        /// "9".succ is "10".
        /// </summary>
        private static bool TryIncrementNonAsciiAlphaNumericChar(MutableString/*!*/ str, int index) {
            // index is the end of the character: a char, or the second half of a surrogate pair
            // (U+10400.succ is U+10401)
            int start = index;
            int c = str.GetChar(index);
            if (Char.IsLowSurrogate((char)c) && index > 0 && Char.IsHighSurrogate(str.GetChar(index - 1))) {
                start = index - 1;
                c = Char.ConvertToUtf32(str.GetChar(start), (char)c);
            }
            bool digit = IsSuccDigit(c);
            Func<int, bool> sameKind = digit ? (Func<int, bool>)IsSuccDigit : IsSuccAlpha;

            for (int step = 1; step <= 2; step++) {
                int next = c + step;
                if (sameKind(next)) {
                    ReplaceCodePoint(str, start, c, next);
                    return true;
                }
            }

            int first = c;
            while (first > 0x80 && sameKind(first - 1)) {
                first--;
            }
            if (first == c) {
                return false;
            }

            ReplaceCodePoint(str, start, c, first);
            int nextIndex = GetIndexOfRightmostAlphaNumericCharacter(str, start - 1);
            if (nextIndex == -1) {
                str.Insert(start, Char.ConvertFromUtf32(digit ? first + 1 : first));
            } else {
                IncrementAlphaNumericChar(str, nextIndex);
            }
            return true;
        }

        /// <summary>
        /// Emacs-Mule and the stateless ISO-2022-JPs, which MRI makes its replicas: Onigmo's
        /// emacs_mule.c answers ALPHA for every character of more than one byte.
        /// </summary>
        private static bool IsEmacsMuleShaped(RubyEncoding/*!*/ encoding) {
            switch (encoding.CodePage) {
                case RubyEncoding.CodePageEmacsMule:
                case RubyEncoding.CodePageStatelessISO2022JP:
                case RubyEncoding.CodePageStatelessISO2022JPKDDI:
                    return true;
                default:
                    return false;
            }
        }

        // A character of two to four bytes is held as a surrogate pair (see EmacsMuleEncoding);
        // index is that of its second half, the end of the character.
        private static bool IsEmacsMuleMultibyte(MutableString/*!*/ str, int index) {
            return index > 0 && Char.IsLowSurrogate(str.GetChar(index)) && Char.IsHighSurrogate(str.GetChar(index - 1));
        }

        /// <summary>
        /// MRI's enc_succ_alnum_char for a multibyte character of the Emacs-Mule family: its bytes
        /// step to the next character of the same length, and one that wraps tries once more
        /// from zero (max_gaps), which finds the first character of that length - "\x8F\xFF".succ
        /// is "\x81\xA0" - so nothing carries into the character to its left.
        /// </summary>
        private static void SuccEmacsMuleChar(MutableString/*!*/ str, int index) {
            var encoding = str.Encoding;
            var strict = encoding.StrictEncoding;
            byte[] bytes = strict.GetBytes(new[] { str.GetChar(index - 1), str.GetChar(index) });
            if (!SuccCharacterBytes(encoding, bytes, 0, bytes.Length)) {
                SuccCharacterBytes(encoding, bytes, 0, bytes.Length);
            }
            char[] chars = strict.GetChars(bytes);
            str.SetChar(index - 1, chars[0]);
            str.SetChar(index, chars[1]);
        }

        public static void IncrementAlphaNumericChar(MutableString/*!*/ str, int index) {
            while (true) {
                char c = str.GetChar(index);
                if (Char.IsLowSurrogate(c) && IsEmacsMuleShaped(str.Encoding) && IsEmacsMuleMultibyte(str, index)) {
                    SuccEmacsMuleChar(str, index);
                    return;
                }
                if (c >= 0x80 && str.Encoding.HasUnicodeCodePoints && TryIncrementNonAsciiAlphaNumericChar(str, index)) {
                    return;
                }
                if (c != 'z' && c != 'Z' && c != '9') {
                    IncrementCharacterOrByte(str, index);
                    return;
                }

                // c wraps round and carries into the alphanumeric to its left - unless
                // something else stands between the two and they are of different kinds
                // (rb_str_succ): "1.9".succ is "2.0" but "a-9".succ is "a-10".
                char first = (c == '9') ? '0' : (char)(c - 25);
                str.SetChar(index, first);
                int nextIndex = GetIndexOfRightmostAlphaNumericCharacter(str, index - 1);
                if (nextIndex != -1 && nextIndex != index - 1) {
                    char left = str.GetChar(nextIndex);
                    if (c == '9' ? Char.IsAsciiLetter(left) : Char.IsAsciiDigit(left)) {
                        nextIndex = -1;
                    }
                }
                if (nextIndex == -1) {
                    str.Insert(index, (c == '9') ? '1' : first);
                    return;
                }
                index = nextIndex;
            }
        }

        /// <summary>
        /// MRI's rb_str_succ is encoding-aware: in a character encoding the code point of
        /// the character goes up by one, and only a binary string steps its bytes. Always
        /// stepping bytes turned "\u0999".succ into a broken character instead of
        /// "\u099a", and made a range of non-ASCII characters walk off the end of the
        /// string's byte array.
        /// </summary>
        private static void IncrementCharacterOrByte(MutableString/*!*/ str, int index) {
            if (str.Encoding != RubyEncoding.Binary) {
                char c = str.GetChar(index);
                if (c < Char.MaxValue) {
                    str.SetChar(index, (char)(c + 1));
                    return;
                }
            }
            IncrementChar(str, index);
        }

        public static void IncrementChar(MutableString/*!*/ str, int index) {
            byte c = str.GetByte(index);
            if (c == 255) {
                str.SetByte(index, 0);
                if (index > 0) {
                    IncrementChar(str, index - 1);
                } else {
                    str.Insert(0, 1);
                }
            } else {
                str.SetByte(index, unchecked((byte)(c + 1)));
            }
        }

        /// <summary>
        /// MRI's rb_enc_precise_mbclen over bytes[start, start + count): the length of the
        /// character there, 0 if the bytes are only the start of one, -1 if they are invalid.
        /// </summary>
        private static int PreciseCharLength(Encoding/*!*/ strict, byte[]/*!*/ bytes, int start, int count) {
            var decoder = strict.GetDecoder();
            var chars = new char[8];
            for (int k = 0; k < count; k++) {
                int produced;
                try {
                    produced = decoder.GetChars(bytes, start + k, 1, chars, 0, false);
                } catch (DecoderFallbackException) {
                    return -1;
                } catch (ArgumentException) {
                    return -1;
                }
                if (produced > 0) {
                    return k + 1;
                }
            }
            return 0;
        }

        /// <summary>
        /// PreciseCharLength as succ needs it: MRI's rb_enc_precise_mbclen goes by the shape of the
        /// bytes, so in EUC-JP "\xA2\xAF" is a character although the table has nothing for it,
        /// and "\xA2\xAE".succ is "\xA2\xAF", not the next character the table knows.
        /// </summary>
        private static int SuccCharLength(RubyEncoding/*!*/ encoding, byte[]/*!*/ bytes, int start, int count) {
            // No encoding has a character longer than 8 bytes (MRI's longest is GB18030's and
            // UTF-8's 4), so the window copies no more than that: succ measures every character of
            // a string without alphanumerics, and copying the rest of the string each time made it
            // quadratic.
            int windowCount = Math.Min(count, 8);
            int maxLength;
            byte[] window = start == 0 ? bytes : SliceBytes(bytes, start, windowCount);
            int length = encoding.GetPreciseCharacterLength(window, windowCount, out maxLength);
            if (maxLength > 0) {
                return length < 0 ? -1 : length;
            }
            return PreciseCharLength(encoding.StrictEncoding, bytes, start, count);
        }

        private static byte[]/*!*/ SliceBytes(byte[]/*!*/ bytes, int start, int count) {
            var result = new byte[count];
            Array.Copy(bytes, start, result, 0, count);
            return result;
        }

        /// <summary>
        /// MRI's enc_succ_char for an encoding whose characters are one byte or more: steps the
        /// bytes of the character as a big-endian number until they spell a valid character of
        /// the same length. Returns false when that wrapped around through all-zero bytes.
        /// </summary>
        private static bool SuccCharacterBytes(RubyEncoding/*!*/ strict, byte[]/*!*/ p, int start, int len) {
            // the walk only ever goes up, so it ends; the cap is a guard against an encoding
            // whose decoder never accepts a character of this length
            for (int guard = 0; guard < (1 << 20); guard++) {
                int i;
                for (i = len - 1; i >= 0 && p[start + i] == 0xff; i--) {
                    p[start + i] = 0;
                }
                if (i < 0) {
                    return false;
                }
                p[start + i]++;
                int l = SuccCharLength(strict, p, start, len);
                if (l > 0) {
                    if (l == len) {
                        return true;
                    }
                    for (int j = l; j < len; j++) {
                        p[start + j] = 0xff;
                    }
                } else if (l < 0 && i < len - 1) {
                    int len2;
                    for (len2 = len - 1; len2 > 0; len2--) {
                        if (SuccCharLength(strict, p, start, len2) >= 0) {
                            break;
                        }
                    }
                    for (int j = len2 + 1; j < len; j++) {
                        p[start + j] = 0xff;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// MRI's str_succ for a string with no alphanumeric character, in an ASCII-compatible
        /// encoding: the rightmost valid character is stepped to the next valid character of
        /// the same byte length, carrying into the one before it when it wraps, and "\x01"
        /// goes in front once every character has wrapped. Invalid bytes are passed over. The
        /// bytes are what is stepped, not the code point: "\xA1\xFE" in EUC-JP is followed by
        /// "\xA2\xA1", and "\uFFFF" by "\x01\u0800".
        /// </summary>
        private static void SuccNonAlphaNumeric(MutableString/*!*/ self) {
            var strict = self.Encoding;
            byte[] bytes = self.ToByteArray();

            var starts = new List<int>();
            var lengths = new List<int>();
            int pos = 0;
            while (pos < bytes.Length) {
                int l = SuccCharLength(strict, bytes, pos, bytes.Length - pos);
                if (l > 0) {
                    starts.Add(pos);
                    lengths.Add(l);
                    pos += l;
                } else {
                    pos++;
                }
            }

            bool done = false;
            // MRI's carry_pos: the "\x01" of a carry goes in front of the leftmost character that
            // wrapped, after any invalid bytes before it ("\xFF\x7F".succ is "\xFF\x01\x00").
            int carryPos = 0;
            for (int c = starts.Count - 1; c >= 0 && !done; c--) {
                int start = starts[c], len = lengths[c];
                if (SuccCharacterBytes(strict, bytes, start, len)) {
                    done = true;
                } else {
                    if (SuccCharLength(strict, bytes, start, len) != len) {
                        // wrapped to \0...\0: search the next valid character
                        SuccCharacterBytes(strict, bytes, start, len);
                    }
                    carryPos = start;
                }
            }

            var encoding = self.Encoding;
            self.Clear();
            if (done) {
                self.Append(bytes);
            } else {
                self.Append(bytes, 0, carryPos);
                self.Append((byte)1);
                self.Append(bytes, carryPos, bytes.Length - carryPos);
            }
            self.ForceEncoding(encoding);
        }

        [RubyMethod("succ!")]
        [RubyMethod("next!")]
        public static MutableString/*!*/ SuccInPlace(MutableString/*!*/ self) {
            self.RequireNotFrozen();

            if (self.IsEmpty) {
                return self;
            }

            // Length counts bytes once the string has been read as binary - which anything
            // that asks for its byte count makes it do - while the increment below indexes
            // characters, so a multi-byte string walked off the end of itself.
            int last = self.GetCharCount() - 1;
            int index = GetIndexOfRightmostAlphaNumericCharacter(self, last);
            if (index == -1 && self.Encoding != RubyEncoding.Binary && self.Encoding.IsAsciiIdentity) {
                SuccNonAlphaNumeric(self);
            } else if (index == -1) {
                // MRI passes over bytes that are not valid in the encoding (held as escapes, see
                // EscapingEncoding) and steps the rightmost character; with none, "\x01" goes in
                // front: "\xE3\x81".succ is "\x01\xE3\x81".
                while (last >= 0 && IsEscapedByte(self, last)) {
                    last--;
                }
                if (last >= 0) {
                    IncrementCharacterOrByte(self, last);
                } else {
                    self.Insert(0, '\u0001');
                }
            } else {
                IncrementAlphaNumericChar(self, index);
            }

            return self;
        }

        [RubyMethod("succ")]
        [RubyMethod("next")]
        public static MutableString/*!*/ Succ(MutableString/*!*/ self) {
            return SuccInPlace(self.CloneDerived());
        }

        #endregion


        #region split

        private static bool IsAwkWhiteSpace(char c) {
            return c == ' ' || c == '\n' || c == '\r' || c == '\t' || c == '\v' || c == '\f';
        }

        /// <summary>
        /// "awk" split: the separator is a single space or absent. This follows MRI's
        /// rb_str_split_m loop, which is not simply "split on runs of whitespace and drop
        /// the empties" once a positive limit is involved: the limit counts fields, the
        /// remainder of the string becomes the last field verbatim, and an empty trailing
        /// field survives unless no limit was given at all.
        /// </summary>
        private static RubyArray/*!*/ WhitespaceSplit(MutableString/*!*/ str, int limit) {
            str.PrepareForCharacterRead();

            RubyArray result = new RubyArray();
            int length = str.GetCharCount();
            int begin = 0, end = 0, position = 0, fields = 1;
            bool skipping = true;

            while (position < length) {
                char c = str.GetChar(position);
                position++;

                if (skipping) {
                    if (IsAwkWhiteSpace(c)) {
                        begin = position;
                    } else {
                        end = position;
                        skipping = false;
                        if (limit > 0 && limit <= fields) {
                            break;
                        }
                    }
                } else if (IsAwkWhiteSpace(c)) {
                    result.Add(str.CreateDerived().Append(str, begin, end - begin));
                    skipping = true;
                    begin = position;
                    if (limit > 0) {
                        fields++;
                    }
                } else {
                    end = position;
                }
            }

            if (length > 0 && (limit != 0 || length > begin)) {
                result.Add(str.CreateDerived().Append(str, begin, length - begin));
            }

            if (limit == 0) {
                RemoveTrailingEmptyItems(result);
            }

            return result;
        }

        private static RubyArray/*!*/ InternalSplit(MutableString/*!*/ str, MutableString separator, int limit) {
            RubyArray result;
            if (limit == 1) {
                // one field: the whole string, but as a fresh String
                result = new RubyArray(1);
                result.Add(str.CreateDerived().Append(str));
                return result;
            }

            if (separator == null || separator.StartsWith(' ') && separator.GetLength() == 1) {
                return WhitespaceSplit(str, limit);
            }

            if (separator.IsEmpty) {
                return CharacterSplit(str, limit);
            }

            return LiteralSplit(str, separator, limit);
        }

        /// <summary>
        /// Splits at every occurrence of <paramref name="separator"/>, taken as it is (MRI's
        /// SPLIT_TYPE_STRING). <paramref name="limit"/> is not 1.
        /// </summary>
        private static RubyArray/*!*/ LiteralSplit(MutableString/*!*/ str, MutableString/*!*/ separator, int limit) {
            RubyArray result;
            if (limit <= 0) {
                result = new RubyArray();
            } else {
                result = new RubyArray(limit + 1);
            }

            // TODO: invalid characters, k-coding?
            str.PrepareForCharacterRead();
            separator.PrepareForCharacterRead();
            str.RequireCompatibleEncoding(separator);

            int separatorLength = separator.GetCharCount();
            int i = 0;
            int next;
            while ((limit <= 0 || result.Count < limit - 1) && (next = str.IndexOf(separator, i)) != -1) {
                result.Add(str.CreateDerived().Append(str, i, next - i));
                i = next + separatorLength;
            }

            result.Add(str.CreateDerived().Append(str, i));

            if (limit == 0) {
                RemoveTrailingEmptyItems(result);
            }

            return result;
        }

        private static void RemoveTrailingEmptyItems(RubyArray/*!*/ array) {
            while (array.Count != 0 && ((MutableString)array[array.Count - 1]).IsEmpty) {
                array.RemoveAt(array.Count - 1);
            }
        }

        private static RubyArray/*!*/ CharacterSplit(MutableString/*!*/ str, int limit) {
            RubyArray result = new RubyArray();
            
            var charEnum = str.GetCharacters();
            int i = 0;
            while (limit <= 0 || result.Count < limit - 1) {
                if (!charEnum.MoveNext()) {
                    break;
                }

                result.Add(str.CreateDerived().Append(charEnum.Current));
                i++;
            }

            if (charEnum.HasMore || limit != 0) {
                result.Add(str.CreateDerived().AppendRemaining(charEnum));
            }
            
            return result;
        }

        public static RubyArray/*!*/ Split(ConversionStorage<MutableString>/*!*/ stringCast, MutableString/*!*/ self) {
            return Split(stringCast, self, (MutableString)null, 0);
        }

        public static RubyArray/*!*/ Split(ConversionStorage<MutableString>/*!*/ stringCast, MutableString/*!*/ self, 
            [DefaultProtocol]MutableString separator, [DefaultProtocol, Optional]int limit) {

            RequireValidEncoding(self);
            if (separator != null) {
                RequireValidEncoding(separator);
            }

            if (separator == null) {
                object defaultSeparator = stringCast.Context.StringSeparator;
                if (defaultSeparator != null) {
                    // Splitting on $; is deprecated, and MRI says so where the value is used
                    // rather than only where it was set.
                    stringCast.Context.ReportDeprecationWarning("$; is set to non-nil value");
                }

                RubyRegex regexSeparator = defaultSeparator as RubyRegex;
                if (regexSeparator != null) {
                    return Split(stringCast, self, regexSeparator, limit);
                }
                
                if (defaultSeparator != null) {
                    separator = Protocols.CastToString(stringCast, defaultSeparator);
                }
            }

            if (self.IsEmpty) {
                // If self is "", the result is always []. This is special cased because the code will
                // return [""].
                return new RubyArray();
            }

            return InternalSplit(self, separator, limit);            
        }

        public static RubyArray/*!*/ Split(ConversionStorage<MutableString>/*!*/ stringCast, MutableString/*!*/ self,
            [NotNull]RubyRegex/*!*/ regexp, [DefaultProtocol, Optional]int limit) {
            bool searched;
            MatchData lastMatch;
            return Split(self, regexp, limit, out searched, out lastMatch);
        }

        /// <summary>
        /// String#split with a Regexp. <paramref name="searched"/> tells whether MRI's rb_str_split_m
        /// searches with it, and so leaves $~ at <paramref name="lastMatch"/>: the match a limit
        /// stopped at, or nil after the search that found no more. It does not search for a limit of
        /// 1, nor for // (split into characters) and / / (split at a space, like " ").
        /// </summary>
        private static RubyArray/*!*/ Split(MutableString/*!*/ self, RubyRegex/*!*/ regexp, int limit, out bool searched,
            out MatchData lastMatch) {

            RequireValidEncoding(self);
            lastMatch = null;
            searched = limit != 1 && !regexp.IsEmpty && !(regexp.Pattern.Length == 1 && regexp.Pattern.GetChar(0) == ' ');

            if (self.IsEmpty) {
                // If self is "", the result is always []. This is special cased because the code will
                // return [""].
                return new RubyArray();
            }

            if (regexp.IsEmpty) {
                return InternalSplit(self, MutableString.FrozenEmpty, limit);
            }

            if (limit == 1) {
                // one field: the whole string, but as a fresh String
                RubyArray result = new RubyArray(1);
                result.Add(self.CreateDerived().Append(self));
                return result;
            }

            if (regexp.Pattern.Length == 1 && regexp.Pattern.GetChar(0) == ' ') {
                // MRI's rb_str_split_m splits at a Regexp whose source is a single space as at that
                // source taken literally (SPLIT_TYPE_STRING, not " "'s awk-style split), whatever its
                // options: / /x, whose pattern matches only the empty string, splits at each space.
                // The source is in the regexp's encoding (Regexp#source), which an encoding error names.
                MutableString source = MutableString.CreateAscii(" ");
                source.ForceEncoding(regexp.Encoding);
                return LiteralSplit(self, source, limit);
            }

            RubyArray fields = RegexSplit(self, regexp, limit, out lastMatch);
            if (limit == 0) {
                // suppress trailing empty fields
                while (fields.Count != 0 && ((MutableString)fields[fields.Count - 1]).Length == 0) {
                    fields.RemoveAt(fields.Count - 1);
                }
            }
            return fields;
        }

        /// <summary>
        /// MRI's rb_str_split_m for a Regexp separator, which .NET's Regex.Split does not agree
        /// with about an empty match: .NET cuts at every one of them, so "hi mom".split(/\s*/)
        /// came out as ["", "h", "i", "", "m", "o", "m"]. Ruby steps over an empty match that sits
        /// where the field starts and only cuts at the next one, giving ["h", "i", "m", "o", "m"].
        /// The captures of each match go into the result after the field it ended.
        /// </summary>
        private static RubyArray/*!*/ RegexSplit(MutableString/*!*/ self, RubyRegex/*!*/ regexp, int limit, out MatchData lastMatch) {
            // CLR indices throughout: they come from the matches and go straight back into slices.
            lastMatch = null;
            RubyArray result = new RubyArray();
            self.PrepareForCharacterRead();
            int length = self.GetCharCount();
            int searchFrom = 0;
            int fieldStart = 0;
            bool steppedOverEmptyMatch = false;
            int fieldCount = 1;

            while (searchFrom <= length) {
                int matchFrom = searchFrom;
                MatchData match = regexp.Match(self, searchFrom, false);
                if (match == null) {
                    break;
                }

                int matchStart = match.GetGroupStart(0);
                int matchEnd = match.GetGroupEnd(0);

                if (matchStart == searchFrom && matchStart == matchEnd) {
                    if (length == 0) {
                        result.Add(self.CreateDerived());
                        break;
                    }
                    if (!steppedOverEmptyMatch) {
                        // Nothing to cut here: move on a character - a whole surrogate pair if
                        // it is one - and see whether the pattern still matches emptily there.
                        searchFrom = self.NextCharacterClrIndex(searchFrom);
                        steppedOverEmptyMatch = true;
                        continue;
                    }
                    result.Add(self.GetSlice(fieldStart, searchFrom - fieldStart));
                    fieldStart = searchFrom;
                } else {
                    result.Add(self.GetSlice(fieldStart, matchStart - fieldStart));
                    fieldStart = searchFrom = matchEnd;
                }
                steppedOverEmptyMatch = false;

                // A group that matched nothing still contributes an empty field; one that never
                // took part in the match - the other side of an alternation - contributes nothing.
                for (int i = 1; i < match.GroupCount; i++) {
                    if (match.GroupSuccess(i)) {
                        result.Add(match.GetGroupValue(i));
                    }
                }

                if (limit > 0 && limit <= ++fieldCount) {
                    // $~ is the match the limit stopped at, over a snapshot of the string as it is now
                    lastMatch = regexp.Match(self, matchFrom, true);
                    break;
                }
            }

            if (length > 0 && (limit != 0 || length > fieldStart)) {
                result.Add(self.GetSlice(fieldStart, length - fieldStart));
            }

            return result;
        }

        // Ruby 2.6: #split yields each field to a block and answers self instead of
        // building the array. The three splitting overloads above stay the plain
        // array-producing versions and are what the CLR String extension calls.
        [RubyMethod("split")]
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object Split(ConversionStorage<MutableString>/*!*/ stringCast, BlockParam block, MutableString/*!*/ self) {
            // (not a tail call, which optimized code made of it, taking this frame with it: see RangeOps.Each)
            object kept = YieldSplit(block, self, Split(stringCast, self));
            GC.KeepAlive(stringCast);
            return kept;
        }

        [RubyMethod("split")]
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object Split(ConversionStorage<MutableString>/*!*/ stringCast, ConversionStorage<MutableString>/*!*/ stringTryCast,
            BlockParam block, MutableString/*!*/ self, object separator, [DefaultProtocol, Optional]int limit) {
            // MRI's get_pat_quoted: a String, something with #to_str, or nil for $; - anything else
            // was meant to be a Regexp.
            MutableString strSeparator = null;
            if (separator != null) {
                strSeparator = separator as MutableString ?? Protocols.TryCastToString(stringTryCast, separator) ??
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateUnexpectedTypeError(stringCast.Context, separator, "Regexp"));
            }
            return YieldSplit(block, self, Split(stringCast, self, strSeparator, limit));
        }

        [RubyMethod("split")]
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object Split(RubyScope/*!*/ scope, BlockParam block, MutableString/*!*/ self,
            [NotNull]RubyRegex/*!*/ regexp, [DefaultProtocol, Optional]int limit) {
            bool searched;
            MatchData lastMatch;
            RubyArray fields = Split(self, regexp, limit, out searched, out lastMatch);
            if (searched) {
                // as MRI's rb_reg_search leaves it: nil after the search that found no more
                scope.GetInnerMostClosureScope().CurrentMatch = lastMatch;
            }
            // (not a tail call, which optimized code made of it, taking this frame with it: see RangeOps.Each)
            object kept = YieldSplit(block, self, fields);
            GC.KeepAlive(scope);
            return kept;
        }

        private static object YieldSplit(BlockParam block, MutableString/*!*/ self, RubyArray/*!*/ fields) {
            if (block == null) {
                return fields;
            }

            // MRI's str_mod_check after each yield: the block must not change the receiver's
            // buffer or length ("string modified"). A same-length rewrite keeps MRI's buffer and
            // goes unnoticed there, so only the length is compared.
            int length = self.GetByteCount();
            foreach (object field in fields) {
                object blockResult;
                if (block.Yield(field, out blockResult)) {
                    return blockResult;
                }
                if (self.GetByteCount() != length) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateRuntimeError("string modified"));
                }
            }

            return self;
        }

        #endregion


        #region strip, strip!, lstrip, lstrip!, rstrip, rstrip!

        [RubyMethod("strip")]
        public static MutableString/*!*/ Strip(RubyContext/*!*/ context, MutableString/*!*/ self) {
            return Strip(self, true, true);
        }

        [RubyMethod("lstrip")]
        public static MutableString/*!*/ StripLeft(RubyContext/*!*/ context, MutableString/*!*/ self) {
            return Strip(self, true, false);
        }

        [RubyMethod("rstrip")]
        public static MutableString/*!*/ StripRight(RubyContext/*!*/ context, MutableString/*!*/ self) {
            return Strip(self, false, true);
        }

        [RubyMethod("strip!")]
        public static MutableString StripInPlace(RubyContext/*!*/ context, MutableString/*!*/ self) {
            return StripInPlace(self, true, true);
        }

        [RubyMethod("lstrip!")]
        public static MutableString StripLeftInPlace(RubyContext/*!*/ context, MutableString/*!*/ self) {
            return StripInPlace(self, true, false);
        }

        [RubyMethod("rstrip!")]
        public static MutableString StripRightInPlace(RubyContext/*!*/ context, MutableString/*!*/ self) {
            return StripInPlace(self, false, true);
        }
        
        private static MutableString/*!*/ Strip(MutableString/*!*/ str, bool trimLeft, bool trimRight) {
            RequireStrippable(str, trimLeft, trimRight);
            int left, right;
            GetTrimRange(str, trimLeft, trimRight, out left, out right);
            return str.GetSlice(left, right - left);
        }

        public static MutableString StripInPlace(MutableString/*!*/ self, bool trimLeft, bool trimRight) {
            // MRI checks frozen-ness before it works out whether there is anything to trim.
            self.RequireNotFrozen();
            RequireStrippable(self, trimLeft, trimRight);

            int left, right;
            GetTrimRange(self, trimLeft, trimRight, out left, out right);
            int remaining = right - left;

            // nothing to trim:
            if (remaining == self.Length) {
                return null;
            }

            if (remaining == 0) {
                // all whitespace
                self.Clear();
            } else {
                self.Trim(left, remaining);
            }
            return self;
        }

        /// <summary>
        /// Stripping has to read characters, so a broken byte sequence stops it. MRI reports
        /// that as ArgumentError from the left-hand scan and Encoding::CompatibilityError from
        /// the right-hand one - #lstrip and #rstrip really do raise different classes.
        /// </summary>
        // MRI's lstrip_offset reads characters from the left only as far as the whitespace goes, and an
        // invalid one among them is an ArgumentError; rstrip_offset refuses a dummy encoding and any
        // string with an invalid byte in it, with Encoding::CompatibilityError. #strip does the left first.
        private static void RequireStrippable(MutableString/*!*/ str, bool trimLeft, bool trimRight) {
            if (trimRight && str.Encoding.IsDummy) {
                throw new EncodingCompatibilityError(
                    String.Format("incompatible encoding with this operation: {0}", str.Encoding.Name)
                );
            }
            if (!str.ContainsInvalidCharacters()) {
                return;
            }
            if (trimLeft) {
                var characters = str.GetCharacters();
                while (characters.MoveNext()) {
                    if (!characters.Current.IsValid) {
                        throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("invalid byte sequence in {0}", str.Encoding.Name));
                    }
                    int c = characters.Current.Codepoint;
                    if (c >= 0x80 || !IsStrippedCharacter((char)c)) {
                        break;
                    }
                }
            }
            if (trimRight) {
                throw new EncodingCompatibilityError(
                    String.Format("invalid byte sequence in {0}", str.Encoding.Name)
                );
            }
        }

        // MRI strips ASCII whitespace and NUL, on both sides; it does not strip the
        // non-ASCII characters that Char.IsWhiteSpace also reports (U+00A0 and friends).
        private static bool IsStrippedCharacter(char c) {
            return c == ' ' || (c >= '\t' && c <= '\r') || c == '\0';
        }

        private static void GetTrimRange(MutableString/*!*/ str, bool left, bool right, out int leftIndex, out int rightIndex) {
            // Length and GetChar have to agree on the representation: a string held as bytes would
            // give its byte count and then be indexed by character.
            str.PrepareForCharacterRead();
            GetTrimRange(
                str.Length,
                !left ? (Func<int, bool>)null : (i) => IsStrippedCharacter(str.GetChar(i)),
                !right ? (Func<int, bool>)null : (i) => IsStrippedCharacter(str.GetChar(i)),
                out leftIndex, 
                out rightIndex
            );
        }

        // Returns indices of the first non-whitespace character (from left and from right).
        // ensures (leftIndex == rightIndex) ==> all characters are whitespace
        // leftIndex == 0, rightIndex == length if there is no whitespace to be trimmed.
        internal static void GetTrimRange(int length, Func<int, bool> trimLeft, Func<int, bool> trimRight, out int leftIndex, out int rightIndex) {
            int i;
            if (trimLeft != null) {
                i = 0;
                while (i < length) {
                    if (!trimLeft(i)) {
                        break;
                    }
                    i++;
                }
            } else {
                i = 0;
            }

            int j;
            if (trimRight != null) {
                j = length - 1;
                // we need to compare i-th character again as it could be treated as right whitespace but not as left whitespace:
                while (j >= i) {
                    if (!trimRight(j)) {
                        break;
                    }
                    j--;
                }

                // should point right after the non-whitespace character:
                j++;
            } else {
                j = length;
            }

            leftIndex = i;
            rightIndex = j;

            Debug.Assert(leftIndex >= 0 && leftIndex <= length);
            Debug.Assert(rightIndex >= 0 && rightIndex <= length);
        }

        #endregion


        #region squeeze, squeeze!

        [RubyMethod("squeeze")]
        public static MutableString/*!*/ Squeeze(RubyContext/*!*/ context, MutableString/*!*/ self, 
            [DefaultProtocol, NotNullItems]params MutableString/*!*/[]/*!*/ args) {
            return SqueezeCore(self, args, false) ?? self.CloneDerived();
        }

        [RubyMethod("squeeze!")]
        public static MutableString/*!*/ SqueezeInPlace(RubyContext/*!*/ context, MutableString/*!*/ self,
            [DefaultProtocol, NotNullItems]params MutableString/*!*/[]/*!*/ args) {
            return SqueezeCore(self, args, true);
        }

        /// <summary>
        /// The squeezed string - a new one, or <paramref name="str"/> itself when
        /// <paramref name="inPlace"/> - or null when no character is squeezed out. MRI's
        /// rb_str_squeeze_bang sets up the character sets, then refuses a frozen receiver (even
        /// one with nothing to squeeze), then reads the characters.
        /// </summary>
        private static MutableString SqueezeCore(MutableString/*!*/ str, MutableString[]/*!*/ ranges, bool inPlace) {
            Assert.NotNull(str, ranges);

            // the characters to be squeezed (the same sets as #count's), or all of them
            CharacterSelectorSet map = null;
            if (ranges.Length > 0) {
                map = CharacterSelectorSet.Parse(str, ranges);
            }
            if (inPlace) {
                str.RequireNotFrozen();
            }
            RequireValidEncoding(str);
            str.PrepareForCharacterRead();

            MutableString squeezed;
            if (str.HasSurrogatePairs()) {
                // by code point: a pair is one character
                squeezed = str.CreateDerived();
                int previous = -1;
                bool changed = false;
                for (int i = 0; i < str.Length; ) {
                    int start = i;
                    int c = CodePointAt(str, ref i);
                    if (c == previous && (map == null || map.Contains(c))) {
                        changed = true;
                        continue;
                    }
                    squeezed.Append(str, start, i - start);
                    previous = c;
                }
                if (!changed) {
                    return null;
                }
            } else {
                // the characters read in place: one is dropped when it repeats the one before it
                // (and is in the sets)
                ReadOnlySpan<char> chars;
                ReadOnlySpan<byte> bytes;
                if (str.GetCharacterData(out chars, out bytes)) {
                    int first = FirstSqueezed(chars, map);
                    if (first < 0) {
                        return null;
                    }
                    char[] kept = new char[chars.Length];
                    int count = CopySqueezed(chars, first, map, kept);
                    squeezed = str.CreateDerived(kept, count);
                } else {
                    int first = FirstSqueezed(bytes, map);
                    if (first < 0) {
                        return null;
                    }
                    byte[] kept = new byte[bytes.Length];
                    int count = CopySqueezed(bytes, first, map, kept);
                    squeezed = str.CreateDerived(kept, count);
                }
            }

            if (!inPlace) {
                return squeezed;
            }
            str.Clear();
            str.Append(squeezed);
            return str;
        }

        /// <summary>
        /// Copies <paramref name="chars"/> to <paramref name="kept"/> (at least as long) less each
        /// character that repeats the one before it and is selected (all are when
        /// <paramref name="map"/> is null); <paramref name="first"/> is the first one dropped.
        /// Answers how many are kept. Not inlined - see CharacterSelectorSet.Count.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int CopySqueezed(ReadOnlySpan<char> chars, int first, CharacterSelectorSet map, char[]/*!*/ kept) {
            Debug.Assert(first > 0 && kept.Length >= chars.Length);
            chars.Slice(0, first).CopyTo(kept);
            int count = first;
            ref char dst = ref MemoryMarshal.GetArrayDataReference(kept);
            char previous = chars[first - 1];
            // Each character is stored, then kept by moving past it unless it is dropped: no
            // branch to mispredict (count never passes i, so the store stays inside kept). A
            // repeat that is kept equals the one it repeats, so the one before the next is c.
            if (map == null) {
                for (int i = first; i < chars.Length; i++) {
                    char c = chars[i];
                    Unsafe.Add(ref dst, count) = c;
                    count += (c != previous) ? 1 : 0;
                    previous = c;
                }
            } else {
                for (int i = first; i < chars.Length; i++) {
                    char c = chars[i];
                    Unsafe.Add(ref dst, count) = c;
                    if (c == previous) {
                        count += 1 - map.Selected(c);
                    } else {
                        count++;
                    }
                    previous = c;
                }
            }
            return count;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int CopySqueezed(ReadOnlySpan<byte> bytes, int first, CharacterSelectorSet map, byte[]/*!*/ kept) {
            Debug.Assert(first > 0 && kept.Length >= bytes.Length);
            bytes.Slice(0, first).CopyTo(kept);
            int count = first;
            ref byte dst = ref MemoryMarshal.GetArrayDataReference(kept);
            byte previous = bytes[first - 1];
            if (map == null) {
                for (int i = first; i < bytes.Length; i++) {
                    byte b = bytes[i];
                    Unsafe.Add(ref dst, count) = b;
                    count += (b != previous) ? 1 : 0;
                    previous = b;
                }
            } else {
                for (int i = first; i < bytes.Length; i++) {
                    byte b = bytes[i];
                    Unsafe.Add(ref dst, count) = b;
                    if (b == previous) {
                        count += 1 - map.Selected(b);
                    } else {
                        count++;
                    }
                    previous = b;
                }
            }
            return count;
        }

        // The index of the first character squeezed out, or -1 when there is none.
        [MethodImpl(MethodImplOptions.NoInlining)] // see CharacterSelectorSet.Count
        private static int FirstSqueezed(ReadOnlySpan<char> chars, CharacterSelectorSet map) {
            for (int i = 1; i < chars.Length; i++) {
                if (chars[i] == chars[i - 1] && (map == null || map.Contains(chars[i]))) {
                    return i;
                }
            }
            return -1;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int FirstSqueezed(ReadOnlySpan<byte> bytes, CharacterSelectorSet map) {
            for (int i = 1; i < bytes.Length; i++) {
                if (bytes[i] == bytes[i - 1] && (map == null || map.Contains(bytes[i]))) {
                    return i;
                }
            }
            return -1;
        }

        #endregion


        #region to_i, hex, oct

        [RubyMethod("to_i")]
        public static object/*!*/ ToInteger(MutableString/*!*/ self, [DefaultProtocol, DefaultParameterValue(10)]int @base) {
            if (@base >= 0) {
                RequireAsciiCompatibleDigits(self);
            }
            return ClrString.ToInteger(self.ConvertToString(), @base);
        }

        [RubyMethod("hex")]
        public static object/*!*/ ToIntegerHex(MutableString/*!*/ self) {
            RequireAsciiCompatibleDigits(self);
            return ClrString.ToIntegerHex(self.ConvertToString());
        }

        [RubyMethod("oct")]
        public static object/*!*/ ToIntegerOctal(MutableString/*!*/ self) {
            RequireAsciiCompatibleDigits(self);
            return ClrString.ToIntegerOctal(self.ConvertToString());
        }

        // MRI's rb_str_to_inum reads the digits as ASCII bytes and refuses an encoding that does not
        // write them so (rb_must_asciicompat): "0".encode("UTF-32LE").to_i is an error, not 0.
        private static void RequireAsciiCompatibleDigits(MutableString/*!*/ self) {
            RubyEncoding encoding = self.Encoding;
            if (!encoding.IsAsciiIdentity || encoding.IsDummy) {
                throw new EncodingCompatibilityError(String.Format("ASCII incompatible encoding: {0}", encoding.Name));
            }
        }

        #endregion

        #region to_c, to_f, to_s, to_str, to_clr_string, to_sym, intern

        /// <summary>
        /// MRI's string_to_c: the leading part that reads as a complex number, (0+0i) when none does. The scan is
        /// C# (RubyComplex.Scan); a number with parts that are not plain Integers - a Float, a Rational, a polar
        /// form - and a string of another encoding go to complex.rb's Complex.__parse_string__, as every call did.
        /// </summary>
        [RubyMethod("to_c")]
        public static object ToComplex(CallSiteStorage<Func<CallSite, object, object, object, object>>/*!*/ parseStorage,
            MutableString/*!*/ self) {
            var context = parseStorage.Context;
            RubyClass complex = context.GetClass(typeof(RubyComplex));
            if (self.Encoding.IsAsciiIdentity) {
                RubyArray scan = RubyComplex.Scan(complex, self, false);
                if (scan.Count == 2) {
                    return scan[1];
                }
            }
            var site = parseStorage.GetCallSite("__parse_string__", 2);
            return site.Target(site, complex, self, false);
        }

        [RubyMethod("to_f")]
        public static double ToDouble(RubyContext/*!*/ context, MutableString/*!*/ self) {
            if (!self.Encoding.IsAsciiIdentity) {
                throw new EncodingCompatibilityError(
                    String.Format("ASCII incompatible encoding: {0}", self.Encoding.Name)
                );
            }
            return ClrString.ToDouble(context, self.ConvertToString());
        }

        [RubyMethod("to_s")]
        [RubyMethod("to_str")]
        public static MutableString/*!*/ ToS(MutableString/*!*/ self) {
            return self.GetType() == typeof(MutableString) ? self : MutableString.Create(self);
        }

        [RubyMethod("to_clr_string")]
        public static string/*!*/ ToClrString(MutableString/*!*/ str) {
            return str.ConvertToString();
        }

        
        [RubyMethod("to_sym")]
        [RubyMethod("intern")]
        public static RubySymbol/*!*/ ToSymbol(RubyContext/*!*/ context, MutableString/*!*/ self) {
            // A symbol is read as characters, so bytes that are not valid in the string's own
            // encoding cannot name one. Only where an ASCII byte means itself, though: a string
            // of UTF-16 is not read that way and MRI takes it as it is.
            if (self.Encoding.IsAsciiIdentity && self.ContainsInvalidCharacters()) {
                throw new EncodingError(RubyExceptions.FormatMessage("invalid symbol in encoding {0} :{1}",
                    self.Encoding.Name, Inspect(context, self).ToString()));
            }

            return context.CreateSymbol(self);
        }

        #endregion


        #region upto

        [RubyMethod("upto")]
        public static Enumerator/*!*/ UpTo(RangeOps.EachStorage/*!*/ storage, MutableString/*!*/ self, [DefaultProtocol, NotNull]MutableString/*!*/ endString) {
            return new Enumerator(self, "upto", endString);
        }

        [RubyMethod("upto")]
        public static object UpTo(RangeOps.EachStorage/*!*/ storage, [NotNull]BlockParam/*!*/ block, MutableString/*!*/ self, [DefaultProtocol, NotNull]MutableString/*!*/ endString) {
            var range = new Range(self, endString, false);
            object result = RangeOps.Each(storage, block, range);
            // Each answers the range it walked once the block has run to the end; anything
            // else is what a break or a return inside the block produced, and discarding it
            // - as this used to - swallowed the jump entirely.
            return ReferenceEquals(result, range) ? (object)self : result;
        }

        #endregion


        #region replace, reverse, reverse!

        [RubyMethod("replace")]
        public static MutableString/*!*/ Replace(ConversionStorage<MutableString>/*!*/ stringCast, MutableString/*!*/ self, object other) {
            // rb_str_replace checks the receiver before it converts the argument, so a frozen
            // string raises FrozenError even for an argument that is not a String.
            self.RequireNotFrozen();
            var str = other as MutableString ?? Protocols.CastToString(stringCast, other);
            if (ReferenceEquals(self, str)) {
                return self;
            }

            return self.Replace(str);
        }

        public static MutableString/*!*/ Replace(MutableString/*!*/ self, [NotNull]MutableString/*!*/ other) {
            self.RequireNotFrozen();
            return ReferenceEquals(self, other) ? self : self.Replace(other);
        }

        [RubyMethod("reverse")]
        public static MutableString/*!*/ GetReversed(MutableString/*!*/ self) {
            return self.CloneDerived().Reverse();
        }

        [RubyMethod("reverse!")]
        public static MutableString/*!*/ Reverse(MutableString/*!*/ self) {
            self.RequireNotFrozen();
            
            if (self.IsEmpty) {
                return self;
            }
            
            // TODO: MRI 1.9: allows invalid characters
            return self.Reverse();
        }

        #endregion


        #region tr, tr_s

        internal static MutableString/*!*/ Translate(MutableString/*!*/ src, MutableString/*!*/ from, MutableString/*!*/ to, 
            bool inplace, bool squeeze, out bool anyCharacterMaps) {
            Assert.NotNull(src, from, to);

            // MRI checks the receiver before looking at the character sets, so even
            // "\xFF".tr("", "") is an ArgumentError - but an empty receiver is not looked at, nor
            // are the sets then.
            if (src.IsEmpty) {
                anyCharacterMaps = false;
                return inplace ? src : src.CloneDerived();
            }

            // MRI's tr_trans: the result is in the encoding the receiver shares with both character
            // sets, and an incompatible pair raises. It differs from the receiver's own only when the
            // receiver is ASCII-only, whose characters read the same in either. (The empty result
            // built here used to be checked against `to' instead, which passed anything, and the
            // characters went in encoded in the receiver's encoding: "ab".b.tr("a", "\u00e9") was
            // "\xE9b".)
            RubyEncoding e1 = src.RequireCompatibleEncoding(from);
            RubyEncoding e2 = src.RequireCompatibleEncoding(to);
            RubyEncoding encoding = (e1 == e2) ? e1 : from.RequireCompatibleEncoding(to);
            RubyEncoding originalEncoding = src.Encoding;

            // tr_trans settles the encodings (rb_enc_check) before it reads anything: an
            // incompatible set is an Encoding::CompatibilityError even when it, or the receiver,
            // is also broken, or the from-set is empty
            RequireValidEncoding(src);
            if (from.IsEmpty) {
                anyCharacterMaps = false;
                return inplace ? src : src.CloneDerived();
            }
            RequireValidEncoding(from);
            RequireValidEncoding(to);

            // One ASCII character for another, as s.tr("-", "_") is: a copy with the one replaced,
            // which .NET does many characters at a time, instead of a map of the two sets and a
            // lookup and two virtual calls per character (800 ns for a 63 character line against
            // CRuby's 240: Util/bench/strsearch2-shapes.rb tr1_a). A set of one character is that
            // character ("^" and "-" too), and an ASCII one maps nothing else in any encoding that
            // reads ASCII as itself; the receiver is read as characters, as below.
            if (FastSearchEnabled && !inplace && !squeeze && encoding == originalEncoding && originalEncoding.IsAsciiIdentity &&
                from.GetCharCount() == 1 && to.GetCharCount() == 1 && from.IsAscii() && to.IsAscii()) {
                int f = from.GetChar(0), t = to.GetChar(0);
                src.PrepareForCharacterRead();
                ReadOnlySpan<char> chars;
                ReadOnlySpan<byte> bytes;
                if (src.GetCharacterData(out chars, out bytes)) {
                    anyCharacterMaps = chars.Contains((char)f);
                    char[] replaced = new char[chars.Length];
                    chars.Replace(replaced, (char)f, (char)t);
                    return src.CreateDerived(replaced, replaced.Length);
                } else {
                    anyCharacterMaps = bytes.Contains((byte)f);
                    byte[] replaced = new byte[bytes.Length];
                    bytes.Replace(replaced, (byte)f, (byte)t);
                    return src.CreateDerived(replaced, replaced.Length);
                }
            }

            MutableString dst;
            if (inplace) {
                dst = src;
            } else {
                dst = src.CreateDerived();
            }
            if (dst.Encoding != encoding) {
                dst.ForceEncoding(encoding);
            }

            from.PrepareForCharacterRead();
            to.PrepareForCharacterRead();

            src.PrepareForCharacterRead();
            if (src.HasSurrogatePairs() || from.HasSurrogatePairs() || to.HasSurrogatePairs()) {
                // CharacterMap maps single CLR chars; a pair anywhere takes the code point path.
                MutableString translated = TranslateCodePoints(src, from, to, encoding, squeeze, out anyCharacterMaps);
                if (inplace) {
                    if (anyCharacterMaps) {
                        src.Clear();
                        src.Append(translated);
                    }
                    return KeepEncodingIfUnchanged(src, originalEncoding, anyCharacterMaps);
                }
                return KeepEncodingIfUnchanged(translated, originalEncoding, anyCharacterMaps);
            }

            CharacterMap map = CharacterMap.Create(from, to);

            if (to.IsEmpty) {
                anyCharacterMaps = MutableString.TranslateRemove(src, dst, map);
            } else if (squeeze) {
                anyCharacterMaps = MutableString.TranslateSqueeze(src, dst, map);
            } else {
                anyCharacterMaps = MutableString.Translate(src, dst, map);
            }

            return KeepEncodingIfUnchanged(dst, originalEncoding, anyCharacterMaps);
        }

        // MRI gives the result the shared encoding only when a character was translated; an
        // unchanged copy - or receiver, for tr! - keeps its own. It is ASCII-only whenever the two
        // differ, so this changes no character.
        private static MutableString/*!*/ KeepEncodingIfUnchanged(MutableString/*!*/ result, RubyEncoding/*!*/ originalEncoding,
            bool anyCharacterMaps) {
            if (!anyCharacterMaps && result.Encoding != originalEncoding) {
                result.ForceEncoding(originalEncoding);
            }
            return result;
        }

        /// <summary>The code point at CLR index <paramref name="i"/>, which it moves past it.</summary>
        private static int CodePointAt(MutableString/*!*/ str, ref int i) {
            char c = str.GetChar(i++);
            if (Char.IsHighSurrogate(c) && i < str.Length) {
                char low = str.GetChar(i);
                if (Char.IsLowSurrogate(low)) {
                    i++;
                    return Char.ConvertToUtf32(c, low);
                }
            }
            return c;
        }

        private static void AppendCodePoint(MutableString/*!*/ str, int c) {
            if (c >= 0x10000) {
                str.Append(Char.ConvertFromUtf32(c));
            } else {
                str.Append((char)c);
            }
        }

        /// <summary>
        /// A tr operand as the ordered code point ranges it spells (low, high, low, high, ...),
        /// by MRI's trnext rules - the ones CharacterSelector.Parse follows.
        /// </summary>
        private static List<int>/*!*/ ParseTrOperand(MutableString/*!*/ spec, bool allowNegation, out bool negated) {
            spec.PrepareForCharacterRead();
            int length = spec.Length;
            int position = 0;
            negated = allowNegation && length > 1 && spec.GetChar(0) == '^';
            if (negated) {
                position = 1;
            }
            var result = new List<int>();
            while (position < length) {
                if (spec.GetChar(position) == '\\' && position < length - 1) {
                    position++;
                }
                int first = CodePointAt(spec, ref position);
                if (position < length - 1 && spec.GetChar(position) == '-') {
                    position++;
                    int last = CodePointAt(spec, ref position);
                    if (first > last) {
                        throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("invalid range in string transliteration"));
                    }
                    result.Add(first);
                    result.Add(last);
                } else {
                    result.Add(first);
                    result.Add(first);
                }
            }
            return result;
        }

        /// <summary>#tr and #tr_s by code point, for strings with characters above U+FFFF.</summary>
        private static MutableString/*!*/ TranslateCodePoints(MutableString/*!*/ src, MutableString/*!*/ from, MutableString/*!*/ to,
            RubyEncoding/*!*/ encoding, bool squeeze, out bool anyCharacterMaps) {

            bool negated, ignored;
            List<int> fromRanges = ParseTrOperand(from, true, out negated);
            List<int> toRanges = ParseTrOperand(to, false, out ignored);
            int last = toRanges.Count > 0 ? toRanges[toRanges.Count - 1] : -1;
            bool delete = to.IsEmpty;

            var result = src.CreateDerived();
            if (result.Encoding != encoding) {
                result.ForceEncoding(encoding);
            }
            anyCharacterMaps = false;
            int previous = -1;
            for (int i = 0; i < src.Length; ) {
                int start = i;
                int c = CodePointAt(src, ref i);

                // position of c in the from sequence; a character listed twice maps as its last listing
                int position = -1;
                int offset = 0;
                for (int r = 0; r < fromRanges.Count; r += 2) {
                    if (c >= fromRanges[r] && c <= fromRanges[r + 1]) {
                        position = offset + (c - fromRanges[r]);
                    }
                    offset += fromRanges[r + 1] - fromRanges[r] + 1;
                }

                int image;
                if (negated) {
                    image = (position < 0) ? last : -1;
                } else if (position >= 0) {
                    image = last;
                    int at = 0;
                    for (int r = 0; r < toRanges.Count; r += 2) {
                        int size = toRanges[r + 1] - toRanges[r] + 1;
                        if (position < at + size) {
                            image = toRanges[r] + (position - at);
                            break;
                        }
                        at += size;
                    }
                } else {
                    image = -1;
                }

                if (image < 0 && !(delete && (negated ? position < 0 : position >= 0))) {
                    result.Append(src, start, i - start);
                    previous = -1;
                    continue;
                }

                anyCharacterMaps = true;
                if (delete) {
                    continue;
                }
                if (squeeze && image == previous) {
                    continue;
                }
                AppendCodePoint(result, image);
                previous = image;
            }
            return result;
        }

        // encoding aware, TODO: KCODE
        [RubyMethod("tr")]
        public static MutableString/*!*/ GetTranslated(MutableString/*!*/ self,
            [DefaultProtocol, NotNull]MutableString/*!*/ from, [DefaultProtocol, NotNull]MutableString/*!*/ to) {
            bool _;
            return Translate(self, from, to, false, false, out _);
        }

        // encoding aware, TODO: KCODE
        // MRI's tr_trans: an empty string is nil, frozen or not; then the encodings of the two sets are checked against the
        // string's, and only then is the string required to be modifiable. True for the empty string.
        private static bool RequireTranslatable(MutableString/*!*/ self, MutableString/*!*/ from, MutableString/*!*/ to) {
            if (self.IsEmpty) {
                return true;
            }
            self.RequireCompatibleEncoding(from);
            self.RequireCompatibleEncoding(to);
            self.RequireNotFrozen();
            return false;
        }

        [RubyMethod("tr!")]
        public static MutableString Translate(MutableString/*!*/ self,
            [DefaultProtocol, NotNull]MutableString/*!*/ from, [DefaultProtocol, NotNull]MutableString/*!*/ to) {

            bool anyCharacterMaps;
            if (RequireTranslatable(self, from, to)) {
                return null;
            }
            Translate(self, from, to, true, false, out anyCharacterMaps);
            return anyCharacterMaps ? self : null;
        }

        // encoding aware, TODO: KCODE
        [RubyMethod("tr_s")]
        public static MutableString/*!*/ TrSqueeze(MutableString/*!*/ self,
            [DefaultProtocol, NotNull]MutableString/*!*/ from, [DefaultProtocol, NotNull]MutableString/*!*/ to) {
            bool _;
            return Translate(self, from, to, false, true, out _);
        }

        // encoding aware, TODO: KCODE
        [RubyMethod("tr_s!")]
        public static MutableString TrSqueezeInPlace(MutableString/*!*/ self,
            [DefaultProtocol, NotNull]MutableString/*!*/ from, [DefaultProtocol, NotNull]MutableString/*!*/ to) {

            bool anyCharacterMaps;
            if (RequireTranslatable(self, from, to)) {
                return null;
            }
            Translate(self, from, to, true, true, out anyCharacterMaps);
            return anyCharacterMaps ? self : null;
        }

        #endregion

        
        #region ljust

        [RubyMethod("ljust")]
        public static MutableString/*!*/ LeftJustify(MutableString/*!*/ self, [DefaultProtocol]int width) {
            // TODO: is this correct? Is it just a space or is this some configurable whitespace thing?
            return LeftJustify(self, width, _DefaultPadding);
        }

        [RubyMethod("ljust")]
        public static MutableString/*!*/ LeftJustify(MutableString/*!*/ self, 
            [DefaultProtocol]int width, [DefaultProtocol, NotNull]MutableString/*!*/ padding) {

            // Characters, not bytes: MutableString.Length is the content's own count, which for a
            // string held as bytes is its bytesize. "  ü-umlaut  ".ljust(13) is 13 bytes but 12
            // characters, so measuring in bytes left it unpadded - the width of every non-ASCII
            // cell terminal-table draws came out one short.
            int count = JustifyCount(self, width, padding);
            if (count <= 0) {
                return self.CloneDerived();
            }
            if (padding == _DefaultPadding && !self.Encoding.IsAsciiIdentity) {
                return PadWithSpaceBytes(self, 0, count);
            }

            MutableString result = self.CloneDerived();
            AppendPadding(result, padding, count);
            return result;
        }

        #endregion

        #region rjust

        [RubyMethod("rjust")]
        public static MutableString/*!*/ RightJustify(MutableString/*!*/ self, [DefaultProtocol]int width) {
            // TODO: is this correct? Is it just a space or is this some configurable whitespace thing?
            return RightJustify(self, width, _DefaultPadding);
        }

        [RubyMethod("rjust")]
        public static MutableString/*!*/ RightJustify(MutableString/*!*/ self, 
            [DefaultProtocol]int width, [DefaultProtocol, NotNull]MutableString/*!*/ padding) {

            // Characters, not bytes - see #ljust.
            int count = JustifyCount(self, width, padding);
            if (count <= 0) {
                return self.CloneDerived();
            }
            if (padding == _DefaultPadding && !self.Encoding.IsAsciiIdentity) {
                return PadWithSpaceBytes(self, count, 0);
            }

            MutableString result = self.CreateDerived();
            AppendPadding(result, padding, count);
            result.Append(self);
            return result;
        }

        #endregion

        #region unpack

        /// <summary>
        /// The splice String#bytesplice (ruby4.rb) ends with, once it has checked its arguments, the
        /// character boundaries and the encodings: the bytes [index, index + length) replaced by
        /// <paramref name="piece"/>'s, in place, and the result tagged with <paramref name="encoding"/>.
        /// It used to rebuild the string from a dup, two slices and two concatenations, five copies of
        /// the whole receiver per call, which made an encoder splicing length prefixes into a growing
        /// buffer quadratic.
        /// </summary>
        [RubyMethod("__ir_bytesplice__", RubyMethodAttributes.PrivateInstance)]
        public static MutableString/*!*/ ByteSpliceInPlace(MutableString/*!*/ self, int index, int length,
            [NotNull]MutableString/*!*/ piece, [NotNull]RubyEncoding/*!*/ encoding) {

            // refused whatever is replaced, an empty range too, as rb_str_modify does
            self.RequireNotFrozen();
            // a copy first: the piece may be self
            byte[] bytes = piece.ToByteArray();
            self.SwitchToBytes();
            self.Remove(index, length);
            self.Insert(index, bytes);
            self.ForceEncoding(encoding);
            return self;
        }

        [RubyMethod("unpack")]
        public static object Unpack(ConversionStorage<int>/*!*/ fixnumCast, RubyContext/*!*/ context, [Optional]BlockParam block,
            MutableString/*!*/ self, [DefaultProtocol, NotNull]MutableString/*!*/ format,
            [Keywords, DefaultParameterValue(null), DefaultProtocol]IDictionary<object, object> options) {

            int offset = GetUnpackOffset(fixnumCast, context, self, options);
            if (block == null) {
                return RubyEncoder.Unpack(context, self, format, offset, false);
            }

            // MRI's pack_unpack_internal yields each value as it decodes it instead of collecting
            // them, and answers nil. Its UNPACK_PUSH raises "string modified" once the block has
            // changed the string's length (Bug #22315), and then "format string modified" once it
            // has changed the format's.
            int length = self.GetByteCount();
            int formatLength = format.GetByteCount();
            object blockResult = null;
            bool broke = false;
            RubyEncoder.Unpack(context, self, format, offset, false, false, value => {
                if (block.Yield(value, out blockResult)) {
                    broke = true;
                    return true;
                }
                if (self.GetByteCount() != length) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateRuntimeError("string modified"));
                }
                if (format.GetByteCount() != formatLength) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateRuntimeError("format string modified"));
                }
                return false;
            });
            return broke ? blockResult : null;
        }

        [RubyMethod("unpack1")]
        public static object Unpack1(ConversionStorage<int>/*!*/ fixnumCast, RubyContext/*!*/ context, MutableString/*!*/ self,
            [DefaultProtocol, NotNull]MutableString/*!*/ format,
            [Keywords, DefaultParameterValue(null), DefaultProtocol]IDictionary<object, object> options) {

            var result = RubyEncoder.Unpack(context, self, format, GetUnpackOffset(fixnumCast, context, self, options), true);
            return result.Count > 0 ? result[0] : null;
        }

        /// <summary>
        /// unpack(format, offset: n) - where in the receiver's *bytes* to start reading. MRI
        /// rejects a negative offset and one past the end, but allows exactly the end, where every
        /// directive yields nil.
        /// </summary>
        private static int GetUnpackOffset(ConversionStorage<int>/*!*/ fixnumCast, RubyContext/*!*/ context,
            MutableString/*!*/ self, IDictionary<object, object> options) {

            if (options == null || options.Count == 0) {
                return 0;
            }

            int offset = 0;
            object value;
            // `offset: i' alone, the call every unpack1-at-a-position makes: a lookup, not an enumerator
            if (options.Count == 1 && options.TryGetValue(context.CreateAsciiSymbol("offset"), out value)) {
                offset = Protocols.CastToFixnum(fixnumCast, value);
            } else foreach (var entry in options) {
                var key = entry.Key as RubySymbol;
                if (key == null || key.ToString() != "offset") {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("unknown keyword: {0}", context.Inspect(entry.Key)));
                }
                offset = Protocols.CastToFixnum(fixnumCast, entry.Value);
            }

            if (offset < 0) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("offset can't be negative"));
            }
            if (offset > self.GetByteCount()) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("offset outside of string"));
            }
            return offset;
        }


        #endregion

        #region sum

        /// <summary>
        /// The system's crypt(3). Both strings go to it as C strings, which is what settles the
        /// two error cases: a NUL in the receiver would silently shorten the password, so MRI
        /// refuses it, and a NUL in the salt merely ends the salt - leaving it too short, which
        /// is the error that gets reported.
        /// </summary>
        [RubyMethod("crypt")]
        public static MutableString/*!*/ Crypt(RubyContext/*!*/ context, MutableString/*!*/ self,
            [DefaultProtocol, NotNull]MutableString/*!*/ salt) {

            byte[] key = self.ToByteArray();
            if (Array.IndexOf(key, (byte)0) >= 0) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("string contains null byte"));
            }

            byte[] saltBytes = salt.ToByteArray();
            int saltLength = Array.IndexOf(saltBytes, (byte)0);
            if (saltLength < 0) {
                saltLength = saltBytes.Length;
            }
            if (saltLength < 2) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("salt too short (need >=2 bytes)"));
            }

            var keyArg = new byte[key.Length + 1];
            Buffer.BlockCopy(key, 0, keyArg, 0, key.Length);

            var saltArg = new byte[saltLength + 1];
            Buffer.BlockCopy(saltBytes, 0, saltArg, 0, saltLength);

            string hashed = Posix.Crypt(keyArg, saltArg);
            if (hashed == null) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateEINVAL());
            }
            var result = MutableString.CreateAscii(hashed);
            result.ForceEncoding(RubyEncoding.Binary);
            return result;
        }

        [RubyMethod("sum")]
        public static object GetChecksum(MutableString/*!*/ self, [DefaultProtocol, DefaultParameterValue(16)]int bitCount) {
            // The plain total of the bytes cannot overflow 64 bits (that would take 2^56 bytes),
            // and adding modulo 2^64 then masking gives the same low bits as masking each step,
            // so one pass with no overflow checks covers every bit count.
            // The bytes are read a chunk at a time: one GetByte call per byte cost more than the sum.
            const int ChunkSize = 8192;
            int length = self.GetByteCount();
            ulong sum = 0;
            for (int start = 0; start < length; start += ChunkSize) {
                byte[] chunk = self.GetBinarySlice(start, Math.Min(ChunkSize, length - start));
                for (int i = 0; i < chunk.Length; i++) {
                    sum += chunk[i];
                }
            }

            // An n of zero or less asks for no mask at all rather than for a mask of no bits, so
            // "xyz".sum(0) is the plain total of the bytes.
            if (bitCount > 0 && bitCount < 64) {
                sum &= (1UL << bitCount) - 1;
            }

            return (sum > Int32.MaxValue) ? (object)(BigInteger)sum : (object)(int)sum;
        }

        #endregion

        private static void RequireNoVersionChange(MutableString/*!*/ self, int changeCount) {
            if (self.ChangeCount != changeCount) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateRuntimeError("string modified"));
            }
        }
    }
}
