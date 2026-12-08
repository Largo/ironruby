/* ****************************************************************************
 *
 * IronRuby's pg gem: PG::Coder and its subclasses, and the encoder and decoder
 * functions behind PG::TextEncoder, PG::TextDecoder, PG::BinaryEncoder and
 * PG::BinaryDecoder - pg_coder.c, pg_text_encoder.c, pg_text_decoder.c,
 * pg_binary_encoder.c, pg_binary_decoder.c, pg_copy_coder.c and pg_record_coder.c.
 *
 * The C extension builds each coder class with a CFUNC constant holding its function
 * pointer; an instance picks its function up from that constant when it is allocated,
 * so a Ruby subclass of a C coder keeps the C function and a Ruby subclass of
 * PG::SimpleEncoder without one falls back to calling #encode.  The concrete classes are
 * created by pg_ext.rb with CFUNC set to a PgCoderFunction from here, which keeps that
 * behaviour.
 *
 * Where the C encoders make two passes (measure, then write into a buffer), these
 * make one and return the encoded String.
 *
 * This source code is subject to terms and conditions of the Apache License,
 * Version 2.0. A copy of the license can be found in the License.html file at
 * the root of this distribution.
 *
 * ***************************************************************************/

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Numerics;
using System.Runtime.InteropServices;
using IronRuby.Builtins;
using IronRuby.Runtime;
using Microsoft.Scripting.Runtime;
using static IronRuby.StandardLibrary.Pg.PgModule;

namespace IronRuby.StandardLibrary.Pg {

    /// <summary>An encoder: the value as a String in <paramref name="enc"/>.</summary>
    internal delegate MutableString PgEncFunc(RubyContext context, PgCoder coder, object value, RubyEncoding enc);

    /// <summary>A decoder: the Ruby value for <paramref name="length"/> bytes at <paramref name="start"/>.</summary>
    internal delegate object PgDecFunc(RubyContext context, PgCoder coder, byte[] data, int start, int length, int tuple, int field, RubyEncoding enc);

    /// <summary>The value of a coder class's CFUNC constant.</summary>
    public sealed class PgCoderFunction {
        internal readonly string Name;
        internal readonly PgEncFunc Enc;
        internal readonly PgDecFunc Dec;

        internal PgCoderFunction(string name, PgEncFunc enc, PgDecFunc dec) {
            Name = name;
            Enc = enc;
            Dec = dec;
        }

        public override string ToString() {
            return "PG::Coder::CFUNC(" + Name + ")";
        }
    }

    public static partial class PgModule {

        #region the coder classes

        [RubyClass("Coder")]
        public class PgCoder : RubyObject, IMemorySized {
            /// <summary>What the C extension's dsize reports: its t_pg_coder or larger struct.</summary>
            long IMemorySized.ExtraMemorySize {
                get { return this is PgCompositeCoder || this is PgCopyCoder || this is PgRecordCoder ? 56 : 40; }
            }

            internal PgEncFunc EncFunc;
            internal PgDecFunc DecFunc;
            internal uint Oid;
            internal int Format;
            internal int Flags;

            // PG::CompositeCoder
            internal PgCoder Elem;
            internal bool NeedsQuotation = true;
            internal byte Delimiter = (byte)',';
            internal int Dimensions = -1;

            // PG::CopyCoder and PG::RecordCoder
            internal PgTypeMap TypeMap;
            internal MutableString NullString;
            internal byte CopyDelimiter = (byte)'\t';

            internal const int TimestampDbLocal = 0x1;
            internal const int TimestampAppLocal = 0x2;
            internal const int FormatErrorMask = 0xc;
            internal const int FormatErrorToRaise = 0x4;
            internal const int FormatErrorToString = 0x8;
            internal const int FormatErrorToPartial = 0xc;

            public PgCoder(RubyClass/*!*/ rubyClass)
                : base(rubyClass) {
                if (!IsAllocatable) {
                    throw RubyExceptions.CreateTypeError("PG::Coder cannot be instantiated directly");
                }
                object cfunc;
                PgCoderFunction function = null;
                if (rubyClass.TryResolveConstant(null, "CFUNC", out cfunc)) {
                    function = cfunc as PgCoderFunction;
                }
                if (IsEncoder) {
                    EncFunc = function != null ? function.Enc : null;
                } else {
                    DecFunc = function != null ? function.Dec : null;
                }
                var context = rubyClass.Context;
                context.SetInstanceVariable(this, "@name", null);
                if (this is PgCompositeEncoder || this is PgCompositeDecoder) {
                    context.SetInstanceVariable(this, "@elements_type", null);
                }
                if (this is PgCopyEncoder || this is PgCopyDecoder) {
                    TypeMap = PgTypeMapAllStrings.Instance(context);
                    NullString = MutableString.CreateAscii("\\N");
                }
                if (this is PgRecordEncoder || this is PgRecordDecoder) {
                    TypeMap = PgTypeMapAllStrings.Instance(context);
                }
            }

            protected virtual bool IsAllocatable {
                get { return false; }
            }

            internal virtual bool IsEncoder {
                get { return false; }
            }

            protected override RubyObject/*!*/ CreateInstance() {
                return (RubyObject)Activator.CreateInstance(GetType(), ImmediateClass.NominalClass);
            }

            internal RubyContext/*!*/ Context {
                get { return ImmediateClass.Context; }
            }

            internal static void CheckFrozen(RubyObject/*!*/ self) {
                if (self.IsFrozen) {
                    throw RubyExceptions.CreateObjectFrozenError(self.ImmediateClass.Context, self);
                }
            }

            [RubyMethod("oid=")]
            public static object SetOid(RubyContext/*!*/ context, PgCoder/*!*/ self, object oid) {
                CheckFrozen(self);
                self.Oid = PgRuby.ToUInt(context, oid);
                return oid;
            }

            [RubyMethod("oid")]
            public static object GetOid(PgCoder/*!*/ self) {
                return PgRuby.Integer((long)self.Oid);
            }

            [RubyMethod("format=")]
            public static object SetFormat(RubyContext/*!*/ context, PgCoder/*!*/ self, object format) {
                CheckFrozen(self);
                self.Format = PgRuby.ToInt(context, format);
                return format;
            }

            [RubyMethod("format")]
            public static int GetFormat(PgCoder/*!*/ self) {
                return self.Format;
            }

            [RubyMethod("flags=")]
            public static object SetFlags(RubyContext/*!*/ context, PgCoder/*!*/ self, object flags) {
                CheckFrozen(self);
                self.Flags = PgRuby.ToInt(context, flags);
                return flags;
            }

            [RubyMethod("flags")]
            public static int GetFlags(PgCoder/*!*/ self) {
                return self.Flags;
            }

            /// <summary>pg_coder_encode: aliased to #encode by the concrete encoder classes.</summary>
            [RubyMethod("__pg_encode", RubyMethodAttributes.PrivateInstance)]
            public static object Encode(RubyContext/*!*/ context, PgCoder/*!*/ self, params object[]/*!*/ args) {
                if (args.Length < 1 || args.Length > 2) {
                    throw RubyExceptions.CreateArgumentError(String.Format("wrong number of arguments ({0} for 1..2)", args.Length));
                }
                RubyEncoding enc = args.Length == 1 ? RubyEncoding.Binary : PgRuby.ToEncoding(context, args[1]);
                object value = args[0];
                if (value == null) {
                    return null;
                }
                if (self.EncFunc == null) {
                    throw RubyExceptions.CreateRuntimeError("no encoder function defined");
                }
                return self.EncFunc(context, self, value, enc);
            }

            /// <summary>pg_coder_decode: aliased to #decode by the concrete decoder classes.</summary>
            [RubyMethod("__pg_decode", RubyMethodAttributes.PrivateInstance)]
            public static object Decode(RubyContext/*!*/ context, PgCoder/*!*/ self, params object[]/*!*/ args) {
                if (args.Length < 1 || args.Length > 3) {
                    throw RubyExceptions.CreateArgumentError(String.Format("wrong number of arguments ({0} for 1..3)", args.Length));
                }
                int tuple = -1, field = -1;
                if (args.Length >= 3) {
                    tuple = PgRuby.ToInt(context, args[1]);
                    field = PgRuby.ToInt(context, args[2]);
                }
                if (args[0] == null) {
                    return null;
                }
                MutableString str = self.Format == 0 ? PgRuby.StringValueCStr(context, args[0]) : PgRuby.StringValue(context, args[0]);
                if (self.DecFunc == null) {
                    throw RubyExceptions.CreateRuntimeError("no decoder function defined");
                }
                byte[] bytes = str.ToByteArray();
                return self.DecFunc(context, self, bytes, 0, bytes.Length, tuple, field, str.Encoding);
            }

            /// <summary>Used by pg_ext.rb to build the concrete coder classes.</summary>
            [RubyMethod("__pg_cfunc", RubyMethodAttributes.PublicSingleton)]
            public static PgCoderFunction GetFunction(RubyClass/*!*/ self, [NotNull]RubySymbol/*!*/ name) {
                PgCoderFunction function;
                if (!PgCodecs.Functions.TryGetValue(name.ToString(), out function)) {
                    throw RubyExceptions.CreateArgumentError("unknown coder function " + name.ToString());
                }
                return function;
            }
        }

        [RubyClass("SimpleCoder")]
        public class PgSimpleCoder : PgCoder {
            public PgSimpleCoder(RubyClass/*!*/ rubyClass) : base(rubyClass) { }
        }

        [RubyClass("SimpleEncoder")]
        public class PgSimpleEncoder : PgSimpleCoder {
            public PgSimpleEncoder(RubyClass/*!*/ rubyClass) : base(rubyClass) { }
            protected override bool IsAllocatable { get { return true; } }
            internal override bool IsEncoder { get { return true; } }
        }

        [RubyClass("SimpleDecoder")]
        public class PgSimpleDecoder : PgSimpleCoder {
            public PgSimpleDecoder(RubyClass/*!*/ rubyClass) : base(rubyClass) { }
            protected override bool IsAllocatable { get { return true; } }
        }

        [RubyClass("CompositeCoder")]
        public class PgCompositeCoder : PgCoder {
            public PgCompositeCoder(RubyClass/*!*/ rubyClass) : base(rubyClass) { }

            [RubyMethod("elements_type=")]
            public static object SetElementsType(RubyContext/*!*/ context, PgCompositeCoder/*!*/ self, object elemType) {
                CheckFrozen(self);
                if (elemType == null) {
                    self.Elem = null;
                } else if (elemType is PgCoder) {
                    self.Elem = (PgCoder)elemType;
                } else {
                    throw RubyExceptions.CreateTypeError(String.Format("wrong elements type {0} (expected some kind of PG::Coder)", PgRuby.TypeName(context, elemType)));
                }
                context.SetInstanceVariable(self, "@elements_type", elemType);
                return elemType;
            }

            [RubyMethod("needs_quotation=")]
            public static object SetNeedsQuotation(PgCompositeCoder/*!*/ self, object value) {
                CheckFrozen(self);
                self.NeedsQuotation = Protocols.IsTrue(value);
                return value;
            }

            [RubyMethod("needs_quotation?")]
            public static bool GetNeedsQuotation(PgCompositeCoder/*!*/ self) {
                return self.NeedsQuotation;
            }

            [RubyMethod("delimiter=")]
            public static object SetDelimiter(RubyContext/*!*/ context, PgCompositeCoder/*!*/ self, object delimiter) {
                CheckFrozen(self);
                var str = PgRuby.StringValue(context, delimiter);
                if (str.GetByteCount() != 1) {
                    throw RubyExceptions.CreateArgumentError("delimiter size must be one byte");
                }
                self.Delimiter = str.GetByte(0);
                return delimiter;
            }

            [RubyMethod("delimiter")]
            public static MutableString/*!*/ GetDelimiter(PgCompositeCoder/*!*/ self) {
                return MutableString.CreateBinary(new[] { self.Delimiter }, RubyEncoding.Binary);
            }

            [RubyMethod("dimensions=")]
            public static object SetDimensions(RubyContext/*!*/ context, PgCompositeCoder/*!*/ self, object dimensions) {
                CheckFrozen(self);
                if (dimensions != null && PgRuby.ToInt(context, dimensions) < 0) {
                    throw RubyExceptions.CreateArgumentError("dimensions must be nil or >= 0");
                }
                self.Dimensions = dimensions == null ? -1 : PgRuby.ToInt(context, dimensions);
                return dimensions;
            }

            [RubyMethod("dimensions")]
            public static object GetDimensions(PgCompositeCoder/*!*/ self) {
                return self.Dimensions < 0 ? null : ScriptingRuntimeHelpers.Int32ToObject(self.Dimensions);
            }
        }

        [RubyClass("CompositeEncoder")]
        public class PgCompositeEncoder : PgCompositeCoder {
            public PgCompositeEncoder(RubyClass/*!*/ rubyClass) : base(rubyClass) { }
            protected override bool IsAllocatable { get { return true; } }
            internal override bool IsEncoder { get { return true; } }
        }

        [RubyClass("CompositeDecoder")]
        public class PgCompositeDecoder : PgCompositeCoder {
            public PgCompositeDecoder(RubyClass/*!*/ rubyClass) : base(rubyClass) { }
            protected override bool IsAllocatable { get { return true; } }
        }

        [RubyClass("CopyCoder")]
        public class PgCopyCoder : PgCoder {
            public PgCopyCoder(RubyClass/*!*/ rubyClass) : base(rubyClass) { }

            [RubyMethod("type_map=")]
            public static object SetTypeMap(RubyContext/*!*/ context, PgCopyCoder/*!*/ self, object typeMap) {
                CheckFrozen(self);
                var tm = typeMap as PgTypeMap;
                if (tm == null) {
                    throw RubyExceptions.CreateTypeError(String.Format("wrong elements type {0} (expected some kind of PG::TypeMap)", PgRuby.TypeName(context, typeMap)));
                }
                self.TypeMap = tm;
                return typeMap;
            }

            [RubyMethod("type_map")]
            public static object GetTypeMap(PgCopyCoder/*!*/ self) {
                return self.TypeMap;
            }

            [RubyMethod("delimiter=")]
            public static object SetDelimiter(RubyContext/*!*/ context, PgCopyCoder/*!*/ self, object delimiter) {
                CheckFrozen(self);
                var str = PgRuby.StringValue(context, delimiter);
                if (str.GetByteCount() != 1) {
                    throw RubyExceptions.CreateArgumentError("delimiter size must be one byte");
                }
                self.CopyDelimiter = str.GetByte(0);
                return delimiter;
            }

            [RubyMethod("delimiter")]
            public static MutableString/*!*/ GetDelimiter(PgCopyCoder/*!*/ self) {
                return MutableString.CreateBinary(new[] { self.CopyDelimiter }, RubyEncoding.Binary);
            }

            [RubyMethod("null_string=")]
            public static object SetNullString(RubyContext/*!*/ context, PgCopyCoder/*!*/ self, object nullString) {
                CheckFrozen(self);
                self.NullString = PgRuby.StringValue(context, nullString);
                return nullString;
            }

            [RubyMethod("null_string")]
            public static MutableString GetNullString(PgCopyCoder/*!*/ self) {
                return self.NullString;
            }
        }

        [RubyClass("CopyEncoder")]
        public class PgCopyEncoder : PgCopyCoder {
            public PgCopyEncoder(RubyClass/*!*/ rubyClass) : base(rubyClass) { }
            protected override bool IsAllocatable { get { return true; } }
            internal override bool IsEncoder { get { return true; } }
        }

        [RubyClass("CopyDecoder")]
        public class PgCopyDecoder : PgCopyCoder {
            public PgCopyDecoder(RubyClass/*!*/ rubyClass) : base(rubyClass) { }
            protected override bool IsAllocatable { get { return true; } }
        }

        [RubyClass("RecordCoder")]
        public class PgRecordCoder : PgCoder {
            public PgRecordCoder(RubyClass/*!*/ rubyClass) : base(rubyClass) { }

            [RubyMethod("type_map=")]
            public static object SetTypeMap(RubyContext/*!*/ context, PgRecordCoder/*!*/ self, object typeMap) {
                CheckFrozen(self);
                var tm = typeMap as PgTypeMap;
                if (tm == null) {
                    throw RubyExceptions.CreateTypeError(String.Format("wrong elements type {0} (expected some kind of PG::TypeMap)", PgRuby.TypeName(context, typeMap)));
                }
                self.TypeMap = tm;
                return typeMap;
            }

            [RubyMethod("type_map")]
            public static object GetTypeMap(PgRecordCoder/*!*/ self) {
                return self.TypeMap;
            }
        }

        [RubyClass("RecordEncoder")]
        public class PgRecordEncoder : PgRecordCoder {
            public PgRecordEncoder(RubyClass/*!*/ rubyClass) : base(rubyClass) { }
            protected override bool IsAllocatable { get { return true; } }
            internal override bool IsEncoder { get { return true; } }
        }

        [RubyClass("RecordDecoder")]
        public class PgRecordDecoder : PgRecordCoder {
            public PgRecordDecoder(RubyClass/*!*/ rubyClass) : base(rubyClass) { }
            protected override bool IsAllocatable { get { return true; } }
        }

        #endregion
    }

    /// <summary>The encoder and decoder functions.</summary>
    internal static class PgCodecs {

        internal static readonly Dictionary<string, PgCoderFunction> Functions = new Dictionary<string, PgCoderFunction>();

        // The fall-backs, compared by reference where the C code compares function pointers.
        internal static readonly PgEncFunc EncToS = EncodeToS;
        internal static readonly PgEncFunc TextEncInRuby = TextEncodeInRuby;
        internal static readonly PgDecFunc TextDecString = TextDecodeString;
        internal static readonly PgDecFunc BinDecBytea = BinaryDecodeBytea;
        internal static readonly PgDecFunc TextDecInRuby = TextDecodeInRuby;
        internal static readonly PgDecFunc BinDecInRuby = BinaryDecodeInRuby;

        private static void Enc(string name, PgEncFunc func) {
            Functions[name] = new PgCoderFunction(name, func, null);
        }

        private static void Dec(string name, PgDecFunc func) {
            Functions[name] = new PgCoderFunction(name, null, func);
        }

        static PgCodecs() {
            Enc("text_enc_boolean", TextEncodeBoolean);
            Enc("text_enc_integer", TextEncodeInteger);
            Enc("text_enc_float", TextEncodeFloat);
            Enc("text_enc_numeric", TextEncodeNumeric);
            Enc("text_enc_string", EncToS);
            Enc("text_enc_bytea", TextEncodeBytea);
            Enc("text_enc_identifier", TextEncodeIdentifier);
            Enc("text_enc_array", TextEncodeArray);
            Enc("text_enc_quoted_literal", TextEncodeQuotedLiteral);
            Enc("text_enc_to_base64", TextEncodeToBase64);
            Enc("text_enc_copy_row", TextEncodeCopyRow);
            Enc("text_enc_record", TextEncodeRecord);

            Enc("bin_enc_boolean", BinaryEncodeBoolean);
            Enc("bin_enc_int2", BinaryEncodeInt2);
            Enc("bin_enc_int4", BinaryEncodeInt4);
            Enc("bin_enc_int8", BinaryEncodeInt8);
            Enc("bin_enc_float4", BinaryEncodeFloat4);
            Enc("bin_enc_float8", BinaryEncodeFloat8);
            Enc("bin_enc_string", EncToS);
            Enc("bin_enc_bytea", EncToS);
            Enc("bin_enc_timestamp", BinaryEncodeTimestamp);
            Enc("bin_enc_date", BinaryEncodeDate);
            Enc("bin_enc_array", BinaryEncodeArray);
            Enc("bin_enc_from_base64", BinaryEncodeFromBase64);
            Enc("bin_enc_copy_row", BinaryEncodeCopyRow);

            Dec("text_dec_boolean", TextDecodeBoolean);
            Dec("text_dec_integer", TextDecodeInteger);
            Dec("text_dec_float", TextDecodeFloat);
            Dec("text_dec_numeric", TextDecodeNumeric);
            Dec("text_dec_string", TextDecString);
            Dec("text_dec_bytea", TextDecodeBytea);
            Dec("text_dec_identifier", TextDecodeIdentifier);
            Dec("text_dec_timestamp", TextDecodeTimestamp);
            Dec("text_dec_inet", TextDecodeInet);
            Dec("text_dec_array", TextDecodeArray);
            Dec("text_dec_from_base64", TextDecodeFromBase64);
            Dec("text_dec_copy_row", TextDecodeCopyRow);
            Dec("text_dec_record", TextDecodeRecord);

            Dec("bin_dec_boolean", BinaryDecodeBoolean);
            Dec("bin_dec_integer", BinaryDecodeInteger);
            Dec("bin_dec_float", BinaryDecodeFloat);
            Dec("bin_dec_string", TextDecString);
            Dec("bin_dec_bytea", BinDecBytea);
            Dec("bin_dec_timestamp", BinaryDecodeTimestamp);
            Dec("bin_dec_date", BinaryDecodeDate);
            Dec("bin_dec_array", BinaryDecodeArray);
            Dec("bin_dec_to_base64", BinaryDecodeToBase64);
            Dec("bin_dec_copy_row", BinaryDecodeCopyRow);
        }

        internal static PgEncFunc EncFuncOf(PgCoder coder) {
            if (coder == null) {
                return EncToS;
            }
            return coder.EncFunc ?? TextEncInRuby;
        }

        internal static PgDecFunc DecFuncOf(PgCoder coder, int format) {
            if (coder == null) {
                return format != 0 ? BinDecBytea : TextDecString;
            }
            return coder.DecFunc ?? (format != 0 ? BinDecInRuby : TextDecInRuby);
        }

        /// <summary>Runs an encoder with the rules the C encoders' first pass applies.</summary>
        internal static MutableString Encode(RubyContext context, PgCoder coder, object value, RubyEncoding enc) {
            return EncFuncOf(coder)(context, coder, value, enc);
        }

        #region helpers

        private static MutableString NewBinary(List<byte> bytes, RubyEncoding enc) {
            return MutableString.CreateBinary(bytes.ToArray(), enc);
        }

        private static MutableString Ascii(string s, RubyEncoding enc) {
            // the digits and punctuation encoders produce are the same bytes in every
            // ASCII-compatible encoding
            var bytes = new byte[s.Length];
            for (int i = 0; i < s.Length; i++) {
                bytes[i] = (byte)s[i];
            }
            return MutableString.CreateBinary(bytes, enc);
        }

        private static void WriteNbo16(List<byte> o, int v) {
            o.Add((byte)(v >> 8));
            o.Add((byte)v);
        }

        private static void WriteNbo32(List<byte> o, long v) {
            o.Add((byte)(v >> 24));
            o.Add((byte)(v >> 16));
            o.Add((byte)(v >> 8));
            o.Add((byte)v);
        }

        private static void WriteNbo64(List<byte> o, long v) {
            for (int shift = 56; shift >= 0; shift -= 8) {
                o.Add((byte)(v >> shift));
            }
        }

        private static short ReadNbo16(byte[] d, int p) {
            return (short)((d[p] << 8) | d[p + 1]);
        }

        private static int ReadNbo32(byte[] d, int p) {
            return (d[p] << 24) | (d[p + 1] << 16) | (d[p + 2] << 8) | d[p + 3];
        }

        private static long ReadNbo64(byte[] d, int p) {
            return ((long)(uint)ReadNbo32(d, p) << 32) | (uint)ReadNbo32(d, p + 4);
        }

        /// <summary>pg_obj_to_i: Integer and Float pass, anything else is asked for #to_i.</summary>
        internal static object ObjToI(RubyContext context, object value) {
            if (value is int || value is long || value is BigInteger || value is double) {
                return value;
            }
            return PgRuby.Call(context, value, "to_i");
        }

        private static bool IsFixnum(object value) {
            if (value is int) return true;
            if (value is long) return true;
            if (value is BigInteger) {
                var b = (BigInteger)value;
                return b >= Int64.MinValue / 2 && b <= Int64.MaxValue / 2;
            }
            return false;
        }

        #endregion

        #region the fall-backs

        /// <summary>pg_coder_enc_to_s: #to_s, exported to the target encoding.</summary>
        private static MutableString EncodeToS(RubyContext context, PgCoder coder, object value, RubyEncoding enc) {
            var str = PgRuby.AsString(context, value);
            return str.Encoding == enc ? str : PgRuby.ExportToEnc(str, enc);
        }

        /// <summary>pg_text_enc_in_ruby: an encoder class whose #encode is written in Ruby.</summary>
        private static MutableString TextEncodeInRuby(RubyContext context, PgCoder coder, object value, RubyEncoding enc) {
            object method = PgRuby.Call(context, coder, "method", context.EncodeIdentifier("encode"));
            int arity = PgRuby.ToInt(context, PgRuby.Call(context, method, "arity"));
            if (arity == 1) {
                var outStr = PgRuby.StringValue(context, PgRuby.Call(context, coder, "encode", value));
                return PgRuby.ExportToEnc(outStr, enc);
            }
            return PgRuby.StringValue(context, PgRuby.Call(context, coder, "encode", value, enc));
        }

        internal static object TextDecodeString(RubyContext context, PgCoder coder, byte[] data, int start, int length, int tuple, int field, RubyEncoding enc) {
            return PgRuby.NewString(data, start, length, enc);
        }

        internal static object BinaryDecodeBytea(RubyContext context, PgCoder coder, byte[] data, int start, int length, int tuple, int field, RubyEncoding enc) {
            return PgRuby.NewString(data, start, length, RubyEncoding.Binary);
        }

        private static object TextDecodeInRuby(RubyContext context, PgCoder coder, byte[] data, int start, int length, int tuple, int field, RubyEncoding enc) {
            var str = TextDecodeString(context, coder, data, start, length, tuple, field, enc);
            return PgRuby.Call(context, coder, "decode", str, ScriptingRuntimeHelpers.Int32ToObject(tuple), ScriptingRuntimeHelpers.Int32ToObject(field));
        }

        private static object BinaryDecodeInRuby(RubyContext context, PgCoder coder, byte[] data, int start, int length, int tuple, int field, RubyEncoding enc) {
            var str = BinaryDecodeBytea(context, coder, data, start, length, tuple, field, enc);
            return PgRuby.Call(context, coder, "decode", str, ScriptingRuntimeHelpers.Int32ToObject(tuple), ScriptingRuntimeHelpers.Int32ToObject(field));
        }

        #endregion

        #region text encoders

        private static MutableString TextEncodeBoolean(RubyContext context, PgCoder coder, object value, RubyEncoding enc) {
            if (value is bool) {
                return Ascii((bool)value ? "t" : "f", enc);
            }
            if (value is int || value is long || value is BigInteger) {
                BigInteger v = value is int ? (int)value : value is long ? (long)value : (BigInteger)value;
                if (v >= Int64.MinValue && v <= Int64.MaxValue) {
                    long l = (long)v;
                    if (l == 0) return Ascii("0", enc);
                    if (l == 1) return Ascii("1", enc);
                } else {
                    throw RubyExceptions.CreateRangeError("bignum too big to convert into 'long'");
                }
                return TextEncodeInteger(context, coder, value, enc);
            }
            return EncodeToS(context, coder, value, enc);
        }

        private static MutableString TextEncodeInteger(RubyContext context, PgCoder coder, object value, RubyEncoding enc) {
            object intermediate = ObjToI(context, value);
            if (IsFixnum(intermediate)) {
                long l = intermediate is int ? (int)intermediate : intermediate is long ? (long)intermediate : (long)(BigInteger)intermediate;
                return Ascii(l.ToString(CultureInfo.InvariantCulture), enc);
            }
            return EncodeToS(context, coder, intermediate, enc);
        }

        private const int MaxDoubleDigits = 16;

        private static int Frexp(double d) {
            // the exponent of frexp: d = m * 2^e with 0.5 <= m < 1
            long bits = BitConverter.DoubleToInt64Bits(d);
            int exp = (int)((bits >> 52) & 0x7ff);
            if (exp == 0) {
                // subnormal
                long mantissa = bits & 0xfffffffffffffL;
                if (mantissa == 0) {
                    return 0;
                }
                int e = -1022;
                while ((mantissa & (1L << 52)) == 0) {
                    mantissa <<= 1;
                    e--;
                }
                return e + 1;
            }
            return exp - 1022;
        }

        /// <summary>pg_text_enc_float: the digits of "%.16E", laid out the way Float#to_s lays them out.</summary>
        internal static string FormatFloat(double dvalue) {
            if (Double.IsInfinity(dvalue)) {
                return dvalue < 0 ? "-Infinity" : "Infinity";
            }
            if (Double.IsNaN(dvalue)) {
                return "NaN";
            }
            var o = new char[1 + MaxDoubleDigits + 1 + 1 + 1 + 3 + 4];
            int neg = 0;
            int pos = 0;
            if (dvalue < 0) {
                dvalue = -dvalue;
                o[pos++] = '-';
                neg++;
            }
            int exp2i = Frexp(dvalue);
            int exp10i = (int)Math.Floor(exp2i * 0.30102999566398114);
            ulong ll = (ulong)(dvalue * Math.Pow(10, MaxDoubleDigits - 1 - exp10i) + 0.5);
            if (ll < 1000000000000000UL) {
                exp10i--;
                ll *= 10;
            }
            int len = 0;
            ulong remainder, oldval;
            if (exp10i <= -5 || exp10i >= 15) {
                // exponent format
                for (int i = MaxDoubleDigits; i > 1; i--) {
                    oldval = ll;
                    ll /= 10;
                    remainder = oldval - ll * 10;
                    if (remainder != 0 || len != 0) {
                        o[pos + i] = (char)('0' + remainder);
                        len++;
                    }
                }
                if (len != 0) {
                    o[pos + 1] = '.';
                    len++;
                }
                oldval = ll;
                ll /= 10;
                remainder = oldval - ll * 10;
                o[pos] = (char)('0' + remainder);
                len++;
                // the digits between were written sparse from the right: compact them
                var s = new System.Text.StringBuilder();
                s.Append(o, 0, pos);
                s.Append(o[pos]);
                if (len > 1) {
                    s.Append('.');
                    for (int i = 2; i <= MaxDoubleDigits; i++) {
                        if (o[pos + i] != '\0') {
                            s.Append(o[pos + i]);
                        }
                    }
                }
                s.Append('e');
                s.Append(exp10i.ToString(CultureInfo.InvariantCulture));
                return s.ToString();
            } else {
                int lz = exp10i < 0 ? 0 : exp10i;
                var buf = new char[MaxDoubleDigits + 32];
                int top = MaxDoubleDigits - (exp10i < 0 ? exp10i : 0);
                for (int i = top; i >= 0; i--) {
                    oldval = ll;
                    ll /= 10;
                    remainder = oldval - ll * 10;
                    if (i - 1 == lz) {
                        buf[i--] = '.';
                        len++;
                    }
                    if (remainder != 0 || len != 0 || i - 2 == lz) {
                        buf[i] = (char)('0' + remainder);
                        len++;
                    }
                }
                var s = new System.Text.StringBuilder();
                s.Append(o, 0, pos);
                for (int i = 0; i < buf.Length; i++) {
                    if (buf[i] != '\0') {
                        s.Append(buf[i]);
                    }
                }
                return s.ToString();
            }
        }

        private static MutableString TextEncodeFloat(RubyContext context, PgCoder coder, object value, RubyEncoding enc) {
            return Ascii(FormatFloat(PgRuby.ToDouble(context, value)), enc);
        }

        private static MutableString TextEncodeNumeric(RubyContext context, PgCoder coder, object value, RubyEncoding enc) {
            if (value is int || value is long || value is BigInteger) {
                return TextEncodeInteger(context, coder, value, enc);
            }
            if (value is double) {
                return TextEncodeFloat(context, coder, value, enc);
            }
            object bigDecimal = PgRuby.Constant(context, context.ObjectClass, "BigDecimal");
            if (bigDecimal is RubyModule && context.IsKindOf(value, (RubyModule)bigDecimal)) {
                return PgRuby.StringValue(context, PgRuby.Call(context, value, "to_s", MutableString.CreateAscii("F")));
            }
            return EncodeToS(context, coder, value, enc);
        }

        private const string HexTable = "0123456789abcdef";

        private static MutableString TextEncodeBytea(RubyContext context, PgCoder coder, object value, RubyEncoding enc) {
            byte[] input = PgRuby.AsString(context, value).ToByteArray();
            var o = new byte[2 + input.Length * 2];
            o[0] = (byte)'\\';
            o[1] = (byte)'x';
            for (int i = 0; i < input.Length; i++) {
                o[2 + i * 2] = (byte)HexTable[input[i] >> 4];
                o[3 + i * 2] = (byte)HexTable[input[i] & 0xf];
            }
            return MutableString.CreateBinary(o, enc);
        }

        private static bool IsArraySpace(byte c) {
            return c == ' ' || c == '\t' || c == '\n' || c == '\r' || c == '\v' || c == '\f';
        }

        /// <summary>quote_array_buffer.</summary>
        private static void QuoteArrayElement(PgCoder composite, byte[] p, List<byte> o) {
            int len = p.Length;
            bool needquote;
            if (len == 0) {
                needquote = true;
            } else if (len == 4 && (p[0] | 0x20) == 'n' && (p[1] | 0x20) == 'u' && (p[2] | 0x20) == 'l' && (p[3] | 0x20) == 'l') {
                needquote = true;
            } else {
                needquote = false;
            }
            for (int i = 0; i < len && !needquote; i++) {
                byte ch = p[i];
                if (ch == '"' || ch == '\\' || ch == '{' || ch == '}' || ch == composite.Delimiter ||
                    ch == ' ' || ch == '\t' || ch == '\n' || ch == '\r' || ch == '\v' || ch == '\f') {
                    needquote = true;
                }
            }
            if (!needquote) {
                o.AddRange(p);
                return;
            }
            o.Add((byte)'"');
            foreach (byte ch in p) {
                if (ch == '"' || ch == '\\') {
                    o.Add((byte)'\\');
                }
                o.Add(ch);
            }
            o.Add((byte)'"');
        }

        private static void QuoteLiteral(byte[] p, List<byte> o) {
            o.Add((byte)'\'');
            foreach (byte ch in p) {
                if (ch == '\'') {
                    o.Add((byte)'\'');
                }
                o.Add(ch);
            }
            o.Add((byte)'\'');
        }

        private static void WriteArray(RubyContext context, PgCoder self, RubyArray value, List<byte> o, bool quote, RubyEncoding enc, int dimension) {
            o.Add((byte)'{');
            if (value.Count == 0 && self.Dimensions >= 0 && dimension != self.Dimensions) {
                throw RubyExceptions.CreateArgumentError(String.Format("less array dimensions to encode ({0}) than expected ({1})", dimension, self.Dimensions));
            }
            for (int i = 0; i < value.Count; i++) {
                object entry = value[i];
                if (i > 0) {
                    o.Add(self.Delimiter);
                }
                if (entry == null) {
                    if (self.Dimensions >= 0 && dimension != self.Dimensions) {
                        throw RubyExceptions.CreateArgumentError(String.Format("less array dimensions to encode ({0}) than expected ({1})", dimension, self.Dimensions));
                    }
                    o.Add((byte)'N'); o.Add((byte)'U'); o.Add((byte)'L'); o.Add((byte)'L');
                    continue;
                }
                var array = entry as RubyArray;
                if (array != null && (self.Dimensions < 0 || dimension < self.Dimensions)) {
                    WriteArray(context, self, array, o, quote, enc, dimension + 1);
                    continue;
                }
                if (self.Dimensions >= 0 && dimension != self.Dimensions) {
                    throw RubyExceptions.CreateArgumentError(String.Format("less array dimensions to encode ({0}) than expected ({1})", dimension, self.Dimensions));
                }
                byte[] encoded = Encode(context, self.Elem, entry, enc).ToByteArray();
                if (quote) {
                    QuoteArrayElement(self, encoded, o);
                } else {
                    o.AddRange(encoded);
                }
            }
            o.Add((byte)'}');
        }

        private static MutableString TextEncodeArray(RubyContext context, PgCoder coder, object value, RubyEncoding enc) {
            var array = value as RubyArray;
            if (array == null) {
                return EncodeToS(context, coder, value, enc);
            }
            var o = new List<byte>();
            WriteArray(context, coder, array, o, coder.NeedsQuotation, enc, 1);
            return NewBinary(o, enc);
        }

        private static void QuoteIdentifierBytes(byte[] p, List<byte> o) {
            o.Add((byte)'"');
            foreach (byte c in p) {
                if (c == '"') {
                    o.Add((byte)'"');
                } else if (c == 0) {
                    throw RubyExceptions.CreateArgumentError("string contains null byte");
                }
                o.Add(c);
            }
            o.Add((byte)'"');
        }

        /// <summary>pg_text_enc_identifier (also PG::Connection.quote_ident).</summary>
        internal static MutableString TextEncodeIdentifier(RubyContext context, PgCoder coder, object value, RubyEncoding enc) {
            var o = new List<byte>();
            var array = value as RubyArray;
            if (array != null) {
                for (int i = 0; i < array.Count; i++) {
                    var entry = PgRuby.StringValue(context, array[i]);
                    if (entry.Encoding != enc) {
                        entry = PgRuby.ExportToEnc(entry, enc);
                    }
                    QuoteIdentifierBytes(entry.ToByteArray(), o);
                    if (i < array.Count - 1) {
                        o.Add((byte)'.');
                    }
                }
            } else {
                var str = PgRuby.StringValue(context, value);
                if (str.Encoding != enc) {
                    str = PgRuby.ExportToEnc(str, enc);
                }
                QuoteIdentifierBytes(str.ToByteArray(), o);
            }
            return NewBinary(o, enc);
        }

        private static MutableString TextEncodeQuotedLiteral(RubyContext context, PgCoder coder, object value, RubyEncoding enc) {
            byte[] encoded = Encode(context, coder.Elem, value, enc).ToByteArray();
            var o = new List<byte>();
            if (coder.NeedsQuotation) {
                QuoteLiteral(encoded, o);
            } else {
                o.AddRange(encoded);
            }
            return NewBinary(o, enc);
        }

        private const string Base64Table = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

        internal static byte[] Base64Encode(byte[] input) {
            int len = input.Length;
            var o = new byte[(len + 2) / 3 * 4];
            int op = 0;
            int i = 0;
            for (; i + 2 < len; i += 3) {
                int triple = (input[i] << 16) | (input[i + 1] << 8) | input[i + 2];
                o[op++] = (byte)Base64Table[(triple >> 18) & 0x3f];
                o[op++] = (byte)Base64Table[(triple >> 12) & 0x3f];
                o[op++] = (byte)Base64Table[(triple >> 6) & 0x3f];
                o[op++] = (byte)Base64Table[triple & 0x3f];
            }
            int part = len - i;
            if (part > 0) {
                int byte0 = input[i];
                int byte1 = part > 1 ? input[i + 1] : 0;
                int triple = (byte0 << 16) | (byte1 << 8);
                o[op++] = (byte)Base64Table[(triple >> 18) & 0x3f];
                o[op++] = (byte)Base64Table[(triple >> 12) & 0x3f];
                o[op++] = part > 1 ? (byte)Base64Table[(triple >> 6) & 0x3f] : (byte)'=';
                o[op++] = (byte)'=';
            }
            return o;
        }

        private static int Base64Value(byte c) {
            if (c >= 'A' && c <= 'Z') return c - 'A';
            if (c >= 'a' && c <= 'z') return c - 'a' + 26;
            if (c >= '0' && c <= '9') return c - '0' + 52;
            if (c == '+') return 62;
            if (c == '/') return 63;
            return 0xff;
        }

        /// <summary>rbpg_base64_decode.</summary>
        internal static byte[] Base64Decode(byte[] input, int start, int len) {
            var o = new List<byte>((len + 3) / 4 * 3);
            int p = start;
            int end = start + len;
            while (true) {
                int a, b, c, d;
                if (p + 3 < end &&
                    (a = Base64Value(input[p])) != 0xff && (b = Base64Value(input[p + 1])) != 0xff &&
                    (c = Base64Value(input[p + 2])) != 0xff && (d = Base64Value(input[p + 3])) != 0xff) {
                    p += 4;
                    o.Add((byte)((a << 2) | (b >> 4)));
                    o.Add((byte)((b << 4) | (c >> 2)));
                    o.Add((byte)((c << 6) | d));
                } else if (p < end) {
                    b = c = d = 0xff;
                    while ((a = Base64Value(input[p++])) == 0xff && p < end) { }
                    if (p < end) {
                        while ((b = Base64Value(input[p++])) == 0xff && p < end) { }
                        if (p < end) {
                            while ((c = Base64Value(input[p++])) == 0xff && p < end) { }
                            if (p < end) {
                                while ((d = Base64Value(input[p++])) == 0xff && p < end) { }
                            }
                        }
                    }
                    if (a != 0xff && b != 0xff) {
                        o.Add((byte)((a << 2) | (b >> 4)));
                        if (c != 0xff) {
                            o.Add((byte)((b << 4) | (c >> 2)));
                            if (d != 0xff) {
                                o.Add((byte)((c << 6) | d));
                            }
                        }
                    }
                } else {
                    break;
                }
            }
            return o.ToArray();
        }

        private static MutableString TextEncodeToBase64(RubyContext context, PgCoder coder, object value, RubyEncoding enc) {
            byte[] encoded = Encode(context, coder.Elem, value, enc).ToByteArray();
            return MutableString.CreateBinary(Base64Encode(encoded), enc);
        }

        /// <summary>pg_text_enc_copy_row.</summary>
        private static MutableString TextEncodeCopyRow(RubyContext context, PgCoder coder, object value, RubyEncoding enc) {
            var array = value as RubyArray;
            var tm = coder.TypeMap;
            tm.FitToQuery(context, value);
            if (array == null) {
                throw RubyExceptions.CreateTypeError(String.Format("wrong argument type {0} (expected Array)", PgRuby.TypeName(context, value)));
            }
            var o = new List<byte>();
            byte[] nullString = coder.NullString.ToByteArray();
            for (int i = 0; i < array.Count; i++) {
                object entry = array[i];
                if (i > 0) {
                    o.Add(coder.CopyDelimiter);
                }
                if (entry == null) {
                    o.AddRange(nullString);
                    continue;
                }
                PgCoder elem = tm.TypecastQueryParam(context, entry, i);
                byte[] encoded = Encode(context, elem, entry, enc).ToByteArray();
                foreach (byte c in encoded) {
                    if (c == '\\' || c == '\n' || c == '\r' || c == coder.CopyDelimiter) {
                        o.Add((byte)'\\');
                    }
                    o.Add(c);
                }
            }
            o.Add((byte)'\n');
            return NewBinary(o, enc);
        }

        /// <summary>pg_text_enc_record.</summary>
        private static MutableString TextEncodeRecord(RubyContext context, PgCoder coder, object value, RubyEncoding enc) {
            var tm = coder.TypeMap;
            tm.FitToQuery(context, value);
            var array = value as RubyArray;
            if (array == null) {
                throw RubyExceptions.CreateTypeError(String.Format("wrong argument type {0} (expected Array)", PgRuby.TypeName(context, value)));
            }
            var o = new List<byte>();
            o.Add((byte)'(');
            for (int i = 0; i < array.Count; i++) {
                object entry = array[i];
                if (i > 0) {
                    o.Add((byte)',');
                }
                if (entry == null) {
                    continue;
                }
                PgCoder elem = tm.TypecastQueryParam(context, entry, i);
                byte[] encoded = Encode(context, elem, entry, enc).ToByteArray();
                o.Add((byte)'"');
                foreach (byte c in encoded) {
                    if (c == '"' || c == '\\') {
                        o.Add(c);
                    }
                    o.Add(c);
                }
                o.Add((byte)'"');
            }
            o.Add((byte)')');
            return NewBinary(o, enc);
        }

        #endregion

        #region binary encoders

        private static MutableString BinaryEncodeBoolean(RubyContext context, PgCoder coder, object value, RubyEncoding enc) {
            if (value is bool) {
                return MutableString.CreateBinary(new[] { (byte)((bool)value ? 1 : 0) }, enc);
            }
            throw RubyExceptions.CreateTypeError("wrong data for binary boolean converter");
        }

        private static MutableString BinaryEncodeInt2(RubyContext context, PgCoder coder, object value, RubyEncoding enc) {
            int v = PgRuby.ToInt(context, ObjToI(context, value));
            var o = new List<byte>(2);
            WriteNbo16(o, v);
            return NewBinary(o, enc);
        }

        private static MutableString BinaryEncodeInt4(RubyContext context, PgCoder coder, object value, RubyEncoding enc) {
            long v = PgRuby.ToLong(context, ObjToI(context, value));
            var o = new List<byte>(4);
            WriteNbo32(o, v);
            return NewBinary(o, enc);
        }

        private static MutableString BinaryEncodeInt8(RubyContext context, PgCoder coder, object value, RubyEncoding enc) {
            long v = PgRuby.ToLong(context, ObjToI(context, value));
            var o = new List<byte>(8);
            WriteNbo64(o, v);
            return NewBinary(o, enc);
        }

        private static MutableString BinaryEncodeFloat4(RubyContext context, PgCoder coder, object value, RubyEncoding enc) {
            float f = (float)PgRuby.ToDouble(context, value);
            var o = new List<byte>(4);
            WriteNbo32(o, BitConverter.SingleToInt32Bits(f));
            return NewBinary(o, enc);
        }

        private static MutableString BinaryEncodeFloat8(RubyContext context, PgCoder coder, object value, RubyEncoding enc) {
            double d = PgRuby.ToDouble(context, value);
            var o = new List<byte>(8);
            WriteNbo64(o, BitConverter.DoubleToInt64Bits(d));
            return NewBinary(o, enc);
        }

        private static readonly long PgEpochSeconds = 10957L * 24 * 3600;

        private static MutableString BinaryEncodeTimestamp(RubyContext context, PgCoder coder, object value, RubyEncoding enc) {
            var str = value as MutableString;
            var o = new List<byte>(8);
            if (str != null) {
                byte[] p = str.ToByteArray();
                if (p.Length >= 1) {
                    if (p[0] == 'I' || p[0] == 'i') {
                        WriteNbo64(o, Int64.MaxValue);
                        return NewBinary(o, enc);
                    }
                    if (p[0] == '-' && p.Length >= 2 && (p[1] == 'I' || p[1] == 'i')) {
                        WriteNbo64(o, Int64.MinValue);
                        return NewBinary(o, enc);
                    }
                }
                return EncodeToS(context, coder, value, enc);
            }
            if ((coder.Flags & PgCoder.TimestampDbLocal) != 0) {
                value = PgRuby.Call(context, value, "getlocal");
            }
            // rb_time_timespec
            long sec = PgRuby.ToLong(context, PgRuby.Call(context, value, "to_i"));
            long nsec = PgRuby.ToLong(context, PgRuby.Call(context, value, "nsec"));
            long timestamp = (sec - PgEpochSeconds) * 1000000 + nsec / 1000;
            if ((coder.Flags & PgCoder.TimestampDbLocal) != 0) {
                timestamp += PgRuby.ToLong(context, PgRuby.Call(context, value, "utc_offset")) * 1000000;
            }
            WriteNbo64(o, timestamp);
            return NewBinary(o, enc);
        }

        private const int PostgresEpochJDate = 2451545;

        internal static int Date2J(int year, int month, int day) {
            int julian, century;
            if (month > 2) {
                month += 1;
                year += 4800;
            } else {
                month += 13;
                year += 4799;
            }
            century = year / 100;
            julian = year * 365 - 32167;
            julian += year / 4 - century + century / 4;
            julian += 7834 * month / 256 + day;
            return julian;
        }

        private static MutableString BinaryEncodeDate(RubyContext context, PgCoder coder, object value, RubyEncoding enc) {
            var str = value as MutableString;
            var o = new List<byte>(4);
            if (str != null) {
                byte[] p = str.ToByteArray();
                if (p.Length >= 1) {
                    if (p[0] == 'I' || p[0] == 'i') {
                        WriteNbo32(o, Int32.MaxValue);
                        return NewBinary(o, enc);
                    }
                    if (p[0] == '-' && p.Length >= 2 && (p[1] == 'I' || p[1] == 'i')) {
                        WriteNbo32(o, Int32.MinValue);
                        return NewBinary(o, enc);
                    }
                }
                return EncodeToS(context, coder, value, enc);
            }
            int year = PgRuby.ToInt(context, PgRuby.Call(context, value, "year"));
            int month = PgRuby.ToInt(context, PgRuby.Call(context, value, "month"));
            int day = PgRuby.ToInt(context, PgRuby.Call(context, value, "day"));
            WriteNbo32(o, Date2J(year, month, day) - PostgresEpochJDate);
            return NewBinary(o, enc);
        }

        private const int MaxDim = 6;

        private static MutableString BinaryEncodeArray(RubyContext context, PgCoder coder, object value, RubyEncoding enc) {
            var top = value as RubyArray;
            if (top == null) {
                return EncodeToS(context, coder, value, enc);
            }
            var dimSizes = new int[MaxDim];
            int ndim = 1;
            if (top.Count == 0) {
                ndim = 0;
                dimSizes[0] = 0;
            } else {
                object el1 = top;
                while (true) {
                    var a1 = (RubyArray)el1;
                    dimSizes[ndim - 1] = a1.Count;
                    object el2 = a1.Count > 0 ? a1[0] : null;
                    if ((coder.Dimensions < 0 || ndim < coder.Dimensions) && el2 is RubyArray) {
                        ndim++;
                        if (ndim > MaxDim) {
                            throw RubyExceptions.CreateArgumentError(String.Format("unsupported number of array dimensions: >{0}", ndim));
                        }
                    } else {
                        break;
                    }
                    el1 = el2;
                }
            }
            if (coder.Dimensions >= 0 && (ndim == 0 ? 1 : ndim) != coder.Dimensions) {
                throw RubyExceptions.CreateArgumentError(String.Format("less array dimensions to encode ({0}) than expected ({1})", ndim, coder.Dimensions));
            }

            // Validate the shape and encode the elements (the C first pass).
            var encoded = new List<byte[]>();
            var nulls = new List<bool>();
            var arrays = new RubyArray[MaxDim];
            var dimpos = new int[MaxDim];
            int dim = 0;
            arrays[0] = top;
            if (ndim > 0) {
                while (true) {
                    while (dim < ndim - 1) {
                        object next = arrays[dim][dimpos[dim]];
                        var array = next as RubyArray;
                        if (array == null) {
                            throw RubyExceptions.CreateArgumentError(String.Format("expected Array instead of {0} in dimension {1}",
                                context.Inspect(next), dim + 1));
                        }
                        if (dimSizes[dim + 1] != array.Count) {
                            throw RubyExceptions.CreateArgumentError(String.Format("varying number of array elements ({0} and {1}) in dimension {2}",
                                dimSizes[dim + 1], array.Count, dim + 1));
                        }
                        arrays[dim + 1] = array;
                        dim++;
                    }
                    for (int i = 0; i < dimSizes[dim]; i++) {
                        object item = arrays[dim][i];
                        if (item == null) {
                            encoded.Add(null);
                        } else {
                            encoded.Add(Encode(context, coder.Elem, item, enc).ToByteArray());
                        }
                    }
                    bool done = false;
                    do {
                        if (dim > 0) {
                            dimpos[dim] = 0;
                            dim--;
                            dimpos[dim]++;
                        } else {
                            done = true;
                            break;
                        }
                    } while (dimpos[dim] >= dimSizes[dim]);
                    if (done) {
                        break;
                    }
                }
            }

            var o = new List<byte>();
            uint elemOid = coder.Elem != null ? coder.Elem.Oid : 0;
            WriteNbo32(o, ndim);
            WriteNbo32(o, 1);
            WriteNbo32(o, elemOid);
            for (int i = 0; i < ndim; i++) {
                WriteNbo32(o, dimSizes[i]);
                WriteNbo32(o, 1);
            }
            foreach (var e in encoded) {
                if (e == null) {
                    WriteNbo32(o, -1);
                } else {
                    WriteNbo32(o, e.Length);
                    o.AddRange(e);
                }
            }
            return NewBinary(o, enc);
        }

        private static MutableString BinaryEncodeFromBase64(RubyContext context, PgCoder coder, object value, RubyEncoding enc) {
            byte[] encoded = Encode(context, coder.Elem, value, enc).ToByteArray();
            // The C code leaves the result of the direct path in the element's encoding
            // (ASCII-8BIT for a new String); the decoded bytes are binary data.
            return MutableString.CreateBinary(Base64Decode(encoded, 0, encoded.Length), RubyEncoding.Binary);
        }

        /// <summary>pg_bin_enc_copy_row.</summary>
        private static MutableString BinaryEncodeCopyRow(RubyContext context, PgCoder coder, object value, RubyEncoding enc) {
            var tm = coder.TypeMap;
            tm.FitToQuery(context, value);
            var array = value as RubyArray;
            if (array == null) {
                throw RubyExceptions.CreateTypeError(String.Format("wrong argument type {0} (expected Array)", PgRuby.TypeName(context, value)));
            }
            var o = new List<byte>();
            WriteNbo16(o, array.Count);
            for (int i = 0; i < array.Count; i++) {
                object entry = array[i];
                if (entry == null) {
                    WriteNbo32(o, -1);
                    continue;
                }
                PgCoder elem = tm.TypecastQueryParam(context, entry, i);
                byte[] encoded = Encode(context, elem, entry, enc).ToByteArray();
                WriteNbo32(o, encoded.Length);
                o.AddRange(encoded);
            }
            return NewBinary(o, enc);
        }

        #endregion

        #region text decoders

        private static object TextDecodeBoolean(RubyContext context, PgCoder coder, byte[] data, int start, int length, int tuple, int field, RubyEncoding enc) {
            if (length < 1) {
                throw RubyExceptions.CreateTypeError(String.Format("wrong data for text boolean converter in tuple {0} field {1}", tuple, field));
            }
            return ScriptingRuntimeHelpers.BooleanToObject(data[start] == 't');
        }

        private static object TextDecodeInteger(RubyContext context, PgCoder coder, byte[] data, int start, int length, int tuple, int field, RubyEncoding enc) {
            if (length <= 18 && length > 0) {
                int p = start;
                int end = start + length;
                bool neg = false;
                long i;
                byte digit = data[p];
                if (digit == '-') {
                    neg = true;
                    i = 0;
                } else if (digit >= '0' && digit <= '9') {
                    i = digit - '0';
                } else {
                    return CStrToInum(data, start, length);
                }
                p++;
                bool error = false;
                while (p < end) {
                    digit = data[p++];
                    if (digit == 0) {
                        break;
                    }
                    if (digit >= '0' && digit <= '9') {
                        i = i * 10 + (digit - '0');
                    } else {
                        error = true;
                        break;
                    }
                }
                if (!error) {
                    return PgRuby.Integer(neg ? -i : i);
                }
            }
            return CStrToInum(data, start, length);
        }

        /// <summary>rb_cstr2inum(val, 10): leading whitespace, sign, digits with underscores; 0 if none.</summary>
        private static object CStrToInum(byte[] data, int start, int length) {
            int p = start;
            int end = start + length;
            for (int k = start; k < end; k++) {
                if (data[k] == 0) {
                    end = k;
                    break;
                }
            }
            while (p < end && (data[p] == ' ' || (data[p] >= '\t' && data[p] <= '\r'))) {
                p++;
            }
            bool neg = false;
            if (p < end && (data[p] == '+' || data[p] == '-')) {
                neg = data[p] == '-';
                p++;
            }
            BigInteger value = BigInteger.Zero;
            bool lastUnderscore = false;
            while (p < end) {
                byte c = data[p];
                if (c >= '0' && c <= '9') {
                    value = value * 10 + (c - '0');
                    lastUnderscore = false;
                } else if (c == '_' && !lastUnderscore) {
                    lastUnderscore = true;
                } else {
                    break;
                }
                p++;
            }
            if (neg) {
                value = -value;
            }
            if (value >= Int32.MinValue && value <= Int32.MaxValue) {
                return ScriptingRuntimeHelpers.Int32ToObject((int)value);
            }
            return value;
        }

        private static object TextDecodeNumeric(RubyContext context, PgCoder coder, byte[] data, int start, int length, int tuple, int field, RubyEncoding enc) {
            var str = PgRuby.NewString(data, start, length, RubyEncoding.Binary);
            return PgRuby.Call(context, context.ObjectClass, "BigDecimal", str);
        }

        private static object TextDecodeFloat(RubyContext context, PgCoder coder, byte[] data, int start, int length, int tuple, int field, RubyEncoding enc) {
            if (length > 0) {
                switch (data[start]) {
                    case (byte)'N':
                        return Double.NaN;
                    case (byte)'I':
                        return Double.PositiveInfinity;
                    case (byte)'-':
                        if (length > 1 && data[start + 1] == 'I') {
                            return Double.NegativeInfinity;
                        }
                        break;
                }
            }
            return CStrToDbl(data, start, length);
        }

        /// <summary>rb_cstr_to_dbl(val, false): the longest leading number, 0.0 if none.</summary>
        private static double CStrToDbl(byte[] data, int start, int length) {
            int p = start;
            int end = start + length;
            while (p < end && (data[p] == ' ' || (data[p] >= '\t' && data[p] <= '\r'))) {
                p++;
            }
            int numStart = p;
            if (p < end && (data[p] == '+' || data[p] == '-')) p++;
            bool digits = false;
            while (p < end && data[p] >= '0' && data[p] <= '9') { p++; digits = true; }
            if (p < end && data[p] == '.') {
                int save = p;
                p++;
                bool frac = false;
                while (p < end && data[p] >= '0' && data[p] <= '9') { p++; frac = true; }
                if (!frac && !digits) p = save;
                digits = digits || frac;
            }
            if (digits && p < end && (data[p] == 'e' || data[p] == 'E')) {
                int save = p;
                p++;
                if (p < end && (data[p] == '+' || data[p] == '-')) p++;
                bool exp = false;
                while (p < end && data[p] >= '0' && data[p] <= '9') { p++; exp = true; }
                if (!exp) p = save;
            }
            if (!digits) {
                return 0.0;
            }
            string s = System.Text.Encoding.ASCII.GetString(data, numStart, p - numStart);
            double result;
            if (Double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out result)) {
                return result;
            }
            return 0.0;
        }

        private static object TextDecodeBytea(RubyContext context, PgCoder coder, byte[] data, int start, int length, int tuple, int field, RubyEncoding enc) {
            return MutableString.CreateBinary(PgEscape.UnescapeBytea(data, start, length), RubyEncoding.Binary);
        }

        private static void ArrayParserError(PgCoder coder, string text) {
            if ((coder.Flags & PgCoder.FormatErrorMask) == PgCoder.FormatErrorToRaise) {
                throw RubyExceptions.CreateTypeError(text);
            }
        }

        private static byte At(byte[] data, int index, int end) {
            return index < end ? data[index] : (byte)0;
        }

        private static RubyArray ReadArrayWithoutDim(RubyContext context, PgCoder coder, ref int index, byte[] data, int end,
            byte[] word, RubyEncoding enc, int tuple, int field, PgDecFunc decFunc) {

            var array = new RubyArray();
            int wordIndex = 0;
            int openQuote = 0;
            bool escapeNext = false;

            if (index < end && data[index] == '}') {
                return array;
            }

            for (; index < end; ++index) {
                byte c = data[index];
                if (openQuote < 1) {
                    if (c == coder.Delimiter || c == '}') {
                        if (!escapeNext) {
                            if (openQuote == 0 && wordIndex == 4 && word[0] == 'N' && word[1] == 'U' && word[2] == 'L' && word[3] == 'L') {
                                array.Add(null);
                            } else {
                                array.Add(decFunc(context, coder.Elem, word, 0, wordIndex, tuple, field, enc));
                            }
                        }
                        if (c == '}') {
                            return array;
                        }
                        escapeNext = false;
                        openQuote = 0;
                        wordIndex = 0;
                    } else if (c == '"') {
                        openQuote = 1;
                    } else if (c == '{') {
                        index++;
                        var subarray = ReadArrayWithoutDim(context, coder, ref index, data, end, word, enc, tuple, field, decFunc);
                        array.Add(subarray);
                        escapeNext = true;
                    } else if (c == 0) {
                        ArrayParserError(coder, "premature end of the array string");
                        return array;
                    } else {
                        word[wordIndex++] = c;
                    }
                } else if (escapeNext) {
                    word[wordIndex++] = c;
                    escapeNext = false;
                } else if (c == '\\') {
                    escapeNext = true;
                } else if (c == '"') {
                    openQuote = -1;
                } else {
                    word[wordIndex++] = c;
                }
            }

            ArrayParserError(coder, "premature end of the array string");
            return array;
        }

        private static bool IsArrayDim(byte ch) {
            return (ch >= '0' && ch <= '9') || ch == '-' || ch == '+' || ch == ':';
        }

        private static object TextDecodeArray(RubyContext context, PgCoder coder, byte[] input, int start, int length, int tuple, int field, RubyEncoding enc) {
            // The C decoder reads a NUL-terminated copy; indexes are relative to it here.
            var data = new byte[length];
            Buffer.BlockCopy(input, start, data, 0, length);
            int end = length;
            int index = 0;
            int ndim = 0;
            while (true) {
                while (IsArraySpace(At(data, index, end))) {
                    index++;
                }
                if (At(data, index, end) != '[') {
                    break;
                }
                index++;
                while (IsArrayDim(At(data, index, end))) {
                    index++;
                }
                if (At(data, index, end) != ']') {
                    ArrayParserError(coder, "missing \"]\" in array dimensions");
                    break;
                }
                index++;
                ndim++;
            }
            if (ndim != 0) {
                if (At(data, index, end) != '=') {
                    ArrayParserError(coder, "missing assignment operator");
                    index -= 2;
                }
                index++;
                while (IsArraySpace(At(data, index, end))) {
                    index++;
                }
            }
            if (At(data, index, end) != '{') {
                ArrayParserError(coder, "array value must start with \"{\" or dimension information");
            }
            index++;

            RubyArray result;
            if (index < end && data[index] == '}') {
                result = new RubyArray();
            } else {
                PgDecFunc decFunc = DecFuncOf(coder.Elem, 0);
                var word = new byte[length + 1];
                result = ReadArrayWithoutDim(context, coder, ref index, data, end, word, enc, tuple, field, decFunc);
            }
            if (At(data, index, end) != '}') {
                ArrayParserError(coder, "array value must end with \"}\"");
            }
            index++;
            for (; index < end; ++index) {
                if (!IsArraySpace(data[index])) {
                    ArrayParserError(coder, "malformed array literal: Junk after closing right brace.");
                }
            }
            return result;
        }

        private static object TextDecodeIdentifier(RubyContext context, PgCoder coder, byte[] data, int start, int length, int tuple, int field, RubyEncoding enc) {
            var array = new RubyArray();
            var word = new byte[length + 1];
            int wordIndex = 0;
            int openQuote = 0;
            for (int i = start; i < start + length; i++) {
                byte c = data[i];
                if (c == '.' && openQuote < 2) {
                    array.Add(TextDecodeString(context, coder, word, 0, wordIndex, tuple, field, enc));
                    openQuote = 0;
                    wordIndex = 0;
                } else if (c == '"') {
                    if (openQuote == 1) {
                        word[wordIndex++] = c;
                        openQuote = 2;
                    } else if (openQuote == 2) {
                        openQuote = 1;
                    } else {
                        openQuote = 2;
                    }
                } else {
                    word[wordIndex++] = c;
                }
            }
            array.Add(TextDecodeString(context, coder, word, 0, wordIndex, tuple, field, enc));
            return array;
        }

        private static object TextDecodeFromBase64(RubyContext context, PgCoder coder, byte[] data, int start, int length, int tuple, int field, RubyEncoding enc) {
            PgDecFunc decFunc = DecFuncOf(coder.Elem, coder.Format);
            byte[] decoded = Base64Decode(data, start, length);
            if (coder.Format == 0 && decFunc == TextDecString) {
                return MutableString.CreateBinary(decoded, enc);
            }
            if (coder.Format == 1 && decFunc == BinDecBytea) {
                return MutableString.CreateBinary(decoded, RubyEncoding.Binary);
            }
            return decFunc(context, coder.Elem, decoded, 0, decoded.Length, tuple, field, enc);
        }

        private static bool IsDigit(byte[] d, int i, int end) {
            return i < end && d[i] >= '0' && d[i] <= '9';
        }

        private static int Str2ToInt(byte[] d, int i) {
            return (d[i] - '0') * 10 + (d[i + 1] - '0');
        }

        /// <summary>A Time at seconds + nsec since the epoch; utcOffset null = local, int.MinValue = UTC.</summary>
        internal static RubyTime MakeTime(long seconds, long nsec, int? utcOffset, bool utc) {
            ExactNum subsec = nsec == 0 ? ExactNum.Zero : ExactNum.Make(nsec, 1000000000);
            if (utc) {
                return new RubyTime(seconds, subsec, RubyTimeZoneKind.Utc, ExactNum.Zero);
            }
            if (utcOffset.HasValue) {
                return new RubyTime(seconds, subsec, RubyTimeZoneKind.FixedOffset, ExactNum.FromInteger(utcOffset.Value));
            }
            return new RubyTime(seconds, subsec, RubyTimeZoneKind.Local, ExactNum.Zero);
        }

        private static long TimeGm(int year, int mon, int day, int hour, int min, int sec) {
            long days = DaysFromCivil(year, mon, day);
            return days * 86400 + hour * 3600 + min * 60 + sec;
        }

        /// <summary>Days since 1970-01-01 in the proleptic Gregorian calendar.</summary>
        private static long DaysFromCivil(long y, int m, int d) {
            y -= m <= 2 ? 1 : 0;
            long era = (y >= 0 ? y : y - 399) / 400;
            long yoe = y - era * 400;
            long doy = (153 * (m + (m > 2 ? -3 : 9)) + 2) / 5 + d - 1;
            long doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
            return era * 146097 + doe - 719468;
        }

        private static object TextDecodeTimestamp(RubyContext context, PgCoder coder, byte[] input, int start, int length, int tuple, int field, RubyEncoding enc) {
            var d = input;
            int end = start + length;
            int s = start;
            int year = 0;
            int i;
            for (i = 0; IsDigit(d, s, end) && i < 7; i++, s++) {
                year = 10 * year + (d[s] - '0');
            }
            if (year > 0 && s + 14 < end + 0 + 1 &&
                At(d, s, end) == '-' && IsDigit(d, s + 1, end) && IsDigit(d, s + 2, end) &&
                At(d, s + 3, end) == '-' && IsDigit(d, s + 4, end) && IsDigit(d, s + 5, end) &&
                At(d, s + 6, end) == ' ' && IsDigit(d, s + 7, end) && IsDigit(d, s + 8, end) &&
                At(d, s + 9, end) == ':' && IsDigit(d, s + 10, end) && IsDigit(d, s + 11, end) &&
                At(d, s + 12, end) == ':' && IsDigit(d, s + 13, end) && IsDigit(d, s + 14, end)) {

                int mon = Str2ToInt(d, s + 1); s += 3;
                int day = Str2ToInt(d, s + 1); s += 3;
                int hour = Str2ToInt(d, s + 1); s += 3;
                int min = Str2ToInt(d, s + 1); s += 3;
                int sec = Str2ToInt(d, s + 1); s += 3;
                int nsec = 0;
                int tzGiven = 0;
                int tzHour = 0, tzMin = 0, tzSec = 0;

                if (At(d, s, end) == '.' && IsDigit(d, s + 1, end)) {
                    int[] coef = { 100000000, 10000000, 1000000, 100000, 10000, 1000, 100, 10, 1 };
                    s++;
                    for (i = 0; i < 9 && IsDigit(d, s, end); i++) {
                        nsec += coef[i] * (d[s++] - '0');
                    }
                    while (IsDigit(d, s, end)) {
                        s++;
                    }
                }
                if ((At(d, s, end) == '+' || At(d, s, end) == '-') && IsDigit(d, s + 1, end) && IsDigit(d, s + 2, end)) {
                    tzGiven = At(d, s, end) == '-' ? 1 : 2;
                    tzHour = Str2ToInt(d, s + 1); s += 3;
                    if (At(d, s, end) == ':' && IsDigit(d, s + 1, end) && IsDigit(d, s + 2, end)) {
                        tzMin = Str2ToInt(d, s + 1); s += 3;
                    }
                    if (At(d, s, end) == ':' && IsDigit(d, s + 1, end) && IsDigit(d, s + 2, end)) {
                        tzSec = Str2ToInt(d, s + 1); s += 3;
                    }
                }
                if (At(d, s, end) == ' ' && At(d, s + 1, end) == 'B' && At(d, s + 2, end) == 'C') {
                    year = -year + 1;
                    s += 3;
                }
                if (s >= end || d[s] == 0) {
                    bool dbLocal = (coder.Flags & PgCoder.TimestampDbLocal) != 0;
                    bool appLocal = (coder.Flags & PgCoder.TimestampAppLocal) != 0;
                    if (tzGiven != 0) {
                        int gmtOffset = tzHour * 3600 + tzMin * 60 + tzSec;
                        if (tzGiven == 1) {
                            gmtOffset = -gmtOffset;
                        }
                        long t = TimeGm(year, mon, day, hour, min, sec);
                        return MakeTime(t - gmtOffset, nsec, gmtOffset, false);
                    }
                    long time;
                    if (dbLocal) {
                        // mktime: the wall clock time in the local zone
                        object local = PgRuby.Call7(context, context.GetClass(typeof(RubyTime)), "new",
                            ScriptingRuntimeHelpers.Int32ToObject(year), ScriptingRuntimeHelpers.Int32ToObject(mon),
                            ScriptingRuntimeHelpers.Int32ToObject(day), ScriptingRuntimeHelpers.Int32ToObject(hour),
                            ScriptingRuntimeHelpers.Int32ToObject(min), ScriptingRuntimeHelpers.Int32ToObject(sec), null);
                        time = PgRuby.ToLong(context, PgRuby.Call(context, local, "to_i"));
                    } else {
                        time = TimeGm(year, mon, day, hour, min, sec);
                    }
                    return MakeTime(time, nsec, null, !appLocal);
                }
            }
            return TextDecodeString(context, coder, input, start, length, tuple, field, enc);
        }

        private sealed class InetState {
            internal object IPAddrClass;
            internal bool UseAlloc;
            internal object[] Masks4;
            internal object[] Masks6;
            internal object AfInet;
            internal object AfInet6;
        }

        private static readonly object _inetKey = new object();

        private static InetState GetInetState(RubyContext context) {
            return (InetState)context.GetOrCreateLibraryData(_inetKey, () => {
                var state = new InetState();
                state.IPAddrClass = PgRuby.Constant(context, context.ObjectClass, "IPAddr");
                object sample = PgRuby.Call(context, state.IPAddrClass, "new");
                var ivars = PgRuby.Call(context, PgRuby.Call(context, sample, "instance_variables"), "sort") as RubyArray;
                state.UseAlloc = ivars != null && ivars.Count == 3 &&
                    ivars[0].ToString() == "@addr" && ivars[1].ToString() == "@family" && ivars[2].ToString() == "@mask_addr";
                state.Masks4 = new object[33];
                BigInteger m = (BigInteger.One << 32) - 1;
                for (int i = 32; i >= 0; i--) {
                    state.Masks4[i] = Normalize(i == 0 ? BigInteger.Zero : m);
                    if (i > 0) m -= BigInteger.One << (32 - i);
                }
                state.Masks6 = new object[129];
                m = (BigInteger.One << 128) - 1;
                for (int i = 128; i >= 0; i--) {
                    state.Masks6[i] = Normalize(i == 0 ? BigInteger.Zero : m);
                    if (i > 0) m -= BigInteger.One << (128 - i);
                }
                var socket = PgRuby.Constant(context, context.ObjectClass, "Socket") as RubyModule;
                state.AfInet = socket != null ? PgRuby.Constant(context, socket, "AF_INET") : ScriptingRuntimeHelpers.Int32ToObject(2);
                state.AfInet6 = socket != null ? PgRuby.Constant(context, socket, "AF_INET6") : ScriptingRuntimeHelpers.Int32ToObject(10);
                return state;
            });
        }

        private static object Normalize(BigInteger value) {
            if (value >= Int32.MinValue && value <= Int32.MaxValue) {
                return ScriptingRuntimeHelpers.Int32ToObject((int)value);
            }
            return value;
        }

        private static object TextDecodeInet(RubyContext context, PgCoder coder, byte[] data, int start, int length, int tuple, int field, RubyEncoding enc) {
            var state = GetInetState(context);
            if (length >= 64) {
                throw RubyExceptions.CreateTypeError(String.Format("too long data for text inet converter in tuple {0} field {1}", tuple, field));
            }
            string val = System.Text.Encoding.ASCII.GetString(data, start, length);
            bool v4 = val.IndexOf('.') >= 0;
            int mask = -1;
            int len = val.Length;
            if (len >= 4) {
                if (val[len - 2] == '/') {
                    mask = val[len - 1] - '0';
                    val = val.Substring(0, len - 2);
                } else if (val[len - 3] == '/') {
                    mask = (val[len - 2] - '0') * 10 + val[len - 1] - '0';
                    val = val.Substring(0, len - 3);
                } else if (val[len - 4] == '/') {
                    mask = (val[len - 3] - '0') * 100 + (val[len - 2] - '0') * 10 + val[len - 1] - '0';
                    val = val.Substring(0, len - 4);
                }
            }
            IPAddress address;
            bool valid = IPAddress.TryParse(val, out address) &&
                (v4 ? address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && val.Split('.').Length == 4
                    : address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && val.IndexOf('%') < 0);
            if (!valid) {
                throw RubyExceptions.CreateTypeError(String.Format("wrong data for text inet converter in tuple {0} field {1} val", tuple, field));
            }
            byte[] dst = address.GetAddressBytes();
            object ipInt;
            object[] masks;
            object family;
            if (v4) {
                if (mask == -1) {
                    mask = 32;
                } else if (mask < 0 || mask > 32) {
                    throw RubyExceptions.CreateTypeError(String.Format("invalid mask for IPv4: {0}", mask));
                }
                uint native = (uint)((dst[0] << 24) | (dst[1] << 16) | (dst[2] << 8) | dst[3]);
                if (mask == 0) {
                    native = 0;
                } else if (mask != 32) {
                    native &= ~((1u << (32 - mask)) - 1);
                }
                ipInt = PgRuby.Integer((long)native);
                masks = state.Masks4;
                family = state.AfInet;
            } else {
                if (mask == -1) {
                    mask = 128;
                } else if (mask < 0 || mask > 128) {
                    throw RubyExceptions.CreateTypeError(String.Format("invalid mask for IPv6: {0}", mask));
                }
                BigInteger big = BigInteger.Zero;
                foreach (byte b in dst) {
                    big = (big << 8) | b;
                }
                if (mask != 128) {
                    BigInteger keep = mask == 0 ? BigInteger.Zero : (((BigInteger.One << mask) - 1) << (128 - mask));
                    big &= keep;
                }
                ipInt = Normalize(big);
                masks = state.Masks6;
                family = state.AfInet6;
            }
            if (state.UseAlloc) {
                object ip = PgRuby.Call(context, state.IPAddrClass, "allocate");
                context.SetInstanceVariable(ip, "@family", family);
                context.SetInstanceVariable(ip, "@addr", ipInt);
                context.SetInstanceVariable(ip, "@mask_addr", masks[mask]);
                return ip;
            }
            object result = PgRuby.Call(context, state.IPAddrClass, "new", ipInt, family);
            return PgRuby.Call(context, result, "mask", ScriptingRuntimeHelpers.Int32ToObject(mask));
        }

        private static readonly byte[] BinarySignature = { (byte)'P', (byte)'G', (byte)'C', (byte)'O', (byte)'P', (byte)'Y', (byte)'\n', 0xff, (byte)'\r', (byte)'\n', 0 };

        private static int HexDigit(byte c) {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return -1;
        }

        /// <summary>pg_text_dec_copy_row.</summary>
        private static object TextDecodeCopyRow(RubyContext context, PgCoder coder, byte[] data, int start, int length, int tuple, int field, RubyEncoding enc) {
            var tm = coder.TypeMap;
            int expected = tm.FitToCopyGet(context);
            var array = new RubyArray(expected);
            byte delimc = coder.CopyDelimiter;
            byte[] nullString = coder.NullString.ToByteArray();
            int cur = start;
            int lineEnd = start + length;
            int fieldno = 0;
            var output = new List<byte>();
            while (true) {
                bool foundDelim = false;
                int startPtr = cur;
                int endPtr;
                output.Clear();
                while (true) {
                    endPtr = cur;
                    if (cur >= lineEnd) {
                        break;
                    }
                    byte c = data[cur++];
                    if (c == delimc) {
                        foundDelim = true;
                        break;
                    }
                    if (c == '\n') {
                        break;
                    }
                    if (c == '\\') {
                        if (cur >= lineEnd) {
                            break;
                        }
                        c = data[cur++];
                        switch ((char)c) {
                            case '0': case '1': case '2': case '3': case '4': case '5': case '6': case '7': {
                                int val = c - '0';
                                if (cur < lineEnd && data[cur] >= '0' && data[cur] <= '7') {
                                    val = (val << 3) + (data[cur++] - '0');
                                    if (cur < lineEnd && data[cur] >= '0' && data[cur] <= '7') {
                                        val = (val << 3) + (data[cur++] - '0');
                                    }
                                }
                                c = (byte)(val & 0xff);
                                break;
                            }
                            case 'x':
                                if (cur < lineEnd) {
                                    int val = HexDigit(data[cur]);
                                    if (val >= 0) {
                                        cur++;
                                        if (cur < lineEnd) {
                                            int val2 = HexDigit(data[cur]);
                                            if (val2 >= 0) {
                                                cur++;
                                                val = (val << 4) + val2;
                                            }
                                        }
                                        c = (byte)(val & 0xff);
                                    }
                                }
                                break;
                            case 'b': c = (byte)'\b'; break;
                            case 'f': c = (byte)'\f'; break;
                            case 'n': c = (byte)'\n'; break;
                            case 'r': c = (byte)'\r'; break;
                            case 't': c = (byte)'\t'; break;
                            case 'v': c = (byte)'\v'; break;
                        }
                    }
                    output.Add(c);
                }
                if (!foundDelim && cur < lineEnd) {
                    throw RubyExceptions.CreateArgumentError(String.Format("trailing data after linefeed at position: {0}", cur - start + 1));
                }
                int inputLen = endPtr - startPtr;
                bool isNull = inputLen == nullString.Length;
                for (int k = 0; isNull && k < inputLen; k++) {
                    if (data[startPtr + k] != nullString[k]) {
                        isNull = false;
                    }
                }
                if (isNull) {
                    array.Add(null);
                } else {
                    var fieldStr = MutableString.CreateBinary(output.ToArray(), RubyEncoding.Binary);
                    array.Add(tm.TypecastCopyGet(context, fieldStr, fieldno, 0, enc));
                }
                fieldno++;
                if (!foundDelim) {
                    break;
                }
            }
            return array;
        }

        /// <summary>pg_bin_dec_copy_row.</summary>
        private static object BinaryDecodeCopyRow(RubyContext context, PgCoder coder, byte[] data, int start, int length, int tuple, int field, RubyEncoding enc) {
            var tm = coder.TypeMap;
            int expected = tm.FitToCopyGet(context);
            int cur = start;
            int lineEnd = start + length;
            if (lineEnd - cur >= 11) {
                bool signature = true;
                for (int k = 0; k < 11; k++) {
                    if (data[cur + k] != BinarySignature[k]) {
                        signature = false;
                        break;
                    }
                }
                if (signature) {
                    cur += 11;
                    if (lineEnd - cur < 4) goto lengthError;
                    cur += 4;
                    if (lineEnd - cur < 4) goto lengthError;
                    int extBytes = ReadNbo32(data, cur);
                    if (extBytes < 0) goto lengthError;
                    cur += 4;
                    if (lineEnd - cur < extBytes) goto lengthError;
                    cur += extBytes;
                }
            }
            if (lineEnd - cur < 2) goto lengthError;
            int nfields = ReadNbo16(data, cur);
            cur += 2;
            object result;
            if (nfields < 0) {
                if (nfields != -1) goto lengthError;
                result = null;
            } else {
                var array = new RubyArray(expected);
                for (int fieldno = 0; fieldno < nfields; fieldno++) {
                    if (lineEnd - cur < 4) goto lengthError;
                    int inputLen = ReadNbo32(data, cur);
                    cur += 4;
                    if (inputLen < 0) {
                        if (inputLen != -1) goto lengthError;
                        array.Add(null);
                    } else {
                        if (lineEnd - cur < inputLen) goto lengthError;
                        var fieldStr = PgRuby.NewString(data, cur, inputLen, RubyEncoding.Binary);
                        cur += inputLen;
                        array.Add(tm.TypecastCopyGet(context, fieldStr, fieldno, 1, enc));
                    }
                }
                result = array;
            }
            if (cur < lineEnd) {
                throw RubyExceptions.CreateArgumentError(String.Format("trailing data after row data at position: {0}", cur - start + 1));
            }
            return result;
        lengthError:
            throw RubyExceptions.CreateArgumentError(String.Format("premature end of COPY data at position: {0}", cur - start + 1));
        }

        private static bool IsRecordSpace(byte ch) {
            return ch == ' ' || ch == '\t' || ch == '\n' || ch == '\r' || ch == '\v' || ch == '\f';
        }

        /// <summary>pg_text_dec_record.</summary>
        private static object TextDecodeRecord(RubyContext context, PgCoder coder, byte[] input, int start, int length, int tuple, int field, RubyEncoding enc) {
            // The C decoder works on a NUL-terminated string: stop at the first NUL.
            int end = start;
            while (end < start + length && input[end] != 0) {
                end++;
            }
            string inputLine = System.Text.Encoding.UTF8.GetString(input, start, end - start);
            var tm = coder.TypeMap;
            int expected = tm.FitToCopyGet(context);
            var array = new RubyArray(expected);
            int cur = start;
            while (cur < end && IsRecordSpace(input[cur])) {
                cur++;
            }
            if (At(input, cur++, end) != '(') {
                throw RubyExceptions.CreateArgumentError(String.Format("malformed record literal: \"{0}\" - Missing left parenthesis.", inputLine));
            }
            var output = new List<byte>();
            for (int fieldno = 0; ; fieldno++) {
                byte ch0 = At(input, cur, end);
                if (ch0 == ',' || ch0 == ')') {
                    array.Add(null);
                } else {
                    bool inquote = false;
                    output.Clear();
                    while (inquote || !(At(input, cur, end) == ',' || At(input, cur, end) == ')')) {
                        byte ch = At(input, cur++, end);
                        if (ch == 0) {
                            throw RubyExceptions.CreateArgumentError(String.Format("malformed record literal: \"{0}\" - Unexpected end of input.", inputLine));
                        }
                        if (ch == '\\') {
                            if (At(input, cur, end) == 0) {
                                throw RubyExceptions.CreateArgumentError(String.Format("malformed record literal: \"{0}\" - Unexpected end of input.", inputLine));
                            }
                            output.Add(input[cur++]);
                        } else if (ch == '"') {
                            if (!inquote) {
                                inquote = true;
                            } else if (At(input, cur, end) == '"') {
                                output.Add(input[cur++]);
                            } else {
                                inquote = false;
                            }
                        } else {
                            output.Add(ch);
                        }
                    }
                    var fieldStr = MutableString.CreateBinary(output.ToArray(), RubyEncoding.Binary);
                    array.Add(tm.TypecastCopyGet(context, fieldStr, fieldno, 0, enc));
                }
                byte next = At(input, cur, end);
                if (next == ',') {
                    cur++;
                } else if (next == ')') {
                    cur++;
                    break;
                } else {
                    throw RubyExceptions.CreateArgumentError(String.Format("malformed record literal: \"{0}\" - Too few columns.", inputLine));
                }
            }
            while (cur < end && IsRecordSpace(input[cur])) {
                cur++;
            }
            if (cur < end) {
                throw RubyExceptions.CreateArgumentError(String.Format("malformed record literal: \"{0}\" - Junk after right parenthesis.", inputLine));
            }
            return array;
        }

        #endregion

        #region binary decoders

        private static object BinaryDecodeBoolean(RubyContext context, PgCoder coder, byte[] data, int start, int length, int tuple, int field, RubyEncoding enc) {
            if (length < 1) {
                throw RubyExceptions.CreateTypeError(String.Format("wrong data for binary boolean converter in tuple {0} field {1}", tuple, field));
            }
            return ScriptingRuntimeHelpers.BooleanToObject(data[start] != 0);
        }

        private static object BinaryDecodeInteger(RubyContext context, PgCoder coder, byte[] data, int start, int length, int tuple, int field, RubyEncoding enc) {
            switch (length) {
                case 2: return ScriptingRuntimeHelpers.Int32ToObject(ReadNbo16(data, start));
                case 4: return ScriptingRuntimeHelpers.Int32ToObject(ReadNbo32(data, start));
                case 8: return PgRuby.Integer(ReadNbo64(data, start));
                default:
                    throw RubyExceptions.CreateTypeError(String.Format("wrong data for binary integer converter in tuple {0} field {1} length {2}", tuple, field, length));
            }
        }

        private static object BinaryDecodeFloat(RubyContext context, PgCoder coder, byte[] data, int start, int length, int tuple, int field, RubyEncoding enc) {
            switch (length) {
                case 4: return (double)BitConverter.Int32BitsToSingle(ReadNbo32(data, start));
                case 8: return BitConverter.Int64BitsToDouble(ReadNbo64(data, start));
                default:
                    throw RubyExceptions.CreateTypeError(String.Format("wrong data for BinaryFloat converter in tuple {0} field {1} length {2}", tuple, field, length));
            }
        }

        private static object BinaryDecodeToBase64(RubyContext context, PgCoder coder, byte[] data, int start, int length, int tuple, int field, RubyEncoding enc) {
            PgDecFunc decFunc = DecFuncOf(coder.Elem, coder.Format);
            var input = new byte[length];
            Buffer.BlockCopy(data, start, input, 0, length);
            byte[] encoded = Base64Encode(input);
            if (coder.Format == 0 && decFunc == TextDecString) {
                return MutableString.CreateBinary(encoded, enc);
            }
            if (coder.Format == 1 && decFunc == BinDecBytea) {
                return MutableString.CreateBinary(encoded, RubyEncoding.Binary);
            }
            return decFunc(context, coder.Elem, encoded, 0, encoded.Length, tuple, field, enc);
        }

        private static object BinaryDecodeArray(RubyContext context, PgCoder coder, byte[] data, int start, int length, int tuple, int field, RubyEncoding enc) {
            PgDecFunc decFunc = DecFuncOf(coder.Elem, coder.Format);
            int cur = start;
            int lineEnd = start + length;
            var dimSizes = new int[MaxDim];
            var arrays = new RubyArray[MaxDim];

            if (lineEnd - cur < 4) goto lengthError;
            int ndim = ReadNbo32(data, cur);
            if (ndim < 0 || ndim > MaxDim) {
                throw RubyExceptions.CreateArgumentError(String.Format("unsupported number of array dimensions: {0}", ndim));
            }
            cur += 4;
            if (lineEnd - cur < 4) goto lengthError;
            int flags = ReadNbo32(data, cur);
            if (flags != 0 && flags != 1) {
                throw RubyExceptions.CreateArgumentError(String.Format("unsupported binary array flags: {0}", flags));
            }
            cur += 4;
            if (lineEnd - cur < 4) goto lengthError;
            cur += 4;

            int nitems32 = ndim == 0 ? 0 : 1;
            for (int i = 0; i < ndim; i++) {
                if (lineEnd - cur < 8) goto lengthError;
                dimSizes[i] = ReadNbo32(data, cur);
                long prod = (long)nitems32 * dimSizes[i];
                nitems32 = (int)prod;
                if (dimSizes[i] < 0 || nitems32 != prod) {
                    throw RubyExceptions.CreateArgumentError(String.Format("unsupported array size: {0}", prod));
                }
                cur += 8;
            }
            int nitems = nitems32;

            int dim = 0;
            arrays[dim] = new RubyArray(ndim == 0 ? 0 : dimSizes[dim]);
            for (int i = 0; i < nitems; i++) {
                while (dim < ndim - 1) {
                    dim++;
                    arrays[dim] = new RubyArray(dimSizes[dim]);
                    arrays[dim - 1].Add(arrays[dim]);
                }
                if (lineEnd - cur < 4) goto lengthError;
                int inputLen = ReadNbo32(data, cur);
                cur += 4;
                if (inputLen < 0) {
                    if (inputLen != -1) goto lengthError;
                    arrays[dim].Add(null);
                } else {
                    if (lineEnd - cur < inputLen) goto lengthError;
                    arrays[dim].Add(decFunc(context, coder.Elem, data, cur, inputLen, tuple, field, enc));
                    cur += inputLen;
                }
                while (arrays[dim].Count >= dimSizes[dim] && dim > 0) {
                    dim--;
                }
            }
            if (cur < lineEnd) {
                throw RubyExceptions.CreateArgumentError(String.Format("trailing data after binary array data at position: {0}", cur - start + 1));
            }
            return arrays[0];
        lengthError:
            throw RubyExceptions.CreateArgumentError(String.Format("premature end of binary array data at position: {0}", cur - start + 1));
        }

        private static object BinaryDecodeTimestamp(RubyContext context, PgCoder coder, byte[] data, int start, int length, int tuple, int field, RubyEncoding enc) {
            if (length != 8) {
                throw RubyExceptions.CreateTypeError(String.Format("wrong data for timestamp converter in tuple {0} field {1} length {2}", tuple, field, length));
            }
            long timestamp = ReadNbo64(data, start);
            if (timestamp == Int64.MaxValue) {
                return MutableString.CreateAscii("infinity");
            }
            if (timestamp == Int64.MinValue) {
                return MutableString.CreateAscii("-infinity");
            }
            long sec = timestamp / 1000000 + PgEpochSeconds;
            long nsec = (timestamp % 1000000) * 1000;
            if (nsec < 0) {
                // timespec wants 0 <= nsec < 1e9
                nsec += 1000000000;
                sec -= 1;
            }
            bool appLocal = (coder.Flags & PgCoder.TimestampAppLocal) != 0;
            object t = MakeTime(sec, nsec, null, !appLocal);
            if ((coder.Flags & PgCoder.TimestampDbLocal) != 0) {
                t = PgRuby.Call(context, t, "-", PgRuby.Call(context, t, "utc_offset"));
            }
            return t;
        }

        private static void J2Date(int jd, out int year, out int month, out int day) {
            uint julian = (uint)jd;
            uint quad, extra;
            int y;
            julian += 32044;
            quad = julian / 146097;
            extra = (julian - quad * 146097) * 4 + 3;
            julian += 60 + quad * 3 + extra / 146097;
            quad = julian / 1461;
            julian -= quad * 1461;
            y = (int)(julian * 4 / 1461);
            julian = ((y != 0) ? ((julian + 305) % 365) : ((julian + 306) % 366)) + 123;
            y += (int)(quad * 4);
            year = y - 4800;
            quad = julian * 2141 / 65536;
            day = (int)(julian - 7834 * quad / 256);
            month = (int)((quad + 10) % 12 + 1);
        }

        private static object BinaryDecodeDate(RubyContext context, PgCoder coder, byte[] data, int start, int length, int tuple, int field, RubyEncoding enc) {
            if (length != 4) {
                throw RubyExceptions.CreateTypeError("unexpected date format != 4 bytes");
            }
            int date = ReadNbo32(data, start);
            if (date == Int32.MaxValue) {
                return MutableString.CreateAscii("infinity");
            }
            if (date == Int32.MinValue) {
                return MutableString.CreateAscii("-infinity");
            }
            int year, month, day;
            J2Date(date + PostgresEpochJDate, out year, out month, out day);
            object dateClass = PgRuby.Constant(context, context.ObjectClass, "Date");
            return PgRuby.Call(context, dateClass, "new", ScriptingRuntimeHelpers.Int32ToObject(year),
                ScriptingRuntimeHelpers.Int32ToObject(month), ScriptingRuntimeHelpers.Int32ToObject(day));
        }

        #endregion
    }
}
