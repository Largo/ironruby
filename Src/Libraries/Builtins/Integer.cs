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
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using IronRuby.Compiler;
using IronRuby.Runtime;
using IronRuby.Runtime.Calls;
using IronRuby.Runtime.Osr;
using System.Numerics;
using Microsoft.Scripting.Runtime;
using Microsoft.Scripting.Utils;

namespace IronRuby.Builtins {

    // Ruby 2.4 unified Fixnum and Bignum into a single Integer and 3.2 removed both
    // constants, so this one class backs both CLR representations of an integer: it extends
    // System.Int32, and RubyContext additionally maps System.Numerics.BigInteger onto the
    // very same RubyClass.  The int-self and BigInteger-self operations are therefore
    // overloads of one Ruby method, which is why ClrInteger is a single trait type.
    [RubyClass("Integer", Extends = typeof(int), Inherits = typeof(Numeric))]
    // Precision is a Ruby 1.8 module that MRI removed in 1.9; Integer.ancestors matches
    // CRuby exactly without it.  Float still includes it, so the module itself stays.
    [Includes(typeof(ClrInteger), Copy = true)]
    [UndefineMethod("new", IsStatic = true)]
    public partial class Integer : Numeric {
        public Integer(RubyClass/*!*/ cls) 
            : base(cls) { 
        }

        #region hash

        /// <summary>
        /// Seeded per process, as in MRI (CVE-2011-4815).
        /// </summary>
        [RubyMethod("hash")]
        public static int Hash(int self) {
            return RubyUtils.GetFixnumHashCode(self);
        }

        [RubyMethod("hash")]
        public static int Hash(long self) {
            return RubyUtils.GetIntegerHashCode(self);
        }

        [RubyMethod("hash")]
        public static int Hash([NotNull]BigInteger/*!*/ self) {
            return RubyUtils.GetIntegerHashCode(self);
        }

        #endregion

        #region to_i, to_int, floor, ceil, round, truncate

        /// <summary>
        /// As self is already an Integer, just return self.
        /// </summary>
        [RubyMethod("to_i")]
        [RubyMethod("to_int")]
        [RubyMethod("floor")]
        [RubyMethod("ceil")]
        [RubyMethod("round")]
        [RubyMethod("truncate")]
        public static object ToInteger(object/*!*/ self) {
            return self;
        }

        // A Fixnum and an Integer ndigits: long arithmetic (NumericRounding.TryRoundFixnum).

        [RubyMethod("round")]
        public static object Round(int self, int ndigits) {
            object result;
            return NumericRounding.TryRoundFixnum(self, ndigits, NumericRounding.IntegerRounding.Round, NumericRounding.Half.Up, out result)
                ? result : NumericRounding.RoundInteger(new BigInteger(self), ndigits, NumericRounding.Half.Up);
        }

        [RubyMethod("floor")]
        public static object Floor(int self, int ndigits) {
            object result;
            return NumericRounding.TryRoundFixnum(self, ndigits, NumericRounding.IntegerRounding.Floor, NumericRounding.Half.Up, out result)
                ? result : NumericRounding.FloorInteger(new BigInteger(self), ndigits);
        }

        [RubyMethod("ceil")]
        public static object Ceil(int self, int ndigits) {
            object result;
            return NumericRounding.TryRoundFixnum(self, ndigits, NumericRounding.IntegerRounding.Ceil, NumericRounding.Half.Up, out result)
                ? result : NumericRounding.CeilInteger(new BigInteger(self), ndigits);
        }

        [RubyMethod("truncate")]
        public static object Truncate(int self, int ndigits) {
            object result;
            return NumericRounding.TryRoundFixnum(self, ndigits, NumericRounding.IntegerRounding.Truncate, NumericRounding.Half.Up, out result)
                ? result : NumericRounding.TruncateInteger(new BigInteger(self), ndigits);
        }

        /// <summary>
        /// Rounds self to a multiple of 10**(-ndigits). A non-negative ndigits returns self.
        /// Accepts the <c>half:</c> option (:up, :down or :even).
        /// </summary>
        [RubyMethod("round")]
        public static object Round(ConversionStorage<IntegerValue>/*!*/ integerCast, object/*!*/ self,
            object ndigits, [Keywords, Optional]object options) {

            var opts = options as IDictionary<object, object>;
            // round(ndigits, half: mode): the options only ever come as keywords
            if (options != Missing.Value && opts == null) {
                throw RubyOps.MakeWrongNumberOfArgumentsErrorN(2, "0..1");
            }
            if (opts == null && options == Missing.Value) {
                // round(half: :up) - the only argument is the options hash
                opts = ndigits as IDictionary<object, object>;
                if (opts != null) {
                    ndigits = Missing.Value;
                }
            }

            NumericRounding.Half half = NumericRounding.GetHalfOption(integerCast.Context, opts);
            int nd = (ndigits == Missing.Value) ? 0 : NumericRounding.GetNDigits(integerCast, ndigits);
            if (nd >= 0) {
                return self;
            }
            object fixnumResult;
            if (self is int && NumericRounding.TryRoundFixnum((int)self, nd, NumericRounding.IntegerRounding.Round, half, out fixnumResult)) {
                return fixnumResult;
            }
            // (not a tail call, which optimized code made of it, taking this frame with it: see RangeOps.Each)
            object kept = NumericRounding.RoundInteger(ToBigInteger(self), nd, half);
            GC.KeepAlive(integerCast);
            return kept;
        }

        /// <summary>Rounds self down to a multiple of 10**(-ndigits).</summary>
        [RubyMethod("floor")]
        public static object Floor(ConversionStorage<IntegerValue>/*!*/ integerCast, object/*!*/ self, object ndigits) {
            int nd = NumericRounding.GetNDigits(integerCast, ndigits);
            // (not a tail call, which optimized code made of it, taking this frame with it: see RangeOps.Each)
            object kept = (nd >= 0) ? self : NumericRounding.FloorInteger(ToBigInteger(self), nd);
            GC.KeepAlive(integerCast);
            return kept;
        }

        /// <summary>Rounds self up to a multiple of 10**(-ndigits).</summary>
        [RubyMethod("ceil")]
        public static object Ceil(ConversionStorage<IntegerValue>/*!*/ integerCast, object/*!*/ self, object ndigits) {
            int nd = NumericRounding.GetNDigits(integerCast, ndigits);
            // (not a tail call, which optimized code made of it, taking this frame with it: see RangeOps.Each)
            object kept = (nd >= 0) ? self : NumericRounding.CeilInteger(ToBigInteger(self), nd);
            GC.KeepAlive(integerCast);
            return kept;
        }

        /// <summary>Truncates self towards zero to a multiple of 10**(-ndigits).</summary>
        [RubyMethod("truncate")]
        public static object Truncate(ConversionStorage<IntegerValue>/*!*/ integerCast, object/*!*/ self, object ndigits) {
            int nd = NumericRounding.GetNDigits(integerCast, ndigits);
            // (not a tail call, which optimized code made of it, taking this frame with it: see RangeOps.Each)
            object kept = (nd >= 0) ? self : NumericRounding.TruncateInteger(ToBigInteger(self), nd);
            GC.KeepAlive(integerCast);
            return kept;
        }

        private static BigInteger ToBigInteger(object/*!*/ self) {
            if (self is int) {
                return new BigInteger((int)self);
            }
            if (self is long) {
                return new BigInteger((long)self);
            }
            if (self is BigInteger) {
                return (BigInteger)self;
            }
            throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("can't convert {0} into Integer", self == null ? "nil" : self.GetType().Name));
        }

        #endregion

        /// <summary>numeric_to_c: self + 0i (complex.rb's Numeric#to_c, for the commonest receivers).</summary>
        [RubyMethod("to_c")]
        public static RubyComplex/*!*/ ToComplex(RubyContext/*!*/ context, object/*!*/ self) {
            return new RubyComplex(context.GetClass(typeof(RubyComplex)), self, ScriptingRuntimeHelpers.Int32ToObject(0));
        }

        #region numerator/ord, denominator

        [RubyMethod("numerator")]
        [RubyMethod("ord")]
        public static object/*!*/ Numerator(object/*!*/ self) {
            return self;
        }

        [RubyMethod("denominator")]
        public static object/*!*/ Denominator(object/*!*/ self) {
            return ClrInteger.One;
        }

        #endregion

        #region chr

        /// <summary>
        /// MRI's int_chr. The receiver is first narrowed to an unsigned 32 bit code point;
        /// anything outside 0..0xffffffff is rejected here, and the message depends on whether
        /// the receiver was a Fixnum ("-1 out of char range") or a Bignum ("bignum out of char
        /// range") - which is why the parameter is an <see cref="IntegerValue"/> rather than an
        /// int: taking an int made every oversized receiver fail during argument conversion
        /// with "bignum too big to convert into Fixnum" instead.
        ///
        /// With no encoding argument a code point of 0xff or less is returned as that single
        /// raw byte - US-ASCII below 0x80, BINARY otherwise - no matter what
        /// Encoding.default_internal is. default_internal is only consulted above 0xff, and
        /// when it is nil that case is a RangeError.
        /// </summary>
        [RubyMethod("chr")]
        public static MutableString/*!*/ ToChr(ConversionStorage<MutableString>/*!*/ toStr, [DefaultProtocol]IntegerValue self,
            [Optional]object encoding) {

            BigInteger value = self.IsFixnum ? (BigInteger)self.Fixnum : self.Bignum;
            if (value.Sign < 0 || value > UInt32.MaxValue) {
                // "bignum" is what MRI calls a number that is no Fixnum there, one beyond 62 bits:
                // 2**32 is named.
                if (self.IsFixnum || value >= -(BigInteger.One << 62) && value < (BigInteger.One << 62)) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateRangeError("{0} out of char range", value));
                }
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateRangeError("bignum out of char range"));
            }
            uint codepoint = (uint)value;

            if (encoding == Missing.Value) {
                if (codepoint <= 0xff) {
                    return MutableString.CreateBinary(
                        new[] { (byte)codepoint },
                        codepoint <= 0x7f ? RubyEncoding.Ascii : RubyEncoding.Binary
                    );
                }
                var internalEncoding = toStr.Context.DefaultInternalEncoding;
                if (internalEncoding == null) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateRangeError("{0} out of char range", codepoint));
                }
                return ToChr(internalEncoding, internalEncoding, codepoint);
            }

            var enc = Protocols.ConvertToEncoding(toStr, encoding);
            return ToChr(enc, enc, codepoint);
        }

        internal static MutableString/*!*/ ToChr(RubyEncoding/*!*/ encoding, RubyEncoding/*!*/ resultEncoding, int codepoint) {
            if (codepoint < 0) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateRangeError("{0} out of char range", codepoint));
            }
            return ToChr(encoding, resultEncoding, (uint)codepoint);
        }

        /// <summary>
        /// The bytes of a %c directive: MRI's rb_str_format asks the encoding how long the
        /// character of the number is (rb_enc_codelen, the encoding's code_to_mbclen) and puts
        /// that many bytes (rb_enc_mbcput, its code_to_mbc) without asking whether they are a
        /// well formed character, which rb_enc_uint_chr does: "%c" % 0x100 is "\x01\x00" in
        /// EUC-KR, where 0x100.chr("EUC-KR") is an invalid codepoint. Null when the encoding has
        /// no length for the number ("invalid character"); a single byte encoding has a length
        /// for every number and refuses one above 0xFF when it puts it, with a RangeError. Null
        /// in <paramref name="known"/> for an encoding whose family is not one of these.
        /// </summary>
        internal static byte[] ToFormatBytes(RubyEncoding/*!*/ encoding, uint code, out bool known) {
            known = true;
            switch (encoding.CodePage) {
                case RubyEncoding.CodePageUTF8:
                case RubyEncoding.CodePageUTF8Mac:
                case RubyEncoding.CodePageUTF8DoCoMo:
                case RubyEncoding.CodePageUTF8KDDI:
                case RubyEncoding.CodePageUTF8SoftBank:
                    // enc/utf_8.c: a surrogate has a length too, and comes out as three bytes
                    if (code > 0x10ffff) {
                        return null;
                    }
                    if (code < 0x80) {
                        return new[] { (byte)code };
                    }
                    if (code < 0x800) {
                        return new[] { (byte)(0xc0 | code >> 6), (byte)(0x80 | code & 0x3f) };
                    }
                    if (code < 0x10000) {
                        return Utf8ThreeBytes(code);
                    }
                    return new[] { (byte)(0xf0 | code >> 18), (byte)(0x80 | code >> 12 & 0x3f), (byte)(0x80 | code >> 6 & 0x3f), (byte)(0x80 | code & 0x3f) };

                case RubyEncoding.CodePageCESU8:
                    // enc/cesu_8.c: a character outside the BMP is its two surrogates
                    if (code > 0x10ffff) {
                        return null;
                    }
                    if (code < 0x80) {
                        return new[] { (byte)code };
                    }
                    if (code < 0x800) {
                        return new[] { (byte)(0xc0 | code >> 6), (byte)(0x80 | code & 0x3f) };
                    }
                    if (code < 0x10000) {
                        return Utf8ThreeBytes(code);
                    } else {
                        var pair = new byte[6];
                        Utf8ThreeBytes(0xd800 + (code - 0x10000 >> 10)).CopyTo(pair, 0);
                        Utf8ThreeBytes(0xdc00 + (code - 0x10000 & 0x3ff)).CopyTo(pair, 3);
                        return pair;
                    }

                case RubyEncoding.CodePageSJIS:
                case RubyEncoding.CodePageShiftJIS:
                case RubyEncoding.CodePageSJISDoCoMo:
                case RubyEncoding.CodePageSJISKDDI:
                case RubyEncoding.CodePageSJISSoftBank:
                case RubyEncoding.CodePageMacJapanese:
                    // enc/shift_jis.h: one byte unless it is a lead byte; two when the low one
                    // can follow a lead byte, whatever the high one is
                    if (code < 0x100) {
                        return (code >= 0x81 && code <= 0x9f || code >= 0xe0 && code <= 0xfc) ? null : new[] { (byte)code };
                    }
                    if (code <= 0xffff) {
                        uint low = code & 0xff;
                        return (low >= 0x40 && low <= 0xfc && low != 0x7f) ? new[] { (byte)(code >> 8), (byte)low } : null;
                    }
                    return null;

                case RubyEncoding.CodePageEUCJP:
                case RubyEncoding.CodePageEucJpMs:
                case RubyEncoding.CodePageCP51932:
                case RubyEncoding.CodePageEUCJIS2004:
                    // enc/euc_jp.c: two or three bytes that all have their high bit set
                    if (code < 0x80) {
                        return new[] { (byte)code };
                    }
                    if ((code & 0xff808080) == 0x00808080) {
                        return new[] { (byte)(code >> 16), (byte)(code >> 8), (byte)code };
                    }
                    if ((code & 0xffff8080) == 0x00008080) {
                        return new[] { (byte)(code >> 8), (byte)code };
                    }
                    return null;

                case RubyEncoding.CodePageEmacsMule:
                case RubyEncoding.CodePageStatelessISO2022JP:
                case RubyEncoding.CodePageStatelessISO2022JPKDDI:
                    // enc/emacs_mule.c: the length is that of the highest byte that has its high
                    // bit set, and the bytes put are the ones that are not zero, the lowest
                    // always - which need not be as many
                    if (code < 0x80) {
                        return new[] { (byte)code };
                    } else {
                        int length = ((code & 0xff000000) >= 0x80000000) ? 4 : ((code & 0xff0000) >= 0x800000) ? 3 : ((code & 0xff00) >= 0x8000) ? 2 : 0;
                        if (length == 0) {
                            return null;
                        }
                        var mule = new byte[length];
                        int count = 0;
                        for (int shift = 24; shift >= 0 && count < length; shift -= 8) {
                            byte b = (byte)(code >> shift);
                            if (b != 0 || shift == 0) {
                                mule[count++] = b;
                            }
                        }
                        return mule;
                    }

                case 54936:
                case RubyEncoding.CodePageEUCTW:
                    // onigenc_mb4_code_to_mbclen: as many bytes as the number has
                    if (code > 0xffffff) {
                        return new[] { (byte)(code >> 24), (byte)(code >> 16), (byte)(code >> 8), (byte)code };
                    }
                    if (code > 0xffff) {
                        return new[] { (byte)(code >> 16), (byte)(code >> 8), (byte)code };
                    }
                    return (code > 0xff) ? new[] { (byte)(code >> 8), (byte)code } : new[] { (byte)code };
            }

            if (encoding.IsSingleByteCharacterSet || encoding.StrictEncoding.IsSingleByte) {
                // onigenc_single_byte_code_to_mbc. CRuby 4.0's codelen has no length for a code above 0xFF (ONIGERR_INVALID_CODE_POINT_VALUE):
                // "invalid character", but for BINARY and US-ASCII, whose %c rb_str_format writes as a byte ("256 out of char range").
                if (code > 0xff) {
                    if (encoding == RubyEncoding.Binary || encoding == RubyEncoding.Ascii) {
                        throw OutOfCharRange(code);
                    }
                    return null;
                }
                return new[] { (byte)code };
            }
            if (encoding.IsDoubleByteCharacterSet) {
                // onigenc_mb2_code_to_mbclen
                if (code > 0xffff) {
                    return null;
                }
                return (code > 0xff) ? new[] { (byte)(code >> 8), (byte)code } : new[] { (byte)code };
            }
            known = false;
            return null;
        }

        private static byte[]/*!*/ Utf8ThreeBytes(uint code) {
            return new[] { (byte)(0xe0 | code >> 12), (byte)(0x80 | code >> 6 & 0x3f), (byte)(0x80 | code & 0x3f) };
        }

        /// <summary>MRI's rb_enc_uint_chr: either the encoded character, or a RangeError.</summary>
        internal static MutableString/*!*/ ToChr(RubyEncoding/*!*/ encoding, RubyEncoding/*!*/ resultEncoding, uint codepoint) {
            switch (encoding.CodePage) {
                case RubyEncoding.CodePageUTF16BE:
                case RubyEncoding.CodePageUTF16LE:
                    // UTF-16 is the one Unicode form where a too-wide value is reported as invalid
                    // rather than as out of range: a UTF-16 character is never longer than the
                    // surrogate pair it already has room for, so rb_enc_codelen answers
                    // ONIGERR_INVALID_CODE_POINT_VALUE instead of TOO_BIG_WIDE_CHAR_VALUE.
                    if (codepoint > 0x10ffff || codepoint >= 0xd800 && codepoint <= 0xdfff) {
                        throw InvalidCodePoint(encoding, codepoint);
                    }
                    return MutableString.CreateMutable(Tokenizer.UnicodeCodePointToString((int)codepoint), resultEncoding);

                case RubyEncoding.CodePageUTF32BE:
                case RubyEncoding.CodePageUTF32LE:
                    // A UTF-32 character is four bytes whatever the number, so one that is too
                    // large is an invalid codepoint, not one out of range - from 0x80000000 up too in
                    // CRuby 4.0 (older MRIs compared the number as a signed one and let it through).
                    if (codepoint > 0x10ffff || codepoint >= 0xd800 && codepoint <= 0xdfff) {
                        throw InvalidCodePoint(encoding, codepoint);
                    }
                    return MutableString.CreateMutable(Tokenizer.UnicodeCodePointToString((int)codepoint), resultEncoding);

                case RubyEncoding.CodePageEmacsMule:
                case RubyEncoding.CodePageStatelessISO2022JP:
                case RubyEncoding.CodePageStatelessISO2022JPKDDI:
                    // enc/emacs_mule.c, which stateless-ISO-2022-JP is a replica of: a lead byte
                    // of 0x81-0x8F begins two bytes, 0x90-0x9B three, 0x9C-0x9D four, and the
                    // bytes after it are 0xA0-0xFF - but the second byte of a private charset
                    // names it, and is 0xE0-0xEF after 0x9A and 0x9B, 0xF0-0xF4 after 0x9C and
                    // 0xF5-0xFE after 0x9D. Nothing else above 0x7F is a character.
                    if (codepoint <= 0x7f) {
                        return MutableString.CreateBinary(new[] { (byte)codepoint }, resultEncoding);
                    } else {
                        int count = (codepoint <= 0xff) ? 1 : (codepoint <= 0xffff) ? 2 : (codepoint <= 0xffffff) ? 3 : 4;
                        var mule = new byte[count];
                        for (int i = 0; i < count; i++) {
                            mule[i] = (byte)(codepoint >> (8 * (count - 1 - i)));
                        }
                        int lead = mule[0];
                        bool valid = count == ((lead >= 0x81 && lead <= 0x8f) ? 2 : (lead >= 0x90 && lead <= 0x9b) ? 3 : (lead == 0x9c || lead == 0x9d) ? 4 : 0);
                        for (int i = 1; valid && i < count; i++) {
                            valid = mule[i] >= 0xa0;
                        }
                        if (valid && lead >= 0x9a) {
                            int second = mule[1];
                            valid = (lead <= 0x9b) ? second >= 0xe0 && second <= 0xef :
                                (lead == 0x9c) ? second >= 0xf0 && second <= 0xf4 : second >= 0xf5 && second <= 0xfe;
                        }
                        if (!valid) {
                            throw InvalidCodePoint(encoding, codepoint);
                        }
                        return MutableString.CreateBinary(mule, resultEncoding);
                    }

                case RubyEncoding.CodePageUTF7:
                case RubyEncoding.CodePageUTF8:
                case RubyEncoding.CodePageUTF8Mac:
                case RubyEncoding.CodePageUTF8DoCoMo:
                case RubyEncoding.CodePageUTF8KDDI:
                case RubyEncoding.CodePageUTF8SoftBank:
                case RubyEncoding.CodePageCESU8:
                    // Lone surrogates are not code points; letting them through produced a
                    // System.Text.EncoderFallbackException out of the encoder later on.
                    // The two largest numbers are Oniguruma's invalid code units, a byte each.
                    if (codepoint >= 0xfffffffe) {
                        throw InvalidCodePoint(encoding, codepoint);
                    }
                    if (codepoint > 0x10ffff) {
                        throw OutOfCharRange(codepoint);
                    }
                    if (codepoint >= 0xd800 && codepoint <= 0xdfff) {
                        throw InvalidCodePoint(encoding, codepoint);
                    }
                    return MutableString.CreateMutable(Tokenizer.UnicodeCodePointToString((int)codepoint), resultEncoding);

                case RubyEncoding.CodePageAscii:
                    // (any code above 0x7F, 0x100 too: see the default case)
                    if (codepoint > 0x7f) {
                        throw InvalidCodePoint(encoding, codepoint);
                    }
                    goto default;

                case RubyEncoding.CodePageSJIS:
                case RubyEncoding.CodePageShiftJIS:
                    // Single byte: ASCII plus the half-width katakana block. Double byte: a
                    // lead byte from 0x81-0x9f/0xe0-0xfc and a trail byte from 0x40-0xfc
                    // excluding 0x7f.
                    if (codepoint <= 0x7f || codepoint >= 0xa1 && codepoint <= 0xdf) {
                        return MutableString.CreateBinary(new[] { (byte)codepoint }, resultEncoding);
                    }
                    if (codepoint <= 0xffff) {
                        uint lead = codepoint >> 8, trail = codepoint & 0xff;
                        if ((lead >= 0x81 && lead <= 0x9f || lead >= 0xe0 && lead <= 0xfc) &&
                            trail >= 0x40 && trail <= 0xfc && trail != 0x7f) {
                            return MutableString.CreateBinary(new[] { (byte)lead, (byte)trail }, resultEncoding);
                        }
                        throw InvalidCodePoint(encoding, codepoint);
                    }
                    throw OutOfCharRange(codepoint);

                case RubyEncoding.CodePageEUCJP:
                case RubyEncoding.CodePageEucJpMs:
                case RubyEncoding.CodePageCP51932:
                    // Single byte ASCII; two byte 0xa1-0xfe pairs for JIS X 0208 and the 0x8e
                    // prefix for half-width katakana; three byte 0x8f pairs for JIS X 0212.
                    if (codepoint <= 0x7f) {
                        return MutableString.CreateBinary(new[] { (byte)codepoint }, resultEncoding);
                    }
                    if (codepoint > 0xff && codepoint <= 0xffff) {
                        uint lead = codepoint >> 8, trail = codepoint & 0xff;
                        if (lead >= 0xa1 && lead <= 0xfe && trail >= 0xa1 && trail <= 0xfe ||
                            lead == 0x8e && trail >= 0xa1 && trail <= 0xfe) {
                            return MutableString.CreateBinary(new[] { (byte)lead, (byte)trail }, resultEncoding);
                        }
                    }
                    if (codepoint > 0xffff && codepoint <= 0xffffff) {
                        uint b1 = codepoint >> 16, b2 = (codepoint >> 8) & 0xff, b3 = codepoint & 0xff;
                        if (b1 == 0x8f && b2 >= 0xa1 && b2 <= 0xfe && b3 >= 0xa1 && b3 <= 0xfe) {
                            return MutableString.CreateBinary(new[] { (byte)b1, (byte)b2, (byte)b3 }, resultEncoding);
                        }
                    }
                    if (codepoint > 0xffffff) {
                        throw OutOfCharRange(codepoint);
                    }
                    throw InvalidCodePoint(encoding, codepoint);

                default:
                    // A multibyte encoding whose shape is known: the bytes of the number - as many
                    // as it has, which is what MRI's code_to_mbclen answers for these - are the
                    // character if they are exactly one well formed sequence. One that is longer
                    // than the encoding's longest character is out of range, anything else that
                    // is not a character is an invalid codepoint: 0x80 and 0x100 in EUC-KR,
                    // 0x10000 in GB18030. A well formed sequence the table has no character for
                    // is a character all the same.
                    if (codepoint > 0x7f) {
                        int count = (codepoint <= 0xff) ? 1 : (codepoint <= 0xffff) ? 2 : (codepoint <= 0xffffff) ? 3 : 4;
                        var bytes = new byte[count];
                        for (int i = 0; i < count; i++) {
                            bytes[i] = (byte)(codepoint >> (8 * (count - 1 - i)));
                        }
                        int maxLength;
                        int length = encoding.GetPreciseCharacterLength(bytes, count, out maxLength);
                        if (maxLength > 0) {
                            if (count > maxLength) {
                                throw OutOfCharRange(codepoint);
                            }
                            if (length != count) {
                                throw InvalidCodePoint(encoding, codepoint);
                            }
                            return MutableString.CreateBinary(bytes, resultEncoding);
                        }
                    }
                    if (codepoint <= 0xff) {
                        return MutableString.CreateBinary(new[] { (byte)codepoint }, resultEncoding);
                    }
                    if (encoding.IsDoubleByteCharacterSet) {
                        if (codepoint <= 0xffff) {
                            return MutableString.CreateBinary(new[] { (byte)(codepoint >> 8), (byte)(codepoint & 0xff) }, resultEncoding);
                        }
                        throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateRangeError("{0} out of char range", codepoint));
                    }
                    // Everything else - single byte encodings (BINARY too), dummy encodings, and anything
                    // whose structure we don't model - has no character this wide. CRuby 4.0's onigmo
                    // answers ONIGERR_INVALID_CODE_POINT_VALUE for it (a single byte encoding's
                    // code_to_mbclen), so rb_enc_uint_chr raises "invalid codepoint 0x100 in US-ASCII".
                    // (String#<< onto a BINARY or US-ASCII string says "256 out of char range": see
                    // MutableStringOps.Append.)
                    throw InvalidCodePoint(encoding, codepoint);
            }
        }

        /// <summary>
        /// MRI distinguishes two RangeErrors: a code point that is wider than the encoding's
        /// longest character is "out of char range", while one that fits but is not assigned is
        /// "invalid codepoint". A single byte encoding calls a code above 0xFF invalid in CRuby
        /// 4.0, as it does an unassigned one: 0x100.chr("US-ASCII") and 0x80.chr("US-ASCII") are both
        /// "invalid codepoint ... in US-ASCII".
        /// </summary>
        private static Exception/*!*/ InvalidCodePoint(RubyEncoding/*!*/ encoding, uint codepoint) {
            return RubyExceptions.CreateRangeError("invalid codepoint 0x{0:X} in {1}", codepoint, encoding.Name);
        }

        private static Exception/*!*/ OutOfCharRange(uint codepoint) {
            return RubyExceptions.CreateRangeError("{0} out of char range", codepoint);
        }

        #endregion

        #region integer?, odd?, even?

        /// <summary>
        /// Always returns true.
        /// </summary>
        /// <returns>true</returns>
        [RubyMethod("integer?")]
        public static new bool IsInteger(object/*!*/ self) {
            return true;
        }

        [RubyMethod("odd?")]
        public static bool IsOdd(int self) {
            return (self & 1) != 0;
        }

        [RubyMethod("odd?")]
        public static bool IsOdd(BigInteger/*!*/ self) {
            return !self.IsEven;
        }

        [RubyMethod("even?")]
        public static bool IsEven(int self) {
            return (self & 1) == 0;
        }

        [RubyMethod("even?")]
        public static bool IsEven(BigInteger/*!*/ self) {
            return self.IsEven;
        }

        /// <summary>
        /// The number of bits of the two's complement representation of self, excluding the
        /// sign bit: 0.bit_length == 0, 255.bit_length == 8, (-256).bit_length == 8.
        /// </summary>
        [RubyMethod("bit_length")]
        public static int BitLength(int self) {
            // ~self for negatives, so that -1 -> 0 and -257 -> 9, the way MRI counts.
            uint magnitude = self < 0 ? (uint)~self : (uint)self;
            return 32 - System.Numerics.BitOperations.LeadingZeroCount(magnitude);
        }

        /// <summary>
        /// <see cref="BigInteger.GetBitLength"/> already uses MRI's definition (shortest
        /// two's complement representation, sign bit excluded).
        /// </summary>
        [RubyMethod("bit_length")]
        public static object BitLength(BigInteger/*!*/ self) {
            long bits = self.GetBitLength();
            return bits <= Int32.MaxValue ? ScriptingRuntimeHelpers.Int32ToObject((int)bits) : (object)(BigInteger)bits;
        }

        #endregion

        #region allbits?, anybits?, nobits?

        /// <summary>
        /// Both operands are widened to <see cref="BigInteger"/> first: BigInteger's bitwise
        /// operators already use the infinite two's complement representation that Ruby
        /// specifies for negative integers, so (~0b1).allbits?(42) comes out true without any
        /// special casing of the sign.
        /// </summary>
        private static BigInteger MaskBits(object/*!*/ self, IntegerValue mask) {
            return ToBigInteger(self) & (mask.IsFixnum ? (BigInteger)mask.Fixnum : mask.Bignum);
        }

        /// <summary>Returns true when every bit set in mask is also set in self.</summary>
        [RubyMethod("allbits?")]
        public static bool AllBits(object/*!*/ self, [DefaultProtocol]IntegerValue mask) {
            BigInteger m = mask.IsFixnum ? (BigInteger)mask.Fixnum : mask.Bignum;
            return MaskBits(self, mask) == m;
        }

        /// <summary>Returns true when at least one bit set in mask is also set in self.</summary>
        [RubyMethod("anybits?")]
        public static bool AnyBits(object/*!*/ self, [DefaultProtocol]IntegerValue mask) {
            return !MaskBits(self, mask).IsZero;
        }

        /// <summary>Returns true when no bit set in mask is set in self.</summary>
        [RubyMethod("nobits?")]
        public static bool NoBits(object/*!*/ self, [DefaultProtocol]IntegerValue mask) {
            return MaskBits(self, mask).IsZero;
        }

        #endregion

        #region ceildiv

        /// <summary>
        /// self.ceildiv(other) == -((-self).div(other)), which is how MRI defines it. Going
        /// through the dynamic `div` (rather than dividing here) is what makes
        /// 3.ceildiv(1.2) and 3.ceildiv(6/5r) work: `div` already floors the result of `/`
        /// for whatever numeric type `other` turns out to be, and always yields an Integer.
        /// </summary>
        [RubyMethod("ceildiv")]
        public static object CeilDiv(UnaryOpStorage/*!*/ negateStorage, BinaryOpStorage/*!*/ divStorage, object/*!*/ self, object other) {
            var negate = negateStorage.GetCallSite("-@");
            var div = divStorage.GetCallSite("div");
            return negate.Target(negate, div.Target(div, negate.Target(negate, self), other));
        }

        #endregion

        #region next, succ, pred

        /// <summary>
        /// Returns the Integer equal to self + 1, where self is Fixnum.
        /// </summary>
        /// <returns>May return Fixnum or Bignum depending on overflow/underflow.</returns>
        /// <example>
        /// 1.next      #=> 2
        /// (-1).next   #=> 0
        /// </example>
        [RubyMethod("succ")]
        [RubyMethod("next")]
        public static object Next(int self) {
            return ClrInteger.Add(self, 1);
        }

        /// <summary>
        /// Returns the Integer equal to self + 1, where self is not Fixnum (probably Bignum).
        /// </summary>
        /// <returns>May return Fixnum or Bignum depending on overflow/underflow.</returns>
        /// <remarks>Dynamically invokes "+" operator to get next value.</remarks>
        [RubyMethod("succ")]
        [RubyMethod("next")]
        public static object Next(BinaryOpStorage/*!*/ addStorage, object/*!*/ self) {
            var site = addStorage.GetCallSite("+");
            return site.Target(site, self, ClrInteger.One);
        }

        [RubyMethod("pred")]
        public static object Pred(int self) {
            return ClrInteger.Subtract(self, 1);
        }

        [RubyMethod("pred")]
        public static object Pred(BinaryOpStorage/*!*/ subStorage, object/*!*/ self) {
            var site = subStorage.GetCallSite("-");
            return site.Target(site, self, ClrInteger.One);
        }

        #endregion

        #region step

        // Integer#step(limit[, step]) { } with Fixnums, the common case, loops here. Everything
        // else - no block, a Float or Rational, a Bignum, the by:/to: keywords - goes to the
        // prelude's Numeric step (__ir_step_slow__ in ruby4.rb). The prelude's own entry point
        // takes *args and **kw, a signature the JIT does not compile, so a short Fixnum step
        // spent most of its time getting into it.

        [RubyMethod("step")]
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object Step(CallSiteStorage<Func<CallSite, object, Proc, object, object, object>>/*!*/ slow,
            BlockParam block, int self, int limit) {
            if (block == null) {
                return StepSlow(slow, null, self, new object[] { ScriptingRuntimeHelpers.Int32ToObject(limit) });
            }
            return StepImpl(block, self, limit, 1);
        }

        [RubyMethod("step")]
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object Step(CallSiteStorage<Func<CallSite, object, Proc, object, object, object>>/*!*/ slow,
            BlockParam block, int self, int limit, int step) {
            if (block == null || step == 0) {
                return StepSlow(slow, block, self, new object[] {
                    ScriptingRuntimeHelpers.Int32ToObject(limit), ScriptingRuntimeHelpers.Int32ToObject(step)
                });
            }
            return StepImpl(block, self, limit, step);
        }

        [RubyMethod("step")]
        [MethodImpl(MethodImplOptions.NoInlining)]
        [ReceivesKeywords]
        public static object Step(CallSiteStorage<Func<CallSite, object, Proc, object, object, object>>/*!*/ slow,
            BlockParam block, object/*!*/ self, params object[]/*!*/ args) {
            int limit, step;
            if (block != null && self is int start && TryGetFixnumStepKeywords(args, out limit, out step)) {
                return StepImpl(block, start, limit, step);
            }
            object result;
            if (block != null && TryFloatStep(block, self, args, out result)) {
                return result;
            }
            return StepSlow(slow, block, self, args);
        }

        /// <summary>
        /// Numeric#step with a block where MRI's num_step takes ruby_float_step: self, the limit and
        /// the step are each a Fixnum or a Float, at least one of them a Float, and the step is not 0;
        /// given positionally or as to: and by:. Anything else - no limit, another kind of number, a
        /// step of 0, a keyword the prelude has to complain about - is false and goes to the prelude
        /// (__ir_step_slow__), which took ~6 us to get to the same loop for a short Float step.
        /// </summary>
        internal static bool TryFloatStep(BlockParam/*!*/ block, object self, object[]/*!*/ args, out object result) {
            result = null;
            object limit, step;
            double beg, end, unit;
            if (!TryGetStepArguments(args, out limit, out step) ||
                !(self is double || limit is double || step is double) ||
                !TryGetStepDouble(self, out beg) || !TryGetStepDouble(limit, out end) || !TryGetStepDouble(step, out unit) || unit == 0) {
                return false;
            }
            double n = KernelOps.FloatStepSize(beg, end, unit, false);
            result = KernelOps.FloatStepLoop(block, beg, end, unit, n, out object blockResult) ? blockResult : self;
            return true;
        }

        private static bool TryGetStepDouble(object value, out double result) {
            switch (value) {
                case double d: result = d; return true;
                case int i: result = i; return true;
                default: result = 0; return false;
            }
        }

        // The limit and the step of step(limit, step), step(limit, by: step), step(by: step, to: limit) and
        // the like (MRI's num_step_extract_args), the step 1 when it is not given; false for no limit, an
        // unknown keyword, or one given both ways.
        private static bool TryGetStepArguments(object[]/*!*/ args, out object limit, out object step) {
            limit = null;
            step = ScriptingRuntimeHelpers.Int32ToObject(1);
            int count = args.Length;
            var keywords = (count > 0) ? args[count - 1] as Hash : null;
            if (keywords != null && keywords.IsKeywordArguments) {
                count--;
            } else {
                keywords = null;
            }
            if (count > 2) {
                return false;
            }
            bool hasLimit = count >= 1;
            if (hasLimit) {
                limit = args[0];
            }
            if (count == 2) {
                step = args[1];
            }
            if (keywords != null) {
                if (keywords.Count > 2) {
                    return false;
                }
                foreach (var entry in keywords) {
                    string name = (entry.Key as RubySymbol)?.ToString();
                    if (name == "to" && !hasLimit) {
                        limit = entry.Value;
                        hasLimit = true;
                    } else if (name == "by" && count < 2) {
                        step = entry.Value;
                        count = 2;
                    } else {
                        return false;
                    }
                }
            }
            return hasLimit;
        }

        // 1.step(by: 3, to: 10) and 1.step(10, by: 3) with Fixnums: the limit and a non-zero step. Anything
        // the prelude would treat otherwise - another keyword, a limit given both ways, no limit (an endless
        // step), a step of 0 (an error) - is false and goes there.
        private static bool TryGetFixnumStepKeywords(object[]/*!*/ args, out int limit, out int step) {
            limit = 0;
            step = 1;
            if (args.Length == 0 || args.Length > 2) {
                return false;
            }
            var keywords = args[args.Length - 1] as Hash;
            if (keywords == null || !keywords.IsKeywordArguments || keywords.Count > 2) {
                return false;
            }
            bool hasLimit = false;
            if (args.Length == 2) {
                if (!(args[0] is int to)) {
                    return false;
                }
                limit = to;
                hasLimit = true;
            }
            foreach (var entry in keywords) {
                if (!(entry.Key is RubySymbol key) || !(entry.Value is int value)) {
                    return false;
                }
                string name = key.ToString();
                if (name == "to" && !hasLimit) {
                    limit = value;
                    hasLimit = true;
                } else if (name == "by" && value != 0) {
                    step = value;
                } else {
                    return false;
                }
            }
            return hasLimit;
        }

        private static object StepImpl(BlockParam/*!*/ block, int self, int limit, int step) {
            // in a long: i + step must not wrap round past Int32.MaxValue or MinValue
            long i = self;
            if (step > 0) {
                while (i <= limit) {
                    object result;
                    if (block.Yield((int)i, out result)) {
                        return result;
                    }
                    i += step;
                }
            } else {
                while (i >= limit) {
                    object result;
                    if (block.Yield((int)i, out result)) {
                        return result;
                    }
                    i += step;
                }
            }
            return self;
        }

        // The prelude takes the positional arguments as an Array and the keywords as a Hash: a
        // trailing keyword hash is split off here, where it can still be told from a positional one.
        internal static object StepSlow(CallSiteStorage<Func<CallSite, object, Proc, object, object, object>>/*!*/ slow,
            BlockParam block, object self, object[]/*!*/ args) {
            Hash keywords = (args.Length > 0) ? args[args.Length - 1] as Hash : null;
            int count = args.Length;
            if (keywords != null && keywords.IsKeywordArguments) {
                count--;
            } else {
                keywords = null;
            }
            var positional = new RubyArray(count);
            for (int k = 0; k < count; k++) {
                positional.Add(args[k]);
            }
            var site = slow.GetCallSite("__ir_step_slow__", new RubyCallSignature(2, RubyCallFlags.HasImplicitSelf | RubyCallFlags.HasBlock));
            return site.Target(site, self, (block != null) ? block.Proc : null, positional, keywords);
        }

        #endregion

        #region times

        /// <summary>
        /// Iterates block self times, passing in values from zero to self - 1, where self is Fixnum.
        /// </summary>
        /// <returns>self</returns>
        // Not inlined: a backtrace taken in the block has to show this frame ('Integer#times'), and the
        // JIT would otherwise fold a forwarder this small into a compiled call-site rule.
        [RubyMethodAttribute("times")]
        [MethodImpl(MethodImplOptions.NoInlining)]
        [BlockNotKept]
        public static object Times(BinaryOpStorage/*!*/ lessThanStorage, UnaryOpStorage/*!*/ succStorage, BlockParam/*!*/ block, int self) {
            if (block == null) {
                return new Enumerator(self, "times");
            }
            // numeric.rb's Integer#times is `while i < self; yield i; i = i.succ; end`, whose
            // `<` and `succ` are calls once either has been redefined (#times on a Bignum does the same)
            return AreTimesOpsBasic(lessThanStorage.Context)
                ? TimesImpl(block, self)
                : TimesImpl(lessThanStorage, succStorage, block, self);
        }

        private sealed class TimesOpsState {
            internal readonly RubyContext/*!*/ Context;
            internal readonly int Version;
            internal readonly bool Basic;

            internal TimesOpsState(RubyContext/*!*/ context, int version, bool basic) {
                Context = context;
                Version = version;
                Basic = basic;
            }
        }

        private static volatile TimesOpsState _timesOps;

        private static bool AreTimesOpsBasic(RubyContext/*!*/ context) {
            var state = _timesOps;
            if (state == null || state.Context != context || state.Version != RubyModule.GlobalMethodVersion) {
                // read before the lookups: a change that races with them leaves the state stale, not wrong
                int version = RubyModule.GlobalMethodVersion;
                bool basic = IsLibraryMethod(context, "<", "LessThan") && IsLibraryMethod(context, "succ", "Next");
                _timesOps = state = new TimesOpsState(context, version, basic);
            }
            return state.Basic;
        }

        // The code behind it, not only its owner: alias_method :<, :> keeps the owner.
        private static bool IsLibraryMethod(RubyContext/*!*/ context, string/*!*/ name, string/*!*/ clrName) {
            var lookup = context.IntegerClass.ResolveMethod(name, VisibilityContext.AllVisible);
            return lookup.Found && lookup.Info is RubyLibraryMethodInfo && lookup.Info.DeclaringModule == context.IntegerClass &&
                Array.TrueForAll(lookup.Info.GetMembers(), m => m.Name == clrName);
        }

        private static object TimesImpl(BlockParam/*!*/ block, int self) {
            int i = 0;
            // -X:OSR: once the block is hot, the rest of the loop runs in a typed copy of the loop
            // this and the block make together (BlockLoopSite); one too short to be outlined never asks
            var loop = BlockLoopSite.For(block, BlockLoopKind.Times, self);
            long countdown = (loop != null) ? loop.Countdown : Int64.MaxValue;
            // a block that never sees the counter is given nothing, not a box (BlockParam.IgnoresArguments)
            bool unseen = block.IgnoresArguments;
            while (i < self) {
                if (--countdown <= 0 && self - i >= loop.Floor) {
                    i = loop.Run(block, i, self, ref countdown);
                    if (i >= self) { break; }
                }
                object result;
                if (block.Yield(unseen ? null : ScriptingRuntimeHelpers.Int32ToObject(i), out result)) {
                    return result;
                }
                i++;
            }
            if (loop != null) { loop.Leave(countdown); }
            return self;
        }

        /// <summary>
        /// Iterates block self times, passing in values from zero to self - 1, where self is not Fixnum (probably Bignum).
        /// </summary>
        /// <returns>self</returns>
        /// <remarks>
        /// Dynamically invokes "succ" to find next item.
        /// Dynamically invokes "&lt;" operator to check if we have reached self - 1.
        /// </remarks>
        [RubyMethodAttribute("times")]
        [MethodImpl(MethodImplOptions.NoInlining)]
        [BlockNotKept]
        public static object Times(BinaryOpStorage/*!*/ lessThanStorage, UnaryOpStorage/*!*/ succStorage, BlockParam block, object/*!*/ self) {
            if (block == null) {
                return new Enumerator(self, "times");
            }
            // (not a tail call, which optimized code made of it, taking this frame with it: see RangeOps.Each)
            object result = TimesImpl(lessThanStorage, succStorage, block, self);
            GC.KeepAlive(block);
            return result;
        }

        public static object TimesImpl(BinaryOpStorage/*!*/ lessThanStorage, UnaryOpStorage/*!*/ succStorage, BlockParam/*!*/ block, object/*!*/ self) {
            object i = 0;
            var lessThan = lessThanStorage.GetCallSite("<");
            while (RubyOps.IsTrue(lessThan.Target(lessThan, i, self))) {
                object result;
                if (block.Yield(i, out result)) {
                    return result;
                }

                var succ = succStorage.GetCallSite("succ");
                i = succ.Target(succ, i);
            }
            return self;
        }

        #endregion

        #region upto

        /// <summary>
        /// Iterates block, passing in integer values from self up to and including other, where both self and other are Fixnum. 
        /// </summary>
        /// <returns>self</returns>
        /// <example>
        ///    5.upto(10) { |i| print i, " " }
        /// produces: 
        ///    5 6 7 8 9 10
        /// </example>
        /// <remarks>
        /// Since both self and other are Fixnum then this algorithm doesn't need to worry about overflowing into Bignum.
        /// </remarks>
        [RubyMethod("upto")]
        public static object UpTo(BlockParam block, int self, int other) {
            if (block == null) {
                return new Enumerator(self, "upto", other);
            }
            // (not a tail call, which optimized code made of it, taking this frame with it: see RangeOps.Each)
            object result = UpToImpl(block, self, other);
            GC.KeepAlive(block);
            return result;
        }

        private static object UpToImpl(BlockParam block, int self, int other) {
            int i = self;
            var loop = BlockLoopSite.For(block, BlockLoopKind.UpTo, (long)other - self);
            long countdown = (loop != null) ? loop.Countdown : Int64.MaxValue;
            while (i <= other) {
                if (--countdown <= 0 && (long)other - i >= loop.Floor) {
                    i = loop.Run(block, i, other, ref countdown);
                    if (i > other) { break; }
                }
                object result;
                if (block.Yield(i, out result)) {
                    return result;
                }
                // i++ would wrap round when other is Int32.MaxValue
                if (i == other) { break; }
                i++;
            }
            if (loop != null) { loop.Leave(countdown); }
            return self;
        }

        /// <summary>
        /// Iterates block, passing in integer values from self up to and including other, where both self and other are Fixnum. 
        /// </summary>
        /// <returns>self</returns>
        /// <remarks>
        /// Dynamically invokes "+" operator to find next item down.
        /// Dynamically invokes "&gt;" operator and takes the negation to see if we have reached the bottom.
        /// This approach automatically deals with Floats and overflow/underflow between Fixnum and Bignum.
        /// </remarks>
        [RubyMethod("upto")]
        public static object UpTo(BinaryOpStorage/*!*/ greaterThanStorage, BinaryOpStorage/*!*/ addStorage, 
            BlockParam block, object/*!*/ self, object other) {
            if (block == null) {
                return new Enumerator(self, "upto", other);
            }
            // (not a tail call, which optimized code made of it, taking this frame with it: see RangeOps.Each)
            object result = UpToImpl(greaterThanStorage, addStorage, block, self, other);
            GC.KeepAlive(block);
            return result;
        }

        private static object UpToImpl(BinaryOpStorage/*!*/ greaterThanStorage, BinaryOpStorage/*!*/ addStorage,
            BlockParam/*!*/ block, object/*!*/ self, object other) {

            object i = self;
            object compare = null;
            var greaterThan = greaterThanStorage.GetCallSite(">");
            while (RubyOps.IsFalse(compare)) {
                // Rather than test i <= other we test !(i > other)
                compare = greaterThan.Target(greaterThan, i, other);

                // If the comparison failed (i.e. returned null) then we throw an error.
                if (compare == null) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.MakeComparisonError(greaterThanStorage.Context, i, other));
                }

                // If the comparison worked but returned false then we carry on
                if (RubyOps.IsFalse(compare)) {
                    object result;
                    if (block.Yield(i, out result)) {
                        return result;
                    }

                    var add = addStorage.GetCallSite("+");
                    i = add.Target(add, i, 1);
                }
            }
            return self;
        }

        #endregion

        #region downto

        /// <summary>
        /// Iterates block, passing decreasing values from self down to and including other, where both self and other are Fixnum.
        /// </summary>
        /// <returns>self</returns>
        /// <example>
        /// 5.downto(1) { |n| print n, ".. " }
        ///   print "  Liftoff!\n"
        /// produces: 
        /// 5.. 4.. 3.. 2.. 1..   Liftoff!
        /// </example>
        /// <remarks>
        /// Since both self and other are Fixnum then this algorithm doesn't need to worry about overflowing into Bignum.
        /// </remarks>
        // Only yields to its block: a literal block's Proc, and the method's scope with it, can be made again for the next
        // call ([BlockNotKept], as Integer#times; MethodDefinition.NeverParkedIterators).
        [RubyMethod("downto")]
        [BlockNotKept]
        public static object DownTo(BlockParam block, int self, int other) {
            if (block == null) {
                return new Enumerator(self, "downto", other);
            }
            // (not a tail call, which optimized code made of it, taking this frame with it: see RangeOps.Each)
            object result = DownToImpl(block, self, other);
            GC.KeepAlive(block);
            return result;
        }

        private static object DownToImpl(BlockParam/*!*/ block, int self, int other) {
            int i = self;
            var loop = BlockLoopSite.For(block, BlockLoopKind.DownTo, (long)self - other);
            long countdown = (loop != null) ? loop.Countdown : Int64.MaxValue;
            while (i >= other) {
                if (--countdown <= 0 && (long)i - other >= loop.Floor) {
                    i = loop.Run(block, i, other, ref countdown);
                    if (i < other) { break; }
                }
                object result;
                if (block.Yield(i, out result)) {
                    return result;
                }
                // i-- would wrap round when other is Int32.MinValue
                if (i == other) { break; }
                i--;
            }
            if (loop != null) { loop.Leave(countdown); }
            return self;
        }

        /// <summary>
        /// Iterates block, passing decreasing values from self down to and including other, where other is not Fixnum (probably Bignum or Float).
        /// </summary>
        /// <returns>self</returns>
        /// <remarks>
        /// Dynamically invokes "-" operator to find next item down.
        /// Dynamically invokes "&lt;" operator and takes the negation to see if we have reached the bottom.
        /// This approach automatically deals with Floats and overflow/underflow between Fixnum and Bignum.
        /// </remarks>
        [RubyMethod("downto")]
        [BlockNotKept]
        public static object DownTo(BinaryOpStorage/*!*/ lessThanStorage, BinaryOpStorage/*!*/ subtractStorage,
            BlockParam block, object/*!*/ self, object other) {

            if (block == null) {
                return new Enumerator(self, "downto", other);
            }
            // (not a tail call, which optimized code made of it, taking this frame with it: see RangeOps.Each)
            object result = DownToImpl(lessThanStorage, subtractStorage, block, self, other);
            GC.KeepAlive(block);
            return result;
        }

        private static object DownToImpl(BinaryOpStorage/*!*/ lessThanStorage, BinaryOpStorage/*!*/ subtractStorage,
            BlockParam block, object/*!*/ self, object other) {
            object i = self;
            object compare = null;

            var lessThan = lessThanStorage.GetCallSite("<");
            while (RubyOps.IsFalse(compare)) {
                // Rather than test i >= other we test !(i < other)
                compare = lessThan.Target(lessThan, i, other);

                // If the comparison failed (i.e. returned null) then we throw an error.
                if (compare == null) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.MakeComparisonError(lessThanStorage.Context, i, other));
                }

                // If the comparison worked but returned false then we 
                if (RubyOps.IsFalse(compare)) {
                    object result;
                    if (block.Yield(i, out result)) {
                        return result;
                    }

                    var subtract = subtractStorage.GetCallSite("-");
                    i = subtract.Target(subtract, i, 1);
                }
            }
            return self;
        }

        #endregion

        #region gcd, lcm, gcdlcm

        private static int SignedGcd(int a, int b) {
            // avoid overflow (Int32.MinValue % -1)
            if (b == -1) {
                return -1;
            }

            while (b != 0) {
                int t = b;
                b = a % b;
                a = t;
            }

            return a;
        }

        private static BigInteger/*!*/ SignedGcd(BigInteger/*!*/ a, BigInteger/*!*/ b) {
            while (!b.IsZero()) {
                BigInteger t = b;
                b = a % b;
                a = t;
            }

            return a;
        }

        private static object/*!*/ Lcm(int self, int other, int gcd) {
            return gcd == 0 ? ClrInteger.Zero : Protocols.Normalize(Math.Abs((long)self / gcd * other));
        }

        private static object/*!*/ Lcm(BigInteger/*!*/ self, BigInteger/*!*/ other, BigInteger/*!*/ gcd) {
            return gcd == 0 ? ClrInteger.Zero : Protocols.Normalize((self / gcd * other).Abs());
        }

        [RubyMethod("gcd")]
        public static object/*!*/ Gcd(int self, int other) {
            return ClrInteger.Abs(SignedGcd(self, other));
        }

        [RubyMethod("gcd")]
        public static object/*!*/ Gcd(BigInteger/*!*/ self, BigInteger/*!*/ other) {
            return ClrInteger.Abs(SignedGcd(self, other));
        }

        [RubyMethod("gcd")]
        public static object/*!*/ Gcd(object/*!*/ self, object other) {
            throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("not an integer"));
        }

        [RubyMethod("lcm")]
        public static object/*!*/ Lcm(int self, int other) {
            return Lcm(self, other, SignedGcd(self, other));
        }

        [RubyMethod("lcm")]
        public static object/*!*/ Lcm(BigInteger/*!*/ self, BigInteger/*!*/ other) {
            return Lcm(self, other, SignedGcd(self, other));
        }

        [RubyMethod("lcm")]
        public static object/*!*/ Lcm(object/*!*/ self, object other) {
            throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("not an integer"));
        }

        [RubyMethod("gcdlcm")]
        public static RubyArray/*!*/ GcdLcm(int self, int other) {
            int gcd = SignedGcd(self, other);
            return new RubyArray { ClrInteger.Abs(gcd), Lcm(self, other, gcd) };
        }

        [RubyMethod("gcdlcm")]
        public static RubyArray/*!*/ GcdLcm(BigInteger/*!*/ self, BigInteger/*!*/ other) {
            BigInteger gcd = SignedGcd(self, other);
            return new RubyArray { ClrInteger.Abs(gcd), Lcm(self, other, gcd) };
        }

        [RubyMethod("gcdlcm")]
        public static RubyArray/*!*/ GcdLcm(object/*!*/ self, object other) {
            throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("not an integer"));
        }

        #endregion

        #region Helpers

        public static object TryUnaryMinus(object obj) {
            if (obj is int) {
                int i = (int)obj;
                return (i != Int32.MinValue) ? ScriptingRuntimeHelpers.Int32ToObject(-i) : ClrInteger.Narrow(-(long)i);
            }

            if (obj is long l) {
                return ClrInteger.NegateWide(l);
            }

            if (obj is BigInteger bignum) {
                return Protocols.Normalize(-bignum);
            }

            return null;
        }

        #endregion

        #region sqrt, pow, digits

        // Math::DomainError is the prelude's (ruby4.rb); an ArgumentError stands in until it exists.
        private static Exception/*!*/ CreateDomainError(BinaryOpStorage/*!*/ newStorage, string/*!*/ message) {
            RubyContext context = newStorage.Context;
            object math, errorClass;
            if (context.ObjectClass.TryGetConstant(null, "Math", out math) && math is RubyModule &&
                ((RubyModule)math).TryGetConstant(null, "DomainError", out errorClass)) {
                var site = newStorage.GetCallSite("new");
                var exception = site.Target(site, errorClass, MutableString.CreateAscii(message)) as Exception;
                if (exception != null) {
                    return exception;
                }
            }
            return RubyExceptions.CreateArgumentError(message);
        }

        private static bool TryGetInteger(object value, out BigInteger result) {
            if (value is int) {
                result = (int)value;
            } else if (value is long) {
                result = (long)value;
            } else if (value is BigInteger) {
                result = (BigInteger)value;
            } else {
                result = BigInteger.Zero;
                return false;
            }
            return true;
        }

        private static BigInteger/*!*/ CastToBigInteger(ConversionStorage<IntegerValue>/*!*/ integerCast, object value) {
            BigInteger result;
            if (TryGetInteger(value, out result)) {
                return result;
            }
            IntegerValue converted = Protocols.CastToInteger(integerCast, value);
            return converted.IsFixnum ? (BigInteger)converted.Fixnum : converted.Bignum;
        }

        /// <summary>
        /// Integer.sqrt: the largest Integer whose square is at most n (n converted with #to_int).
        /// Below 2**62 it is a double's square root, corrected to the exact floor; above, <see cref="SqrtRem"/>.
        /// </summary>
        [RubyMethod("sqrt", RubyMethodAttributes.PublicSingleton)]
        public static object Sqrt(ConversionStorage<IntegerValue>/*!*/ integerCast, BinaryOpStorage/*!*/ newStorage, RubyClass/*!*/ self, object n) {
            if (n is int) {
                int value = (int)n;
                if (value < 0) {
                    throw CreateDomainError(newStorage, "Numerical argument is out of domain - \"isqrt\"");
                }
                return Protocols.Normalize(LongSqrt(value));
            }

            BigInteger number = CastToBigInteger(integerCast, n);
            if (number.Sign < 0) {
                throw CreateDomainError(newStorage, "Numerical argument is out of domain - \"isqrt\"");
            }
            long bits = number.GetBitLength();
            if (bits <= 62) {
                return Protocols.Normalize(LongSqrt((long)number));
            }
            if (bits <= SmallSqrtBits) {
                return Protocols.Normalize((BigInteger)SmallSqrt((UInt128)number));
            }
            return Protocols.Normalize(SqrtRem(number, out _));
        }

        // The largest operand SmallSqrt takes: its root is below 2**53, so a double holds it and the double's root is off
        // by no more than a few units.
        private const int SmallSqrtBits = 106;

        /// <summary>
        /// The integer square root s of n &gt;= 0, and the remainder n - s*s, by Zimmermann's "Karatsuba square root" (Brent
        /// and Zimmermann, Modern Computer Arithmetic, algorithm 1.12 SqrtRem; GMP's mpz_sqrtrem is the same): with
        /// n = A*B**2 + a1*B + a0 for B = 2**k, the root of A and its remainder r' give the next k bits of the root in
        /// one division, q = (r'*B + a1) / (2*root(A)), and n's remainder in one squaring of q; at most one correction
        /// follows. k is chosen so that A &gt;= B**2/4, which is what bounds the correction to one. Each level divides
        /// numbers about half the size of the level above, so the whole costs about one division of n's size by half
        /// of it, where Newton's iteration made several (and .NET 11's division is slow).
        /// </summary>
        public static BigInteger SqrtRem(BigInteger n, out BigInteger remainder) {
            Debug.Assert(n.Sign >= 0);
            long bits = n.GetBitLength();
            if (bits <= SmallSqrtBits) {
                UInt128 value = (UInt128)n;
                ulong root = SmallSqrt(value);
                remainder = (BigInteger)(value - (UInt128)root * root);
                return root;
            }

            // A = n >> 2k has bits - 2k >= 2k - 1 bits, so A >= B**2/4. bits < 2**31 (BigInteger's limit), so k fits an int.
            int k = (int)((bits + 1) / 4);
            BigInteger mask = (BigInteger.One << k) - BigInteger.One;
            BigInteger a0 = n & mask;
            BigInteger a1 = (n >> k) & mask;
            BigInteger topRoot = SqrtRem(n >> (2 * k), out BigInteger topRemainder);
            BigInteger q = BigInteger.DivRem((topRemainder << k) + a1, topRoot << 1, out BigInteger u);
            BigInteger result = (topRoot << k) + q;
            remainder = (u << k) + a0 - q * q;
            if (remainder.Sign < 0) {
                remainder += (result << 1) - BigInteger.One;
                result -= BigInteger.One;
            }
            Debug.Assert(remainder.Sign >= 0 && remainder <= (result << 1));
            return result;
        }

        // floor(sqrt(n)) for 0 <= n < 2**106 (SmallSqrtBits): the double's root of n, which is off by a few units at most
        // (n rounds to a double, and the root to an integer), corrected to the exact floor.
        private static ulong SmallSqrt(UInt128 n) {
            Debug.Assert(n >> SmallSqrtBits == UInt128.Zero);
            ulong root = (ulong)Math.Sqrt((double)(ulong)(n >> 64) * 18446744073709551616.0 + (double)(ulong)n);
            while ((UInt128)root * root > n) {
                root--;
            }
            while ((UInt128)(root + 1) * (root + 1) <= n) {
                root++;
            }
            return root;
        }

        // floor(sqrt(n)) for 0 <= n < 2**62: the double's root, corrected by one either way where
        // rounding put it off (sqrt(2**52 - 1) rounds up to 2**26, for one)
        private static long LongSqrt(long n) {
            long r = (long)Math.Sqrt(n);
            while (r * r > n) {
                r--;
            }
            while ((r + 1) * (r + 1) <= n) {
                r++;
            }
            return r;
        }

        /// <summary>
        /// Integer#pow with one argument is **. In MRI the two are one C function (rb_int_pow), so
        /// a redefined ** does not change #pow: a Fixnum to a non-negative Fixnum power is computed
        /// here directly. Anything else goes through a call to **, for the coercions it does and
        /// for a negative exponent, which the prelude's rational.rb answers with a Rational.
        /// </summary>
        [RubyMethod("pow")]
        public static object Pow(BinaryOpStorage/*!*/ powStorage, int self, int other) {
            if (other >= 0) {
                return ClrInteger.PowerNonNegativeFixnum(self, other);
            }
            var site = powStorage.GetCallSite("**");
            // (not a tail call, which optimized code made of it, taking this frame with it: see RangeOps.Each)
            object kept = site.Target(site, self, other);
            GC.KeepAlive(powStorage);
            return kept;
        }


        [RubyMethod("pow")]
        public static object Pow(BinaryOpStorage/*!*/ powStorage, object/*!*/ self, object other) {
            var site = powStorage.GetCallSite("**");
            // (not a tail call, which optimized code made of it, taking this frame with it: see RangeOps.Each)
            object kept = site.Target(site, self, other);
            GC.KeepAlive(powStorage);
            return kept;
        }

        // Fixnums all: the square-and-multiply in a long, as |modulus| <= 2**31 keeps every product below 2**62. Through
        // BigInteger.ModPow, 12345.pow(5, 1000) cost ~150 ns, most of it making and reducing BigIntegers.
        [RubyMethod("pow")]
        public static object Pow(int self, int exponent, int modulus) {
            if (exponent < 0) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateRangeError("Integer#pow() 1st argument cannot be negative when 2nd argument specified"));
            }
            // MRI's shortcut: 0 ** x is 0 for any modulus, 0 included, unless x is 0
            if (self == 0 && exponent != 0) {
                return ClrInteger.Zero;
            }
            long m = Math.Abs((long)modulus);
            if (m == 0) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(new DivideByZeroException("divided by 0"));
            }
            if (m == 1) {
                return ClrInteger.Zero;
            }
            long a = self % m, z = 1;
            if (a < 0) {
                a += m;
            }
            for (int e = exponent; e != 0; e >>= 1) {
                if ((e & 1) != 0) {
                    z = z * a % m;
                }
                a = a * a % m;
            }
            // the result takes the sign of the modulus, as in the BigInteger case below
            if (modulus < 0 && z > 0) {
                z -= m;
            }
            return Microsoft.Scripting.Runtime.ScriptingRuntimeHelpers.Int32ToObject((int)z);
        }

        /// <summary>
        /// Integer#pow(b, m): modular exponentiation, by BigInteger.ModPow, with MRI's checks in
        /// MRI's order (rb_int_powm) and its sign rule - the result takes the sign of m.
        /// </summary>
        [RubyMethod("pow")]
        public static object Pow(object/*!*/ self, object exponent, object modulus) {
            BigInteger b, m;
            if (!TryGetInteger(exponent, out b)) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("Integer#pow() 2nd argument not allowed unless a 1st argument is integer"));
            }
            if (b.Sign < 0) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateRangeError("Integer#pow() 1st argument cannot be negative when 2nd argument specified"));
            }
            if (!TryGetInteger(modulus, out m)) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("Integer#pow() 2nd argument not allowed unless all arguments are integers"));
            }
            BigInteger a;
            TryGetInteger(self, out a);
            // MRI's shortcut: 0 ** x is 0 for any modulus, 0 included, unless x is 0
            if (a.IsZero && !b.IsZero) {
                return ClrInteger.Zero;
            }
            bool negative = m.Sign < 0;
            if (negative) {
                m = -m;
            }
            if (m.IsZero) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(new DivideByZeroException("divided by 0"));
            }
            if (m.IsOne) {
                return ClrInteger.Zero;
            }

            a %= m;
            if (a.Sign < 0) {
                a += m;
            }
            BigInteger z = BigInteger.ModPow(a, b, m);
            if (negative && z.Sign > 0) {
                z -= m;
            }
            return Protocols.Normalize(z);
        }

        /// <summary>
        /// Integer#digits: the digits in the given base, least significant first. As in MRI
        /// (rb_int_digits), a negative receiver is refused before the base is even converted.
        /// </summary>
        [RubyMethod("digits")]
        public static RubyArray/*!*/ Digits(ConversionStorage<IntegerValue>/*!*/ integerCast, BinaryOpStorage/*!*/ newStorage,
            object/*!*/ self, [Optional]object radix) {

            BigInteger number;
            TryGetInteger(self, out number);
            if (number.Sign < 0) {
                throw CreateDomainError(newStorage, "out of domain");
            }

            BigInteger radixValue = (radix == Missing.Value) ? new BigInteger(10) : CastToBigInteger(integerCast, radix);
            if (radixValue.Sign < 0) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("negative radix"));
            }
            if (radixValue < 2) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError(String.Format("invalid radix {0}", radixValue)));
            }

            var result = new RubyArray();
            if (number.IsZero) {
                result.Add(ClrInteger.Zero);
                return result;
            }

            if (number <= Int64.MaxValue && radixValue <= Int64.MaxValue) {
                long n = (long)number, r = (long)radixValue;
                while (n > 0) {
                    result.Add(Protocols.Normalize(n % r));
                    n /= r;
                }
                return result;
            }

            if (radixValue <= 36) {
                // Integer#to_s's digits, which are subquadratic, read backwards
                string text = ClrInteger.ToRadixString(number, (int)radixValue);
                for (int i = text.Length - 1; i >= 0; i--) {
                    char c = text[i];
                    result.Add(ScriptingRuntimeHelpers.Int32ToObject(c <= '9' ? c - '0' : c - 'a' + 10));
                }
                return result;
            }

            // Dividing by the radix once per digit is quadratic (~200 ms for 100k bits in base 1000). Split by the
            // radix ** 2**k instead: powers[k] is that, and the largest is at most the number.
            var powers = new System.Collections.Generic.List<BigInteger> { radixValue };
            long numberBits = (long)number.GetBitLength();
            while (true) {
                // a square of b bits has at least 2b - 1 of them: past the number's, it need not be computed
                BigInteger last = powers[powers.Count - 1];
                if (2 * (long)last.GetBitLength() - 1 > numberBits) {
                    break;
                }
                BigInteger square = last * last;
                if (square > number) {
                    break;
                }
                powers.Add(square);
            }
            AddDigits(result, number, radixValue, powers, powers.Count - 1, false);
            return result;
        }

        /// <summary>
        /// Adds the digits of <paramref name="number"/>, which is less than radix ** 2**(level + 1), least significant first:
        /// exactly 2**(level + 1) of them, leading zeros included, when <paramref name="pad"/> is set.
        /// </summary>
        private static void AddDigits(RubyArray/*!*/ result, BigInteger number, BigInteger radix,
            System.Collections.Generic.List<BigInteger>/*!*/ powers, int level, bool pad) {

            if (number <= Int64.MaxValue && radix <= Int64.MaxValue) {
                long n = (long)number, r = (long)radix;
                long count = 0;
                while (n > 0) {
                    result.Add(Protocols.Normalize(n % r));
                    n /= r;
                    count++;
                }
                if (pad) {
                    for (long width = (level < 0) ? 1 : 2L << level; count < width; count++) {
                        result.Add(ClrInteger.Zero);
                    }
                }
                return;
            }
            if (level < 0) {
                // a single digit, at least as large as a long
                result.Add(Protocols.Normalize(number));
                return;
            }
            BigInteger high = BigInteger.DivRem(number, powers[level], out BigInteger low);
            if (high.IsZero && !pad) {
                AddDigits(result, low, radix, powers, level - 1, false);
            } else {
                AddDigits(result, low, radix, powers, level - 1, true);
                AddDigits(result, high, radix, powers, level - 1, pad);
            }
        }

        #endregion
    }
}
 
