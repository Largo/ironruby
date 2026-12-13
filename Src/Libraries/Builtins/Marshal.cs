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
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using IronRuby.Runtime;
using System.Numerics;
using Microsoft.Scripting.Runtime;
using Microsoft.Scripting.Utils;
using IronRuby.Runtime.Calls;
using IronRuby.Runtime.Conversions;
using System.Globalization;
using System.Text;

namespace IronRuby.Builtins {

    [RubyModule("Marshal")]
    public class RubyMarshal {

        /// <summary>
        /// The sites MRI's rb_obj_respond_to(obj, name, TRUE) needs: the writer asks it for
        /// marshal_dump and _dump, the reader for _load.
        /// </summary>
        public abstract class RespondToSites : RubyCallSiteStorage {
            protected RespondToSites(RubyContext/*!*/ context) : base(context) { }

            private RespondToStorage _respondTo;

            public RespondToStorage/*!*/ RespondTo {
                get { return _respondTo ?? (_respondTo = new RespondToStorage(Context)); }
            }

            // respond_to?(name, true) and respond_to_missing?(name, true), called the way MRI's
            // rb_obj_respond_to does: as if from the object itself, so a private one is called too
            private CallSite<Func<CallSite, object, object, object, object>> _respondToIncludeAll;
            private CallSite<Func<CallSite, object, object, object, object>> _respondToMissing;

            public CallSite<Func<CallSite, object, object, object, object>>/*!*/ RespondToIncludeAll {
                get { return RubyUtils.GetCallSite(ref _respondToIncludeAll, Context, "respond_to?", RubyCallSignature.WithImplicitSelf(2)); }
            }

            public CallSite<Func<CallSite, object, object, object, object>>/*!*/ RespondToMissing {
                get { return RubyUtils.GetCallSite(ref _respondToMissing, Context, "respond_to_missing?", RubyCallSignature.WithImplicitSelf(2)); }
            }
        }

        public sealed class WriterSites : RespondToSites {
            public WriterSites(RubyContext/*!*/ context) : base(context) { }

            private CallSite<Func<CallSite, object, object>> _marshalDump;
            private CallSite<Func<CallSite, object, int, object>> _dump;

            public CallSite<Func<CallSite, object, object>>/*!*/ MarshalDump {
                get { return RubyUtils.GetCallSite(ref _marshalDump, Context, "marshal_dump", 0); }
            }

            public CallSite<Func<CallSite, object, int, object>>/*!*/ Dump {
                get { return RubyUtils.GetCallSite(ref _dump, Context, "_dump", 1); }
            }

            private CallSite<Func<CallSite, object, object>> _dumpData;

            public CallSite<Func<CallSite, object, object>>/*!*/ DumpData {
                get { return RubyUtils.GetCallSite(ref _dumpData, Context, "_dump_data", RubyCallSignature.WithImplicitSelf(0)); }
            }

            private CallSite<Func<CallSite, object, object>> _binmode;

            public CallSite<Func<CallSite, object, object>>/*!*/ Binmode {
                get { return RubyUtils.GetCallSite(ref _binmode, Context, "binmode", 0); }
            }
        }

        public sealed class ReaderSites : RespondToSites {
            public ReaderSites(RubyContext/*!*/ context) : base(context) { }

            private CallSite<Func<CallSite, object, object, object>> _marshalLoad;
            private CallSite<Func<CallSite, object, MutableString, object>> _load;
            public CallSite<Func<CallSite, object, object, object>> _procCall;

            public CallSite<Func<CallSite, object, object, object>>/*!*/ MarshalLoad {
                get { return RubyUtils.GetCallSite(ref _marshalLoad, Context, "marshal_load", 1); }
            }

            // MRI loads a Rational or a Complex through a compat class (rb_marshal_define_compat), whose
            // marshal_load the number itself does not have: Rational(1, 2).respond_to?(:marshal_load, true)
            // is false. Theirs is private and named so that it is not found as marshal_load (rational.rb,
            // complex.rb).
            private CallSite<Func<CallSite, object, object, object>> _compatLoad;

            public CallSite<Func<CallSite, object, object, object>>/*!*/ CompatLoad {
                get { return RubyUtils.GetCallSite(ref _compatLoad, Context, CompatLoadName, 1); }
            }

            public const string CompatLoadName = "__ir_marshal_load__";

            public static bool UsesCompatLoad(object obj) {
                return obj is RubyRational || obj is RubyComplex;
            }

            private CallSite<Func<CallSite, object, object, object>> _compare;

            public CallSite<Func<CallSite, object, object, object>>/*!*/ Compare {
                get { return RubyUtils.GetCallSite(ref _compare, Context, "<=>", 1); }
            }

            public CallSite<Func<CallSite, object, MutableString, object>>/*!*/ Load {
                get { return RubyUtils.GetCallSite(ref _load, Context, "_load", 1); }
            }

            // private in MRI's classes, so called as if from the object itself
            private CallSite<Func<CallSite, object, object, object>> _loadData;

            public CallSite<Func<CallSite, object, object, object>>/*!*/ LoadData {
                get { return RubyUtils.GetCallSite(ref _loadData, Context, "_load_data", RubyCallSignature.WithImplicitSelf(1)); }
            }

            public CallSite<Func<CallSite, object, object, object>>/*!*/ ProcCall {
                get { return RubyUtils.GetCallSite(ref _procCall, Context, "call", 1); }
            }

            private CallSite<Func<CallSite, object, object>> _binmode;

            public CallSite<Func<CallSite, object, object>>/*!*/ Binmode {
                get { return RubyUtils.GetCallSite(ref _binmode, Context, "binmode", 0); }
            }

            private CallSite<Func<CallSite, object, object>> _getbyte;
            private CallSite<Func<CallSite, object, object, object>> _read;
            private CallSite<Func<CallSite, object, MutableString>> _stringCast;

            public CallSite<Func<CallSite, object, object>>/*!*/ Getbyte {
                get { return RubyUtils.GetCallSite(ref _getbyte, Context, "getbyte", 0); }
            }

            public CallSite<Func<CallSite, object, object, object>>/*!*/ Read {
                get { return RubyUtils.GetCallSite(ref _read, Context, "read", 1); }
            }

            public CallSite<Func<CallSite, object, MutableString>>/*!*/ StringCast {
                get { return RubyUtils.GetCallSite(ref _stringCast, ConvertToStrAction.Make(Context)); }
            }
        }

        /// <summary>
        /// An IO-like object (a StringIO, a Zlib::GzipReader...) read the way MRI's marshal.c reads
        /// one: a byte by #getbyte (r_byte) and a string's bytes by #read with their count
        /// (r_bytes1), so that the object is left right after the dump. Only while the loader
        /// knows that more is coming - the rest of an Array's, Hash's or Struct's elements, which
        /// it counts in Readable as load_arg.readable does - does it read ahead, and then keeps
        /// whatever #read gave beyond what it asked for (r_byte1_buffered, r_bytes1_buffered).
        /// </summary>
        internal sealed class IOSourceStream : Stream {
            private const int DefaultBufferSize = 8192; // BUFSIZ

            private readonly ReaderSites/*!*/ _sites;
            private readonly object _io;
            private byte[]/*!*/ _buffer = new byte[DefaultBufferSize];
            private int _offset;
            private int _length;

            /// <summary>load_arg.readable: a lower bound on the records still to come.</summary>
            internal long Readable;

            internal IOSourceStream(ReaderSites/*!*/ sites, object io) {
                _sites = sites;
                _io = io;
            }

            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }

            private static Exception/*!*/ TooShort() {
                return RubyExceptions.CreateArgumentError("marshal data too short");
            }

            private byte[]/*!*/ CallRead(long count) {
                var site = _sites.Read;
                object result = site.Target(site, _io, Protocols.Normalize(count));
                if (result == null) {
                    throw TooShort();
                }
                var cast = _sites.StringCast;
                return cast.Target(cast, result).ToByteArray();
            }

            public override int ReadByte() {
                if (Readable > 0 || _length > 0) {
                    if (_length == 0) {
                        int readable = (int)Math.Min(Readable, _buffer.Length);
                        byte[] data = CallRead(readable);
                        if (data.Length < readable) {
                            throw TooShort();
                        }
                        if (data.Length > _buffer.Length) {
                            _buffer = new byte[data.Length];
                        }
                        Buffer.BlockCopy(data, 0, _buffer, 0, data.Length);
                        _offset = 0;
                        _length = data.Length;
                    }
                    _length--;
                    return _buffer[_offset++];
                }

                var site = _sites.Getbyte;
                object b = site.Target(site, _io);
                if (b == null) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(new EOFError("end of file reached"));
                }
                if (b is MutableString str) {
                    // NUM2CHR takes a String's first byte
                    return str.IsEmpty ? 0 : str.GetByte(0);
                }
                if (b is int i) {
                    return i & 0xff;
                }
                if (b is BigInteger big) {
                    return (int)(big & 0xff);
                }
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeConversionError(_sites.Context.GetClassDisplayName(b), "Integer"));
            }

            public override int Read(byte[]/*!*/ buffer, int offset, int count) {
                if (count == 0) {
                    return 0;
                }

                if (Readable == 0 && _length == 0) {
                    byte[] data = CallRead(count);
                    if (data.Length != count) {
                        throw TooShort();
                    }
                    Buffer.BlockCopy(data, 0, buffer, offset, count);
                    return count;
                }

                if (count <= _length) {
                    Buffer.BlockCopy(_buffer, _offset, buffer, offset, count);
                    _offset += count;
                    _length -= count;
                    return count;
                }

                int buffered = _length;
                int need = count - buffered;
                long readable = Math.Min(Readable + 1, _buffer.Length);
                byte[] more = CallRead(Math.Max(need, readable));
                if (more.Length < need) {
                    throw TooShort();
                }
                Buffer.BlockCopy(_buffer, _offset, buffer, offset, buffered);
                Buffer.BlockCopy(more, 0, buffer, offset + buffered, need);

                int rest = more.Length - need;
                if (rest > _buffer.Length) {
                    _buffer = new byte[rest];
                }
                Buffer.BlockCopy(more, need, _buffer, 0, rest);
                _offset = 0;
                _length = rest;
                return count;
            }
        }


        #region Constants

        // The two "pseudo instance variables" MRI uses to carry an object's encoding through the
        // marshal stream. ":E" is a shorthand for the two encodings that appear everywhere
        // (true => UTF-8, false => US-ASCII); everything else is spelled out by name under
        // ":encoding". ASCII-8BIT is represented by the absence of both.
        internal const string EncodingShortIVarName = "E";
        internal const string Ruby2KeywordsIVarName = "K";
        // MRI's ARG_ENCODING_NONE option bit in a regexp record (/n)
        internal const int NoEncodingFlag = 0x20;
        internal const string EncodingIVarName = "encoding";

        #endregion

        #region Encoding helpers

        /// <summary>
        /// The encoding MRI would record for <paramref name="obj"/>, or null if the object carries none
        /// (in which case no encoding instance variable is written and the object loads as ASCII-8BIT).
        /// </summary>
        internal static RubyEncoding GetMarshalEncoding(object obj) {
            var str = obj as MutableString;
            if (str != null) {
                return str.Encoding;
            }

            var regex = obj as RubyRegex;
            if (regex != null) {
                return regex.Encoding;
            }

            return null;
        }

        /// <summary>
        /// An 'o' record is instance variables and nothing else, so it can only carry an object
        /// whose whole state is instance variables. MRI refuses anything backed by C data - a
        /// StringIO, a Dir, a Method - unless its class defines _dump_data, and the classes here
        /// that are backed by a CLR object are the same set. The two exceptions are the two that
        /// Marshal writes as 'o' records itself: an exception, whose message and backtrace are
        /// written as pseudo instance variables, and a Range.
        /// </summary>
        internal static bool IsDumpableAsObject(RubyClass/*!*/ theClass) {
            for (RubyClass cls = theClass; cls != null; cls = cls.SuperClass) {
                // Reaching a root - Object, or BasicObject for a class that descends from it
                // directly - means nothing along the way was backed by a CLR object.
                if (cls.IsObjectClass || cls == cls.Context.BasicObjectClass) {
                    return true;
                }
                if (cls.IsRubyClass) {
                    continue;
                }

                Type type = cls.GetUnderlyingSystemType();
                return typeof(Exception).IsAssignableFrom(type) || typeof(Range).IsAssignableFrom(type) ||
                    typeof(RubyProcess.Status).IsAssignableFrom(type);
            }
            return true;
        }

        internal static bool NeedsEncodingIVar(RubyEncoding encoding) {
            return encoding != null && encoding != RubyEncoding.Binary;
        }

        internal static void ForceMarshalEncoding(object obj, RubyEncoding/*!*/ encoding) {
            var str = obj as MutableString;
            if (str != null) {
                str.ForceEncoding(encoding);
                return;
            }

            var regex = obj as RubyRegex;
            if (regex != null) {
                // A regexp freezes the pattern it holds, so the encoding goes on a copy that
                // replaces it rather than on the pattern itself.
                var pattern = regex.Pattern.Clone();
                pattern.ForceEncoding(encoding);
                regex.Set(pattern, regex.Options);
            }
        }

        #endregion

        #region MarshalWriter

        /// <summary>
        /// MRI's rb_obj_respond_to(obj, name, TRUE), for a name the all-visible lookup on <paramref name="immediate"/>
        /// found no method of. A #respond_to? of the program's own is asked - with include_all true unless it takes
        /// a single argument; otherwise (Kernel's, or none at all on a BasicObject) only a #respond_to_missing?
        /// of the program's own can still say yes, and Kernel's answers false without being called. That is
        /// nearly always the case, and then nothing is dispatched at all.
        /// </summary>
        internal static bool ObjRespondTo(RespondToSites/*!*/ sites, RubyClass/*!*/ immediate, object obj, string/*!*/ name, ref bool ranUserCode) {
            var respondTo = immediate.GetMethodLookup("respond_to?");
            if (!respondTo.Found || IsKernelMethod(respondTo.Info, _kernelRespondTo, ref _defaultRespondTo)) {
                var missing = immediate.GetMethodLookup("respond_to_missing?");
                if (!missing.Found || IsKernelMethod(missing.Info, _kernelRespondToMissing, ref _defaultRespondToMissing)) {
                    return false;
                }
                ranUserCode = true;
                var missingSite = sites.RespondToMissing;
                return Protocols.IsTrue(missingSite.Target(missingSite, obj, sites.Context.EncodeIdentifier(name), ScriptingRuntimeHelpers.True));
            }

            ranUserCode = true;
            if (respondTo.Info.GetArity() == 1) {
                return Protocols.RespondTo(sites.RespondTo, obj, name);
            }
            var site = sites.RespondToIncludeAll;
            return Protocols.IsTrue(site.Target(site, obj, sites.Context.EncodeIdentifier(name), ScriptingRuntimeHelpers.True));
        }

        private static readonly MethodInfo/*!*/ _kernelRespondTo = typeof(KernelOps).GetMethod("RespondTo");
        private static readonly MethodInfo/*!*/ _kernelRespondToMissing = typeof(KernelOps).GetMethod("RespondToMissing");

        // The last method infos found to be the Kernel methods themselves (or aliases of them).
        private static RubyMemberInfo _defaultRespondTo, _defaultRespondToMissing;

        private static bool IsKernelMethod(RubyMemberInfo method, MethodInfo/*!*/ kernelMethod, ref RubyMemberInfo lastFound) {
            if (method == null) {
                return false;
            }
            if (ReferenceEquals(method, lastFound)) {
                return true;
            }
            var libraryMethod = method as RubyLibraryMethodInfo;
            if (libraryMethod == null) {
                return false;
            }
            var members = libraryMethod.GetMembers();
            if (members.Length == 1 && members[0] == kernelMethod) {
                lastFound = method;
                return true;
            }
            return false;
        }

        internal class MarshalWriter {
            private readonly BinaryWriter/*!*/ _writer;
            private readonly RubyContext/*!*/ _context;
            private readonly WriterSites/*!*/ _sites;
            private int _recursionLimit;
            private readonly Dictionary<string/*!*/, int>/*!*/ _symbols;
            private readonly Dictionary<object, int>/*!*/ _objects;

            internal MarshalWriter(WriterSites/*!*/ sites, BinaryWriter/*!*/ writer, RubyContext/*!*/ context, int? limit) {
                Assert.NotNull(sites, writer, context);

                _sites = sites;
                _writer = writer;
                _context = context;
                _recursionLimit = (limit.HasValue ? limit.Value : -1);
                _symbols = new Dictionary<string, int>();
                _objects = new Dictionary<object, int>(ReferenceEqualityComparer<object>.Instance);
            }

            private void WritePreamble() {
                _writer.Write((byte)MAJOR_VERSION);
                _writer.Write((byte)MINOR_VERSION);
            }

            private void WriteBignumValue(BigInteger/*!*/ value) {
                char sign;
                if (value.Sign > 0) {
                    sign = '+';
                } else if (value.Sign < 0) {
                    sign = '-';
                } else {
                    sign = '0';
                }
                _writer.Write((byte)sign);
                uint[] bits = value.GetWords();
                int n = bits.Length * 2, mn = bits.Length - 1;
                bool truncate = false;
                if (bits.Length > 0 && (bits[mn] >> 16) == 0) {
                    n--;
                    truncate = true;
                }
                WriteInt32(n);
                for (int i = 0; i < bits.Length; i++) {
                    if (truncate && i == mn) {
                        _writer.Write(unchecked((ushort)(bits[i])));
                    } else {
                        _writer.Write(bits[i]);
                    }
                }
            }

            private void WriteBignum(BigInteger/*!*/ value) {
                _writer.Write((byte)'l');
                WriteBignumValue(value);
            }

            private void WriteInt32(int value) {
                if (value == 0) {
                    _writer.Write((byte)0);
                } else if (value > 0 && value < 123) {
                    _writer.Write((byte)(value + 5));
                } else if (value < 0 && value > -124) {
                    _writer.Write((sbyte)(value - 5));
                } else {
                    Span<byte> _buffer = stackalloc byte[5];
                    _buffer[1] = (byte)(value & 0xff);
                    _buffer[2] = (byte)((value >> 8) & 0xff);
                    _buffer[3] = (byte)((value >> 16) & 0xff);
                    _buffer[4] = (byte)((value >> 24) & 0xff);

                    int len = 4;
                    sbyte lenbyte;
                    if (value < 0) {
                        while (_buffer[len] == 0xff) {
                            len--;
                        }
                        lenbyte = (sbyte)-len;
                    } else {
                        while (_buffer[len] == 0x00) {
                            len--;
                        }
                        lenbyte = (sbyte)len;
                    }
                    _buffer[0] = unchecked((byte)lenbyte);

                    _writer.Write(_buffer.Slice(0, len + 1));
                }
            }

            private void WriteFixnum(int value) {
                _writer.Write((byte)'i');
                WriteInt32(value);
            }

            private void WriteFloat(double value) {
                _writer.Write((byte)'f');
                WriteStringValue(FormatFloat(value), RubyEncoding.Binary);
            }


            private void WriteSubclassData(object/*!*/ obj, RubyClass/*!*/ theClass, Type type) {
                RubyClass libClass = _context.GetClass(type);

                if (libClass != theClass && !(obj is RubyStruct)) {
                    _writer.Write((byte)'C');
                    WriteModuleName(theClass);
                }
            }

            private void WriteStringValue(MutableString/*!*/ value) {
                byte[] data = value.ToByteArray();
                WriteInt32(data.Length);
                _writer.Write(data);
            }

            private void WriteModuleName(RubyModule/*!*/ module) {
                TestForAnonymous(module);
                WriteSymbol(module.Name, module.Context.GetIdentifierEncoding());
            }

            private void WriteStringValue(string/*!*/ value, RubyEncoding/*!*/ encoding) {
                byte[] data = encoding.StrictEncoding.GetBytes(value);
                WriteInt32(data.Length);
                _writer.Write(data);
            }

            private void WriteString(MutableString/*!*/ value, RubyClass/*!*/ theClass) {
                WriteSubclassData(value, theClass, typeof(MutableString));
                _writer.Write((byte)'"');
                WriteStringValue(value);
            }

            private void WriteRegex(RubyRegex/*!*/ value, RubyClass/*!*/ theClass) {
                WriteSubclassData(value, theClass, typeof(RubyRegex));
                _writer.Write((byte)'/');
                WriteStringValue(value.Pattern);
                // MRI only stores the three matching flags plus its "encoding is fixed" bit, which
                // it sets for any regexp that can only match one encoding - whether that is because
                // the source is not ASCII only or because Regexp::FIXEDENCODING said so.
                int flags = (int)(value.Options & (RubyRegexOptions.IgnoreCase | RubyRegexOptions.Extended | RubyRegexOptions.Multiline));
                if (value.IsFixedEncoding) {
                    flags |= (int)RubyRegexOptions.FIXED;
                }
                if ((value.Options & RubyRegexOptions.FIXED) != 0) {
                    // /n: MRI's ARG_ENCODING_NONE bit
                    flags |= NoEncodingFlag;
                }
                _writer.Write((byte)flags);
            }

            private void WriteArray(RubyArray/*!*/ value, RubyClass/*!*/ theClass) {
                WriteSubclassData(value, theClass, typeof(RubyArray));
                _writer.Write((byte)'[');
                // A _dump or marshal_dump the elements call may change the array; MRI checks its
                // length after each element.
                int count = value.Count;
                WriteInt32(count);
                for (int i = 0; i < value.Count; i++) {
                    WriteAnObject(value[i]);
                    if (value.Count != count) {
                        throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateRuntimeError("array modified during dump"));
                    }
                }
            }

            private void WriteHash(Hash/*!*/ value, RubyClass/*!*/ theClass) {
                if (value.DefaultProc != null) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("can't dump hash with default proc"));
                }

                WriteSubclassData(value, theClass, typeof(Hash));
                if (value.ComparesByIdentity) {
                    // MRI wraps a compare_by_identity hash in a "user class" record naming Hash,
                    // which is how the flag survives a round trip.
                    _writer.Write((byte)'C');
                    WriteSymbol("Hash", _context.GetIdentifierEncoding());
                }
                char typeFlag = (value.DefaultValue != null) ? '}' : '{';
                _writer.Write((byte)typeFlag);
                WriteInt32(value.Count);
                // Walked as Hash#each walks it, which is what MRI's rb_hash_foreach amounts to: a
                // _dump that adds a key meanwhile gets "can't add a new key into hash during iteration".
                value.BeginIteration();
                try {
                    int index = 0;
                    object key, entryValue;
                    while (value.TryGetNextEntry(ref index, out key, out entryValue)) {
                        WriteAnObject(CustomStringDictionary.ObjToNull(key));
                        WriteAnObject(entryValue);
                    }
                } finally {
                    value.EndIteration();
                }
                if (value.DefaultValue != null) {
                    WriteAnObject(value.DefaultValue);
                }
            }

            private void WriteSymbol(string/*!*/ value, RubyEncoding/*!*/ encoding) {
                WriteSymbol(value, encoding.StrictEncoding.GetBytes(value), encoding);
            }

            private void WriteSymbol(RubySymbol/*!*/ symbol) {
                WriteSymbol(symbol.ToString(), symbol.String.ToByteArray(), symbol.Encoding);
            }

            private void WriteSymbol(string/*!*/ value, byte[]/*!*/ data, RubyEncoding/*!*/ encoding) {
                int position;
                if (_symbols.TryGetValue(value, out position)) {
                    _writer.Write((byte)';');
                    WriteInt32(position);
                } else {
                    // MRI only records an encoding for a symbol whose name is not ASCII only.
                    bool writeEncoding = NeedsEncodingIVar(encoding) && !IsAscii(data);
                    if (writeEncoding) {
                        _writer.Write((byte)'I');
                    }
                    position = _symbols.Count;
                    _symbols[value] = position;
                    _writer.Write((byte)':');
                    WriteInt32(data.Length);
                    _writer.Write(data);
                    if (writeEncoding) {
                        WriteInt32(1);
                        WriteEncodingIVar(encoding);
                    }
                }
            }

            private static bool IsAscii(byte[]/*!*/ data) {
                for (int i = 0; i < data.Length; i++) {
                    if (data[i] >= 0x80) {
                        return false;
                    }
                }
                return true;
            }

            private static readonly byte[]/*!*/ _encodingShortIVarNameBytes = Encoding.ASCII.GetBytes(EncodingShortIVarName);
            private static readonly byte[]/*!*/ _encodingIVarNameBytes = Encoding.ASCII.GetBytes(EncodingIVarName);

            private void WriteEncodingIVar(RubyEncoding/*!*/ encoding) {
                // MRI's w_encoding gives the encoding's value a level of its own, so that the depth
                // limit that lets a string through lets its encoding through too
                // (Marshal.dump of a non-ASCII string with a limit of 1, [ruby-core:24100]).
                if (_recursionLimit >= 0) {
                    _recursionLimit++;
                }
                WriteEncodingIVarValue(encoding);
                if (_recursionLimit > 0) {
                    _recursionLimit--;
                }
            }

            private void WriteEncodingIVarValue(RubyEncoding/*!*/ encoding) {
                if (encoding == RubyEncoding.UTF8) {
                    WriteSymbol(EncodingShortIVarName, _encodingShortIVarNameBytes, RubyEncoding.Binary);
                    WriteAnObject(true);
                } else if (encoding == RubyEncoding.Ascii) {
                    WriteSymbol(EncodingShortIVarName, _encodingShortIVarNameBytes, RubyEncoding.Binary);
                    WriteAnObject(false);
                } else {
                    WriteSymbol(EncodingIVarName, _encodingIVarNameBytes, RubyEncoding.Binary);
                    WriteAnObject(MutableString.CreateBinary(Encoding.UTF8.GetBytes(encoding.Name)));
                }
            }

            private void TestForAnonymous(RubyModule/*!*/ theModule) {
                // MRI's class2path: a module whose path starts with "#" is anonymous too - a class
                // defined in a singleton class ("#<Class:#<Object:...>>::C") has no name to load by.
                if (theModule.Name == null || theModule.GetDisplayName(_context, false).ToString().StartsWith("#", StringComparison.Ordinal)) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("can't dump anonymous {0} {1}",
                        theModule.IsClass ? "class" : "module",
                        theModule.GetDisplayName(_context, false)
                    ));
                }
            }

            /// <summary>
            /// MRI marshals a Process::Status through rb_marshal_define_compat: an 'o' record of the class
            /// holding the wait status and the pid as "status" and "pid" (process_status_dump), or nothing
            /// at all for one with no pid (Process::Status.allocate).
            /// </summary>
            private void WriteProcessStatus(RubyProcess.Status/*!*/ status) {
                WriteObject(status);
                if (status.ProcessId == 0) {
                    WriteInt32(0);
                    return;
                }
                WriteInt32(2);
                WriteSymbol("status", RubyEncoding.Binary);
                WriteAnObject(ScriptingRuntimeHelpers.Int32ToObject(status.RawStatus));
                WriteSymbol("pid", RubyEncoding.Binary);
                WriteAnObject(ScriptingRuntimeHelpers.Int32ToObject(status.ProcessId));
            }

            private void WriteRange(Range/*!*/ range) {
                WriteObject(range);
                WriteInt32(3);
                // MRI writes the three attributes, in the order excl, begin, end, as an 'o' record of
                // their own; the instance variables of a Range subclass's instance go in an "I" wrapper.
                WriteSymbol("excl", RubyEncoding.Binary);
                // an uninitialized one (Range.allocate) has no excl yet: nil
                WriteAnObject(range.IsInitialized ? (object)range.ExcludeEnd : null);
                WriteSymbol("begin", RubyEncoding.Binary);
                WriteAnObject(range.Begin);
                WriteSymbol("end", RubyEncoding.Binary);
                WriteAnObject(range.End);
            }

            private void WriteObject(object/*!*/ obj) {
                RubyClass theClass = _context.GetClassOf(obj);
                _writer.Write((byte)'o');
                TestForAnonymous(theClass);
                WriteModuleName(theClass);
            }

            private void RequireDumpableAsObject(RubyClass/*!*/ theClass) {
                if (!IsDumpableAsObject(theClass)) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("no _dump_data is defined for class {0}",
                        theClass.Name ?? theClass.GetDisplayName(_context, false).ToString()
                    ));
                }
            }

            /// <summary>
            /// An exception's message and backtrace live outside the instance variable table in
            /// IronRuby, but MRI writes them as the "mesg" and "bt" instance variables.
            /// </summary>
            private void WriteException(Exception/*!*/ exception, string[]/*!*/ instanceNames) {
                var data = RubyExceptionData.GetInstance(exception);
                Exception cause = data.HasCause ? data.Cause : null;

                // NameError#name, NoMethodError#args and #private_call?, which MRI keeps as internal ivars too
                RubyClass theClass = _context.GetClassOf(exception);
                bool isNameError = theClass.IsSubclassOf(_context.GetClass(typeof(MemberAccessException)));
                bool isNoMethodError = isNameError && theClass.IsSubclassOf(_context.GetClass(typeof(MissingMethodException)));

                // MRI's internal ones - KeyError#receiver and the like - which the prelude keeps hidden
                var internalNames = new List<string>();
                foreach (string name in ExceptionInternalIVars) {
                    object value;
                    if (_context.TryGetInstanceVariable(exception, HiddenIVarName(name), out value)) {
                        internalNames.Add(name);
                    }
                }

                // MRI keeps the backtrace of the raise in "bt_locations" as well and writes it out:
                // the very array of "bt" (a link) while the exception still has the backtrace it
                // was raised with, the raise's strings once #set_backtrace replaced it, and nothing
                // for an exception that was never raised (or got its backtrace from #raise's
                // argument, or from Marshal).
                object locations = null;
                if (data.HasBacktrace) {
                    object value;
                    if (!_context.TryGetInstanceVariable(exception, RubyUtils.GetCoreStateInstanceVariableName("@__backtrace_from_strings__"), out value)) {
                        locations = data.Backtrace;
                    } else if (_context.TryGetInstanceVariable(exception, RubyUtils.GetCoreStateInstanceVariableName("@__raise_backtrace_strings__"), out value)) {
                        locations = value;
                    }
                }

                WriteObject(exception);
                WriteInt32(2 + (locations != null ? 1 : 0) + (isNameError ? 1 : 0) + (isNoMethodError ? 2 : 0) + (cause != null ? 1 : 0) + internalNames.Count + instanceNames.Length);
                WriteSymbol("mesg", RubyEncoding.Binary);
                object message = data.Message;
                var messageString = message as MutableString;
                if (messageString != null && messageString.Equals(
                        RubyExceptionData.GetDefaultMessage(_context.GetClassOf(exception)))) {
                    // MRI leaves "mesg" nil when #initialize was never given one; the class name it
                    // reports from #message is synthesised on demand, exactly as IronRuby does.
                    message = null;
                }
                WriteAnObject(message);

                WriteSymbol("bt", RubyEncoding.Binary);
                WriteAnObject(data.Backtrace);

                if (isNameError) {
                    WriteSymbol("name", RubyEncoding.Binary);
                    WriteAnObject(data.Name);
                }
                if (isNoMethodError) {
                    WriteSymbol("args", RubyEncoding.Binary);
                    WriteAnObject(data.Arguments);
                    WriteSymbol("private_call?", RubyEncoding.Binary);
                    WriteAnObject(data.PrivateCall);
                }

                foreach (string name in internalNames) {
                    object value;
                    _context.TryGetInstanceVariable(exception, HiddenIVarName(name), out value);
                    WriteSymbol(name, RubyEncoding.Binary);
                    WriteAnObject(value);
                }

                WriteIVarPairs(exception, instanceNames);

                // MRI writes the cause as another pseudo instance variable, and only when the
                // exception has one - an exception that was never raised inside a rescue has not.
                // It and "bt_locations" are set when the exception is raised, so they come after
                // the instance variables #initialize set.
                if (cause != null) {
                    WriteSymbol("cause", RubyEncoding.Binary);
                    WriteAnObject(cause);
                }
                if (locations != null) {
                    WriteSymbol("bt_locations", RubyEncoding.Binary);
                    WriteAnObject(locations);
                }
            }

            // MRI's arg->userdefs: the objects whose _dump string's instance variables are being written.
            // Meeting one of them again among those - a Time whose @v is itself - is a recursion
            // MRI refuses, where it would otherwise call _dump without end.
            private HashSet<object> _userDefs;

            private void WriteUsingDump(object/*!*/ obj) {
                if (_userDefs != null && _userDefs.Contains(obj)) {
                    throw RubyExceptions.CreateRuntimeError("can't dump recursive object using _dump()");
                }
                MutableString dumpResult = _sites.Dump.Target(_sites.Dump, obj, _recursionLimit) as MutableString;
                if (dumpResult == null) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("_dump() must return string"));
                }

                // What gets written are the instance variables of the string _dump returned, and
                // never the object's own: a class that wants those kept copies them onto the string
                // itself, which is what Time does with its zone, its offset and anything else it
                // was carrying.
                string[] resultIVars = _context.GetInstanceVariableNames(dumpResult);
                RubyEncoding resultEncoding = GetMarshalEncoding(dumpResult);
                bool hasIVars = resultIVars.Length > 0 || NeedsEncodingIVar(resultEncoding);

                if (hasIVars) {
                    _writer.Write((byte)'I');
                }
                _writer.Write((byte)'u');
                RubyClass theClass = _context.GetClassOf(obj);
                TestForAnonymous(theClass);
                WriteModuleName(theClass);
                WriteStringValue(dumpResult);
                if (hasIVars) {
                    if (_userDefs == null) {
                        _userDefs = new HashSet<object>(ReferenceEqualityComparer<object>.Instance);
                    }
                    _userDefs.Add(obj);
                    try {
                        WriteIVars(dumpResult, resultIVars, resultEncoding);
                    } finally {
                        _userDefs.Remove(obj);
                    }
                }
            }

            private void WriteUsingMarshalDump(object/*!*/ obj) {
                _writer.Write((byte)'U');
                RubyClass theClass = _context.GetClassOf(obj);
                TestForAnonymous(theClass);
                WriteModuleName(theClass);
                object data = _sites.MarshalDump.Target(_sites.MarshalDump, obj);
                // The dumped form has to be something else, or loading it would never end. MRI
                // compares the immediate classes, so an object with a singleton class may answer
                // another instance of its own class as long as that one has no singleton of its own.
                if (data != null && ReferenceEquals(_context.GetImmediateClassOf(data), _context.GetImmediateClassOf(obj))) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateRuntimeError("{0}#marshal_dump returned same class instance",
                        _context.GetImmediateClassOf(obj).GetDisplayName(_context, false)));
                }
                WriteAnObject(data);
            }

            private void WriteClass(RubyClass/*!*/ obj) {
                if (obj.IsSingletonClass) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("singleton class can't be dumped"));
                }
                WriteModuleDefinition((byte)'c', obj);
            }

            private void WriteModule(RubyModule/*!*/ obj) {
                WriteModuleDefinition((byte)'m', obj);
            }

            /// <summary>
            /// A 'c' or 'm' record is the module's name written as a string, so a name that is not
            /// ASCII only carries its encoding the same way a String does: the record is wrapped in
            /// an 'I' and followed by the one 'E' flag.
            /// </summary>
            private void WriteModuleDefinition(byte tag, RubyModule/*!*/ obj) {
                TestForAnonymous(obj);

                RubyEncoding encoding = _context.GetIdentifierEncoding();
                byte[] data = encoding.StrictEncoding.GetBytes(obj.Name);
                bool writeEncoding = NeedsEncodingIVar(encoding) && !IsAscii(data);

                if (writeEncoding) {
                    _writer.Write((byte)'I');
                }
                _writer.Write(tag);
                WriteInt32(data.Length);
                _writer.Write(data);
                if (writeEncoding) {
                    WriteInt32(1);
                    WriteEncodingIVar(encoding);
                }
            }

            /// <summary>
            /// A Data instance, and the members its class was defined with. Data keeps its values
            /// in hidden instance variables (RubyUtils.GetHiddenInstanceVariableName), and it is
            /// dumped the way a Struct is - an 'S' record of member-name/value pairs.
            /// </summary>
            private bool TryGetDataMembers(object obj, out RubyArray members) {
                members = null;

                object dataClass;
                if (!_context.ObjectClass.TryGetConstant(null, "Data", out dataClass)) {
                    return false;
                }

                var theClass = _context.GetClassOf(obj) as RubyClass;
                var dataBase = dataClass as RubyClass;
                if (theClass == null || dataBase == null || !theClass.IsSubclassOf(dataBase)) {
                    return false;
                }

                for (RubyClass klass = theClass; klass != null; klass = klass.SuperClass) {
                    object names;
                    if (_context.TryGetInstanceVariable(klass, RubyUtils.GetHiddenInstanceVariableName("data_members"), out names)) {
                        members = names as RubyArray;
                        return members != null;
                    }
                }
                return false;
            }

            private void WriteData(object/*!*/ obj, RubyArray/*!*/ members) {
                _writer.Write((byte)'S');
                RubyClass theClass = _context.GetClassOf(obj);
                TestForAnonymous(theClass);
                WriteModuleName(theClass);
                WriteInt32(members.Count);

                var identifierEncoding = _context.GetIdentifierEncoding();
                foreach (object member in members) {
                    string name = member.ToString();
                    object value;
                    if (!_context.TryGetInstanceVariable(obj, RubyUtils.GetHiddenInstanceVariableName(name), out value)) {
                        value = null;
                    }
                    WriteSymbol(name, identifierEncoding);
                    WriteAnObject(value);
                }
            }

            private void WriteStruct(RubyStruct/*!*/ obj, RubyClass/*!*/ theClass) {
                WriteSubclassData(obj, theClass, typeof(RubyStruct));
                _writer.Write((byte)'S');
                TestForAnonymous(theClass);
                WriteModuleName(theClass);
                var names = obj.GetNames();
                WriteInt32(names.Count);
                foreach (string name in names) {
                    int index = obj.GetIndex(name);
                    WriteSymbol(name, _context.GetIdentifierEncoding());
                    WriteAnObject(obj[index]);
                }
            }

            private void WriteIVars(object/*!*/ obj, string[]/*!*/ names, RubyEncoding encoding) {
                bool writeEncoding = NeedsEncodingIVar(encoding);
                bool ruby2Keywords = IsRuby2KeywordsHash(obj);
                WriteInt32(names.Length + (writeEncoding ? 1 : 0) + (ruby2Keywords ? 1 : 0));
                if (writeEncoding) {
                    WriteEncodingIVar(encoding);
                }
                if (ruby2Keywords) {
                    // MRI's w_ivar: the flag of a Hash.ruby2_keywords_hash, as a pseudo instance
                    // variable "K" after the encoding, one level up as the encoding is.
                    WriteSymbol(Ruby2KeywordsIVarName, _ruby2KeywordsIVarNameBytes, RubyEncoding.Binary);
                    if (_recursionLimit >= 0) {
                        _recursionLimit++;
                    }
                    WriteAnObject(true);
                    if (_recursionLimit > 0) {
                        _recursionLimit--;
                    }
                }
                WriteIVarPairs(obj, names);
            }

            private static bool IsRuby2KeywordsHash(object obj) {
                Hash hash = obj as Hash;
                return hash != null && hash.IsRuby2KeywordsHash;
            }

            private static readonly byte[]/*!*/ _ruby2KeywordsIVarNameBytes = Encoding.ASCII.GetBytes(Ruby2KeywordsIVarName);

            /// <summary>
            /// A Set: MRI 4.0 writes its table as the "@hash" instance variable the Set of set.rb had, which
            /// the prelude's Set keeps in a hidden one. Any instance variables of the set's own go in an
            /// "I" wrapper around this record.
            /// </summary>
            private void WriteSetObject(object setTable) {
                WriteInt32(1);
                WriteSymbol("@hash", _context.GetIdentifierEncoding());
                WriteAnObject(setTable);
            }

            private void WriteIVarPairs(object/*!*/ obj, string[]/*!*/ names) {
                // The values are taken before any is written, as MRI's rb_ivar_foreach_buffered takes
                // them: a marshal_dump one of them runs may remove another, which is still written
                // with the value it had ([Bug #15968]).
                object[] values = new object[names.Length];
                for (int i = 0; i < names.Length; i++) {
                    if (!_context.TryGetInstanceVariable(obj, names[i], out values[i])) {
                        values[i] = null;
                    }
                }
                var identifierEncoding = _context.GetIdentifierEncoding();
                for (int i = 0; i < names.Length; i++) {
                    WriteSymbol(names[i], identifierEncoding);
                    WriteAnObject(values[i]);
                }
            }

            /// <summary>
            /// MRI raises rather than serialize objects whose state lives outside the Ruby heap.
            /// </summary>
            private void CheckDumpable(object/*!*/ obj) {
                if (obj is Proc || obj is RubyMethod || obj is UnboundMethod ||
                    obj is IronRuby.StandardLibrary.Threading.RubyMutex ||
                    obj is IronRuby.StandardLibrary.Monitors.RubyMonitor ||
                    obj is System.Threading.Thread || obj is Binding) {

                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("no _dump_data is defined for class {0}",
                        _context.GetClassDisplayName(obj)));
                }

                if (obj is RubyIO || obj is MatchData) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("can't dump {0}", _context.GetClassDisplayName(obj)));
                }
            }

            private void CheckSingleton(RubyClass/*!*/ immediate) {
                if (immediate.IsSingletonClass && !immediate.IsDummySingletonClass) {
                    bool hasState = false;
                    using (_context.ClassHierarchyLocker()) {
                        immediate.EnumerateMethods((_module, _name, _member) => { hasState = true; return true; });
                    }
                    if (!hasState) {
                        hasState = _context.GetInstanceVariableNames(immediate).Length > 0;
                    }
                    if (hasState) {
                        throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("singleton can't be dumped"));
                    }
                }
            }

            private void WriteExtendedModules(RubyClass/*!*/ theClass) {
                if (theClass.IsSingletonClass) {
                    // MRI's w_extended walks the singleton's ancestors: the modules prepended to it come
                    // first, then the singleton's origin, written as the object's class ([Bug #8041]), then
                    // the extended ones.
                    var prepends = theClass.GetPrepends();
                    if (prepends.Length > 0) {
                        foreach (var prepended in prepends) {
                            if (prepended.Name == null) {
                                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("can't dump anonymous class {0}",
                                    prepended.GetDisplayName(_context, false)
                                ));
                            }
                            _writer.Write((byte)'e');
                            WriteModuleName(prepended);
                        }
                        _writer.Write((byte)'e');
                        WriteModuleName(theClass.GetNonSingletonClass());
                    }
                    foreach (var mixin in theClass.GetMixins()) {
                        _writer.Write((byte)'e');
                        // MRI reaches an extended module through its iclass and reports an
                        // anonymous one as a class, not as a module.
                        if (mixin.Name == null) {
                            throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("can't dump anonymous class {0}",
                                mixin.GetDisplayName(_context, false)
                            ));
                        }
                        WriteModuleName(mixin);
                    }
                }
            }

            private void WriteAnObject(object obj) {
                if (_recursionLimit == 0) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("exceed depth limit"));
                }
                if (_recursionLimit > 0) {
                    _recursionLimit--;
                }

                if (obj is int) {
                    int value = (int)obj;
                    if (value < -(1 << 30) || value >= (1 << 30)) {
                        obj = (BigInteger)value;
                    }
                } else if (obj is long) {
                    // Marshal has only the two integer records, and a long is always outside the
                    // fixnum one, so it goes out as a bignum - byte for byte what MRI writes.
                    obj = (BigInteger)(long)obj;
                }

                RubySymbol sym;
                if (obj == null) {
                    _writer.Write((byte)'0');
                } else if (obj is bool) {
                    _writer.Write((byte)((bool)obj ? 'T' : 'F'));
                } else if (obj is int) {
                    WriteFixnum((int)obj);
                } else if ((sym = obj as RubySymbol) != null) {
                    WriteSymbol(sym);
                } else {
                    int objectRef;
                    if (_objects.TryGetValue(obj, out objectRef)) {
                        _writer.Write((byte)'@');
                        WriteInt32(objectRef);
                    } else {
                        CheckDumpable(obj);

                        // TODO: visibility?
                        RubyClass immediate = _context.GetImmediateClassOf(obj);
                        // MRI asks for marshal_dump first, and for _dump only when there is none.
                        bool ranUserCode = false;
                        bool implementsMarshalDump = immediate.ResolveMethod("marshal_dump", VisibilityContext.AllVisible).Found
                            || ObjRespondTo(_sites, immediate, obj, "marshal_dump", ref ranUserCode);
                        bool implementsDump = false;
                        if (!implementsMarshalDump) {
                            if (ranUserCode) {
                                // a respond_to? may have given the object a singleton class
                                immediate = _context.GetImmediateClassOf(obj);
                            }
                            implementsDump = immediate.ResolveMethod("_dump", VisibilityContext.AllVisible).Found
                                || ObjRespondTo(_sites, immediate, obj, "_dump", ref ranUserCode);
                        }

                        if (implementsMarshalDump) {
                            _objects[obj] = _objects.Count;
                            WriteUsingMarshalDump(obj);
                        } else if (implementsDump) {
                            // MRI indexes the object *after* whatever the string returned by #_dump pulls in.
                            WriteUsingDump(obj);
                            _objects[obj] = _objects.Count;
                        } else {
                            objectRef = _objects.Count;
                            _objects[obj] = objectRef;

                            if (ranUserCode) {
                                // a respond_to? may have given the object a singleton class
                                immediate = _context.GetImmediateClassOf(obj);
                            }
                            RubyClass theClass = immediate.GetNonSingletonClass();

                            if (!(obj is RubyModule)) {
                                CheckSingleton(immediate);
                            }

                            RubyEncoding encoding = GetMarshalEncoding(obj);
                            string[] instanceNames = _context.GetInstanceVariableNames(obj);

                            // Data instances are plain objects: none of the built-in representations
                            // below can be one, so they skip the Data class lookup.
                            RubyArray dataMembers = null;
                            bool isData = !(obj is double || obj is float || obj is BigInteger || obj is MutableString ||
                                  obj is RubyArray || obj is Hash || obj is RubyRegex || obj is RubyModule ||
                                  obj is RubyStruct || obj is Range || obj is Exception)
                                && TryGetDataMembers(obj, out dataMembers);
                            if (isData) {
                                // The members are the instance variables, and the 'S' record is
                                // already carrying them.
                                instanceNames = ArrayUtils.EmptyStrings;
                            }

                            // An 'o' record (a plain object, or an exception) carries its instance data inline
                            // rather than behind an "I" wrapper. A Range's record holds its three attributes.
                            bool isObjectRecord =
                                !(obj is double || obj is float || obj is BigInteger || obj is MutableString ||
                                  obj is RubyArray || obj is Hash || obj is RubyRegex || obj is RubyModule ||
                                  obj is RubyStruct || obj is Range || isData);

                            // Except a Set's: MRI 4.0 writes the 'o' record of the Set of set.rb, holding only
                            // its table, and the instance variables of its own behind an "I" wrapper.
                            object setTable = null;
                            bool isSet = isObjectRecord && !(obj is Range || obj is Exception) &&
                                IsSet(_context, theClass) && _context.TryGetInstanceVariable(obj, SetTableIVar, out setTable);
                            if (isSet) {
                                isObjectRecord = false;
                            }

                            // MRI's T_DATA: an object backed by native data is a 'd' record of what its #_dump_data
                            // (private ones too) answers - a Time subclass that aliased _dump_data to _dump and
                            // undefined _dump, say - and with no _dump_data it cannot be dumped at all. Its instance
                            // variables go behind an "I" wrapper, as a String's do.
                            bool isNativeData = false;
                            if (isObjectRecord && !isSet && !(obj is RubyProcess.Status || obj is Exception ||
                                obj is IronRuby.StandardLibrary.Threading.RubyQueue || obj is IronRuby.StandardLibrary.Threading.RubyConditionVariable) &&
                                !IsDumpableAsObject(theClass)) {
                                bool ranDataCode = false;
                                isNativeData = immediate.ResolveMethod("_dump_data", VisibilityContext.AllVisible).Found
                                    || ObjRespondTo(_sites, immediate, obj, "_dump_data", ref ranDataCode);
                                if (isNativeData) {
                                    isObjectRecord = false;
                                }
                            }

                            bool writeInstanceData = !isObjectRecord && !(obj is RubyModule) &&
                                (instanceNames.Length > 0 || NeedsEncodingIVar(encoding) || IsRuby2KeywordsHash(obj));

                            if (writeInstanceData) {
                                _writer.Write((byte)'I');
                            }

                            if (!(obj is RubyModule)) {
                                WriteExtendedModules(immediate);
                            }

                            if (obj is double) {
                                WriteFloat((double)obj);
                            } else if (obj is float) {
                                WriteFloat((double)(float)obj);
                            } else if (obj is BigInteger) {
                                WriteBignum((BigInteger)obj);
                            } else if (obj is MutableString) {
                                WriteString((MutableString)obj, theClass);
                            } else if (obj is RubyArray) {
                                WriteArray((RubyArray)obj, theClass);
                            } else if (obj is Hash) {
                                WriteHash((Hash)obj, theClass);
                            } else if (obj is RubyRegex) {
                                WriteRegex((RubyRegex)obj, theClass);
                            } else if (obj is RubyClass) {
                                WriteClass((RubyClass)obj);
                            } else if (obj is RubyModule) {
                                WriteModule((RubyModule)obj);
                            } else if (isData) {
                                WriteData(obj, dataMembers);
                            } else if (obj is RubyStruct) {
                                WriteStruct((RubyStruct)obj, theClass);
                            } else if (obj is Range) {
                                WriteRange((Range)obj);
                            } else if (obj is RubyProcess.Status) {
                                WriteProcessStatus((RubyProcess.Status)obj);
                            } else if (obj is Exception) {
                                WriteException((Exception)obj, instanceNames);
                            } else {
                                // A Queue or a ConditionVariable gets here only when its class has no #marshal_dump
                                // (Queue's own says "can't dump"), such as a Queue.dup that removed it: a Ruby class
                                // as far as the class chain says, backed by C data all the same ([Bug #9674]).
                                if (obj is IronRuby.StandardLibrary.Threading.RubyQueue || obj is IronRuby.StandardLibrary.Threading.RubyConditionVariable) {
                                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("no _dump_data is defined for class {0}", _context.GetClassDisplayName(obj)));
                                }
                                if (isNativeData) {
                                    object data = _sites.DumpData.Target(_sites.DumpData, obj);
                                    _writer.Write((byte)'d');
                                    TestForAnonymous(theClass);
                                    WriteModuleName(theClass);
                                    WriteAnObject(data);
                                } else {
                                    RequireDumpableAsObject(theClass);
                                    WriteObject(obj);
                                    if (isSet) {
                                        WriteSetObject(setTable);
                                    } else {
                                        WriteIVars(obj, instanceNames, encoding);
                                    }
                                }
                            }

                            if (writeInstanceData) {
                                WriteIVars(obj, instanceNames, encoding);
                            }
                        }
                    }
                }
                if (_recursionLimit >= 0) {
                    _recursionLimit++;
                }
            }

            internal void Dump(object obj) {
                WritePreamble();
                WriteAnObject(obj);
                _writer.BaseStream.Flush();
            }
        }

        #endregion

        #region Instance variables MRI keeps in C

        /// <summary>
        /// The instance variables MRI's exceptions keep without an "@" - Marshal writes them by those names -
        /// that the prelude keeps as hidden ones (@__receiver__, ...): KeyError, FrozenError and
        /// NoMatchingPatternKeyError's receiver, key and matchee, SignalException's signo, StopIteration's result.
        /// </summary>
        private static readonly string/*!*/[]/*!*/ ExceptionInternalIVars = { "receiver", "matchee", "key", "signo", "result" };

        private static string/*!*/ HiddenIVarName(string/*!*/ name) {
            return RubyUtils.GetCoreStateInstanceVariableName("@__" + name + "__");
        }

        private static readonly string SetTableIVar = RubyUtils.GetCoreStateInstanceVariableName("@__hash__");

        private static bool IsSet(RubyContext/*!*/ context, RubyClass/*!*/ theClass) {
            object set;
            return context.ObjectClass.TryGetConstant(null, "Set", out set) && set is RubyClass setClass && theClass.IsSubclassOf(setClass);
        }

        #endregion

        #region Float formatting

        /// <summary>
        /// MRI's marshal.c w_float: the shortest representation that round trips, formatted the way
        /// "%g" would with a precision equal to the number of significant digits.
        /// </summary>
        internal static string/*!*/ FormatFloat(double value) {
            if (Double.IsPositiveInfinity(value)) {
                return "inf";
            }
            if (Double.IsNegativeInfinity(value)) {
                return "-inf";
            }
            if (Double.IsNaN(value)) {
                return "nan";
            }
            if (value == 0.0) {
                return Double.IsNegative(value) ? "-0" : "0";
            }

            bool negative = value < 0;
            double abs = negative ? -value : value;

            string digits;
            int decpt;
            SplitShortestRepresentation(abs.ToString("R", CultureInfo.InvariantCulture), out digits, out decpt);

            int digs = digits.Length;
            string body;
            if (decpt - 1 < -4 || decpt - 1 >= digs) {
                StringBuilder sb = new StringBuilder();
                sb.Append(digits[0]);
                if (digs > 1) {
                    sb.Append('.');
                    sb.Append(digits, 1, digs - 1);
                }
                sb.Append('e');
                sb.Append((decpt - 1).ToString(CultureInfo.InvariantCulture));
                body = sb.ToString();
            } else if (decpt <= 0) {
                body = "0." + new String('0', -decpt) + digits;
            } else if (digs <= decpt) {
                body = digits + new String('0', decpt - digs);
            } else {
                body = digits.Substring(0, decpt) + "." + digits.Substring(decpt);
            }

            return negative ? "-" + body : body;
        }

        private static void SplitShortestRepresentation(string/*!*/ str, out string/*!*/ digits, out int decpt) {
            int e = str.IndexOfAny(new[] { 'E', 'e' });
            int exponent = 0;
            string mantissa = str;
            if (e >= 0) {
                exponent = Int32.Parse(str.Substring(e + 1), CultureInfo.InvariantCulture);
                mantissa = str.Substring(0, e);
            }

            int dot = mantissa.IndexOf('.');
            string integerPart, fractionPart;
            if (dot >= 0) {
                integerPart = mantissa.Substring(0, dot);
                fractionPart = mantissa.Substring(dot + 1);
            } else {
                integerPart = mantissa;
                fractionPart = String.Empty;
            }

            string all = integerPart + fractionPart;
            decpt = integerPart.Length + exponent;

            int first = 0;
            while (first < all.Length - 1 && all[first] == '0') {
                first++;
                decpt--;
            }
            all = all.Substring(first);

            int last = all.Length;
            while (last > 1 && all[last - 1] == '0') {
                last--;
            }
            all = all.Substring(0, last);

            digits = all;
        }

        #endregion

        #region MarshalReader

        internal class MarshalReader {
            private sealed class Symbol {
                private string _string;
                private RubySymbol _symbol;

                public Symbol(string str, RubySymbol sym) {
                    _string = str;
                    _symbol = sym;
                }

                /// <summary>
                /// Encoded in an encoding that is not ASCII compatible (UTF-7, UTF-16LE): MRI's symbol then differs from the
                /// plain one with the same characters, so `:K' in UTF-7 is not the ruby2_keywords flag.
                /// </summary>
                public bool IsForeign;

                public string/*!*/ GetString() {
                    return _string ?? (_string = _symbol.ToString());
                }

                public RubySymbol/*!*/ GetSymbol(RubyContext/*!*/ context) {
                    return _symbol ?? (_symbol = context.EncodeIdentifier(_string));
                }
            }

            private readonly BinaryReader/*!*/ _reader;
            private readonly ReaderSites/*!*/ _sites;
            private readonly RubyGlobalScope/*!*/ _globalScope;
            private readonly object _proc;
            private readonly bool _freeze;
            private readonly Dictionary<int, Symbol>/*!*/ _symbols;
            private readonly Dictionary<int, object>/*!*/ _objects;

            // Whether the dump is being read from a stream, and whether any record has begun:
            // together they tell "the file is at its end" from "the dump is cut short".
            private bool _started;

            internal bool FromStream { get; set; }

            // An IO-like source, read as MRI reads one; null for a String or an IO.
            internal IOSourceStream IOSource { get; set; }

            // load_arg.readable, which only an IO-like source has a use for.
            private void AddReadable(long delta) {
                if (IOSource != null) {
                    IOSource.Readable += delta;
                }
            }

            private RubyContext/*!*/ Context {
                get { return _globalScope.Context; }
            }

            internal MarshalReader(ReaderSites/*!*/ sites, BinaryReader/*!*/ reader,
                RubyGlobalScope/*!*/ globalScope, object proc)
                : this(sites, reader, globalScope, proc, false) {
            }

            internal MarshalReader(ReaderSites/*!*/ sites, BinaryReader/*!*/ reader,
                RubyGlobalScope/*!*/ globalScope, object proc, bool freeze) {
                _sites = sites;
                _reader = reader;
                _globalScope = globalScope;
                _proc = proc;
                _freeze = freeze;
                _symbols = new Dictionary<int, Symbol>();
                _objects = new Dictionary<int, object>();
            }

            private void CheckPreamble() {
                int major = _reader.ReadByte();
                int minor = _reader.ReadByte();
                if (major != MAJOR_VERSION || minor > MINOR_VERSION) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError(
                        "incompatible marshal file format (can't be read)\n\tformat version {0}.{1} required; {2}.{3} given",
                        MAJOR_VERSION, MINOR_VERSION, major, minor
                    ));
                }

                if (minor < MINOR_VERSION) {
                    Context.ReportWarning(
                        String.Format(CultureInfo.InvariantCulture,
                            "incompatible marshal file format (can be read)\n\tformat version {0}.{1} required; {2}.{3} given",
                            MAJOR_VERSION, MINOR_VERSION, major, minor
                        )
                    );
                }
            }

            private byte[]/*!*/ ReadBytes(int count) {
                if (count < 0) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("negative string size (or size too big)"));
                }
                byte[] data = _reader.ReadBytes(count);
                if (data.Length != count) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("marshal data too short"));
                }
                return data;
            }

            private BigInteger/*!*/ ReadBignum() {
                int sign;
                int csign = _reader.ReadByte();
                if (csign == '+') {
                    sign = 1;
                } else if (csign == '-') {
                    sign = -1;
                } else {
                    sign = 0;
                }
                int words = ReadInt32();
                if (words < 0) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("negative length"));
                }
                // MRI reads up to four 16-bit words a byte at a time (r_byte, so an IO-like source
                // is asked for #getbyte) and a longer payload in one piece (r_bytes0). A length
                // whose byte count does not fit in an Int32 cannot be followed by its payload.
                byte[] data;
                if (words <= 4) {
                    data = new byte[words * 2];
                    for (int i = 0; i < data.Length; i++) {
                        data[i] = _reader.ReadByte();
                    }
                } else if (words > Int32.MaxValue / 2) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("marshal data too short"));
                } else {
                    data = ReadBytes(words * 2);
                }

                uint[] bits = new uint[(data.Length + 3) / 4];
                for (int i = 0; i < data.Length; i++) {
                    bits[i / 4] |= (uint)data[i] << (i % 4 * 8);
                }

                return BigIntegerCompat.Create(sign, bits);
            }

            private int ReadInt32() {
                sbyte first = _reader.ReadSByte();
                if (first == 0) {
                    return 0;
                } else if (first > 4) {
                    return (first - 5);
                } else if (first < -4) {
                    return (first + 5);
                } else {
                    byte fill;
                    if (first < 0) {
                        fill = 0xff;
                        first = (sbyte)-first;
                    } else {
                        fill = 0x00;
                    }
                    uint value = 0;
                    for (int i = 0; i < 4; i++) {
                        uint nextByte;
                        if (i < first) {
                            nextByte = _reader.ReadByte();
                        } else {
                            nextByte = fill;
                        }
                        value |= nextByte << (i * 8);
                    }
                    return unchecked((int)value);
                }
            }

            private double ReadFloat() {
                byte[] data = ReadBytes(ReadInt32());
                if (IsAscii(data, "inf")) {
                    return Double.PositiveInfinity;
                }
                if (IsAscii(data, "-inf")) {
                    return Double.NegativeInfinity;
                }
                if (IsAscii(data, "nan")) {
                    return Double.NaN;
                }

                // strtod: the longest numeric prefix counts - [+-]?(\d+(\.\d+)?|\.\d+)([eE][+-]?\d+)? -
                // and no number at all is 0.0. MRI may append the binary mantissa after a NUL, and
                // the scan stops there too: the decimal prefix is authoritative. Scanned by hand
                // rather than with a Regex, which was most of the cost of loading a Float.
                // As in MRI's ruby_strtod, leading white space is skipped and a '.' is part of the
                // number only when a digit follows it ("1.e5" is 1.0).
                int n = data.Length;
                int i = 0;
                while (i < n && (data[i] == ' ' || (data[i] >= '\t' && data[i] <= '\r'))) {
                    i++;
                }
                int numberStart = i;
                if (i < n && (data[i] == '+' || data[i] == '-')) {
                    i++;
                }
                int intDigits = SkipDigits(data, ref i);
                int fracDigits = 0;
                if (i + 1 < n && data[i] == '.' && data[i + 1] >= '0' && data[i + 1] <= '9') {
                    i++;
                    fracDigits = SkipDigits(data, ref i);
                }
                if (intDigits == 0 && fracDigits == 0) {
                    return 0.0;
                }
                if (i < n && (data[i] == 'e' || data[i] == 'E')) {
                    int e = i++;
                    if (i < n && (data[i] == '+' || data[i] == '-')) {
                        i++;
                    }
                    if (SkipDigits(data, ref i) == 0) {
                        i = e;
                    }
                }

                int length = i - numberStart;
                Span<char> chars = length <= 128 ? stackalloc char[length] : new char[length];
                for (int j = 0; j < length; j++) {
                    chars[j] = (char)data[numberStart + j];
                }
                double result;
                return Double.TryParse(chars, NumberStyles.Float, CultureInfo.InvariantCulture, out result) ? result : 0.0;
            }

            private static int SkipDigits(byte[]/*!*/ data, ref int i) {
                int start = i;
                while (i < data.Length && data[i] >= '0' && data[i] <= '9') {
                    i++;
                }
                return i - start;
            }

            private static bool IsAscii(byte[]/*!*/ data, string/*!*/ text) {
                if (data.Length != text.Length) {
                    return false;
                }
                for (int i = 0; i < data.Length; i++) {
                    if (data[i] != text[i]) {
                        return false;
                    }
                }
                return true;
            }

            private MutableString/*!*/ ReadString() {
                int count = ReadInt32();
                byte[] data = ReadBytes(count);
                return MutableString.CreateBinary(data, RubyEncoding.Binary);
            }

            // Set while ReadInstanced reads a Regexp whose "I" wrapper follows with its instance variables.
            private bool _regexHasIVars;

            // The link id of the Regexp ReadInstanced is about to read, and of the one whose instance variables are
            // being read (-1: none), which a link among them cannot refer to yet.
            private int _regexRef = -1, _regexBeingRead = -1;

            // Set while ReadInstanced reads a 'C' record under an "I" wrapper, until ReadUserClass has read its type.
            private bool _userClassHasIVars;

            // The instance variables of that wrapper, which ReadRegex has to read itself (below); ReadInstanced
            // assigns them once the Regexp exists.
            private List<KeyValuePair<string, object>> _regexIVars;

            private RubyRegex/*!*/ ReadRegex() {
                MutableString pattern = ReadString();
                bool wrapped = _regexHasIVars;
                _regexHasIVars = false;
                int raw = _reader.ReadByte();

                // MRI's r_object reads the wrapper's instance variables before it looks at the pattern, and takes a
                // record for a Ruby 1.8 one unless an encoding is among them: an "I" wrapper that only carries
                // other instance variables (@note) does not make it a 1.9 record.
                bool hasEncoding = false;
                RubyEncoding encoding = null;
                if (wrapped) {
                    var ivars = new List<KeyValuePair<string, object>>();
                    int count = ReadInt32();
                    int outer = _regexBeingRead;
                    _regexBeingRead = _regexRef;
                    try {
                        for (int i = 0; i < count; i++) {
                            string name = ReadIdentifier();
                            object value = ReadAnObject(false);
                            RubyEncoding parsed = ParseEncodingIVar(name, value);
                            if (parsed != null) {
                                hasEncoding = true;
                                encoding = parsed;
                            }
                            ivars.Add(new KeyValuePair<string, object>(name, value));
                        }
                    } finally {
                        _regexBeingRead = outer;
                    }
                    _regexIVars = ivars;
                }
                if (!hasEncoding) {
                    pattern = RemoveUndefinedEscapes(pattern);
                }
                var flags = (RubyRegexOptions)(raw & (int)(RubyRegexOptions.IgnoreCase | RubyRegexOptions.Extended | RubyRegexOptions.Multiline | RubyRegexOptions.FIXED));

                // The bit MRI writes at 0x10 means "this regexp's encoding is fixed", which is
                // Regexp::FIXEDENCODING here; 0x10 on its own is /n, which says the opposite,
                // and is what MRI's 0x20 (ARG_ENCODING_NONE) asks for.
                if ((flags & RubyRegexOptions.FIXED) != 0) {
                    flags = (flags & ~RubyRegexOptions.FIXED) | RubyRegexOptions.FixedEncoding;
                }
                if ((raw & NoEncodingFlag) != 0) {
                    flags |= RubyRegexOptions.FIXED;
                }

                // The encoding goes on the pattern before the regexp is made, not only afterwards with the
                // other instance variables: which property names a regexp may use depends on it
                // (/\p{L}/ is only a regexp in a Unicode encoding).
                if (encoding != null) {
                    pattern.ForceEncoding(encoding);
                }
                // MRI makes the regexp with rb_reg_new_str, which refuses a source Regexp.new would:
                // a US-ASCII regexp may hold bytes that are not ASCII (RubyRegex.HasLiteralNonAscii),
                // and its source, US-ASCII too, then no longer makes a regexp.
                try {
                    RubyRegex.RequireValidPattern(pattern, flags);
                    return new RubyRegex(pattern, flags);
                } catch (RegexpError e) {
                    RubyRegex.DescribeIn(e, Context);
                    throw;
                }
            }

            /// <summary>
            /// A Regexp record with no encoding (no "I" wrapper) is a Ruby 1.8 one, whose escapes of letters 1.8 did
            /// not define stood for the letter itself: MRI's r_object drops the backslash of each (an odd run of them)
            /// before g h i j k l m o p q u y E F H I J K L N O P Q R S T U V X Y, so "a\\u3042" loads as /au3042/.
            /// </summary>
            private static MutableString/*!*/ RemoveUndefinedEscapes(MutableString/*!*/ pattern) {
                byte[] bytes = pattern.ToByteArray();
                var result = new List<byte>(bytes.Length);
                int backslashes = 0;
                foreach (byte b in bytes) {
                    switch ((char)b) {
                        case '\\':
                            backslashes++;
                            result.Add(b);
                            continue;
                        case 'g': case 'h': case 'i': case 'j': case 'k': case 'l':
                        case 'm': case 'o': case 'p': case 'q': case 'u': case 'y':
                        case 'E': case 'F': case 'H': case 'I': case 'J': case 'K':
                        case 'L': case 'N': case 'O': case 'P': case 'Q': case 'R':
                        case 'S': case 'T': case 'U': case 'V': case 'X': case 'Y':
                            if ((backslashes & 1) != 0) {
                                result.RemoveAt(result.Count - 1);
                            }
                            break;
                    }
                    backslashes = 0;
                    result.Add(b);
                }
                return result.Count == bytes.Length ? pattern : MutableString.CreateBinary(result.ToArray(), RubyEncoding.Binary);
            }

            private RubyArray/*!*/ ReadArray(RubyArray/*!*/ result) {
                int count = ReadInt32();
                if (count < 0) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("negative array size (or size too big)"));
                }
                AddReadable(count - 1);
                for (int i = 0; i < count; i++) {
                    result.Add(ReadAnObject(false));
                    AddReadable(-1);
                }
                AddReadable(1);
                return result;
            }

            private Hash/*!*/ ReadHash(int typeFlag, Hash/*!*/ result) {
                int count = ReadInt32();
                AddReadable((count - 1) * 2L);
                for (int i = 0; i < count; i++) {
                    object key = ReadAnObject(false);
                    result[key] = ReadAnObject(false);
                    AddReadable(-2);
                }
                AddReadable(2);
                if (typeFlag == '}') {
                    result.DefaultValue = ReadAnObject(false);
                }
                return result;
            }

            private string/*!*/ ReadIdentifier() {
                Symbol identifier = ReadSymbolOrIdentifier(_reader.ReadByte(), false);
                _lastIdentifierForeign = identifier.IsForeign;
                return identifier.GetString();
            }

            // Whether the identifier ReadIdentifier read last is Symbol.IsForeign.
            private bool _lastIdentifierForeign;

            // We don't want to intern identifiers unnecessarily, so we read them as CLR strings.
            private Symbol/*!*/ ReadSymbolOrIdentifier(int typeFlag, bool symbol) {
                Symbol result;
                if (typeFlag == ';') {
                    int position = ReadInt32();
                    if (!_symbols.TryGetValue(position, out result) || result == null) {
                        throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("bad symbol"));
                    }
                } else if (typeFlag == 'I') {
                    // An encoded symbol: "I" ":" <bytes> <ivars>.
                    int inner = _reader.ReadByte();
                    if (inner != ':') {
                        throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("dump format error for symbol"));
                    }
                    result = ReadEncodedSymbol(symbol);
                } else {
                    // Ruby appears to assume ':'
                    int count = ReadInt32();
                    byte[] data = ReadBytes(count);
                    if (symbol) {
                        result = new Symbol(null, Context.CreateSymbol(data, RubyEncoding.Binary));
                    } else {
                        result = new Symbol(Context.GetIdentifierEncoding().Encoding.GetString(data, 0, data.Length), null);
                    }

                    _symbols[_symbols.Count] = result;
                }
                return result;
            }

            private Symbol/*!*/ ReadEncodedSymbol(bool symbol) {
                int count = ReadInt32();
                byte[] data = ReadBytes(count);
                // MRI's r_symreal enters the bytes in the symbol table before it reads the instance
                // variables, so that a link among them to this very symbol finds it ([Bug #10991]).
                int slot = _symbols.Count;
                // (Made a symbol only if such a link asks for one.)
                _symbols[slot] = new Symbol(Context.GetIdentifierEncoding().Encoding.GetString(data, 0, data.Length), null);

                RubyEncoding encoding = RubyEncoding.Binary;
                int ivarCount = ReadInt32();
                for (int i = 0; i < ivarCount; i++) {
                    string name = ReadIdentifier();
                    object value = ReadAnObject(false);
                    RubyEncoding parsed = ParseEncodingIVar(name, value);
                    if (parsed != null) {
                        encoding = parsed;
                    }
                }

                // MRI's r_symreal: the bytes have to be valid in the encoding the record names
                if (encoding != RubyEncoding.Binary) {
                    var text = MutableString.CreateBinary(data, encoding);
                    if (text.ContainsInvalidCharacters()) {
                        throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError(
                            "invalid byte sequence in {0}: {1}", encoding.Name, Context.Inspect(text)));
                    }
                }

                Symbol result;
                if (symbol) {
                    result = new Symbol(null, Context.CreateSymbol(data, encoding));
                } else {
                    result = new Symbol(encoding.Encoding.GetString(data, 0, data.Length), null);
                }
                result.IsForeign = !encoding.IsAsciiIdentity || encoding.IsDummy;
                _symbols[slot] = result;
                return result;
            }

            /// <summary>
            /// Returns the encoding an ":E"/":encoding" pseudo instance variable denotes, or null if
            /// the name is an ordinary instance variable.
            /// </summary>
            private RubyEncoding ParseEncodingIVar(string/*!*/ name, object value) {
                if (name == EncodingShortIVarName) {
                    return (value is bool && (bool)value) ? RubyEncoding.UTF8 : RubyEncoding.Ascii;
                }
                if (name == EncodingIVarName) {
                    var str = value as MutableString;
                    if (str != null) {
                        return Context.GetRubyEncoding(str);
                    }
                }
                return null;
            }

            private RubyClass/*!*/ ReadType() {
                return (RubyClass)ReadClassOrModule('c', ReadIdentifier());
            }

            private object/*!*/ UnmarshalNewObject() {
                return RubyUtils.CreateObject(ReadType());
            }

            private object/*!*/ ReadObject(int objectRef) {
                RubyClass theClass = ReadType();

                // Ruby 1.8 dumped a Complex (Rational) as an 'o' record of @real and @image
                // (@numerator and @denominator); MRI still loads one, through the compat loader
                // rb_marshal_define_compat gives the class (nucomp_loader, nurat_loader).
                Type compatType = theClass.GetUnderlyingSystemType();
                if (typeof(RubyComplex).IsAssignableFrom(compatType) || typeof(RubyRational).IsAssignableFrom(compatType)) {
                    return ReadNumericCompat(theClass, typeof(RubyComplex).IsAssignableFrom(compatType), objectRef);
                }

                // The writing side refuses to put a class backed by a CLR object into an 'o'
                // record, and the reading side refuses to take one out of it: an 'o' record is
                // instance variables and nothing else, so it cannot rebuild a File.
                if (!IsDumpableAsObject(theClass)) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("dump format error"));
                }

                int count = ReadInt32();
                Type type = theClass.GetUnderlyingSystemType();
                if (typeof(Range).IsAssignableFrom(type)) {
                    return ReadRange(theClass, count, objectRef);
                }
                if (typeof(RubyProcess.Status).IsAssignableFrom(type)) {
                    return ReadProcessStatus(theClass, count, objectRef);
                }
                if (typeof(Exception).IsAssignableFrom(type)) {
                    // built from its attributes, which are not instance variables of the result; it is
                    // in the link table before they are read, so that a cause can refer back to it
                    var exception = (Exception)RubyUtils.CreateObject(theClass);
                    if (objectRef >= 0) {
                        _objects[objectRef] = exception;
                    }
                    var attributes = new Dictionary<string, object>();
                    for (int i = 0; i < count; i++) {
                        string name = ReadIdentifier();
                        attributes[name] = ReadAnObject(false);
                    }
                    return InitializeException(exception, theClass, attributes);
                }

                // The object is in the link table before its instance variables are read, so one
                // that refers to itself (@a = self) links back to the object being built.
                object obj = RubyUtils.CreateObject(theClass);
                if (objectRef >= 0) {
                    _objects[objectRef] = obj;
                }
                // A Set's record holds its table and nothing else MRI 4.0 keeps: its own instance
                // variables come in an "I" wrapper, and any others in the record are dropped.
                bool isSet = IsSet(Context, theClass);
                for (int i = 0; i < count; i++) {
                    string name = ReadIdentifier();
                    object value = ReadAnObject(false);
                    if (isSet) {
                        if (name != "@hash") {
                            continue;
                        }
                        name = SetTableIVar;
                    }
                    Context.SetInstanceVariable(obj, name, value);
                }
                return obj;
            }

            private object/*!*/ ReadNumericCompat(RubyClass/*!*/ theClass, bool isComplex, int objectRef) {
                object obj = RubyUtils.CreateObject(theClass);
                if (objectRef >= 0) {
                    _objects[objectRef] = obj;
                }
                int count = ReadInt32();
                object first = null, second = null;
                for (int i = 0; i < count; i++) {
                    string name = ReadIdentifier();
                    object value = ReadAnObject(false);
                    if (name == (isComplex ? "@real" : "@numerator")) {
                        first = value;
                    } else if (name == (isComplex ? "@image" : "@denominator")) {
                        second = value;
                    }
                }
                // the compat load makes the same checks as MRI's compat loader (nurat_int_check)
                var parts = new RubyArray(2);
                parts.Add(first);
                parts.Add(second);
                var load = ReaderSites.UsesCompatLoad(obj) ? _sites.CompatLoad : _sites.MarshalLoad;
                load.Target(load, obj, parts);
                return obj;
            }

            /// <summary>
            /// MRI's range_loader: the range is allocated, and in the link table, before its attributes are read, so
            /// a range that is its own begin or end links back to itself; the ends have to compare (begin &lt;=&gt; end
            /// not nil). Any other pair in the record is ignored, as MRI ignores it (IronRuby used to write a
            /// subclass's instance variables there).
            /// </summary>
            // MRI's process_status_load: the "status" and "pid" of the record, each 0 when it is absent
            private object/*!*/ ReadProcessStatus(RubyClass/*!*/ theClass, int count, int objectRef) {
                var status = (RubyProcess.Status)RubyUtils.CreateObject(theClass);
                if (objectRef >= 0) {
                    _objects[objectRef] = status;
                }
                int pid = 0, word = 0;
                for (int i = 0; i < count; i++) {
                    string name = ReadIdentifier();
                    object value = ReadAnObject(false);
                    if (value == null) {
                        continue;
                    }
                    switch (name) {
                        case "status": word = LoadedInt(value); break;
                        case "pid": pid = LoadedInt(value); break;
                    }
                }
                status.InitializeLoaded(pid, word);
                return status;
            }

            // NUM2INT of a value read back from a dump
            private int LoadedInt(object/*!*/ value) {
                if (value is int) {
                    return (int)value;
                }
                if (value is BigInteger) {
                    throw RubyExceptions.CreateRangeError("bignum too big to convert into 'int'");
                }
                throw RubyExceptions.CreateTypeError("no implicit conversion of {0} into Integer", Context.GetClassDisplayName(value));
            }

            private object/*!*/ ReadRange(RubyClass/*!*/ theClass, int count, int objectRef) {
                return ReadRange(theClass, count, objectRef, false);
            }

            // MRI's Range is a struct of begin, end and excl, which an 'S' record has to name in that
            // order (GH-6832: a Range dumped by a program that had redefined Range as a Struct).
            private static readonly string[]/*!*/ RangeMembers = new[] { "begin", "end", "excl" };

            private object/*!*/ ReadRange(RubyClass/*!*/ theClass, int count, int objectRef, bool asStruct) {
                if (asStruct && count != RangeMembers.Length) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("struct {0} not compatible (struct size differs)", theClass.Name));
                }
                var range = (Range)RubyUtils.CreateObject(theClass);
                if (objectRef >= 0) {
                    _objects[objectRef] = range;
                }
                object rangeBegin = null, rangeEnd = null;
                bool excludeEnd = false, exclGiven = false;
                for (int i = 0; i < count; i++) {
                    string name = ReadIdentifier();
                    if (asStruct && name != RangeMembers[i]) {
                        throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("struct {0} not compatible (:{1} for :{2})", theClass.Name, name, RangeMembers[i]));
                    }
                    object value = ReadAnObject(false);
                    switch (name) {
                        case "begin": rangeBegin = value; break;
                        case "end": rangeEnd = value; break;
                        case "excl": excludeEnd = RubyOps.IsTrue(value); exclGiven = value != null; break;
                    }
                }
                // range_loader leaves a range whose excl is nil - the dump of Range.allocate - uninitialized
                if (!exclGiven) {
                    return range;
                }
                if (rangeBegin != null && rangeEnd != null) {
                    var compare = _sites.Compare;
                    if (compare.Target(compare, rangeBegin, rangeEnd) == null) {
                        throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("bad value for range"));
                    }
                }
                range.InitializeLoaded(rangeBegin, rangeEnd, excludeEnd, theClass == Context.GetClass(typeof(Range)));
                return range;
            }

            private object/*!*/ InitializeException(Exception/*!*/ exception, RubyClass/*!*/ theClass, Dictionary<string, object>/*!*/ attributes) {
                var data = RubyExceptionData.GetInstance(exception);
                bool isNameError = theClass.IsSubclassOf(Context.GetClass(typeof(MemberAccessException)));
                bool isNoMethodError = isNameError && theClass.IsSubclassOf(Context.GetClass(typeof(MissingMethodException)));

                // A loaded exception was never raised here: like MRI's, it has a backtrace and no Locations
                // (see Exception#backtrace_locations in the prelude).
                Context.SetInstanceVariable(exception, RubyUtils.GetCoreStateInstanceVariableName("@__backtrace_from_strings__"), true);
                foreach (var pair in attributes) {
                    switch (pair.Key) {
                        case "mesg":
                            // A nil "mesg" is MRI's way of saying "no message was ever set"; #message
                            // then answers the class name.
                            data.Message = pair.Value ?? RubyExceptionData.GetDefaultMessage(theClass);
                            break;

                        case "bt":
                            data.Backtrace = pair.Value as RubyArray;
                            break;

                        case "cause":
                            var cause = pair.Value as Exception;
                            if (cause != null) {
                                // MRI's exception_loader refuses a chain of causes that comes back
                                // round (rb_exc_check_circular_cause), the exception itself included.
                                var seen = new HashSet<Exception>(ReferenceEqualityComparer<Exception>.Instance) { exception };
                                data.TrySetCause(cause);
                                for (Exception e = cause; e != null; e = RubyExceptionData.GetInstance(e).Cause) {
                                    if (!seen.Add(e)) {
                                        throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("circular causes"));
                                    }
                                }
                            }
                            break;

                        case "bt_locations":
                            // MRI writes the Locations of a raised exception as the "bt" strings again, and
                            // the one it loads answers nil for #backtrace_locations. IronRuby's say so below.
                            break;

                        case "name":
                            if (isNameError) {
                                data.Name = pair.Value;
                                break;
                            }
                            goto default;

                        case "args":
                            if (isNoMethodError) {
                                data.Arguments = pair.Value;
                                break;
                            }
                            goto default;

                        case "private_call?":
                            if (isNoMethodError) {
                                data.PrivateCall = RubyOps.IsTrue(pair.Value);
                                break;
                            }
                            goto default;

                        default:
                            Context.SetInstanceVariable(exception,
                                Array.IndexOf(ExceptionInternalIVars, pair.Key) >= 0 ? HiddenIVarName(pair.Key) : pair.Key, pair.Value);
                            break;
                    }
                }
                return exception;
            }

            /// <summary>
            /// The class of a 'u' record; null for MRI's NameError::message - the message of a NameError, which
            /// MRI formats when it is first asked for - whose _load answers the string it was dumped as.
            /// </summary>
            private RubyClass ReadLoadableType() {
                string name = ReadIdentifier();
                return name == "NameError::message" ? null : (RubyClass)ReadClassOrModule('c', name);
            }

            private object/*!*/ ReadUsingLoad() {
                RubyClass theClass = ReadLoadableType();
                if (theClass == null) {
                    return ReadString();
                }
                CheckLoad(theClass);
                return _sites.Load.Target(_sites.Load, theClass, ReadString());
            }

            // r_object checks for _load before it reads the string, with or without instance variables,
            // with rb_obj_respond_to: a _load that a respond_to_missing? promises counts.
            private void CheckLoad(RubyClass/*!*/ theClass) {
                bool ranUserCode = false;
                if (!Context.ResolveMethod(theClass, "_load", VisibilityContext.AllVisible).Found
                    && !ObjRespondTo(_sites, Context.GetImmediateClassOf(theClass), theClass, "_load", ref ranUserCode)) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("class {0} needs to have method '_load'",
                        theClass.GetDisplayName(Context, false).ToString()));
                }
            }

            // MRI's TYPE_DATA: an object wrapping native data, rebuilt by #_load_data from the
            // object #_dump_data gave. A class whose instances are plain objects has no such data.
            private object/*!*/ ReadData(int objectRef) {
                RubyClass theClass = ReadType();
                if (IsDumpableAsObject(theClass)) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("dump format error"));
                }

                object obj = RubyUtils.CreateObject(theClass);
                if (objectRef >= 0) {
                    _objects[objectRef] = obj;
                }
                // rb_obj_respond_to, as for _load: a #respond_to_missing? that answers for _load_data counts.
                bool ranUserCode = false;
                if (!Context.ResolveMethod(obj, "_load_data", true).Found
                    && !ObjRespondTo(_sites, Context.GetImmediateClassOf(obj), obj, "_load_data", ref ranUserCode)) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("class {0} needs to have instance method '_load_data'",
                        theClass.GetDisplayName(Context, false).ToString()));
                }
                object data = ReadAnObject(false);
                _sites.LoadData.Target(_sites.LoadData, obj, data);
                return obj;
            }

            private object/*!*/ ReadUsingMarshalLoad(int objectRef) {
                // taken before anything nested is read, which must not be extended with it
                RubyModule extension = _pendingExtension;
                _pendingExtension = null;

                object obj = UnmarshalNewObject();
                if (objectRef >= 0) {
                    _objects[objectRef] = obj;
                }
                if (extension != null) {
                    ModuleOps.ExtendObject(extension, obj);
                }
                bool compat = ReaderSites.UsesCompatLoad(obj);
                if (!Context.ResolveMethod(obj, compat ? ReaderSites.CompatLoadName : "marshal_load", VisibilityContext.AllVisible).Found) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("instance of {0} needs to have method 'marshal_load'",
                        Context.GetClassOf(obj).GetDisplayName(Context, false).ToString()));
                }
                object data = ReadAnObject(false);
                var load = compat ? _sites.CompatLoad : _sites.MarshalLoad;
                load.Target(load, obj, data);

                // MRI's r_copy_ivar: the instance variables the dumped data carried, and which
                // #marshal_load did not set itself, go onto the object - a FrozenError if
                // #marshal_load froze it ([Bug #8276]).
                if (data != null && Context.HasInstanceVariables(data)) {
                    foreach (string name in Context.GetInstanceVariableNames(data)) {
                        object value, existing;
                        if (!Context.TryGetInstanceVariable(obj, name, out existing) && Context.TryGetInstanceVariable(data, name, out value)) {
                            Context.SetInstanceVariable(obj, name, value);
                        }
                    }
                }
                return obj;
            }

            private object/*!*/ ReadClassOrModule(int typeFlag) {
                // The name is written as raw bytes, and a name that is not ASCII only arrives
                // wrapped in an 'I' record whose encoding flag is only read once the class has
                // been resolved - too late to decode by. MRI reads the bytes as the identifier
                // encoding either way.
                byte[] name = ReadString().ToByteArray();
                return ReadClassOrModule(typeFlag, Context.GetIdentifierEncoding().Encoding.GetString(name, 0, name.Length));
            }

            // MRI's rb_path_to_class: a name that is not defined is an ArgumentError, one that is
            // defined as something other than a class or module (C3 = nil) a TypeError.
            private RubyModule/*!*/ ResolvePath(string/*!*/ name) {
                RubyModule result;
                bool notModule;
                if (!Context.TryGetModule(_globalScope, name, out result, out notModule)) {
                    if (notModule) {
                        throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("{0} does not refer to class/module", name));
                    }
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("undefined class/module {0}", name));
                }
                return result;
            }

            private object/*!*/ ReadClassOrModule(int typeFlag, string/*!*/ name) {
                RubyModule result = ResolvePath(name);

                bool isClass = result is RubyClass;
                if (isClass && typeFlag == 'm') {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("{0} does not refer to module", name));
                }
                if (!isClass && typeFlag == 'c') {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("{0} does not refer to class", name));
                }
                return result;
            }

            private object/*!*/ ReadStruct(int objectRef) {
                RubyClass theClass = ReadType();
                if (theClass.IsSubclassOf(Context.GetClass(typeof(Range)))) {
                    return ReadRange(theClass, ReadInt32(), objectRef, true);
                }

                // Data shares the Struct record, so which of the two this is can only be told from
                // the class that was named in it. Anything else is not a struct at all, which MRI's
                // rb_struct_s_members says before the object is made ([ruby-dev:31709]).
                bool isStruct = theClass.IsSubclassOf(Context.GetClass(typeof(RubyStruct)));
                if (!isStruct && GetDataMembers(theClass) == null) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("class {0} not a struct", theClass.Name));
                }

                object instance = RubyUtils.CreateObject(theClass);
                if (objectRef >= 0) {
                    _objects[objectRef] = instance;
                }

                if (!(instance is RubyStruct)) {
                    return ReadData(instance);
                }

                RubyStruct obj = (RubyStruct)instance;

                var names = obj.GetNames();
                int count = ReadInt32();
                if (count != names.Count) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("struct {0} not compatible (struct size differs)", Context.GetClassOf(obj).Name));
                }

                AddReadable((count - 1) * 2L);
                for (int i = 0; i < count; i++) {
                    string name = ReadIdentifier();
                    if (name != names[i]) {
                        throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("struct {0} not compatible (:{1} for :{2})", theClass.Name, name, names[i]));
                    }
                    obj[i] = ReadAnObject(false);
                    AddReadable(-2);
                }
                AddReadable(2);

                return obj;
            }

            /// <summary>
            /// The members of an 'S' record whose class is a Data go back into the hidden instance
            /// variables named after them, and the result is frozen - every Data is.
            /// </summary>
            private object/*!*/ ReadData(object/*!*/ instance) {
                RubyClass dataClass = Context.GetClassOf(instance);
                RubyArray members = GetDataMembers(dataClass);
                int count = ReadInt32();
                if (members != null && count != members.Count) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("struct {0} not compatible (struct size differs)", dataClass.Name));
                }
                AddReadable((count - 1) * 2L);
                for (int i = 0; i < count; i++) {
                    string name = ReadIdentifier();
                    if (members != null && name != members[i].ToString()) {
                        throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("struct {0} not compatible (:{1} for :{2})", dataClass.Name, name, members[i]));
                    }
                    Context.SetInstanceVariable(instance, RubyUtils.GetHiddenInstanceVariableName(name), ReadAnObject(false));
                    AddReadable(-2);
                }
                AddReadable(2);
                Context.FreezeObject(instance);
                return instance;
            }

            // The member list Data.define recorded on the class (or on the Data class a plain
            // subclass derives from), in a hidden instance variable; null when there is none.
            private RubyArray GetDataMembers(RubyClass/*!*/ dataClass) {
                string ivar = RubyUtils.GetHiddenInstanceVariableName("data_members");
                for (RubyClass cls = dataClass; cls != null; cls = cls.SuperClass) {
                    object names;
                    if (Context.TryGetInstanceVariable(cls, ivar, out names) && names is RubyArray) {
                        return (RubyArray)names;
                    }
                }
                return null;
            }

            private object/*!*/ ReadInstanced(int objectRef) {
                int typeFlag = _reader.ReadByte();
                if (typeFlag == ':') {
                    return ReadEncodedSymbol(true).GetSymbol(Context);
                }

                if (typeFlag == 'u') {
                    // The instance variables written with a _dump string belong to that string,
                    // and _load is handed them along with it - that is how Time gets its zone and
                    // its offset back.
                    RubyClass theClass = ReadLoadableType();
                    if (theClass != null) {
                        CheckLoad(theClass);
                    }
                    MutableString data = ReadString();

                    // The object itself is entered in the link table only once those instance
                    // variables have been read, so they take the earlier ids: in a dump of one
                    // Time twice, the second is a link to id 2, not to id 1.
                    if (objectRef >= 0 && _objects.Count == objectRef + 1) {
                        _objects.Remove(objectRef);
                    }

                    ReadIVars(data);
                    object loaded = theClass != null ? _sites.Load.Target(_sites.Load, theClass, data) : data;
                    _objects[_objects.Count] = loaded;
                    _selfLinked = true;
                    return loaded;
                }

                // a Regexp, or a Regexp subclass's instance ('C')
                // The wrapper belongs to the object right under it: a Regexp, or a Regexp subclass's instance ('C',
                // where ReadUserClass hands it on once it has seen what the subclass wraps). Left set for every 'C',
                // it reached a Regexp that was an element of an Array subclass, which then took the bytes after
                // it for instance variables of its own.
                _regexHasIVars = (typeFlag == '/');
                // (a Regexp subclass's instance exists before its record is read, and can be linked to)
                _regexRef = (typeFlag == '/') ? objectRef : -1;
                _userClassHasIVars = (typeFlag == 'C');
                _regexIVars = null;
                object obj = ReadAnObject(typeFlag, objectRef);
                _regexHasIVars = false;
                _userClassHasIVars = false;
                var read = _regexIVars;
                _regexIVars = null;
                if (read != null) {
                    // ReadRegex has read them already
                    foreach (var ivar in read) {
                        SetIVar(obj, ivar.Key, ivar.Value);
                    }
                } else {
                    // MRI's partial_objects: what an 'I' record wraps is not finished until its instance
                    // variables are read, so a reference to it among them - a string whose @v is itself -
                    // is not handed to the proc, which would freeze it before they are set.
                    bool wasFinished = objectRef >= 0 && _finished.Remove(objectRef);
                    ReadIVars(obj);
                    if (wasFinished) {
                        _finished.Add(objectRef);
                    }
                }
                return obj;
            }

            private void ReadIVars(object obj) {
                int count = ReadInt32();
                // A dump does not get to set the instance variables of a class or module it names: the
                // one thing that may follow its name is the name's encoding (MRI's r_encname, then
                // prohibit_ivar), and the error comes before anything is set. r_encname reads one entry
                // only, so whatever the count says is left after it is rejected unread.
                RubyModule module = obj as RubyModule;
                if (module != null) {
                    if (count > 0) {
                        string name = ReadIdentifier();
                        object value = ReadAnObject(false);
                        if (ParseEncodingIVar(name, value) != null) {
                            count--;
                        }
                    }
                    if (count > 0) {
                        throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("can't override instance variable of {0} '{1}'",
                            module.IsClass ? "class" : "module", module.GetDisplayName(Context, false).ToString()));
                    }
                    return;
                }
                for (int i = 0; i < count; i++) {
                    string name = ReadIdentifier();
                    bool foreign = _lastIdentifierForeign;
                    object value = ReadAnObject(false);
                    SetIVar(obj, name, value, foreign);
                }
            }

            private void SetIVar(object obj, string/*!*/ name, object value, bool foreignName = false) {
                RubyEncoding encoding = ParseEncodingIVar(name, value);
                if (encoding != null) {
                    ForceMarshalEncoding(obj, encoding);
                } else if (name == Ruby2KeywordsIVarName && !foreignName) {
                    // MRI's r_ivar: the flag Hash.ruby2_keywords_hash leaves, whatever its value
                    Hash hash = obj as Hash;
                    if (hash == null) {
                        throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("ruby2_keywords flag is given but {0} is not a Hash",
                            ((obj as MutableString) ?? RubyUtils.ObjectToMutableString(Context, obj)).ToString()));
                    }
                    hash.IsRuby2KeywordsHash = true;
                } else {
                    Context.SetInstanceVariable(obj, name, value);
                }
            }

            private object/*!*/ ReadExtended(int objectRef) {
                string extensionName = ReadIdentifier();
                RubyModule module = ResolvePath(extensionName);
                int typeFlag = _reader.ReadByte();

                // A class among the 'e' records is the singleton's origin (see WriteExtendedModules): the
                // modules named before it were prepended to the singleton, not extended. It has to be the
                // object's own class.
                RubyClass originClass = module as RubyClass;
                if (originClass != null) {
                    object instance = ReadAnObject(typeFlag, objectRef);
                    RubyClass actual = Context.GetClassOf(instance);
                    if (actual != originClass) {
                        throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("prepended class {0} differs from class {1}",
                            extensionName, actual.GetDisplayName(Context, false).ToString()));
                    }
                    _prependedBelow = true;
                    return instance;
                }

                // MRI extends a user-marshaled object as soon as it is allocated, so that its
                // #marshal_load already sees the module (see ReadUsingMarshalLoad).
                if (typeFlag == 'U') {
                    _pendingExtension = module;
                }
                object obj = ReadAnObject(typeFlag, objectRef);

                // Only the 'e' record right inside this one says whether the origin marker is
                // further in; anything else read meanwhile may have left the flag set.
                bool prepend = typeFlag == 'e' && _prependedBelow;
                if (prepend) {
                    RubyUtils.RequireDefinableSingleton(obj);
                    Context.GetOrCreateSingletonClass(obj).PrependModules(module);
                } else if (typeFlag != 'U') {
                    ModuleOps.ExtendObject(module, obj);
                }
                _prependedBelow = prepend;
                return obj;
            }

            // Set by the 'e' record of an object's class, and passed out through the 'e' records
            // around it: those name modules prepended to the object's singleton class.
            private bool _prependedBelow;

            private RubyModule _pendingExtension;

            private object/*!*/ ReadUserClass(int objectRef) {
                object obj = UnmarshalNewObject();
                if (objectRef >= 0) {
                    _objects[objectRef] = obj;
                }
                bool loaded = false;
                int typeFlag = _reader.ReadByte();
                // see ReadInstanced
                _regexHasIVars = _userClassHasIVars && typeFlag == '/';
                _userClassHasIVars = false;
                switch (typeFlag) {
                    case '"':
                        MutableString msc = (obj as MutableString);
                        if (msc != null) {
                            msc.Replace(0, msc.Length, ReadString());
                            loaded = true;
                        }
                        break;

                    case '/':
                        RubyRegex rsc = (obj as RubyRegex);
                        if (rsc != null) {
                            RubyRegex regex = ReadRegex();
                            rsc.Set(regex.Pattern, regex.Options);
                            loaded = true;
                        }
                        break;

                    case '[':
                        RubyArray asc = (obj as RubyArray);
                        if (asc != null) {
                            ReadArray(asc);
                            loaded = true;
                        }
                        break;

                    case '{':
                    case '}':
                        Hash hsc = (obj as Hash);
                        if (hsc != null) {
                            // A "C" record naming Hash itself says nothing about the class, so it
                            // says the other thing MRI writes it for: the hash compares by identity.
                            if (Context.GetClassOf(hsc) == Context.GetClass(typeof(Hash))) {
                                hsc.CompareByIdentity();
                            }
                            ReadHash(typeFlag, hsc);
                            loaded = true;
                        }
                        break;

                    case 'C':
                        // MRI writes "C" ":Hash" "{" for a compare_by_identity hash, and nests it inside
                        // another "C" record when the hash is an instance of a Hash subclass.
                        Hash inner = ReadUserClass(-1) as Hash;
                        Hash outer = obj as Hash;
                        if (inner != null && outer != null) {
                            outer.CompareByIdentity();
                            outer.DefaultValue = inner.DefaultValue;
                            foreach (var pair in inner) {
                                outer[pair.Key] = pair.Value;
                            }
                            loaded = true;
                        }
                        break;

                    case 'S':
                    case '@':
                        // MRI reads the record - a struct, or a link to one - and relabels it with the "C" record's class,
                        // which must have as many members (r_object's TYPE_UCLASS: "struct size differs"). A struct
                        // record of the right size is the relabelled struct; a link to one would have to change the class
                        // of an object that already exists, which this cannot do.
                        var relabelled = obj as RubyStruct;
                        if (relabelled != null) {
                            var read = ReadAnObject(typeFlag, NoRef) as RubyStruct;
                            if (read != null) {
                                if (read.ItemCount != relabelled.ItemCount) {
                                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError(
                                        "struct {0} not compatible (struct size differs)", Context.GetClassDisplayName(relabelled)));
                                }
                                if (typeFlag == 'S') {
                                    relabelled.SetValues(read.Values);
                                    loaded = true;
                                }
                            }
                        }
                        break;

                    default:
                        break;
                }
                if (!loaded) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("incompatible base type"));
                }
                return obj;
            }

            // Object reference slots: NewRef asks for a fresh slot, NoRef suppresses caching, and any
            // value >= 0 is a slot an enclosing record ("I", "e", "C") already reserved for this object.
            private const int NewRef = -1;
            private const int NoRef = -2;

            // Set by a record that entered its object in the link table itself, at a later id than
            // the slot reserved for it - see ReadInstanced's "u" case.
            private bool _selfLinked;

            // Link ids whose record has been read to its end, and those MRI never counts as read
            // to their end at all: only the former run the proc when a later record refers to them.
            private readonly HashSet<int>/*!*/ _finished = new HashSet<int>();
            private readonly HashSet<int>/*!*/ _unfinished = new HashSet<int>();

            private object ReadAnObject(bool noCache) {
                return ReadAnObject(_reader.ReadByte(), noCache ? NoRef : NewRef);
            }

            private object ReadAnObject(int typeFlag, int reservedRef) {
                _started = true;
                object obj = null;
                bool outermost = (reservedRef == NewRef);
                bool runProc = (outermost && _proc != null);
                bool freezable = false;

                // the slot this record took in the link table, if it took one
                int linkRef = -1;
                switch (typeFlag) {
                    case '0':
                        obj = null;
                        break;

                    case 'T':
                        obj = true;
                        break;

                    case 'F':
                        obj = false;
                        break;

                    case 'i':
                        obj = ReadInt32();
                        break;

                    case ':':
                        obj = ReadSymbolOrIdentifier(typeFlag, true).GetSymbol(Context);
                        break;

                    case ';':
                        obj = ReadSymbolOrIdentifier(typeFlag, true).GetSymbol(Context);
                        runProc = false;
                        break;

                    case '@':
                        int link = ReadInt32();
                        if (!_objects.TryGetValue(link, out obj)) {
                            throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("dump format error (unlinked)"));
                        }
                        // A Regexp's instance variables are read before the Regexp exists (ReadRegex): one of them
                        // that refers to it is MRI's "bad link" (r_object's link to an entry that is still Qundef).
                        // Not any empty slot: a _load that answers nil fills its slot with nil.
                        if (link == _regexBeingRead) {
                            throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("dump format error (bad link)"));
                        }
                        // MRI runs the proc over a back-reference too - the proc sees each place
                        // an object appears in the dump, not each object - but only once the
                        // object it points at is finished. A container that contains itself is
                        // read through a reference to its own half-built self, and that one the
                        // proc never sees.
                        runProc = runProc && _finished.Contains(link);
                        break;

                    default:
                        // Reserve a reference
                        int objectRef = reservedRef;
                        if (objectRef == NewRef) {
                            objectRef = _objects.Count;
                            _objects[objectRef] = null;
                        }

                        freezable = true;
                        switch (typeFlag) {
                            case 'f':
                                obj = ReadFloat();
                                freezable = false;
                                break;
                            case 'l':
                                // An Integer travels as a bignum record whenever it is too wide for
                                // MRI's 31-bit fixnum record, which covers most of the values this
                                // runtime carries as a long. Normalize so the loaded value has the
                                // canonical representation for its magnitude.
                                obj = Protocols.Normalize(ReadBignum());
                                freezable = false;
                                break;
                            case '"':
                                obj = ReadString();
                                break;
                            case '/':
                                obj = ReadRegex();
                                break;
                            case '[': {
                                RubyArray array = new RubyArray();
                                if (objectRef >= 0) {
                                    _objects[objectRef] = array;
                                }
                                obj = ReadArray(array);
                                break;
                            }
                            case '{':
                            case '}': {
                                Hash hash = new Hash(Context);
                                if (objectRef >= 0) {
                                    _objects[objectRef] = hash;
                                }
                                obj = ReadHash(typeFlag, hash);
                                break;
                            }
                            case 'o':
                                obj = ReadObject(objectRef);
                                break;
                            case 'u':
                                obj = ReadUsingLoad();
                                break;
                            case 'U':
                                obj = ReadUsingMarshalLoad(objectRef);
                                break;
                            case 'd':
                                obj = ReadData(objectRef);
                                break;
                            case 'c':
                            case 'm':
                                obj = ReadClassOrModule(typeFlag);
                                freezable = false;
                                break;
                            case 'M':
                                obj = ReadOldModule();
                                freezable = false;
                                break;
                            case 'S':
                                obj = ReadStruct(objectRef);
                                break;
                            case 'I':
                                obj = ReadInstanced(objectRef);
                                break;
                            case 'e':
                                obj = ReadExtended(objectRef);
                                break;
                            case 'C':
                                obj = ReadUserClass(objectRef);
                                break;
                            default:
                                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("dump format error({0})",
                                    "0x" + ((int)typeFlag).ToString("x", CultureInfo.InvariantCulture)));
                        }
                        if (objectRef >= 0 && !_selfLinked) {
                            _objects[objectRef] = obj;
                            linkRef = objectRef;
                        }
                        if (objectRef >= 0) {
                            // An object handed to #_load or #marshal_load stays among the
                            // unfinished ones, so a later reference to it does not reach the
                            // proc the way a reference to a finished object does - unless an 'I'
                            // record wraps it, which finishes it as it adds the ivars.
                            if (typeFlag == 'u' || typeFlag == 'U') {
                                _unfinished.Add(objectRef);
                            } else if (typeFlag == 'I') {
                                _unfinished.Remove(objectRef);
                            }

                            if (!_unfinished.Contains(objectRef)) {
                                _finished.Add(objectRef);
                            }
                        }
                        _selfLinked = false;
                        break;
                }
                if (_freeze && freezable && outermost && obj != null) {
                    KernelOps.Freeze(Context, obj);

                    // MRI hands a frozen String to the fstring table, so two equal strings in one
                    // dump come back as one object. The link table has to point at the survivor
                    // too, or a back-reference to the second one would answer a different object
                    // than the record itself did.
                    var str = obj as MutableString;
                    if (str != null) {
                        obj = Deduplicate(str);
                        if (linkRef >= 0 && !ReferenceEquals(obj, str)) {
                            _objects[linkRef] = obj;
                        }
                    }
                }
                if (runProc) {
                    obj = _sites.ProcCall.Target(_sites.ProcCall, _proc, obj);
                }
                return obj;
            }

            /// <summary>
            /// The one frozen string with these bytes and this encoding, as MRI's fstring table
            /// keeps it. Only strings with nothing else about them qualify: one carrying instance
            /// variables or a singleton class is its own object.
            /// </summary>
            private MutableString/*!*/ Deduplicate(MutableString/*!*/ str) {
                // only a plain String joins the table; an instance of a subclass keeps its class, and
                // one an 'e' record extended its singleton class (rb_fstring only freezes a string
                // that is not bare)
                if (Context.HasInstanceVariables(str) || str.GetType() != typeof(MutableString)
                    || Context.GetImmediateClassOf(str).IsSingletonClass) {
                    return str;
                }

                return RubyOps.InternFrozenString(str);
            }

            private object/*!*/ ReadOldModule() {
                // Marshal format 4.6 and earlier wrote classes and modules with a single "M" tag.
                return ResolvePath(ReadString().ToString());
            }

            internal object Load() {
                try {
                    CheckPreamble();
                    return ReadAnObject(false);
                } catch (EndOfStreamException e) {
                    // A stream that ended before a single record began is at its end, which MRI
                    // reports as such; a record that started and ran out is a short dump.
                    if (FromStream && !_started) {
                        throw IronRuby.Runtime.RubyExceptionData.Unkept(new EOFError("end of file reached"));
                    }
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("marshal data too short", e));
                } catch (EOFError) {
                    // an IO-like source's #getbyte answered nil (MRI's r_byte: rb_eof_error)
                    throw;
                } catch (IOException e) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("marshal data too short", e));
                }
            }
        }

        #endregion

        #region Public Instance Methods

        // TODO: Use DefaultValue attribute when it works with the binder
        /// <summary>
        /// A marshalled stream is bytes, so MRI puts the IO it was handed into binary mode first -
        /// for anything that has a #binmode to put into it, which a StringIO does.
        /// </summary>
        private static void SetBinaryMode(CallSite<Func<CallSite, object, object>>/*!*/ binmode,
            RespondToStorage/*!*/ respondToStorage, object io) {

            if (io != null && Protocols.RespondTo(respondToStorage, io, "binmode")) {
                binmode.Target(binmode, io);
            }
        }

        [RubyMethod("dump", RubyMethodAttributes.PublicSingleton)]
        public static MutableString Dump(WriterSites/*!*/ sites, RubyModule/*!*/ self, object obj) {
            return Dump(sites, self, obj, -1);
        }

        // TODO: Use DefaultValue attribute when it works with the binder
        [RubyMethod("dump", RubyMethodAttributes.PublicSingleton)]
        public static MutableString Dump(WriterSites/*!*/ sites, RubyModule/*!*/ self, object obj, int limit) {
            MemoryStream buffer = new MemoryStream();
            BinaryWriter writer = new BinaryWriter(buffer);
            MarshalWriter dumper = new MarshalWriter(sites, writer, self.Context, limit);
            dumper.Dump(obj);
            // one copy, straight out of the stream's buffer, rather than ToArray's and then CreateBinary's
            int length = (int)buffer.Length;
            return MutableString.CreateBinary(length).Append(buffer.GetBuffer(), 0, length);
        }

        // TODO: Use DefaultValue attribute when it works with the binder
        [RubyMethod("dump", RubyMethodAttributes.PublicSingleton)]
        public static object Dump(WriterSites/*!*/ sites, RubyModule/*!*/ self, object obj, [NotNull]RubyIO/*!*/ io, [Optional]int? limit) {
            BinaryWriter writer = io.GetBinaryWriter();
            MarshalWriter dumper = new MarshalWriter(sites, writer, self.Context, limit);
            dumper.Dump(obj);
            return io;
        }

        // TODO: Use DefaultValue attribute when it works with the binder
        [RubyMethod("dump", RubyMethodAttributes.PublicSingleton)]
        public static object Dump(WriterSites/*!*/ sites, RespondToStorage/*!*/ respondToStorage,
            RubyModule/*!*/ self, object obj, object io, [Optional]int? limit) {
            Stream stream = null;
            if (io != null) {
                stream = RubyIOOps.CreateIOWrapper(respondToStorage, io, FileAccess.Write);
            }
            if (stream == null || !stream.CanWrite) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("instance of IO needed"));
            }

            SetBinaryMode(sites.Binmode, respondToStorage, io);

            BinaryWriter writer = new BinaryWriter(stream);
            MarshalWriter dumper = new MarshalWriter(sites, writer, self.Context, limit);
            dumper.Dump(obj);
            return io;
        }

        /// <summary>
        /// Splits the optional trailing arguments of Marshal.load into the proc and the "freeze:" option.
        /// </summary>
        private static bool ParseLoadOptions(RubyContext/*!*/ context, object arg1, object arg2, out object proc) {
            proc = null;
            bool freeze = false;

            for (int i = 0; i < 2; i++) {
                object arg = (i == 0) ? arg1 : arg2;
                if (arg == null || arg == System.Reflection.Missing.Value) {
                    continue;
                }

                var options = arg as IDictionary<object, object>;
                if (options != null) {
                    foreach (var pair in options) {
                        var key = pair.Key as RubySymbol;
                        if (key != null && key.ToString() == "freeze") {
                            freeze = RubyOps.IsTrue(pair.Value);
                        } else {
                            throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("unknown keyword: {0}", context.Inspect(pair.Key)));
                        }
                    }
                    continue;
                }

                // anything that answers #call will do; one that does not fails when it is called
                proc = arg;
            }

            return freeze;
        }

        [RubyMethod("load", RubyMethodAttributes.PublicSingleton)]
        [RubyMethod("restore", RubyMethodAttributes.PublicSingleton)]
        public static object Load(ReaderSites/*!*/ sites, RubyScope/*!*/ scope, RubyModule/*!*/ self, [NotNull]MutableString/*!*/ source,
            [Optional]object proc, [Keywords, Optional]object options) {

            object block;
            bool freeze = ParseLoadOptions(self.Context, proc, options, out block);
            BinaryReader reader = new BinaryReader(new MemoryStream(source.ConvertToBytes()));
            MarshalReader loader = new MarshalReader(sites, reader, scope.GlobalScope, block, freeze);
            return loader.Load();
        }

        [RubyMethod("load", RubyMethodAttributes.PublicSingleton)]
        [RubyMethod("restore", RubyMethodAttributes.PublicSingleton)]
        public static object Load(ReaderSites/*!*/ sites, RubyScope/*!*/ scope, RubyModule/*!*/ self, [NotNull]RubyIO/*!*/ source,
            [Optional]object proc, [Keywords, Optional]object options) {

            object block;
            bool freeze = ParseLoadOptions(self.Context, proc, options, out block);
            BinaryReader reader = source.GetBinaryReader();
            MarshalReader loader = new MarshalReader(sites, reader, scope.GlobalScope, block, freeze) { FromStream = true };
            return loader.Load();
        }

        [RubyMethod("load", RubyMethodAttributes.PublicSingleton)]
        [RubyMethod("restore", RubyMethodAttributes.PublicSingleton)]
        public static object Load(ReaderSites/*!*/ sites, RespondToStorage/*!*/ respondToStorage, ConversionStorage<MutableString>/*!*/ toStr,
            RubyScope/*!*/ scope, RubyModule/*!*/ self, object source, [Optional]object proc, [Keywords, Optional]object options) {

            // MRI: anything with #to_str is the dump itself; otherwise the source has to answer
            // both #getbyte and #read to count as an IO.
            MutableString dump = source != null ? Protocols.TryCastToString(toStr, source) : null;
            if (dump != null) {
                return Load(sites, scope, self, dump, proc, options);
            }

            object block;
            bool freeze = ParseLoadOptions(self.Context, proc, options, out block);

            if (source == null || !Protocols.RespondTo(respondToStorage, source, "getbyte") ||
                !Protocols.RespondTo(respondToStorage, source, "read")) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("instance of IO needed"));
            }

            SetBinaryMode(sites.Binmode, respondToStorage, source);

            var stream = new IOSourceStream(sites, source);
            BinaryReader reader = new BinaryReader(stream);
            MarshalReader loader = new MarshalReader(sites, reader, scope.GlobalScope, block, freeze) { FromStream = true, IOSource = stream };
            return loader.Load();
        }

        #endregion

        #region Declared Constants

        [RubyConstant]
        public const int MAJOR_VERSION = 4;

        [RubyConstant]
        public const int MINOR_VERSION = 8;

        #endregion
    }
}
