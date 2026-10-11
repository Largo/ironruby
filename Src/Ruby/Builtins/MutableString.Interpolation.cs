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
using IronRuby.Runtime;

namespace IronRuby.Builtins {
    public partial class MutableString {

        /// <summary>
        /// The pieces an interpolation is built from, without an array to hold them when there are
        /// only a few: the struct type argument has the JIT compile ConcatLiterals once per shape.
        /// </summary>
        internal interface IConcatParts {
            int Count { get; }
            MutableString this[int index] { get; }
        }

        internal struct ConcatParts2 : IConcatParts {
            private readonly MutableString _p0, _p1;
            public ConcatParts2(MutableString p0, MutableString p1) { _p0 = p0; _p1 = p1; }
            public int Count { get { return 2; } }
            public MutableString this[int index] { get { return index == 0 ? _p0 : _p1; } }
        }

        internal struct ConcatParts3 : IConcatParts {
            private readonly MutableString _p0, _p1, _p2;
            public ConcatParts3(MutableString p0, MutableString p1, MutableString p2) { _p0 = p0; _p1 = p1; _p2 = p2; }
            public int Count { get { return 3; } }
            public MutableString this[int index] { get { return index == 0 ? _p0 : (index == 1 ? _p1 : _p2); } }
        }

        internal struct ConcatPartsN : IConcatParts {
            private readonly MutableString[] _parts;
            public ConcatPartsN(MutableString[]/*!*/ parts) { _parts = parts; }
            public int Count { get { return _parts.Length; } }
            public MutableString this[int index] { get { return _parts[index]; } }
        }

        /// <summary>
        /// Prepares a literal piece of an interpolation ("a" and "b" in "a#{x}b") to be shared by every
        /// evaluation of it: frozen, and with what it is made of already worked out, so that reading it
        /// never writes to it, from whichever thread.
        /// </summary>
        public static MutableString/*!*/ CreateSharedLiteralPart(MutableString/*!*/ literal) {
            literal.IsAscii();
            if (!literal.IsBinary) {
                literal.HasSurrogates();
            }
            return literal.Freeze();
        }

        public static MutableString/*!*/ ConcatLiterals(MutableString str1, MutableString str2) {
            var parts = new ConcatParts2(str1, str2);
            return ConcatLiterals(ref parts);
        }

        public static MutableString/*!*/ ConcatLiterals(MutableString str1, MutableString str2, MutableString str3) {
            var parts = new ConcatParts3(str1, str2, str3);
            return ConcatLiterals(ref parts);
        }

        public static MutableString/*!*/ ConcatLiterals(MutableString/*!*/[]/*!*/ parts) {
            var list = new ConcatPartsN(parts);
            return ConcatLiterals(ref list);
        }

        // The characters of a character representation, or the bytes of an ASCII binary one.
        private static int CopyCharsTo(Content/*!*/ content, char[]/*!*/ dest, int offset) {
            var str = content as StringContent;
            if (str != null) {
                string data = str.Data;
                data.CopyTo(0, dest, offset, data.Length);
                return data.Length;
            }

            var chars = content as CharArrayContent;
            if (chars != null) {
                chars.GetDataSpan().CopyTo(new Span<char>(dest, offset, chars.DataLength));
                return chars.DataLength;
            }

            int count;
            byte[] bytes = content.GetByteArray(out count);
            int written;
            System.Text.Ascii.ToUtf16(new ReadOnlySpan<byte>(bytes, 0, count), new Span<char>(dest, offset, count), out written);
            Debug.Assert(written == count);
            return count;
        }

        /// <summary>
        /// MRI's rb_str_concat_literals: the String "a#{x}b#{y}" builds out of its pieces - the literal
        /// ones and what #to_s made of the others. It starts out in the encoding of the first piece and
        /// each piece is appended as String#&lt;&lt; would, except that a US-ASCII result takes the
        /// encoding of any later piece that is not US-ASCII itself, so "a#{1}b" is in the source
        /// encoding although 1.to_s is US-ASCII. The pieces are only read: the literal ones are shared
        /// by every evaluation.
        /// </summary>
        internal static MutableString/*!*/ ConcatLiterals<TParts>(ref TParts parts) where TParts : struct, IConcatParts {
            int count = parts.Count;
            RubyEncoding encoding = null;
            bool allAscii = true;
            bool noSurrogates = true;
            int length = 0;

            // Common case first: every piece is ASCII, or in the one encoding the non-ASCII ones share.
            // Their characters can then simply be put one after another, into one array of the right
            // size. Anything else - and every incompatibility - is left to the general path below.
            for (int i = 0; i < count; i++) {
                MutableString part = parts[i];
                if (part == null) {
                    continue;
                }

                RubyEncoding partEncoding = part._encoding;
                bool partAscii = part.IsAscii();
                if (!partAscii && part.IsBinary) {
                    goto Slow;
                }

                if (encoding == null) {
                    encoding = partEncoding;
                } else if (partEncoding != encoding) {
                    if (!encoding.IsAsciiIdentity || !partEncoding.IsAsciiIdentity) {
                        goto Slow;
                    }

                    if (!partAscii) {
                        if (!allAscii) {
                            goto Slow;
                        }
                        // the result is all ASCII so far, so the piece's encoding takes over:
                        encoding = partEncoding;
                    }
                }

                if (encoding == RubyEncoding.Ascii && partEncoding != RubyEncoding.Ascii) {
                    encoding = partEncoding;
                }

                if (!partAscii) {
                    allAscii = false;
                    if (noSurrogates && !(part.KnowsSurrogates && !part.HasSurrogates())) {
                        noSurrogates = false;
                    }
                }

                // characters, or the bytes of an ASCII binary piece, one character each:
                length = checked(length + part._content.Count);
            }

            if (encoding == null) {
                return CreateMutable(RubyEncoding.Binary);
            }

            char[] chars = (length == 0) ? Utils.EmptyChars : new char[length];
            int offset = 0;
            for (int i = 0; i < count; i++) {
                MutableString part = parts[i];
                if (part == null) {
                    continue;
                }
                offset += CopyCharsTo(part._content, chars, offset);
            }
            Debug.Assert(offset == length);

            var result = new MutableString(new CharArrayContent(chars, length, null), encoding);
            if (encoding.IsAsciiIdentity) {
                uint flags = result._flags & ~(AsciiUnknownFlag | IsAsciiFlag);
                if (allAscii) {
                    flags = (flags & ~SurrogatesUnknownFlag) | IsAsciiFlag | NoSurrogatesFlag;
                } else if (noSurrogates) {
                    flags = (flags & ~SurrogatesUnknownFlag) | NoSurrogatesFlag;
                }
                result._flags = flags;
            }
            return result;

        Slow:
            MutableString str = null;
            for (int i = 0; i < count; i++) {
                MutableString part = parts[i];
                if (part == null) {
                    continue;
                }

                if (str == null) {
                    str = CreateMutable(part._encoding);
                }

                str.Append(part);
                if (part._encoding != RubyEncoding.Ascii && str._encoding == RubyEncoding.Ascii) {
                    str.ForceEncoding(part._encoding);
                }
            }
            return str;
        }
    }
}
