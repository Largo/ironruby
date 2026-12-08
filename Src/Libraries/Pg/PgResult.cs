/* ****************************************************************************
 *
 * IronRuby's pg gem: PG::Result and PG::Tuple (pg_result.c, pg_tuple.c).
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
using IronRuby.Builtins;
using IronRuby.Runtime;
using Microsoft.Scripting.Runtime;
using static IronRuby.StandardLibrary.Pg.PgModule;

namespace IronRuby.StandardLibrary.Pg {

    public static partial class PgModule {

        [RubyClass("Result")]
        public sealed class PgResult : RubyObject, IMemorySized {
            internal PgResultData Data;
            internal object Connection;          // PG::Connection, nil once frozen
            internal PgTypeMap TypeMap;
            internal RubyEncoding Encoding = RubyEncoding.UTF8;
            internal bool AutoClear;
            internal int Flags;
            internal object[] FieldNames;       // null until materialized
            internal Hash FieldMap;

            internal const int FieldNamesSymbol = 0x01;
            internal const int FieldNamesStaticSymbol = 0x02;
            internal const int FieldNamesMask = 0x03;

            // No allocator: PG::Result.new is refused, as in C.
            internal PgResult(RubyClass/*!*/ rubyClass)
                : base(rubyClass) {
            }

            internal RubyContext/*!*/ Context {
                get { return ImmediateClass.Context; }
            }

            /// <summary>
            /// What PQresultMemorySize would say: the PGresult, its attribute descriptors and
            /// tuple pointers, the values, all in libpq's 2 kB allocation blocks.
            /// </summary>
            long IMemorySized.ExtraMemorySize {
                get {
                    var data = Data;
                    if (data == null) {
                        return 0;
                    }
                    long size = 0;
                    foreach (var fd in data.Fields) {
                        size += 32 + (fd.Name != null ? System.Text.Encoding.UTF8.GetByteCount(fd.Name) + 1 : 1);
                    }
                    foreach (var row in data.Rows) {
                        size += 8 + 16 * row.Length;
                        foreach (var value in row) {
                            size += value != null ? value.Length + 1 : 0;
                        }
                    }
                    const long block = 2048;
                    return 208 + (size + block - 1) / block * block + (size == 0 ? block : 0);
                }
            }

            /// <summary>pg_new_result.</summary>
            internal static PgResult/*!*/ Create(RubyContext/*!*/ context, PgResultData data, PgConnection/*!*/ connection) {
                var self = new PgResult(context.GetClass(typeof(PgResult)));
                self.Data = data;
                self.Connection = connection;
                self.TypeMap = PgTypeMapAllStrings.Instance(context);
                if (data != null) {
                    self.Encoding = connection.Encoding;
                    self.Flags = connection.FieldNameFlags;
                    self.TypeMap = connection.TypeMapForResults.FitToResult(context, self);
                } else {
                    self.Encoding = RubyEncoding.UTF8;
                }
                return self;
            }

            /// <summary>pg_new_result_autoclear (notice receiver results).</summary>
            internal static PgResult/*!*/ CreateAutoClear(RubyContext/*!*/ context, PgResultData data, PgConnection/*!*/ connection) {
                var self = Create(context, data, connection);
                self.AutoClear = true;
                return self;
            }

            internal PgResultData/*!*/ CheckedData {
                get {
                    if (Data == null) {
                        throw PgRuby.MakeError(Context, "Error", "result has been cleared", RubyEncoding.UTF8, null);
                    }
                    return Data;
                }
            }

            private object Name(string name) {
                if ((Flags & FieldNamesSymbol) != 0 || (Flags & FieldNamesStaticSymbol) != 0) {
                    return Context.CreateSymbol(NameBytes(name), Encoding);
                }
                var str = MutableString.CreateBinary(NameBytes(name), Encoding);
                str.Freeze();
                return str;
            }

            private byte[] NameBytes(string name) {
                if (Data != null && Data.Encoding != null && Data.Encoding.DotNet != null) {
                    return Data.Encoding.DotNet.GetBytes(name);
                }
                return System.Text.Encoding.UTF8.GetBytes(name);
            }

            internal void InitFieldNames() {
                var data = CheckedData;
                if (FieldNames == null) {
                    var names = new object[data.Fields.Length];
                    for (int i = 0; i < names.Length; i++) {
                        names[i] = Name(data.Fields[i].Name);
                    }
                    FieldNames = names;
                }
            }

            internal void EnsureInitForTuple() {
                CheckedData.ToString();
                if (FieldMap == null) {
                    InitFieldNames();
                    var map = new Hash(Context);
                    for (int i = 0; i < FieldNames.Length; i++) {
                        map[FieldNames[i]] = ScriptingRuntimeHelpers.Int32ToObject(i);
                    }
                    map.Freeze();
                    FieldMap = map;
                }
            }

            internal object Value(int tuple, int field) {
                return TypeMap.TypecastResultValue(Context, this, tuple, field);
            }

            #region status and errors

            internal static string ResStatus(int status) {
                switch (status) {
                    case 0: return "PGRES_EMPTY_QUERY";
                    case 1: return "PGRES_COMMAND_OK";
                    case 2: return "PGRES_TUPLES_OK";
                    case 3: return "PGRES_COPY_OUT";
                    case 4: return "PGRES_COPY_IN";
                    case 5: return "PGRES_BAD_RESPONSE";
                    case 6: return "PGRES_NONFATAL_ERROR";
                    case 7: return "PGRES_FATAL_ERROR";
                    case 8: return "PGRES_COPY_BOTH";
                    case 9: return "PGRES_SINGLE_TUPLE";
                    case 10: return "PGRES_PIPELINE_SYNC";
                    case 11: return "PGRES_PIPELINE_ABORTED";
                    case 12: return "PGRES_TUPLES_CHUNK";
                    default: return "invalid ExecStatusType code";
                }
            }

            private MutableString Text(string s) {
                return MutableString.CreateBinary(TextBytes(s), Encoding);
            }

            private byte[] TextBytes(string s) {
                if (Data != null && Data.Encoding != null && Data.Encoding.DotNet != null) {
                    return Data.Encoding.DotNet.GetBytes(s);
                }
                return System.Text.Encoding.UTF8.GetBytes(s);
            }

            /// <summary>pg_result_check.</summary>
            internal PgResult Check() {
                var context = Context;
                string error;
                string sqlstate = null;
                if (Data == null) {
                    var conn = Connection as PgConnection;
                    error = conn != null && conn.Conn != null ? conn.Conn.ErrorMessage : "";
                } else {
                    switch (Data.Status) {
                        case PgExecStatus.TuplesOk:
                        case PgExecStatus.CopyOut:
                        case PgExecStatus.CopyIn:
                        case PgExecStatus.CopyBoth:
                        case PgExecStatus.SingleTuple:
                        case PgExecStatus.EmptyQuery:
                        case PgExecStatus.CommandOk:
                        case PgExecStatus.PipelineSync:
                        case PgExecStatus.TuplesChunk:
                            return this;
                        case PgExecStatus.BadResponse:
                        case PgExecStatus.FatalError:
                        case PgExecStatus.NonfatalError:
                        case PgExecStatus.PipelineAborted:
                            error = Data.ErrorMessage;
                            break;
                        default:
                            error = "internal error : unknown result status.";
                            break;
                    }
                    sqlstate = Data.GetErrorField('C');
                }
                var klass = PgRuby.LookupErrorClass(context, sqlstate);
                throw PgRuby.MakeError(context, klass, Text(error), Connection, Data != null ? this : null, true);
            }

            [RubyMethod("result_status")]
            public static int ResultStatus(PgResult/*!*/ self) {
                return (int)self.CheckedData.Status;
            }

            [RubyMethod("res_status", RubyMethodAttributes.PublicSingleton)]
            public static MutableString/*!*/ ResStatusSingleton(RubyContext/*!*/ context, RubyClass/*!*/ self, object status) {
                return MutableString.Create(ResStatus(PgRuby.ToInt(context, status)), RubyEncoding.UTF8);
            }

            [RubyMethod("res_status")]
            public static MutableString/*!*/ ResStatusInstance(RubyContext/*!*/ context, PgResult/*!*/ self, params object[]/*!*/ args) {
                var data = self.CheckedData;
                string s;
                if (args.Length == 0) {
                    s = ResStatus((int)data.Status);
                } else if (args.Length == 1) {
                    s = ResStatus(PgRuby.ToInt(context, args[0]));
                } else {
                    throw RubyExceptions.CreateArgumentError("only 0 or 1 arguments expected");
                }
                return self.Text(s);
            }

            [RubyMethod("error_message")]
            [RubyMethod("result_error_message")]
            public static MutableString/*!*/ ErrorMessage(PgResult/*!*/ self) {
                return self.Text(self.CheckedData.ErrorMessage ?? "");
            }

            [RubyMethod("verbose_error_message")]
            [RubyMethod("result_verbose_error_message")]
            public static MutableString/*!*/ VerboseErrorMessage(RubyContext/*!*/ context, PgResult/*!*/ self, object verbosity, object showContext) {
                var data = self.CheckedData;
                int v = PgRuby.ToInt(context, verbosity);
                int c = PgRuby.ToInt(context, showContext);
                if (data.Status != PgExecStatus.FatalError && data.Status != PgExecStatus.NonfatalError) {
                    return self.Text("PGresult is not an error result\n");
                }
                return self.Text(PgErrorFormat.Build(data, v, c));
            }

            [RubyMethod("error_field")]
            [RubyMethod("result_error_field")]
            public static MutableString ErrorField(RubyContext/*!*/ context, PgResult/*!*/ self, object field) {
                var data = self.CheckedData;
                int code = PgRuby.ToInt(context, field);
                string value = code >= 0 && code < 256 ? data.GetErrorField((char)code) : null;
                return value != null ? self.Text(value) : null;
            }

            [RubyMethod("clear")]
            public static object Clear(PgResult/*!*/ self) {
                PgCoder.CheckFrozen(self);
                self.Data = null;
                self.FieldNames = null;
                return null;
            }

            [RubyMethod("freeze")]
            public static PgResult/*!*/ Freeze(PgResult/*!*/ self) {
                self.EnsureInitForTuple();
                self.Connection = null;
                self.Freeze();
                return self;
            }

            [RubyMethod("check")]
            [RubyMethod("check_result")]
            public static PgResult/*!*/ CheckResult(PgResult/*!*/ self) {
                return self.Check();
            }

            [RubyMethod("cleared?")]
            public static bool IsCleared(PgResult/*!*/ self) {
                return self.Data == null;
            }

            [RubyMethod("autoclear?")]
            public static bool IsAutoClear(PgResult/*!*/ self) {
                return self.AutoClear;
            }

            #endregion

            #region shape

            [RubyMethod("ntuples")]
            [RubyMethod("num_tuples")]
            public static int NTuples(PgResult/*!*/ self) {
                return self.CheckedData.Rows.Count;
            }

            [RubyMethod("nfields")]
            [RubyMethod("num_fields")]
            public static int NFields(PgResult/*!*/ self) {
                return self.CheckedData.Fields.Length;
            }

            [RubyMethod("binary_tuples")]
            public static int BinaryTuples(PgResult/*!*/ self) {
                var data = self.CheckedData;
                if (data.Status == PgExecStatus.CopyIn || data.Status == PgExecStatus.CopyOut || data.Status == PgExecStatus.CopyBoth) {
                    return data.BinaryTuples;
                }
                // PQbinaryTuples: 1 only if every field is binary
                if (data.Fields.Length == 0) {
                    return 0;
                }
                foreach (var f in data.Fields) {
                    if (f.Format == 0) {
                        return 0;
                    }
                }
                return 1;
            }

            private void CheckField(int i, string message) {
                if (i < 0 || i >= CheckedData.Fields.Length) {
                    throw RubyExceptions.CreateArgumentError(String.Format(message, i));
                }
            }

            [RubyMethod("fname")]
            public static object FName(RubyContext/*!*/ context, PgResult/*!*/ self, object index) {
                int i = PgRuby.ToInt(context, index);
                self.CheckField(i, "invalid field number {0}");
                return self.Name(self.Data.Fields[i].Name);
            }

            /// <summary>PQfnumber: an unquoted name is matched case-folded, a quoted one exactly.</summary>
            internal static int FNumber(PgResultData data, string name) {
                if (String.IsNullOrEmpty(name)) {
                    return -1;
                }
                bool optimize = true;
                foreach (char c in name) {
                    if (c == '"' || (c >= 'A' && c <= 'Z')) {
                        optimize = false;
                        break;
                    }
                }
                if (optimize) {
                    for (int i = 0; i < data.Fields.Length; i++) {
                        if (data.Fields[i].Name == name) {
                            return i;
                        }
                    }
                }
                var folded = new System.Text.StringBuilder();
                bool inQuotes = false;
                for (int i = 0; i < name.Length; i++) {
                    char c = name[i];
                    if (inQuotes) {
                        if (c == '"') {
                            if (i + 1 < name.Length && name[i + 1] == '"') {
                                folded.Append('"');
                                i++;
                            } else {
                                inQuotes = false;
                            }
                        } else {
                            folded.Append(c);
                        }
                    } else if (c == '"') {
                        inQuotes = true;
                    } else {
                        folded.Append(c >= 'A' && c <= 'Z' ? (char)(c + 32) : c);
                    }
                }
                string f = folded.ToString();
                for (int i = 0; i < data.Fields.Length; i++) {
                    if (data.Fields[i].Name == f) {
                        return i;
                    }
                }
                return -1;
            }

            private string NameToString(MutableString name) {
                byte[] bytes = name.ToByteArray();
                if (Data != null && Data.Encoding != null && Data.Encoding.DotNet != null) {
                    return Data.Encoding.DotNet.GetString(bytes);
                }
                return System.Text.Encoding.UTF8.GetString(bytes);
            }

            [RubyMethod("fnumber")]
            public static int FNumberMethod(RubyContext/*!*/ context, PgResult/*!*/ self, object name) {
                var str = PgRuby.CheckString(context, name);
                PgRuby.StringValueCStr(context, str);
                int n = FNumber(self.CheckedData, self.NameToString(str));
                if (n == -1) {
                    throw RubyExceptions.CreateArgumentError("Unknown field: " + str.ToString());
                }
                return n;
            }

            [RubyMethod("ftable")]
            public static object FTable(RubyContext/*!*/ context, PgResult/*!*/ self, object column) {
                int i = PgRuby.ToInt(context, column);
                self.CheckField(i, "Invalid column index: {0}");
                return PgRuby.Integer((long)self.Data.Fields[i].TableOid);
            }

            [RubyMethod("ftablecol")]
            public static int FTableCol(RubyContext/*!*/ context, PgResult/*!*/ self, object column) {
                int i = PgRuby.ToInt(context, column);
                self.CheckField(i, "Invalid column index: {0}");
                return self.Data.Fields[i].ColumnId;
            }

            [RubyMethod("fformat")]
            public static int FFormat(RubyContext/*!*/ context, PgResult/*!*/ self, object column) {
                int i = PgRuby.ToInt(context, column);
                self.CheckField(i, "Column number is out of range: {0}");
                return self.Data.Fields[i].Format;
            }

            [RubyMethod("ftype")]
            public static object FType(RubyContext/*!*/ context, PgResult/*!*/ self, object index) {
                int i = PgRuby.ToInt(context, index);
                self.CheckField(i, "invalid field number {0}");
                return PgRuby.Integer((long)self.Data.Fields[i].TypeOid);
            }

            [RubyMethod("fmod")]
            public static int FMod(RubyContext/*!*/ context, PgResult/*!*/ self, object column) {
                int i = PgRuby.ToInt(context, column);
                self.CheckField(i, "Column number is out of range: {0}");
                return self.Data.Fields[i].TypMod;
            }

            [RubyMethod("fsize")]
            public static int FSize(RubyContext/*!*/ context, PgResult/*!*/ self, object index) {
                int i = PgRuby.ToInt(context, index);
                self.CheckField(i, "invalid field number {0}");
                return self.Data.Fields[i].TypLen;
            }

            private void CheckTuple(int t) {
                if (t < 0 || t >= CheckedData.Rows.Count) {
                    throw RubyExceptions.CreateArgumentError(String.Format("invalid tuple number {0}", t));
                }
            }

            [RubyMethod("getvalue")]
            public static object GetValue(RubyContext/*!*/ context, PgResult/*!*/ self, object tupleNum, object fieldNum) {
                int i = PgRuby.ToInt(context, tupleNum);
                int j = PgRuby.ToInt(context, fieldNum);
                self.CheckTuple(i);
                self.CheckField(j, "invalid field number {0}");
                return self.Value(i, j);
            }

            [RubyMethod("getisnull")]
            public static bool GetIsNull(RubyContext/*!*/ context, PgResult/*!*/ self, object tupleNum, object fieldNum) {
                int i = PgRuby.ToInt(context, tupleNum);
                int j = PgRuby.ToInt(context, fieldNum);
                self.CheckTuple(i);
                self.CheckField(j, "invalid field number {0}");
                return self.Data.Rows[i][j] == null;
            }

            [RubyMethod("getlength")]
            public static int GetLength(RubyContext/*!*/ context, PgResult/*!*/ self, object tupleNum, object fieldNum) {
                int i = PgRuby.ToInt(context, tupleNum);
                int j = PgRuby.ToInt(context, fieldNum);
                self.CheckTuple(i);
                self.CheckField(j, "invalid field number {0}");
                byte[] value = self.Data.Rows[i][j];
                return value == null ? 0 : value.Length;
            }

            [RubyMethod("nparams")]
            public static int NParams(PgResult/*!*/ self) {
                return self.CheckedData.ParamTypes.Length;
            }

            [RubyMethod("paramtype")]
            public static object ParamType(RubyContext/*!*/ context, PgResult/*!*/ self, object paramNumber) {
                var data = self.CheckedData;
                int i = PgRuby.ToInt(context, paramNumber);
                if (i < 0 || i >= data.ParamTypes.Length) {
                    return ScriptingRuntimeHelpers.Int32ToObject(0);
                }
                return PgRuby.Integer((long)data.ParamTypes[i]);
            }

            [RubyMethod("cmd_status")]
            public static MutableString/*!*/ CmdStatus(PgResult/*!*/ self) {
                return self.Text(self.CheckedData.CmdStatus ?? "");
            }

            [RubyMethod("cmd_tuples")]
            [RubyMethod("cmdtuples")]
            public static object CmdTuples(PgResult/*!*/ self) {
                string s = self.CheckedData.CmdTuples;
                long n = 0;
                int i = 0;
                bool neg = false;
                if (i < s.Length && (s[i] == '-' || s[i] == '+')) {
                    neg = s[i] == '-';
                    i++;
                }
                for (; i < s.Length && s[i] >= '0' && s[i] <= '9'; i++) {
                    n = n * 10 + (s[i] - '0');
                }
                return PgRuby.Integer(neg ? -n : n);
            }

            [RubyMethod("oid_value")]
            public static object OidValue(PgResult/*!*/ self) {
                uint oid = self.CheckedData.OidValue;
                return oid == 0 ? null : PgRuby.Integer((long)oid);
            }

            #endregion

            #region values

            [RubyMethod("[]")]
            public static Hash/*!*/ GetTuple(RubyContext/*!*/ context, PgResult/*!*/ self, object index) {
                var data = self.CheckedData;
                int tupleNum = PgRuby.ToInt(context, index);
                self.InitFieldNames();
                if (tupleNum < 0 || tupleNum >= data.Rows.Count) {
                    throw RubyExceptions.CreateIndexError(String.Format("Index {0} is out of range", tupleNum));
                }
                return self.RowHash(tupleNum);
            }

            private Hash/*!*/ RowHash(int tupleNum) {
                InitFieldNames();
                var tuple = new Hash(Context);
                for (int field = 0; field < FieldNames.Length; field++) {
                    tuple[FieldNames[field]] = Value(tupleNum, field);
                }
                return tuple;
            }

            private RubyArray/*!*/ RowArray(int row, int nfields) {
                var values = new RubyArray(nfields);
                for (int field = 0; field < nfields; field++) {
                    values.Add(Value(row, field));
                }
                return values;
            }

            private static IronRuby.Builtins.Enumerator/*!*/ SizedEnumerator(PgResult/*!*/ self, string/*!*/ method) {
                return new IronRuby.Builtins.Enumerator(self, method) {
                    SizeSource = ScriptingRuntimeHelpers.Int32ToObject(self.CheckedData.Rows.Count), SizeOp = "self",
                };
            }

            [RubyMethod("each")]
            public static object Each(RubyContext/*!*/ context, BlockParam block, PgResult/*!*/ self) {
                if (block == null) {
                    return SizedEnumerator(self, "each");
                }
                var data = self.CheckedData;
                for (int i = 0; i < self.CheckedData.Rows.Count; i++) {
                    object blockResult;
                    if (block.Yield(self.RowHash(i), out blockResult)) {
                        return blockResult;
                    }
                }
                return self;
            }

            [RubyMethod("each_row")]
            public static object EachRow(RubyContext/*!*/ context, BlockParam block, PgResult/*!*/ self) {
                if (block == null) {
                    return SizedEnumerator(self, "each_row");
                }
                var data = self.CheckedData;
                int rows = data.Rows.Count;
                int nfields = data.Fields.Length;
                for (int row = 0; row < rows; row++) {
                    object blockResult;
                    if (block.Yield(self.RowArray(row, nfields), out blockResult)) {
                        return blockResult;
                    }
                }
                return null;
            }

            [RubyMethod("values")]
            public static RubyArray/*!*/ Values(PgResult/*!*/ self) {
                var data = self.CheckedData;
                int rows = data.Rows.Count;
                int nfields = data.Fields.Length;
                var results = new RubyArray(rows);
                for (int row = 0; row < rows; row++) {
                    results.Add(self.RowArray(row, nfields));
                }
                return results;
            }

            private RubyArray/*!*/ ColumnArray(int col) {
                var data = CheckedData;
                if (col >= data.Fields.Length) {
                    throw RubyExceptions.CreateIndexError(String.Format("no column {0} in result", col));
                }
                var results = new RubyArray(data.Rows.Count);
                for (int i = 0; i < data.Rows.Count; i++) {
                    results.Add(Value(i, col));
                }
                return results;
            }

            [RubyMethod("column_values")]
            public static RubyArray/*!*/ ColumnValues(RubyContext/*!*/ context, PgResult/*!*/ self, object index) {
                return self.ColumnArray(PgRuby.ToInt(context, index));
            }

            [RubyMethod("field_values")]
            public static RubyArray/*!*/ FieldValues(RubyContext/*!*/ context, PgResult/*!*/ self, object field) {
                var data = self.CheckedData;
                if (field is RubySymbol) {
                    field = MutableString.Create(((RubySymbol)field).ToString(), RubyEncoding.UTF8);
                }
                var str = PgRuby.StringValueCStr(context, field);
                int fnum = FNumber(data, self.NameToString(str));
                if (fnum < 0) {
                    throw RubyExceptions.CreateIndexError(String.Format("no such field '{0}' in result", str.ToString()));
                }
                return self.ColumnArray(fnum);
            }

            [RubyMethod("tuple_values")]
            public static RubyArray/*!*/ TupleValues(RubyContext/*!*/ context, PgResult/*!*/ self, object index) {
                var data = self.CheckedData;
                int tupleNum = PgRuby.ToInt(context, index);
                if (tupleNum < 0 || tupleNum >= data.Rows.Count) {
                    throw RubyExceptions.CreateIndexError(String.Format("Index {0} is out of range", tupleNum));
                }
                return self.RowArray(tupleNum, data.Fields.Length);
            }

            [RubyMethod("tuple")]
            public static PgTuple/*!*/ Tuple(RubyContext/*!*/ context, PgResult/*!*/ self, object index) {
                var data = self.CheckedData;
                int tupleNum = PgRuby.ToInt(context, index);
                if (tupleNum < 0 || tupleNum >= data.Rows.Count) {
                    throw RubyExceptions.CreateIndexError(String.Format("Index {0} is out of range", tupleNum));
                }
                self.EnsureInitForTuple();
                return PgTuple.Create(context, self, tupleNum);
            }

            [RubyMethod("fields")]
            public static RubyArray/*!*/ Fields(PgResult/*!*/ self) {
                self.CheckedData.ToString();
                self.InitFieldNames();
                return new RubyArray(self.FieldNames);
            }

            [RubyMethod("type_map=")]
            public static object SetTypeMap(RubyContext/*!*/ context, PgResult/*!*/ self, object typeMap) {
                PgCoder.CheckFrozen(self);
                var tm = PgTypeMap.Check(context, typeMap);
                self.TypeMap = tm.FitToResult(context, self);
                return self.TypeMap;
            }

            [RubyMethod("type_map")]
            public static object GetTypeMap(PgResult/*!*/ self) {
                return self.TypeMap;
            }

            [RubyMethod("field_name_type=")]
            public static object SetFieldNameType(RubyContext/*!*/ context, PgResult/*!*/ self, object sym) {
                PgCoder.CheckFrozen(self);
                if (self.FieldNames != null) {
                    throw RubyExceptions.CreateArgumentError("field names are already materialized");
                }
                self.Flags = (self.Flags & ~FieldNamesMask) | PgConnection.ParseFieldNameType(context, sym);
                return sym;
            }

            [RubyMethod("field_name_type")]
            public static RubySymbol/*!*/ GetFieldNameType(RubyContext/*!*/ context, PgResult/*!*/ self) {
                return PgConnection.FieldNameTypeSymbol(context, self.Flags);
            }

            #endregion

            #region streaming

            private object StreamAny(RubyContext/*!*/ context, BlockParam/*!*/ block, int mode) {
                var data = CheckedData;
                var connection = Connection as PgConnection;
                int nfields = data.Fields.Length;
                PgResult current = this;
                PgResult tupleOwner = null;
                while (true) {
                    int ntuples = current.Data.Rows.Count;
                    switch (current.Data.Status) {
                        case PgExecStatus.TuplesOk:
                        case PgExecStatus.CommandOk:
                            if (ntuples == 0) {
                                return this;
                            }
                            throw PgRuby.MakeError(context, "InvalidResultStatus", "PG::Result is not in single row mode", RubyEncoding.UTF8, connection);
                        case PgExecStatus.SingleTuple:
                        case PgExecStatus.TuplesChunk:
                            break;
                        default:
                            current.Check();
                            break;
                    }
                    int nfields2 = current.Data.Fields.Length;
                    if (nfields != nfields2) {
                        current.Data = null;
                        throw PgRuby.MakeError(context, "InvalidChangeOfResultFields",
                            String.Format("number of fields changed in single row mode from {0} to {1} - this is a sign for intersection with another query", nfields, nfields2),
                            RubyEncoding.UTF8, connection);
                    }
                    object blockResult;
                    if (mode == 2) {
                        // stream_each_tuple: tuples keep a result of their own
                        tupleOwner = new PgResult(context.GetClass(typeof(PgResult))) {
                            Data = current.Data, Connection = current.Connection, TypeMap = current.TypeMap,
                            Encoding = current.Encoding, Flags = current.Flags, FieldNames = FieldNames, FieldMap = FieldMap,
                        };
                        // The copy owns the rows now: an exception in the block leaves this result cleared.
                        current.Data = null;
                        for (int i = 0; i < ntuples; i++) {
                            if (block.Yield(PgTuple.Create(context, tupleOwner, i), out blockResult)) {
                                return blockResult;
                            }
                        }
                    } else {
                        for (int i = 0; i < ntuples; i++) {
                            object row = mode == 0 ? (object)current.RowHash(i) : current.RowArray(i, nfields);
                            if (block.Yield(row, out blockResult)) {
                                return blockResult;
                            }
                        }
                        current.Data = null;
                    }
                    if (connection == null || connection.Conn == null) {
                        throw PgRuby.MakeError(context, "ConnectionBad", "connection is closed", RubyEncoding.UTF8, connection);
                    }
                    var next = connection.Conn.GetResult();
                    connection.RunNotices(context);
                    if (next == null) {
                        throw PgRuby.MakeError(context, "NoResultError", "no result received - possibly an intersection with another query", RubyEncoding.UTF8, connection);
                    }
                    current.Data = next;
                    current.FieldNames = FieldNames;
                }
            }

            [RubyMethod("stream_each")]
            public static object StreamEach(RubyContext/*!*/ context, BlockParam block, PgResult/*!*/ self) {
                PgCoder.CheckFrozen(self);
                if (block == null) {
                    return new IronRuby.Builtins.Enumerator(self, "stream_each");
                }
                return self.StreamAny(context, block, 0);
            }

            [RubyMethod("stream_each_row")]
            public static object StreamEachRow(RubyContext/*!*/ context, BlockParam block, PgResult/*!*/ self) {
                PgCoder.CheckFrozen(self);
                if (block == null) {
                    return new IronRuby.Builtins.Enumerator(self, "stream_each_row");
                }
                return self.StreamAny(context, block, 1);
            }

            [RubyMethod("stream_each_tuple")]
            public static object StreamEachTuple(RubyContext/*!*/ context, BlockParam block, PgResult/*!*/ self) {
                self.EnsureInitForTuple();
                PgCoder.CheckFrozen(self);
                if (block == null) {
                    return new IronRuby.Builtins.Enumerator(self, "stream_each_tuple");
                }
                return self.StreamAny(context, block, 2);
            }

            #endregion
        }

        [RubyClass("Tuple")]
        public sealed class PgTuple : RubyObject, IMemorySized {
            private static readonly object Undef = new object();

            internal PgResult Result;
            internal PgTypeMap TypeMap;
            internal Hash FieldMap;
            internal int RowNum;
            internal int NumFields;
            internal object[] Values;          // null: the tuple is empty (allocated, not loaded)
            internal RubyArray FieldNames;     // only when column names repeat

            public PgTuple(RubyClass/*!*/ rubyClass)
                : base(rubyClass) {
            }

            protected override RubyObject/*!*/ CreateInstance() {
                return new PgTuple(ImmediateClass.NominalClass);
            }

            /// <summary>pg_tuple_memsize: the struct and its value slots.</summary>
            long IMemorySized.ExtraMemorySize {
                get { return 40 + 8 * (NumFields + 1); }
            }

            internal static PgTuple/*!*/ Create(RubyContext/*!*/ context, PgResult/*!*/ result, int rowNum) {
                var self = new PgTuple(context.GetClass(typeof(PgTuple)));
                self.Result = result;
                self.TypeMap = result.TypeMap;
                self.FieldMap = result.FieldMap;
                self.RowNum = rowNum;
                self.NumFields = result.FieldNames.Length;
                self.Values = new object[self.NumFields];
                for (int i = 0; i < self.NumFields; i++) {
                    self.Values[i] = Undef;
                }
                if (self.NumFields != result.FieldMap.Count) {
                    var keys = new RubyArray(result.FieldNames);
                    keys.Freeze();
                    self.FieldNames = keys;
                }
                return self;
            }

            private static PgTuple/*!*/ Get(PgTuple/*!*/ self) {
                if (self.Values == null) {
                    throw RubyExceptions.CreateTypeError("tuple is empty");
                }
                return self;
            }

            private object Materialize(int col) {
                object value = Values[col];
                if (value == Undef) {
                    Result.CheckedData.ToString();
                    value = TypeMap.TypecastResultValue(ImmediateClass.Context, Result, RowNum, col);
                    Values[col] = value;
                }
                return value;
            }

            private void Detach() {
                Result = null;
                TypeMap = null;
                RowNum = -1;
            }

            private void MaterializeAll() {
                for (int i = 0; i < NumFields; i++) {
                    Materialize(i);
                }
                Detach();
            }

            private bool TryIndex(RubyContext context, object key, out int fieldNum) {
                if (key is int || key is long || key is BigInteger) {
                    fieldNum = PgRuby.ToInt(context, key);
                    if (fieldNum < 0) {
                        fieldNum = NumFields + fieldNum;
                    }
                    return fieldNum >= 0 && fieldNum < NumFields;
                }
                object index;
                if (!FieldMap.TryGetValue(key, out index) || index == null) {
                    fieldNum = -1;
                    return false;
                }
                fieldNum = PgRuby.ToInt(context, index);
                return true;
            }

            [RubyMethod("fetch")]
            public static object Fetch(RubyContext/*!*/ context, BlockParam block, PgTuple/*!*/ self, object key, [Optional]object defaultValue) {
                Get(self);
                bool hasDefault = defaultValue != Missing.Value;
                if (block != null && hasDefault) {
                    context.ReportWarning("block supersedes default value argument");
                }
                int fieldNum;
                if (!self.TryIndex(context, key, out fieldNum)) {
                    if (block != null) {
                        object blockResult;
                        block.Yield(key, out blockResult);
                        return blockResult;
                    }
                    if (!hasDefault) {
                        if (key is int || key is long || key is BigInteger) {
                            throw RubyExceptions.CreateIndexError(String.Format("Index {0} is out of range", fieldNum));
                        }
                        var keyError = PgRuby.Constant(context, context.ObjectClass, "KeyError");
                        var exception = PgRuby.Call(context, keyError, "new", MutableString.CreateAscii("column not found")) as Exception;
                        throw exception ?? RubyExceptions.CreateIndexError("column not found");
                    }
                    return defaultValue;
                }
                return self.Materialize(fieldNum);
            }

            [RubyMethod("[]")]
            public static object GetItem(RubyContext/*!*/ context, PgTuple/*!*/ self, object key) {
                Get(self);
                int fieldNum;
                if (!self.TryIndex(context, key, out fieldNum)) {
                    return null;
                }
                return self.Materialize(fieldNum);
            }

            private IronRuby.Builtins.Enumerator SizedEnumerator(string method) {
                return new IronRuby.Builtins.Enumerator(this, method) { SizeSource = ScriptingRuntimeHelpers.Int32ToObject(NumFields), SizeOp = "self" };
            }

            [RubyMethod("each")]
            public static object Each(RubyContext/*!*/ context, BlockParam block, PgTuple/*!*/ self) {
                Get(self);
                if (block == null) {
                    return self.SizedEnumerator("each");
                }
                object blockResult;
                if (self.FieldNames == null) {
                    foreach (var entry in self.FieldMap) {
                        object value = self.Materialize(PgRuby.ToInt(context, entry.Value));
                        if (block.Yield(entry.Key, value, out blockResult)) {
                            return blockResult;
                        }
                    }
                } else {
                    for (int i = 0; i < self.NumFields; i++) {
                        object value = self.Materialize(i);
                        if (block.Yield(self.FieldNames[i], value, out blockResult)) {
                            return blockResult;
                        }
                    }
                }
                self.Detach();
                return self;
            }

            [RubyMethod("each_value")]
            public static object EachValue(RubyContext/*!*/ context, BlockParam block, PgTuple/*!*/ self) {
                Get(self);
                if (block == null) {
                    return self.SizedEnumerator("each_value");
                }
                for (int i = 0; i < self.NumFields; i++) {
                    object blockResult;
                    if (block.Yield(self.Materialize(i), out blockResult)) {
                        return blockResult;
                    }
                }
                self.Detach();
                return self;
            }

            [RubyMethod("values")]
            public static RubyArray/*!*/ GetValues(PgTuple/*!*/ self) {
                Get(self);
                self.MaterializeAll();
                return new RubyArray(self.Values);
            }

            [RubyMethod("length")]
            [RubyMethod("size")]
            public static int Length(PgTuple/*!*/ self) {
                return Get(self).NumFields;
            }

            [RubyMethod("index")]
            public static object Index(PgTuple/*!*/ self, object key) {
                Get(self);
                object value;
                return self.FieldMap.TryGetValue(key, out value) ? value : null;
            }

            [RubyMethod("field_map", RubyMethodAttributes.PrivateInstance)]
            public static Hash/*!*/ GetFieldMap(PgTuple/*!*/ self) {
                return Get(self).FieldMap;
            }

            [RubyMethod("field_names", RubyMethodAttributes.PrivateInstance)]
            public static object GetFieldNames(PgTuple/*!*/ self) {
                Get(self);
                return self.FieldNames != null ? (object)self.FieldNames : ScriptingRuntimeHelpers.False;
            }

            [RubyMethod("marshal_dump", RubyMethodAttributes.PrivateInstance)]
            public static RubyArray/*!*/ MarshalDump(RubyContext/*!*/ context, PgTuple/*!*/ self) {
                Get(self);
                self.MaterializeAll();
                object fieldNames = self.FieldNames != null ? (object)self.FieldNames : new RubyArray(self.FieldMap.Keys);
                var values = new RubyArray(self.Values);
                var a = new RubyArray(2);
                a.Add(fieldNames);
                a.Add(values);
                CopyInstanceVariables(context, self, a);   // rb_copy_generic_ivar: Marshal carries them on the array
                return a;
            }

            private static void CopyInstanceVariables(RubyContext/*!*/ context, object from, object to) {
                foreach (string name in context.GetInstanceVariableNames(from)) {
                    object value;
                    if (context.TryGetInstanceVariable(from, name, out value)) {
                        context.SetInstanceVariable(to, name, value);
                    }
                }
            }

            [RubyMethod("marshal_load", RubyMethodAttributes.PrivateInstance)]
            public static PgTuple/*!*/ MarshalLoad(RubyContext/*!*/ context, PgTuple/*!*/ self, object a) {
                PgCoder.CheckFrozen(self);
                if (self.Values != null) {
                    throw RubyExceptions.CreateTypeError("tuple is not empty");
                }
                var array = a as RubyArray;
                if (array == null) {
                    throw RubyExceptions.CreateTypeError(String.Format("wrong argument type {0} (expected Array)", PgRuby.TypeName(context, a)));
                }
                if (array.Count != 2) {
                    throw RubyExceptions.CreateTypeError("expected an array of 2 elements");
                }
                var fieldNames = array[0] as RubyArray;
                if (fieldNames == null) {
                    throw RubyExceptions.CreateTypeError(String.Format("wrong argument type {0} (expected Array)", PgRuby.TypeName(context, array[0])));
                }
                fieldNames.Freeze();
                var values = array[1] as RubyArray;
                if (values == null) {
                    throw RubyExceptions.CreateTypeError(String.Format("wrong argument type {0} (expected Array)", PgRuby.TypeName(context, array[1])));
                }
                int numFields = values.Count;
                if (fieldNames.Count != numFields) {
                    throw RubyExceptions.CreateTypeError("different number of fields and values");
                }
                var fieldMap = new Hash(context);
                for (int i = 0; i < numFields; i++) {
                    fieldMap[fieldNames[i]] = ScriptingRuntimeHelpers.Int32ToObject(i);
                }
                fieldMap.Freeze();
                self.Result = null;
                self.TypeMap = null;
                self.RowNum = -1;
                self.NumFields = numFields;
                self.FieldMap = fieldMap;
                self.Values = new object[numFields];
                for (int i = 0; i < numFields; i++) {
                    self.Values[i] = values[i];
                }
                if (numFields != fieldMap.Count) {
                    self.FieldNames = fieldNames;
                }
                CopyInstanceVariables(context, array, self);
                return self;
            }
        }
    }
}
