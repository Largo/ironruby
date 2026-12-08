/* ****************************************************************************
 *
 * Mysql2::Statement - statement.c of the mysql2 gem: server-side prepared statements
 * over the binary protocol (COM_STMT_PREPARE, COM_STMT_EXECUTE, and COM_STMT_FETCH on a
 * read-only cursor when the result is streamed).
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

        [RubyClass("Statement")]
        public sealed class Statement : RubyObject {
            private readonly Client/*!*/ _client;
            private readonly int _generation;
            private uint _id;
            private bool _valid;              // stmt_wrapper->stmt != NULL
            private bool _closed;
            private int _paramCount;
            private FieldDefinition[] _fields;
            private ulong _affectedRows = ulong.MaxValue;
            private ulong _insertId;
            private int _errno;
            private string _error = "";
            private string _sqlState = "00000";
            private Result _cursorResult;     // the streamed result reading through the cursor

            private const byte CursorTypeReadOnly = 1;
            private const int FetchBatch = 256;

            // Statement.new and .allocate: "allocator undefined for Mysql2::Statement".
            private Statement(RubyContext/*!*/ context, Client/*!*/ client)
                : base(context.GetClass(typeof(Statement))) {
                _client = client;
                _generation = client._statementGeneration;
            }

            private RubyContext/*!*/ Context {
                get { return ImmediateClass.Context; }
            }

            internal bool IsClosed { get { return _closed; } }

            #region Errors

            private void SetError(MysqlError/*!*/ e) {
                _errno = e.Number;
                _error = e.Message;
                _sqlState = e.SqlState;
            }

            /// <summary>rb_raise_mysql2_stmt_error: message and sql_state in the connection's encoding.</summary>
            private Exception/*!*/ StmtError() {
                RubyEncoding encoding = _client.ConnectionEncoding;
                var message = Tagged(MessageBytes(_error), encoding);
                var sqlState = Tagged(Encoding.ASCII.GetBytes(_sqlState), encoding);
                RubyEncoding defaultInternal = Context.DefaultInternalEncoding;
                if (defaultInternal != null) {
                    message = ExportTo(Context, message, defaultInternal);
                    sqlState = ExportTo(Context, sqlState, defaultInternal);
                }
                return MakeError(Context, message, _client._serverVersion, _errno, sqlState);
            }

            private Exception/*!*/ Raise(MysqlError/*!*/ e) {
                SetError(e);
                _client.SetError(e);
                return StmtError();
            }

            /// <summary>GET_STATEMENT.</summary>
            private void Check() {
                if (!_valid) {
                    throw MakeError(Context, "Invalid statement handle");
                }
                if (_closed) {
                    throw MakeError(Context, "Statement handle already closed");
                }
            }

            /// <summary>A statement prepared before a reconnect no longer exists on the server (libmysqlclient detaches it).</summary>
            private void CheckConnection() {
                if (_generation != _client._statementGeneration || !_client.IsConnected) {
                    throw MysqlError.Client(ClientError.ServerLost, true);
                }
            }

            #endregion

            #region Prepare

            internal static Statement/*!*/ Create(RubyContext/*!*/ context, Client/*!*/ client, object sql) {
                var sqlString = sql as MutableString;
                if (sqlString == null) {
                    throw CheckTypeError(context, sql, "String");
                }
                var statement = new Statement(context, client);
                byte[] bytes = ExportTo(context, sqlString, client.ConnectionEncoding).ToByteArray();
                try {
                    statement.Prepare(bytes);
                } catch (MysqlError e) {
                    throw statement.Raise(e);
                }
                return statement;
            }

            private void Prepare(byte[]/*!*/ sql) {
                _client.StartCommand(new PacketWriter().Write(Command.StmtPrepare).Write(sql));
                var wire = _client._wire;
                byte[] response = wire.Receive();
                var r = new PacketReader(response);
                r.ReadByte(); // 0x00
                _id = r.ReadUInt32();
                int columns = r.ReadUInt16();
                int parameters = r.ReadUInt16();
                if (r.Remaining >= 3) {
                    r.ReadByte();
                    _client._warningCount = r.ReadUInt16();
                }
                _paramCount = parameters;
                for (int i = 0; i < parameters; i++) {
                    wire.Receive();
                }
                if (parameters > 0 && !wire.DeprecateEof) {
                    wire.Receive();
                }
                var fields = new FieldDefinition[columns];
                for (int i = 0; i < columns; i++) {
                    fields[i] = FieldDefinition.Parse(wire.Receive());
                }
                if (columns > 0 && !wire.DeprecateEof) {
                    wire.Receive();
                }
                _fields = fields;
                _valid = true;
            }

            #endregion

            #region Execute

            /// <summary>The value of one bound parameter, as mysql2 fills in its MYSQL_BIND.</summary>
            private void BindParameter(object value, Sites/*!*/ sites, List<byte>/*!*/ types, PacketWriter/*!*/ values, out bool isNull) {
                isNull = false;
                RubyEncoding connectionEncoding = _client.ConnectionEncoding;
                if (value == null) {
                    types.Add(ColumnType.Null);
                    types.Add(0);
                    isNull = true;
                    return;
                }
                if (value is int) {
                    types.Add(ColumnType.LongLong);
                    types.Add(0);
                    values.WriteUInt64((ulong)(long)(int)value);
                    return;
                }
                if (value is long) {
                    types.Add(ColumnType.LongLong);
                    types.Add(0);
                    values.WriteUInt64((ulong)(long)value);
                    return;
                }
                if (value is BigInteger) {
                    var big = (BigInteger)value;
                    if (big >= long.MinValue && big <= long.MaxValue) {
                        types.Add(ColumnType.LongLong);
                        types.Add(0);
                        values.WriteUInt64((ulong)(long)big);
                    } else {
                        // larger than a LONG_LONG: sent as a string
                        types.Add(ColumnType.NewDecimal);
                        types.Add(0);
                        values.WriteLengthEncodedBytes(Encoding.ASCII.GetBytes(big.ToString(CultureInfo.InvariantCulture)));
                    }
                    return;
                }
                if (value is double) {
                    types.Add(ColumnType.Double);
                    types.Add(0);
                    values.WriteUInt64((ulong)BitConverter.DoubleToInt64Bits((double)value));
                    return;
                }
                var str = value as MutableString;
                if (str != null) {
                    types.Add(ColumnType.String);
                    types.Add(0);
                    values.WriteLengthEncodedBytes(ExportTo(Context, str, connectionEncoding).ToByteArray());
                    return;
                }
                if (value is bool) {
                    types.Add(ColumnType.Tiny);
                    types.Add(0);
                    values.Write((byte)((bool)value ? 1 : 0));
                    return;
                }

                object cls = Context.GetClassOf(value);
                if (cls == sites.TimeClass || cls == sites.DateTimeClass) {
                    uint usec;
                    if (cls == sites.TimeClass) {
                        usec = (uint)ToInt(Context, sites.Call(value, "usec"));
                    } else {
                        usec = (uint)(ToDouble(Context, sites.Call(value, "sec_fraction")) * 1000000);
                    }
                    int second = ToInt(Context, sites.Call(value, "sec"));
                    int minute = ToInt(Context, sites.Call(value, "min"));
                    int hour = ToInt(Context, sites.Call(value, "hour"));
                    int day = ToInt(Context, sites.Call(value, "day"));
                    int month = ToInt(Context, sites.Call(value, "month"));
                    int year = ToInt(Context, sites.Call(value, "year"));
                    types.Add(ColumnType.DateTime);
                    types.Add(0);
                    values.Write(11).WriteUInt16(year).Write((byte)month).Write((byte)day)
                        .Write((byte)hour).Write((byte)minute).Write((byte)second).WriteUInt32(usec);
                    return;
                }
                if (cls == sites.DateClass) {
                    int day = ToInt(Context, sites.Call(value, "day"));
                    int month = ToInt(Context, sites.Call(value, "month"));
                    int year = ToInt(Context, sites.Call(value, "year"));
                    types.Add(ColumnType.Date);
                    types.Add(0);
                    values.Write(4).WriteUInt16(year).Write((byte)month).Write((byte)day);
                    return;
                }
                object bigDecimal;
                if (Context.ObjectClass.TryGetConstant(null, "BigDecimal", out bigDecimal) && cls == bigDecimal) {
                    var text = (MutableString)sites.Call(value, "to_s");
                    types.Add(ColumnType.NewDecimal);
                    types.Add(0);
                    values.WriteLengthEncodedBytes(ExportTo(Context, text, connectionEncoding).ToByteArray());
                    return;
                }
                // Any other object: mysql2 leaves the MYSQL_BIND zeroed, a buffer of nothing, which
                // the client library sends as NULL.
                types.Add(ColumnType.Null);
                types.Add(0);
                isNull = true;
            }

            private PacketWriter/*!*/ ExecutePayload(object[]/*!*/ args, int count, bool cursor) {
                var sites = Sites.Get(Context);
                var wire = _client._wire;
                var payload = new PacketWriter().Write(Command.StmtExecute).WriteUInt32(_id);

                // PARAMETER_COUNT_AVAILABLE, except on the MySQL servers where sending it is broken
                // (8.0.23 - 8.0.25); what MySqlConnector does.
                long version = _client._serverVersion;
                bool sendCount = wire.QueryAttributes && !(version >= 80023 && version <= 80025);
                payload.Write((byte)((cursor ? CursorTypeReadOnly : 0) | (sendCount ? 0x08 : 0)));
                payload.WriteUInt32(1);

                if (sendCount || (wire.QueryAttributes && count > 0)) {
                    payload.WriteLengthEncodedInteger((ulong)count);
                }
                if (count > 0) {
                    var nullBitmap = new byte[(count + 7) / 8];
                    var types = new List<byte>(count * 2);
                    var values = new PacketWriter();
                    for (int i = 0; i < count; i++) {
                        bool isNull;
                        BindParameter(args[i], sites, types, values, out isNull);
                        if (isNull) {
                            nullBitmap[i / 8] |= (byte)(1 << (i % 8));
                        }
                    }
                    payload.Write(nullBitmap);
                    payload.Write(1); // new_params_bound_flag
                    for (int i = 0; i < count; i++) {
                        payload.Write(types[i * 2]).Write(types[i * 2 + 1]);
                        if (wire.QueryAttributes) {
                            payload.Write(0); // no name
                        }
                    }
                    var bytes = values.ToMemory().ToArray();
                    payload.Write(bytes);
                }
                return payload;
            }

            [RubyMethod("_execute")]
            public static object Execute(RubyContext/*!*/ context, Statement/*!*/ self, params object[]/*!*/ args) {
                self.Check();
                var client = self._client;

                // rb_scan_args(argc, argv, "*:"): a trailing Hash is the options.
                Hash opts = null;
                int count = args.Length;
                if (count > 0 && args[count - 1] is Hash) {
                    opts = (Hash)args[count - 1];
                    count--;
                }
                if (count != self._paramCount) {
                    throw MakeError(context, String.Format("Bind parameter count ({0}) doesn't match number of arguments ({1})", self._paramCount, count));
                }

                object queryOptions;
                context.TryGetInstanceVariable(client, "@query_options", out queryOptions);
                if (!(queryOptions is Hash)) {
                    throw CheckTypeError(context, queryOptions, "Hash");
                }
                var current = new Hash((Hash)queryOptions);
                if (opts != null) {
                    Sites.Get(context).Call(current, "merge!", opts);
                }
                object stream;
                current.TryGetValue(context.CreateAsciiSymbol("stream"), out stream);
                bool streaming = stream is bool && (bool)stream;

                Result result;
                try {
                    self.CheckConnection();
                    var payload = self.ExecutePayload(args, count, streaming);
                    if (self._cursorResult != null) {
                        // a new execute closes the previous cursor
                        self._cursorResult.CursorDone = true;
                        self._cursorResult = null;
                    }
                    client.StartCommand(payload);
                    self._errno = 0;
                    self._error = "";
                    self._sqlState = "00000";
                    result = self.ReadExecuteResponse(context, current, streaming);
                } catch (MysqlError e) {
                    throw self.Raise(e);
                }
                if (result == null) {
                    return null;
                }
                if (!streaming) {
                    // cache the whole result
                    Result.Each(context, null, result, Missing.Value);
                }
                return result;
            }

            private Result ReadExecuteResponse(RubyContext/*!*/ context, Hash/*!*/ options, bool streaming) {
                var client = _client;
                var wire = client._wire;
                byte[] first = wire.Receive();
                if (first.Length > 0 && first[0] == 0x00) {
                    var ok = OkPacket.Parse(first, wire.SessionTrack);
                    client.ApplyOk(ok);
                    _affectedRows = ok.AffectedRows;
                    _insertId = ok.InsertId;
                    client._status = Client.Status.Ready;
                    return null;
                }
                var reader = new PacketReader(first);
                int columnCount = checked((int)reader.ReadLengthEncodedInteger());
                bool metadataFollows = true;
                if (wire.CacheMetadata && !reader.AtEnd) {
                    metadataFollows = reader.ReadByte() != 0;
                }
                FieldDefinition[] fields;
                if (metadataFollows) {
                    fields = new FieldDefinition[columnCount];
                    for (int i = 0; i < columnCount; i++) {
                        fields[i] = FieldDefinition.Parse(wire.Receive());
                    }
                    _fields = fields;
                } else {
                    fields = _fields;
                }
                bool cursorOpen = false;
                byte[] firstRow = null;
                if (!wire.DeprecateEof) {
                    // the metadata ends with an EOF packet
                    client.ApplyEndOfRows(wire.Receive());
                    cursorOpen = (client._serverStatus & StatusFlags.CursorExists) != 0;
                } else if (streaming) {
                    // With a cursor the server ends the metadata with an OK packet carrying
                    // SERVER_STATUS_CURSOR_EXISTS even under CLIENT_DEPRECATE_EOF.  A statement it
                    // cannot open one for (a CALL) sends its rows straight away instead.
                    byte[] next = wire.Receive();
                    if (client.IsEndOfRows(next)) {
                        client.ApplyEndOfRows(next);
                        cursorOpen = (client._serverStatus & StatusFlags.CursorExists) != 0;
                    } else {
                        firstRow = next;
                    }
                }
                client._affectedRows = ulong.MaxValue;

                if (streaming) {
                    var result = new Result(context, client, this, fields, null, options, true, true);
                    if (cursorOpen) {
                        client._status = Client.Status.Ready;
                        result.CursorDone = false;
                    } else {
                        // no cursor: the rows came with the response and are read now
                        client._status = Client.Status.GetResult;
                        if (firstRow != null) {
                            result.CursorRows.Enqueue(firstRow);
                        }
                        byte[] row;
                        while ((row = client.ReadRow()) != null) {
                            result.CursorRows.Enqueue(row);
                        }
                        result.CursorDone = true;
                    }
                    _cursorResult = result;
                    _affectedRows = ulong.MaxValue; // mysql_stmt_affected_rows knows nothing of a cursor's rows
                    client.SetServerFlags(context, result);
                    return result;
                }

                client._status = Client.Status.GetResult;
                var rows = client.StoreRows();
                _affectedRows = (ulong)rows.Count;
                var stored = new Result(context, client, this, fields, rows, options, false, true);
                client.SetServerFlags(context, stored);
                return stored;
            }

            /// <summary>The next row of a streamed result: COM_STMT_FETCH in batches from the server-side cursor.</summary>
            internal byte[] FetchCursorRow(Result/*!*/ result) {
                var queue = result.CursorRows;
                if (queue.Count > 0) {
                    return queue.Dequeue();
                }
                if (result.CursorDone || _closed || _cursorResult != result) {
                    return null;
                }
                CheckConnection();
                var payload = new PacketWriter().Write(Command.StmtFetch).WriteUInt32(_id).WriteUInt32(FetchBatch);
                _client.StartCommand(payload);
                var wire = _client._wire;
                while (true) {
                    byte[] row = wire.Receive();
                    if (_client.IsEndOfRows(row)) {
                        _client.ApplyEndOfRows(row);
                        if ((_client._serverStatus & StatusFlags.LastRowSent) != 0) {
                            result.CursorDone = true;
                        }
                        break;
                    }
                    queue.Enqueue(row);
                }
                return queue.Count > 0 ? queue.Dequeue() : null;
            }

            #endregion

            #region Information

            [RubyMethod("param_count")]
            public static int ParamCount(Statement/*!*/ self) {
                self.Check();
                return self._paramCount;
            }

            [RubyMethod("field_count")]
            public static int FieldCount(Statement/*!*/ self) {
                self.Check();
                return self._fields.Length;
            }

            [RubyMethod("fields")]
            public static RubyArray Fields(RubyContext/*!*/ context, Statement/*!*/ self) {
                self.Check();
                if (self._fields.Length == 0) {
                    return null;
                }
                RubyEncoding encoding = self._client.ConnectionEncoding;
                RubyEncoding defaultInternal = context.DefaultInternalEncoding;
                var list = new RubyArray(self._fields.Length);
                foreach (var field in self._fields) {
                    var name = MutableString.CreateBinary(field.Name, encoding);
                    if (defaultInternal != null) {
                        name = ExportTo(context, name, defaultInternal);
                    }
                    list.Add(name);
                }
                return list;
            }

            [RubyMethod("last_id")]
            public static object LastId(Statement/*!*/ self) {
                self.Check();
                return Protocols.Normalize(self._insertId);
            }

            [RubyMethod("affected_rows")]
            public static object AffectedRows(Statement/*!*/ self) {
                self.Check();
                if (self._affectedRows == ulong.MaxValue) {
                    throw self.StmtError();
                }
                return Protocols.Normalize(self._affectedRows);
            }

            #endregion

            #region Closing

            [RubyMethod("close")]
            public static object Close(Statement/*!*/ self) {
                if (!self._closed) {
                    self._closed = true;
                    if (self._valid) {
                        self._valid = false;
                        self.SendClose();
                    }
                }
                return null;
            }

            /// <summary>mysql_stmt_close: COM_STMT_CLOSE, which the server does not answer.</summary>
            private void SendClose() {
                var client = _client;
                if (_generation != client._statementGeneration || !client.IsConnected) {
                    return;
                }
                if (_cursorResult != null) {
                    _cursorResult.CursorDone = true;
                    _cursorResult = null;
                }
                try {
                    // A pending unbuffered result is flushed first, as mysql_stmt_close does.
                    if (client._status == Client.Status.UseResult) {
                        client.FlushUseResult();
                    }
                    if (client._status != Client.Status.Ready || (client._serverStatus & StatusFlags.MoreResultsExist) != 0) {
                        return;
                    }
                    var payload = new PacketWriter().Write(Command.StmtClose).WriteUInt32(_id);
                    client._wire.Send(payload);
                } catch (MysqlError) {
                }
            }

            [RubyMethod("closed?")]
            public static bool IsClosedQuery(Statement/*!*/ self) {
                return self._closed;
            }

            #endregion
        }
    }
}
