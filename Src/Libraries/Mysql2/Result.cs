/* ****************************************************************************
 *
 * Mysql2::Result - result.c of the mysql2 gem.
 *
 * Rows are kept as the payloads the server sent (text protocol for queries, binary
 * protocol for prepared statements) and converted to Ruby objects in #each, with the
 * options #each is given, exactly as mysql2 converts MYSQL_ROW and MYSQL_BIND values.
 *
 * This source code is subject to terms and conditions of the Apache License,
 * Version 2.0. A copy of the license can be found in the License.html file at
 * the root of this distribution.
 *
 * ***************************************************************************/

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using IronRuby.Builtins;
using IronRuby.Runtime;
using Microsoft.Scripting.Runtime;

namespace IronRuby.StandardLibrary.Mysql2 {

    public static partial class Mysql2 {

        [RubyClass("Result")]
        public sealed class Result : RubyObject {
            private readonly Client/*!*/ _client;
            internal readonly Statement _statement;
            private FieldDefinition[]/*!*/ _fields;
            private List<byte[]> _rawRows;          // the stored result; null once freed, and when streaming
            private int _cursor;                     // mysql_fetch_row's position in _rawRows
            private readonly RubyEncoding/*!*/ _encoding;
            private readonly bool _binary;           // binary protocol rows (a prepared statement's)

            private RubyArray _fieldKeys;            // wrapper->fields
            private RubyArray _fieldTypes;           // wrapper->fieldTypes
            private RubyArray _rows;                 // wrapper->rows
            private long _numberOfRows;
            private long _lastRowProcessed;
            private bool _resultFreed;
            private bool _streamingComplete;
            private readonly bool _isStreaming;

            // A streaming prepared statement reads through a server-side cursor.
            private readonly Queue<byte[]> _cursorRows;
            private bool _cursorDone;

            // Result.new and Result.allocate: "allocator undefined for Mysql2::Result", as rb_undef_alloc_func makes it.
            internal Result(RubyContext/*!*/ context, Client/*!*/ client, Statement statement, FieldDefinition[]/*!*/ fields,
                List<byte[]> rows, Hash/*!*/ options, bool streaming, bool binary)
                : base(context.GetClass(typeof(Result))) {
                _client = client;
                _statement = statement;
                _fields = fields;
                _rawRows = rows;
                _encoding = client.ConnectionEncoding;
                _binary = binary;
                _isStreaming = streaming;
                if (streaming && statement != null) {
                    _cursorRows = new Queue<byte[]>();
                }
                context.SetInstanceVariable(this, "@query_options", options);
            }

            private RubyContext/*!*/ Context {
                get { return ImmediateClass.Context; }
            }

            internal Client/*!*/ Client { get { return _client; } }
            internal FieldDefinition[]/*!*/ Fields { get { return _fields; } }

            private Hash/*!*/ QueryOptions {
                get {
                    object value;
                    Context.TryGetInstanceVariable(this, "@query_options", out value);
                    var hash = value as Hash;
                    if (hash == null) {
                        throw CheckTypeError(Context, value, "Hash");
                    }
                    return hash;
                }
            }

            private long NumRows {
                get { return _rawRows != null ? _rawRows.Count : 0; }
            }

            #region Freeing

            /// <summary>rb_mysql_result_free_result.</summary>
            internal void FreeResult() {
                if (_resultFreed) {
                    return;
                }
                if (_isStreaming) {
                    if (_statement != null) {
                        _cursorRows.Clear();
                        _cursorDone = true;
                    } else if (_client._useResult == this) {
                        _client.FlushUseResult();
                    }
                }
                _rawRows = null;
                _resultFreed = true;
            }

            [RubyMethod("free")]
            public static object Free(Result/*!*/ self) {
                self.FreeResult();
                return null;
            }

            #endregion

            #region Field names and types

            private static void Store(RubyArray/*!*/ array, int index, object value) {
                while (array.Count <= index) {
                    array.Add(null);
                }
                array[index] = value;
            }

            /// <summary>rb_mysql_result_fetch_field.</summary>
            private object FetchField(int index, bool symbolizeKeys) {
                if (_fieldKeys == null) {
                    _fieldKeys = new RubyArray(_fields.Length);
                }
                object key = index < _fieldKeys.Count ? _fieldKeys[index] : null;
                if (key == null) {
                    var field = _fields[index];
                    if (symbolizeKeys) {
                        key = Context.CreateSymbol(field.Name, RubyEncoding.UTF8);
                    } else {
                        var name = MutableString.CreateBinary(field.Name, _encoding);
                        RubyEncoding defaultInternal = Context.DefaultInternalEncoding;
                        if (defaultInternal != null && defaultInternal != _encoding) {
                            name = ExportTo(Context, name, defaultInternal);
                        }
                        key = name.Freeze();
                    }
                    Store(_fieldKeys, index, key);
                }
                return key;
            }

            [RubyMethod("fields")]
            public static RubyArray/*!*/ GetFields(Result/*!*/ self) {
                object symbolize;
                self.QueryOptions.TryGetValue(self.Context.CreateAsciiSymbol("symbolize_keys"), out symbolize);
                bool symbolizeKeys = symbolize is bool && (bool)symbolize;
                if (self._fieldKeys == null) {
                    self._fieldKeys = new RubyArray(self._fields.Length);
                }
                if (self._fieldKeys.Count != self._fields.Length) {
                    for (int i = 0; i < self._fields.Length; i++) {
                        self.FetchField(i, symbolizeKeys);
                    }
                }
                return self._fieldKeys;
            }

            private const int MaxBytesPerChar = 3;
            private const int BinaryCharset = 63;

            /// <summary>rb_mysql_result_fetch_field_type.</summary>
            private MutableString/*!*/ FieldTypeName(FieldDefinition/*!*/ field) {
                string type;
                long length = field.Length;
                switch (field.Type) {
                    case ColumnType.Null: type = "null"; break;
                    case ColumnType.Tiny: type = "tinyint(" + length + ")"; break;
                    case ColumnType.Short: type = "smallint(" + length + ")"; break;
                    case ColumnType.Year: type = "year(" + length + ")"; break;
                    case ColumnType.Int24: type = "mediumint(" + length + ")"; break;
                    case ColumnType.Long: type = "int(" + length + ")"; break;
                    case ColumnType.LongLong: type = "bigint(" + length + ")"; break;
                    case ColumnType.Float: type = "float(" + length + "," + field.Decimals + ")"; break;
                    case ColumnType.Double: type = "double(" + length + "," + field.Decimals + ")"; break;
                    case ColumnType.Time: type = "time"; break;
                    case ColumnType.Date:
                    case ColumnType.NewDate: type = "date"; break;
                    case ColumnType.DateTime: type = "datetime"; break;
                    case ColumnType.Timestamp: type = "timestamp"; break;
                    case ColumnType.Decimal:
                    case ColumnType.NewDecimal:
                        type = "decimal(" + (int)(length - (field.Decimals > 0 ? 2 : 1)) + "," + field.Decimals + ")";
                        break;
                    case ColumnType.String:
                        if ((field.Flags & FieldFlags.Enum) != 0) {
                            type = "enum";
                        } else if ((field.Flags & FieldFlags.Set) != 0) {
                            type = "set";
                        } else if (field.CharsetNr == BinaryCharset) {
                            type = "binary(" + length + ")";
                        } else {
                            type = "char(" + (length / MaxBytesPerChar) + ")";
                        }
                        break;
                    case ColumnType.VarString:
                        type = field.CharsetNr == BinaryCharset ? "varbinary(" + length + ")" : "varchar(" + (length / MaxBytesPerChar) + ")";
                        break;
                    case ColumnType.VarChar: type = "varchar(" + (length / MaxBytesPerChar) + ")"; break;
                    case ColumnType.TinyBlob: type = "tinyblob"; break;
                    case ColumnType.Blob:
                        if (field.CharsetNr == BinaryCharset) {
                            switch (length) {
                                case 255: type = "tinyblob"; break;
                                case 65535: type = "blob"; break;
                                case 16777215: type = "mediumblob"; break;
                                case 4294967295: type = "longblob"; break;
                                default: type = null; break; // rb_field_type stays nil in mysql2
                            }
                        } else if (length == 255 * MaxBytesPerChar) {
                            type = "tinytext";
                        } else if (length == 65535 * MaxBytesPerChar) {
                            type = "text";
                        } else if (length == 16777215 * MaxBytesPerChar) {
                            type = "mediumtext";
                        } else if (length == 4294967295) {
                            type = "longtext";
                        } else {
                            type = "text(" + length + ")";
                        }
                        break;
                    case ColumnType.MediumBlob: type = "mediumblob"; break;
                    case ColumnType.LongBlob: type = "longblob"; break;
                    case ColumnType.Bit: type = "bit(" + length + ")"; break;
                    case ColumnType.Set: type = "set"; break;
                    case ColumnType.Enum: type = "enum"; break;
                    case ColumnType.Geometry: type = "geometry"; break;
                    case ColumnType.Json: type = "json"; break;
                    case ColumnType.Vector: type = "vector"; break;
                    default: type = "unknown"; break;
                }
                if (type == null) {
                    return null;
                }
                var result = MutableString.CreateBinary(Encoding.ASCII.GetBytes(type), _encoding);
                RubyEncoding defaultInternal = Context.DefaultInternalEncoding;
                if (defaultInternal != null) {
                    result = ExportTo(Context, result, defaultInternal);
                }
                return result;
            }

            [RubyMethod("field_types")]
            public static RubyArray/*!*/ GetFieldTypes(Result/*!*/ self) {
                if (self._fieldTypes == null) {
                    self._fieldTypes = new RubyArray(self._fields.Length);
                }
                if (self._fieldTypes.Count != self._fields.Length) {
                    for (int i = 0; i < self._fields.Length; i++) {
                        if (i >= self._fieldTypes.Count || self._fieldTypes[i] == null) {
                            Store(self._fieldTypes, i, self.FieldTypeName(self._fields[i]));
                        }
                    }
                }
                return self._fieldTypes;
            }

            #endregion

            #region Row conversion

            private sealed class EachArgs {
                public bool SymbolizeKeys, AsArray, CastBool, CacheRows, Cast, BlockGiven;
                public string DbTimezone;   // "local" or "utc"
                public string AppTimezone;  // "local", "utc" or null
            }

            /// <summary>mysql2_set_field_string_encoding.</summary>
            private MutableString/*!*/ FieldString(FieldDefinition/*!*/ field, byte[]/*!*/ data, int offset, int length) {
                var bytes = new byte[length];
                Buffer.BlockCopy(data, offset, bytes, 0, length);
                if ((field.Flags & FieldFlags.Binary) != 0 && field.CharsetNr == BinaryCharset) {
                    return MutableString.CreateBinary(bytes, RubyEncoding.Binary);
                }
                if (field.CharsetNr == 0) {
                    return MutableString.CreateBinary(bytes, RubyEncoding.Binary);
                }
                var encoding = field.StringEncoding as RubyEncoding;
                if (encoding == null) {
                    string encodingName = Charsets.RubyEncodingForCollation(field.CharsetNr);
                    encoding = _encoding;
                    if (encodingName != null) {
                        try {
                            encoding = Context.GetRubyEncoding(encodingName);
                        } catch (Exception) {
                            encoding = _encoding;
                        }
                    }
                    field.StringEncoding = encoding;
                }
                var result = MutableString.CreateBinary(bytes, encoding);
                RubyEncoding defaultInternal = Context.DefaultInternalEncoding;
                if (defaultInternal != null) {
                    result = ExportTo(Context, result, defaultInternal);
                }
                return result;
            }

            private static MutableString/*!*/ BinaryString(byte[]/*!*/ data, int offset, int length) {
                var bytes = new byte[length];
                Buffer.BlockCopy(data, offset, bytes, 0, length);
                return MutableString.CreateBinary(bytes, RubyEncoding.Binary);
            }

            /// <summary>rb_cstr2inum(str, 10): leading whitespace, a sign, digits; the rest is ignored.</summary>
            private static object ParseInteger(byte[]/*!*/ data, int offset, int length) {
                int i = offset, end = offset + length;
                while (i < end && (data[i] == ' ' || data[i] == '\t' || data[i] == '\n' || data[i] == '\r' || data[i] == '\f' || data[i] == '\v')) {
                    i++;
                }
                bool negative = false;
                if (i < end && (data[i] == '+' || data[i] == '-')) {
                    negative = data[i] == '-';
                    i++;
                }
                int start = i;
                while (i < end && data[i] >= '0' && data[i] <= '9') {
                    i++;
                }
                int digits = i - start;
                if (digits == 0) {
                    return ScriptingRuntimeHelpers.Int32ToObject(0);
                }
                if (digits <= 18) {
                    long value = 0;
                    for (int k = start; k < i; k++) {
                        value = value * 10 + (data[k] - '0');
                    }
                    return Protocols.Normalize(negative ? -value : value);
                }
                var big = BigInteger.Parse(Encoding.ASCII.GetString(data, start, digits), CultureInfo.InvariantCulture);
                return Protocols.Normalize(negative ? -big : big);
            }

            /// <summary>strtod: the longest prefix that is a number.</summary>
            private static double ParseDouble(byte[]/*!*/ data, int offset, int length) {
                string s = Encoding.ASCII.GetString(data, offset, length).Trim();
                double value;
                if (Double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) {
                    return value;
                }
                // a prefix
                for (int n = s.Length - 1; n > 0; n--) {
                    if (Double.TryParse(s.Substring(0, n), NumberStyles.Float, CultureInfo.InvariantCulture, out value)) {
                        return value;
                    }
                }
                return 0.0;
            }

            /// <summary>
            /// sscanf's %Nu on the text protocol's dates and times: up to <paramref name="width"/>
            /// digits (a leading sign is accepted, as by strtoul), after <paramref name="separator"/>.
            /// </summary>
            private static bool ScanUnsigned(byte[]/*!*/ data, ref int i, int end, int width, out uint value) {
                value = 0;
                int start = i;
                bool negative = false;
                if (i < end && (data[i] == '-' || data[i] == '+')) {
                    negative = data[i] == '-';
                    i++;
                    width--;
                }
                int digitsStart = i;
                while (i < end && width > 0 && data[i] >= '0' && data[i] <= '9') {
                    value = value * 10 + (uint)(data[i] - '0');
                    i++;
                    width--;
                }
                if (i == digitsStart) {
                    i = start;
                    return false;
                }
                if (negative) {
                    value = unchecked((uint)-(int)value);
                }
                return true;
            }

            private static bool ScanLiteral(byte[]/*!*/ data, ref int i, int end, char c) {
                if (i < end && data[i] == c) {
                    i++;
                    return true;
                }
                return false;
            }

            /// <summary>"%6s" into the "000000" buffer, then msec_char_to_uint.</summary>
            private static uint ScanMicroseconds(byte[]/*!*/ data, ref int i, int end) {
                var buffer = new char[] { '0', '0', '0', '0', '0', '0' };
                int n = 0;
                while (i < end && n < 6 && !Char.IsWhiteSpace((char)data[i])) {
                    buffer[n++] = (char)data[i++];
                }
                uint value = 0;
                foreach (char c in buffer) {
                    if (c < '0' || c > '9') {
                        break;
                    }
                    value = value * 10 + (uint)(c - '0');
                }
                return value;
            }

            private object MakeTime(EachArgs/*!*/ args, object year, object month, object day, uint hour, uint minute, uint second, uint microsecond) {
                var sites = Sites.Get(Context);
                object time = sites.CallN(sites.TimeClass, args.DbTimezone, year, month, day,
                    Protocols.Normalize(hour), Protocols.Normalize(minute), Protocols.Normalize(second), Protocols.Normalize(microsecond));
                if (args.AppTimezone != null) {
                    time = sites.Call(time, args.AppTimezone == "local" ? "localtime" : "utc");
                }
                return time;
            }

            private object LocalOffset() {
                var sites = Sites.Get(Context);
                return sites.Call(Context.GetClass(typeof(Client)), "local_offset");
            }

            /// <summary>DateTime.civil for dates outside what Time handles (MYSQL2_MIN_TIME..MYSQL2_MAX_TIME).</summary>
            private object MakeDateTime(EachArgs/*!*/ args, uint year, uint month, uint day, uint hour, uint minute, uint second) {
                var sites = Sites.Get(Context);
                object offset = ScriptingRuntimeHelpers.Int32ToObject(0);
                if (args.DbTimezone == "local") {
                    offset = LocalOffset();
                }
                object value = sites.CallN(sites.DateTimeClass, "civil", Protocols.Normalize(year), Protocols.Normalize(month), Protocols.Normalize(day),
                    Protocols.Normalize(hour), Protocols.Normalize(minute), Protocols.Normalize(second), offset);
                if (args.AppTimezone != null) {
                    object newOffset = args.AppTimezone == "local" ? LocalOffset() : ScriptingRuntimeHelpers.Int32ToObject(0);
                    value = sites.Call(value, "new_offset", newOffset);
                }
                return value;
            }

            private const ulong MinTime = 2678400UL;
            private const ulong MaxTime = 315578267999UL;

            private static ulong Seconds(uint year, uint month, uint day, uint hour, uint minute, uint second) {
                return year * 31557600UL + month * 2592000UL + day * 86400UL + hour * 3600UL + minute * 60UL + second;
            }

            private Exception/*!*/ InvalidDate(FieldDefinition/*!*/ field, byte[]/*!*/ data, int offset, int length) {
                return MakeError(Context, String.Format("Invalid date in field '{0}': {1}",
                    Encoding.UTF8.GetString(field.Name), Encoding.UTF8.GetString(data, offset, length)));
            }

            /// <summary>One value of a text protocol row (rb_mysql_result_fetch_row).</summary>
            private object CastText(FieldDefinition/*!*/ field, byte[]/*!*/ data, int offset, int length, EachArgs/*!*/ args) {
                byte type = field.Type;
                if (!args.Cast) {
                    return type == ColumnType.Null ? null : (object)FieldString(field, data, offset, length);
                }
                var sites = Sites.Get(Context);
                switch (type) {
                    case ColumnType.Null:
                        return null;

                    case ColumnType.Bit:
                        if (args.CastBool && field.Length == 1) {
                            return length > 0 && data[offset] == 1;
                        }
                        return BinaryString(data, offset, length);

                    case ColumnType.Tiny:
                        if (args.CastBool && field.Length == 1) {
                            return length > 0 && data[offset] != '0';
                        }
                        return ParseInteger(data, offset, length);

                    case ColumnType.Short:
                    case ColumnType.Long:
                    case ColumnType.Int24:
                    case ColumnType.LongLong:
                    case ColumnType.Year:
                        return ParseInteger(data, offset, length);

                    case ColumnType.Decimal:
                    case ColumnType.NewDecimal:
                        if (field.Decimals == 0) {
                            return ParseInteger(data, offset, length);
                        }
                        if (ParseDouble(data, offset, length) == 0.0) {
                            return sites.Call(this, "BigDecimal", MutableString.CreateAscii("0.0"));
                        }
                        return sites.Call(this, "BigDecimal", BinaryString(data, offset, length));

                    case ColumnType.Float:
                    case ColumnType.Double: {
                            double value = ParseDouble(data, offset, length);
                            return value == 0.0 ? 0.0 : value;
                        }

                    case ColumnType.Time: {
                            int i = offset, end = offset + length;
                            uint hour, minute, second;
                            if (!ScanUnsigned(data, ref i, end, 2, out hour) || !ScanLiteral(data, ref i, end, ':') ||
                                !ScanUnsigned(data, ref i, end, 2, out minute) || !ScanLiteral(data, ref i, end, ':') ||
                                !ScanUnsigned(data, ref i, end, 2, out second)) {
                                return null;
                            }
                            uint usec = 0;
                            if (ScanLiteral(data, ref i, end, '.')) {
                                usec = ScanMicroseconds(data, ref i, end);
                            }
                            return MakeTime(args, ScriptingRuntimeHelpers.Int32ToObject(2000), ScriptingRuntimeHelpers.Int32ToObject(1),
                                ScriptingRuntimeHelpers.Int32ToObject(1), hour, minute, second, usec);
                        }

                    case ColumnType.Timestamp:
                    case ColumnType.DateTime: {
                            int i = offset, end = offset + length;
                            uint year, month, day, hour, minute, second;
                            if (!ScanUnsigned(data, ref i, end, 4, out year) || !ScanLiteral(data, ref i, end, '-') ||
                                !ScanUnsigned(data, ref i, end, 2, out month) || !ScanLiteral(data, ref i, end, '-') ||
                                !ScanUnsigned(data, ref i, end, 2, out day) || !ScanLiteral(data, ref i, end, ' ') ||
                                !ScanUnsigned(data, ref i, end, 2, out hour) || !ScanLiteral(data, ref i, end, ':') ||
                                !ScanUnsigned(data, ref i, end, 2, out minute) || !ScanLiteral(data, ref i, end, ':') ||
                                !ScanUnsigned(data, ref i, end, 2, out second)) {
                                return null;
                            }
                            uint usec = 0;
                            if (ScanLiteral(data, ref i, end, '.')) {
                                usec = ScanMicroseconds(data, ref i, end);
                            }
                            ulong seconds = Seconds(year, month, day, hour, minute, second);
                            if (seconds == 0) {
                                return null;
                            }
                            if (month < 1 || day < 1) {
                                throw InvalidDate(field, data, offset, length);
                            }
                            if (seconds < MinTime || seconds > MaxTime) {
                                return MakeDateTime(args, year, month, day, hour, minute, second);
                            }
                            return MakeTime(args, Protocols.Normalize(year), Protocols.Normalize(month), Protocols.Normalize(day), hour, minute, second, usec);
                        }

                    case ColumnType.Date:
                    case ColumnType.NewDate: {
                            int i = offset, end = offset + length;
                            uint year, month, day;
                            if (!ScanUnsigned(data, ref i, end, 4, out year) || !ScanLiteral(data, ref i, end, '-') ||
                                !ScanUnsigned(data, ref i, end, 2, out month) || !ScanLiteral(data, ref i, end, '-') ||
                                !ScanUnsigned(data, ref i, end, 2, out day)) {
                                return null;
                            }
                            if (year + month + day == 0) {
                                return null;
                            }
                            if (month < 1 || day < 1) {
                                throw InvalidDate(field, data, offset, length);
                            }
                            return sites.CallN(sites.DateClass, "new", Protocols.Normalize(year), Protocols.Normalize(month), Protocols.Normalize(day));
                        }

                    default:
                        return FieldString(field, data, offset, length);
                }
            }

            /// <summary>rb_mysql_result_fetch_row: a text protocol row as a Hash or an Array.</summary>
            private object ConvertTextRow(byte[]/*!*/ row, EachArgs/*!*/ args) {
                var reader = new PacketReader(row);
                RubyArray array = args.AsArray ? new RubyArray(_fields.Length) : null;
                Hash hash = args.AsArray ? null : new Hash(Context);
                for (int i = 0; i < _fields.Length; i++) {
                    object key = FetchField(i, args.SymbolizeKeys);
                    int offset, length;
                    reader.ReadLengthEncodedSlice(out offset, out length);
                    object value = length < 0 ? null : CastText(_fields[i], row, offset, length, args);
                    if (array != null) {
                        array.Add(value);
                    } else {
                        hash[key] = value;
                    }
                }
                return (object)array ?? hash;
            }

            /// <summary>rb_mysql_result_fetch_row_stmt: a binary protocol row, as MYSQL_BIND values.</summary>
            private object ConvertBinaryRow(byte[]/*!*/ row, EachArgs/*!*/ args) {
                int count = _fields.Length;
                var reader = new PacketReader(row);
                reader.ReadByte(); // 0x00
                int bitmapOffset = reader.Position;
                reader.Skip((count + 7 + 2) / 8);
                RubyArray array = args.AsArray ? new RubyArray(count) : null;
                Hash hash = args.AsArray ? null : new Hash(Context);
                var sites = Sites.Get(Context);
                for (int i = 0; i < count; i++) {
                    object key = FetchField(i, args.SymbolizeKeys);
                    var field = _fields[i];
                    object value = null;
                    bool isNull = (row[bitmapOffset + (i + 2) / 8] & (1 << ((i + 2) % 8))) != 0;
                    if (!isNull) {
                        value = ReadBinaryValue(ref reader, field, args, sites);
                    }
                    if (array != null) {
                        array.Add(value);
                    } else {
                        hash[key] = value;
                    }
                }
                return (object)array ?? hash;
            }

            private object ReadBinaryValue(ref PacketReader reader, FieldDefinition/*!*/ field, EachArgs/*!*/ args, Sites/*!*/ sites) {
                bool unsigned = field.IsUnsigned;
                switch (field.Type) {
                    case ColumnType.Null:
                        return null;
                    case ColumnType.Tiny: {
                            byte b = reader.ReadByte();
                            if (args.CastBool && field.Length == 1) {
                                return b != 0;
                            }
                            return unsigned ? ScriptingRuntimeHelpers.Int32ToObject(b) : ScriptingRuntimeHelpers.Int32ToObject((sbyte)b);
                        }
                    case ColumnType.Short:
                    case ColumnType.Year: {
                            ushort v = reader.ReadUInt16();
                            return unsigned ? ScriptingRuntimeHelpers.Int32ToObject(v) : ScriptingRuntimeHelpers.Int32ToObject((short)v);
                        }
                    case ColumnType.Int24:
                    case ColumnType.Long: {
                            uint v = reader.ReadUInt32();
                            return unsigned ? Protocols.Normalize(v) : ScriptingRuntimeHelpers.Int32ToObject((int)v);
                        }
                    case ColumnType.LongLong: {
                            ulong v = reader.ReadUInt64();
                            return unsigned ? Protocols.Normalize(v) : Protocols.Normalize((long)v);
                        }
                    case ColumnType.Float:
                        return (double)BitConverter.Int32BitsToSingle((int)reader.ReadUInt32());
                    case ColumnType.Double:
                        return BitConverter.Int64BitsToDouble((long)reader.ReadUInt64());
                    case ColumnType.Date:
                    case ColumnType.NewDate: {
                            uint year, month, day, hour, minute, second, usec;
                            bool negative;
                            ReadBinaryTime(ref reader, false, out negative, out year, out month, out day, out hour, out minute, out second, out usec);
                            return sites.CallN(sites.DateClass, "new", Protocols.Normalize(year), Protocols.Normalize(month), Protocols.Normalize(day));
                        }
                    case ColumnType.Time: {
                            uint year, month, day, hour, minute, second, usec;
                            bool negative;
                            ReadBinaryTime(ref reader, true, out negative, out year, out month, out day, out hour, out minute, out second, out usec);
                            return MakeTime(args, ScriptingRuntimeHelpers.Int32ToObject(2000), ScriptingRuntimeHelpers.Int32ToObject(1),
                                ScriptingRuntimeHelpers.Int32ToObject(1), hour, minute, second, usec);
                        }
                    case ColumnType.DateTime:
                    case ColumnType.Timestamp: {
                            uint year, month, day, hour, minute, second, usec;
                            bool negative;
                            ReadBinaryTime(ref reader, false, out negative, out year, out month, out day, out hour, out minute, out second, out usec);
                            ulong seconds = Seconds(year, month, day, hour, minute, second);
                            if (seconds < MinTime || seconds > MaxTime) {
                                return MakeDateTime(args, year, month, day, hour, minute, second);
                            }
                            return MakeTime(args, Protocols.Normalize(year), Protocols.Normalize(month), Protocols.Normalize(day), hour, minute, second, usec);
                        }
                    case ColumnType.Decimal:
                    case ColumnType.NewDecimal: {
                            int offset, length;
                            reader.ReadLengthEncodedSlice(out offset, out length);
                            return sites.Call(this, "BigDecimal", BinaryString(reader.Data, offset, length));
                        }
                    case ColumnType.Bit: {
                            int offset, length;
                            reader.ReadLengthEncodedSlice(out offset, out length);
                            if (args.CastBool && field.Length == 1) {
                                return length > 0 && reader.Data[offset] != 0;
                            }
                            return BinaryString(reader.Data, offset, length);
                        }
                    default: {
                            int offset, length;
                            reader.ReadLengthEncodedSlice(out offset, out length);
                            return FieldString(field, reader.Data, offset, Math.Max(length, 0));
                        }
                }
            }

            /// <summary>A binary protocol DATE/DATETIME/TIMESTAMP/TIME, into MYSQL_TIME's fields (days become hours for TIME).</summary>
            private static void ReadBinaryTime(ref PacketReader reader, bool isTime, out bool negative, out uint year, out uint month, out uint day,
                out uint hour, out uint minute, out uint second, out uint usec) {
                negative = false;
                year = month = day = hour = minute = second = usec = 0;
                int length = reader.ReadByte();
                int start = reader.Position;
                if (isTime) {
                    if (length >= 8) {
                        negative = reader.ReadByte() != 0;
                        uint days = reader.ReadUInt32();
                        hour = reader.ReadByte() + days * 24;
                        minute = reader.ReadByte();
                        second = reader.ReadByte();
                    }
                    if (length >= 12) {
                        usec = reader.ReadUInt32();
                    }
                } else {
                    if (length >= 4) {
                        year = reader.ReadUInt16();
                        month = reader.ReadByte();
                        day = reader.ReadByte();
                    }
                    if (length >= 7) {
                        hour = reader.ReadByte();
                        minute = reader.ReadByte();
                        second = reader.ReadByte();
                    }
                    if (length >= 11) {
                        usec = reader.ReadUInt32();
                    }
                }
                reader.Position = start + length;
            }

            #endregion

            #region Fetching

            /// <summary>The next row's payload (mysql_fetch_row / mysql_stmt_fetch), or null.</summary>
            private byte[] NextRawRow() {
                if (!_isStreaming) {
                    if (_rawRows == null || _cursor >= _rawRows.Count) {
                        return null;
                    }
                    return _rawRows[_cursor++];
                }
                if (_statement != null) {
                    return _statement.FetchCursorRow(this);
                }
                if (_client._useResult != this || _client._status != Client.Status.UseResult) {
                    return null;
                }
                byte[] row = _client.ReadRow();
                if (row == null) {
                    _client._useResult = null;
                }
                return row;
            }

            internal Queue<byte[]> CursorRows { get { return _cursorRows; } }
            internal bool CursorDone { get { return _cursorDone; } set { _cursorDone = value; } }

            private object FetchRow(EachArgs/*!*/ args) {
                byte[] row;
                try {
                    row = NextRawRow();
                } catch (MysqlError e) {
                    throw _client.Raise(e);
                }
                if (row == null) {
                    return null;
                }
                return _binary ? ConvertBinaryRow(row, args) : ConvertTextRow(row, args);
            }

            [RubyMethod("each")]
            public static object Each(RubyContext/*!*/ context, BlockParam block, Result/*!*/ self, [Optional]object opts) {
                if (self._statement != null && self._statement.IsClosed) {
                    throw MakeError(context, "Statement handle already closed");
                }
                var sites = Sites.Get(context);
                Hash defaults = self.QueryOptions;
                Hash options = defaults;
                if (opts != Missing.Value) {
                    options = (Hash)sites.Call(defaults, "merge", opts);
                }

                Func<string, object> get = name => {
                    object value;
                    options.TryGetValue(context.CreateAsciiSymbol(name), out value);
                    return value;
                };
                var args = new EachArgs();
                args.SymbolizeKeys = Protocols.IsTrue(get("symbolize_keys"));
                args.AsArray = get("as") == (object)context.CreateAsciiSymbol("array");
                args.CastBool = Protocols.IsTrue(get("cast_booleans"));
                args.CacheRows = Protocols.IsTrue(get("cache_rows"));
                args.Cast = Protocols.IsTrue(get("cast"));

                if (self._isStreaming && args.CacheRows) {
                    Warn(context, ":cache_rows is ignored if :stream is true");
                }
                if (self._statement != null && !args.CacheRows && !self._isStreaming) {
                    Warn(context, ":cache_rows is forced for prepared statements (if not streaming)");
                    args.CacheRows = true;
                }
                if (self._statement != null && !args.Cast) {
                    Warn(context, ":cast is forced for prepared statements");
                }

                object dbTz = get("database_timezone");
                if (dbTz == (object)context.CreateAsciiSymbol("local")) {
                    args.DbTimezone = "local";
                } else if (dbTz == (object)context.CreateAsciiSymbol("utc")) {
                    args.DbTimezone = "utc";
                } else {
                    if (dbTz != null) {
                        Warn(context, ":database_timezone option must be :utc or :local - defaulting to :local");
                    }
                    args.DbTimezone = "local";
                }
                object appTz = get("application_timezone");
                if (appTz == (object)context.CreateAsciiSymbol("local")) {
                    args.AppTimezone = "local";
                } else if (appTz == (object)context.CreateAsciiSymbol("utc")) {
                    args.AppTimezone = "utc";
                }

                if (self._rows == null && !self._isStreaming) {
                    self._numberOfRows = self.NumRows;
                    self._rows = new RubyArray();
                } else if (self._rows != null && !args.CacheRows) {
                    if (self._resultFreed) {
                        throw MakeError(context, "Result set has already been freed");
                    }
                    self._cursor = 0;
                    self._lastRowProcessed = 0;
                    self._rows = new RubyArray();
                }
                args.BlockGiven = block != null;
                // A prepared statement's rows are converted with statement semantics even when :cast is false.
                if (self._binary) {
                    args.Cast = true;
                }
                return self.EachImpl(block, args);
            }

            private static void Warn(RubyContext/*!*/ context, string/*!*/ message) {
                // rb_warn: "<file>:<line>: warning: <message>" on stderr, unless $VERBOSE is nil.
                context.ReportWarning(message);
            }

            /// <summary>rb_mysql_result_each_.</summary>
            private object EachImpl(BlockParam block, EachArgs/*!*/ args) {
                if (_isStreaming) {
                    if (_rows == null) {
                        _rows = new RubyArray();
                    }
                    if (!_streamingComplete) {
                        while (true) {
                            object row = FetchRow(args);
                            if (row == null) {
                                break;
                            }
                            _numberOfRows++;
                            if (block != null) {
                                object blockResult;
                                if (block.Yield(row, out blockResult)) {
                                    return blockResult;
                                }
                            }
                        }
                        FreeResult();
                        _streamingComplete = true;
                        if (_client._errno != 0 && _client._errno != ClientError.CommandsOutOfSync) {
                            throw MakeError(Context, _client._error);
                        }
                    } else {
                        throw MakeError(Context, "You have already fetched all the rows for this query and streaming is true. (to reiterate you must requery).");
                    }
                } else {
                    if (args.CacheRows && _resultFreed) {
                        // mysql2 yields here without asking whether there is a block.
                        for (int i = 0; i < _numberOfRows; i++) {
                            if (block == null) {
                                throw RubyExceptions.NoBlockGiven();
                            }
                            object blockResult;
                            if (block.Yield(_rows[i], out blockResult)) {
                                return blockResult;
                            }
                        }
                    } else {
                        long rowsProcessed = _rows.Count;
                        for (long i = 0; i < _numberOfRows; i++) {
                            object row;
                            if (args.CacheRows && i < rowsProcessed) {
                                row = _rows[(int)i];
                            } else {
                                row = FetchRow(args);
                                if (args.CacheRows) {
                                    Store(_rows, (int)i, row);
                                }
                                _lastRowProcessed++;
                            }
                            if (row == null) {
                                if (args.CacheRows) {
                                    FreeResult();
                                }
                                return null;
                            }
                            if (block != null) {
                                object blockResult;
                                if (block.Yield(row, out blockResult)) {
                                    return blockResult;
                                }
                            }
                        }
                        if (_lastRowProcessed == _numberOfRows && args.CacheRows) {
                            FreeResult();
                        }
                    }
                }
                return _rows;
            }

            [RubyMethod("count")]
            [RubyMethod("size")]
            public static object Count(Result/*!*/ self) {
                if (self._isStreaming) {
                    return Protocols.Normalize(self._numberOfRows);
                }
                if (self._resultFreed) {
                    return ScriptingRuntimeHelpers.Int32ToObject(self._rows != null ? self._rows.Count : 0);
                }
                return Protocols.Normalize(self.NumRows);
            }

            #endregion
        }
    }
}
