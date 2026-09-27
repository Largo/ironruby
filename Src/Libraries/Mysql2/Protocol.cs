/* ****************************************************************************
 *
 * The MySQL client/server protocol as the mysql2 gem sees it through libmysqlclient:
 * packets, column definitions, OK/EOF packets and the bridge onto MySqlConnector.
 *
 * MySqlConnector (the MIT ADO.NET driver) is used for what is hard to get right and has
 * nothing to do with mysql2's semantics: opening the socket or pipe, TLS, the handshake,
 * every authentication plugin, compression and packet framing.  Its ADO.NET layer
 * (MySqlCommand, MySqlDataReader) is not used, because it hides exactly what mysql2
 * exposes: every statement of a multi-statement query as its own result, the OK packet's
 * info string, warning count and server status flags, session-state tracking, the column
 * definitions byte for byte (Result#field_types prints their lengths), the text protocol
 * value of every column (cast: false hands those out unconverted) and the binary protocol
 * of prepared statements, including server-side cursors.  So the commands themselves -
 * COM_QUERY, COM_STMT_PREPARE/EXECUTE/FETCH/CLOSE, COM_SET_OPTION, COM_INIT_DB, COM_PING -
 * are written and their responses parsed here, the way libmysqlclient does it, and sent
 * over the session MySqlConnector opened.
 *
 * MySqlConnector has no public API for that, so Connector below binds a handful of its
 * internal members (MySqlConnection.Session, ServerSession.SendAsync/ReceiveReplyAsync, the
 * negotiated capabilities) once, through compiled expression trees.  The package version is
 * pinned in IronRuby.Libraries.csproj; if a new version renames any of them, the first
 * Mysql2::Client.new says so plainly instead of misbehaving.
 *
 * This source code is subject to terms and conditions of the Apache License,
 * Version 2.0. A copy of the license can be found in the License.html file at
 * the root of this distribution.
 *
 * ***************************************************************************/

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq.Expressions;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace IronRuby.StandardLibrary.Mysql2 {

    #region Constants

    /// <summary>enum_field_types</summary>
    internal static class ColumnType {
        public const byte Decimal = 0, Tiny = 1, Short = 2, Long = 3, Float = 4, Double = 5, Null = 6, Timestamp = 7,
            LongLong = 8, Int24 = 9, Date = 10, Time = 11, DateTime = 12, Year = 13, NewDate = 14, VarChar = 15,
            Bit = 16, Timestamp2 = 17, DateTime2 = 18, Time2 = 19, TypedArray = 20, Vector = 242, Json = 245,
            NewDecimal = 246, Enum = 247, Set = 248, TinyBlob = 249, MediumBlob = 250, LongBlob = 251, Blob = 252,
            VarString = 253, String = 254, Geometry = 255;
    }

    /// <summary>Column definition flags (mysql_com.h).</summary>
    internal static class FieldFlags {
        public const int NotNull = 1, PrimaryKey = 2, UniqueKey = 4, MultipleKey = 8, Blob = 16, Unsigned = 32,
            Zerofill = 64, Binary = 128, Enum = 256, AutoIncrement = 512, Timestamp = 1024, Set = 2048;
    }

    /// <summary>SERVER_STATUS_* and SERVER_QUERY_* (mysql_com.h).</summary>
    internal static class StatusFlags {
        public const int InTransaction = 0x0001, AutoCommit = 0x0002, MoreResultsExist = 0x0008,
            NoGoodIndexUsed = 0x0010, NoIndexUsed = 0x0020, CursorExists = 0x0040, LastRowSent = 0x0080,
            NoBackslashEscapes = 0x0200, QueryWasSlow = 0x0800, SessionStateChanged = 0x4000;
    }

    /// <summary>The CLIENT_* capability flags, as mysql2 exposes them on Mysql2::Client.</summary>
    internal static class ClientFlag {
        public const long LongPassword = 1, FoundRows = 2, LongFlag = 4, ConnectWithDb = 8, NoSchema = 16,
            Compress = 32, Odbc = 64, LocalFiles = 128, IgnoreSpace = 256, Protocol41 = 512, Interactive = 1024,
            Ssl = 2048, IgnoreSigpipe = 4096, Transactions = 8192, Reserved = 16384, SecureConnection = 32768,
            MultiStatements = 1L << 16, MultiResults = 1L << 17, PsMultiResults = 1L << 18, PluginAuth = 1L << 19,
            ConnectAttrs = 1L << 20, PluginAuthLenencClientData = 1L << 21, CanHandleExpiredPasswords = 1L << 22,
            SessionTrack = 1L << 23, DeprecateEof = 1L << 24, SslVerifyServerCert = 1L << 30,
            RememberOptions = 1L << 31;
    }

    /// <summary>Command bytes.</summary>
    internal static class Command {
        public const byte Quit = 0x01, InitDb = 0x02, Query = 0x03, Ping = 0x0E, StmtPrepare = 0x16,
            StmtExecute = 0x17, StmtSendLongData = 0x18, StmtClose = 0x19, StmtReset = 0x1A, SetOption = 0x1B,
            StmtFetch = 0x1C;
    }

    /// <summary>
    /// The CR_* client errors used here.  The messages are MariaDB Connector/C 3.4's - the
    /// client library Debian and Ubuntu build mysql2 against - which drop libmysqlclient's
    /// "MySQL" ("Lost connection to server during query").
    /// </summary>
    internal static class ClientError {
        public const int UnknownError = 2000, ConnectionError = 2002, ConnHostError = 2003, UnknownHost = 2005,
            ServerGoneError = 2006, ServerLost = 2013, CommandsOutOfSync = 2014, MalformedPacket = 2027,
            NoPreparedStatement = 2030, NoData = 2051;

        public static string/*!*/ Message(int code) {
            switch (code) {
                case ServerGoneError: return "Server has gone away";
                case ServerLost: return "Lost connection to server during query";
                case CommandsOutOfSync: return "Commands out of sync; you can't run this command now";
                case MalformedPacket: return "Malformed packet";
                default: return "Unknown error";
            }
        }
    }

    #endregion

    #region Packets

    /// <summary>A cursor over one payload, reading the protocol's integer and string encodings.</summary>
    internal struct PacketReader {
        private readonly byte[]/*!*/ _data;
        private readonly int _end;
        private int _pos;

        public PacketReader(byte[]/*!*/ data)
            : this(data, 0, data.Length) {
        }

        public PacketReader(byte[]/*!*/ data, int offset, int count) {
            _data = data;
            _pos = offset;
            _end = offset + count;
        }

        public byte[]/*!*/ Data { get { return _data; } }
        public int Position { get { return _pos; } set { _pos = value; } }
        public int Remaining { get { return _end - _pos; } }
        public bool AtEnd { get { return _pos >= _end; } }

        private void Need(int count) {
            if (_pos + count > _end) {
                throw new MalformedPacketException();
            }
        }

        public byte ReadByte() {
            Need(1);
            return _data[_pos++];
        }

        public byte PeekByte() {
            Need(1);
            return _data[_pos];
        }

        public ushort ReadUInt16() {
            Need(2);
            ushort v = (ushort)(_data[_pos] | (_data[_pos + 1] << 8));
            _pos += 2;
            return v;
        }

        public uint ReadUInt24() {
            Need(3);
            uint v = (uint)(_data[_pos] | (_data[_pos + 1] << 8) | (_data[_pos + 2] << 16));
            _pos += 3;
            return v;
        }

        public uint ReadUInt32() {
            Need(4);
            uint v = (uint)(_data[_pos] | (_data[_pos + 1] << 8) | (_data[_pos + 2] << 16) | (_data[_pos + 3] << 24));
            _pos += 4;
            return v;
        }

        public ulong ReadUInt64() {
            ulong lo = ReadUInt32();
            ulong hi = ReadUInt32();
            return lo | (hi << 32);
        }

        /// <summary>A length-encoded integer; <c>null</c> for the NULL marker 0xFB.</summary>
        public ulong? ReadLengthEncodedIntegerOrNull() {
            byte b = ReadByte();
            switch (b) {
                case 0xFB: return null;
                case 0xFC: return ReadUInt16();
                case 0xFD: return ReadUInt24();
                case 0xFE: return ReadUInt64();
                default: return b;
            }
        }

        public ulong ReadLengthEncodedInteger() {
            return ReadLengthEncodedIntegerOrNull() ?? 0;
        }

        public byte[]/*!*/ ReadBytes(int count) {
            Need(count);
            var result = new byte[count];
            Buffer.BlockCopy(_data, _pos, result, 0, count);
            _pos += count;
            return result;
        }

        public void Skip(int count) {
            Need(count);
            _pos += count;
        }

        /// <summary>Position and length of a length-encoded string, which is skipped.  Length -1 is NULL.</summary>
        public void ReadLengthEncodedSlice(out int offset, out int length) {
            ulong? len = ReadLengthEncodedIntegerOrNull();
            if (len == null) {
                offset = _pos;
                length = -1;
                return;
            }
            if (len.Value > (ulong)(_end - _pos)) {
                throw new MalformedPacketException();
            }
            offset = _pos;
            length = (int)len.Value;
            _pos += length;
        }

        public byte[] ReadLengthEncodedBytes() {
            int offset, length;
            ReadLengthEncodedSlice(out offset, out length);
            if (length < 0) {
                return null;
            }
            var result = new byte[length];
            Buffer.BlockCopy(_data, offset, result, 0, length);
            return result;
        }

        public byte[]/*!*/ ReadRestBytes() {
            return ReadBytes(_end - _pos);
        }
    }

    /// <summary>CR_MALFORMED_PACKET: a payload shorter than its own contents say.</summary>
    internal sealed class MalformedPacketException : MysqlError {
        public MalformedPacketException() : base(ClientError.MalformedPacket, "HY000", "Malformed packet", false) { }
    }

    /// <summary>Builds one payload.</summary>
    internal sealed class PacketWriter {
        private byte[]/*!*/ _buffer = new byte[64];
        private int _length;

        public int Length { get { return _length; } }

        private void Grow(int count) {
            if (_length + count > _buffer.Length) {
                Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _length + count));
            }
        }

        public PacketWriter Write(byte value) {
            Grow(1);
            _buffer[_length++] = value;
            return this;
        }

        public PacketWriter WriteUInt16(int value) {
            Grow(2);
            _buffer[_length++] = (byte)value;
            _buffer[_length++] = (byte)(value >> 8);
            return this;
        }

        public PacketWriter WriteUInt32(uint value) {
            Grow(4);
            _buffer[_length++] = (byte)value;
            _buffer[_length++] = (byte)(value >> 8);
            _buffer[_length++] = (byte)(value >> 16);
            _buffer[_length++] = (byte)(value >> 24);
            return this;
        }

        public PacketWriter WriteUInt64(ulong value) {
            WriteUInt32((uint)value);
            return WriteUInt32((uint)(value >> 32));
        }

        public PacketWriter Write(byte[]/*!*/ bytes) {
            return Write(bytes, 0, bytes.Length);
        }

        public PacketWriter Write(byte[]/*!*/ bytes, int offset, int count) {
            Grow(count);
            Buffer.BlockCopy(bytes, offset, _buffer, _length, count);
            _length += count;
            return this;
        }

        public PacketWriter WriteLengthEncodedInteger(ulong value) {
            if (value < 251) {
                return Write((byte)value);
            } else if (value < 0x10000) {
                Write(0xFC);
                return WriteUInt16((int)value);
            } else if (value < 0x1000000) {
                Write(0xFD);
                Write((byte)value).Write((byte)(value >> 8));
                return Write((byte)(value >> 16));
            } else {
                Write(0xFE);
                return WriteUInt64(value);
            }
        }

        public PacketWriter WriteLengthEncodedBytes(byte[]/*!*/ bytes) {
            WriteLengthEncodedInteger((ulong)bytes.Length);
            return Write(bytes);
        }

        public ReadOnlyMemory<byte> ToMemory() {
            return new ReadOnlyMemory<byte>(_buffer, 0, _length);
        }
    }

    /// <summary>
    /// A column definition (MYSQL_FIELD).  Every name is kept as the bytes the server sent,
    /// in character_set_results; nothing is decoded until mysql2 would.
    /// </summary>
    internal sealed class FieldDefinition {
        public byte[] Catalog, Schema, Table, OrgTable, Name, OrgName;
        public int CharsetNr;
        public long Length;
        public byte Type;
        public int Flags;
        public int Decimals;

        /// <summary>The Ruby encoding this column's strings get, once looked up (Result.FieldString).</summary>
        public object StringEncoding;

        public static FieldDefinition/*!*/ Parse(byte[]/*!*/ payload) {
            var r = new PacketReader(payload);
            var f = new FieldDefinition();
            f.Catalog = r.ReadLengthEncodedBytes();
            f.Schema = r.ReadLengthEncodedBytes();
            f.Table = r.ReadLengthEncodedBytes();
            f.OrgTable = r.ReadLengthEncodedBytes();
            f.Name = r.ReadLengthEncodedBytes() ?? new byte[0];
            f.OrgName = r.ReadLengthEncodedBytes();
            r.ReadLengthEncodedInteger(); // length of the fixed fields, 0x0c
            f.CharsetNr = r.ReadUInt16();
            f.Length = r.ReadUInt32();
            f.Type = r.ReadByte();
            f.Flags = r.ReadUInt16();
            f.Decimals = r.ReadByte();
            return f;
        }

        public bool IsUnsigned { get { return (Flags & FieldFlags.Unsigned) != 0; } }
    }

    /// <summary>What an OK packet (or the OK that ends a result set) tells the client.</summary>
    internal sealed class OkPacket {
        public ulong AffectedRows;
        public ulong InsertId;
        public int ServerStatus;
        public int WarningCount;
        public byte[] Info;
        public List<KeyValuePair<int, byte[]>> SessionState;

        /// <param name="isEof">An old-style EOF packet (0xFE, warnings, status) rather than an OK.</param>
        public static OkPacket/*!*/ Parse(byte[]/*!*/ payload, bool sessionTrack) {
            var r = new PacketReader(payload);
            r.ReadByte(); // 0x00 or 0xFE
            var ok = new OkPacket();
            ok.AffectedRows = r.ReadLengthEncodedInteger();
            ok.InsertId = r.ReadLengthEncodedInteger();
            ok.ServerStatus = r.ReadUInt16();
            ok.WarningCount = r.ReadUInt16();
            if (sessionTrack) {
                if (!r.AtEnd) {
                    byte[] info = r.ReadLengthEncodedBytes();
                    ok.Info = (info != null && info.Length > 0) ? info : null;
                    if ((ok.ServerStatus & StatusFlags.SessionStateChanged) != 0 && !r.AtEnd) {
                        byte[] state = r.ReadLengthEncodedBytes();
                        if (state != null) {
                            ok.SessionState = ParseSessionState(state);
                        }
                    }
                }
            } else if (!r.AtEnd) {
                ok.Info = r.ReadRestBytes();
                if (ok.Info.Length == 0) {
                    ok.Info = null;
                }
            }
            return ok;
        }

        public static OkPacket/*!*/ ParseEof(byte[]/*!*/ payload) {
            var r = new PacketReader(payload);
            r.ReadByte();
            var ok = new OkPacket();
            if (r.Remaining >= 4) {
                ok.WarningCount = r.ReadUInt16();
                ok.ServerStatus = r.ReadUInt16();
            }
            return ok;
        }

        /// <summary>
        /// The session state change block, as libmysqlclient keeps it for
        /// mysql_session_track_get_first/next: SESSION_TRACK_SYSTEM_VARIABLES answers the
        /// name and then the value, SESSION_TRACK_SCHEMA the schema, SESSION_TRACK_STATE_CHANGE
        /// "1", GTIDS the GTID string, the transaction ones their string.
        /// </summary>
        private static List<KeyValuePair<int, byte[]>>/*!*/ ParseSessionState(byte[]/*!*/ data) {
            var result = new List<KeyValuePair<int, byte[]>>();
            var r = new PacketReader(data);
            while (!r.AtEnd) {
                int type = r.ReadByte();
                byte[] body = r.ReadLengthEncodedBytes() ?? new byte[0];
                var b = new PacketReader(body);
                try {
                    switch (type) {
                        case 0: // SESSION_TRACK_SYSTEM_VARIABLES: name, value
                            result.Add(new KeyValuePair<int, byte[]>(type, b.ReadLengthEncodedBytes() ?? new byte[0]));
                            result.Add(new KeyValuePair<int, byte[]>(type, b.ReadLengthEncodedBytes() ?? new byte[0]));
                            break;
                        case 1: // SESSION_TRACK_SCHEMA
                        case 4: // SESSION_TRACK_TRANSACTION_CHARACTERISTICS
                        case 5: // SESSION_TRACK_TRANSACTION_STATE
                            result.Add(new KeyValuePair<int, byte[]>(type, b.ReadLengthEncodedBytes() ?? new byte[0]));
                            break;
                        case 2: // SESSION_TRACK_STATE_CHANGE: "1"
                            result.Add(new KeyValuePair<int, byte[]>(type, b.ReadLengthEncodedBytes() ?? new byte[0]));
                            break;
                        case 3: // SESSION_TRACK_GTIDS: encoding specification byte, then the GTIDs
                            b.ReadByte();
                            result.Add(new KeyValuePair<int, byte[]>(type, b.ReadLengthEncodedBytes() ?? new byte[0]));
                            break;
                        default:
                            result.Add(new KeyValuePair<int, byte[]>(type, body));
                            break;
                    }
                } catch (MalformedPacketException) {
                    result.Add(new KeyValuePair<int, byte[]>(type, body));
                }
            }
            return result;
        }
    }

    #endregion

    #region Errors crossing from the wire

    /// <summary>An ERR packet, or a client error libmysqlclient would have reported with an errno.</summary>
    internal class MysqlError : Exception {
        public readonly int Number;
        public readonly string/*!*/ SqlState;
        /// <summary>The connection is gone (libmysqlclient's end_server()).</summary>
        public readonly bool Disconnected;

        public MysqlError(int number, string/*!*/ sqlState, string/*!*/ message, bool disconnected)
            : base(message) {
            Number = number;
            SqlState = sqlState;
            Disconnected = disconnected;
        }

        public static MysqlError/*!*/ Client(int number, bool disconnected) {
            return new MysqlError(number, "HY000", ClientError.Message(number), disconnected);
        }
    }

    #endregion

    #region MySqlConnector bridge

    /// <summary>
    /// The MySqlConnector internals this implementation stands on, bound once.  Everything
    /// else it uses is public API.
    /// </summary>
    internal static class Connector {
        private static readonly object _lock = new object();
        private static bool _bound;
        private static Exception _bindError;

        private static Func<MySqlConnection, object> _getSession;
        private static Action<object, ReadOnlyMemory<byte>> _send;
        private static Action<object, ReadOnlyMemory<byte>> _sendReply;
        private static Func<object, ReadOnlyMemory<byte>> _receive;
        private static Func<object, bool> _deprecateEof, _queryAttributes, _cacheMetadata, _sessionTrack;
        private static Func<object, Socket> _socket;
        private static Func<object, Stream> _stream;
        private static Action<MySqlConnection, byte[]> _setAttributes;

        public static void EnsureBound() {
            if (_bound) {
                if (_bindError != null) {
                    throw _bindError;
                }
                return;
            }
            lock (_lock) {
                if (!_bound) {
                    try {
                        Bind();
                    } catch (Exception e) {
                        _bindError = new NotSupportedException(
                            "mysql2: this MySqlConnector build (" + typeof(MySqlConnection).Assembly.GetName().Version +
                            ") does not have the internal members IronRuby's mysql2 was built against: " + e.Message, e);
                    }
                    _bound = true;
                }
            }
            if (_bindError != null) {
                throw _bindError;
            }
        }

        private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private static PropertyInfo/*!*/ Property(Type/*!*/ type, string/*!*/ name) {
            var p = type.GetProperty(name, AnyInstance);
            if (p == null) {
                throw new MissingMemberException(type.FullName, name);
            }
            return p;
        }

        private static FieldInfo/*!*/ Field(Type/*!*/ type, string/*!*/ name) {
            var f = type.GetField(name, AnyInstance);
            if (f == null) {
                throw new MissingMemberException(type.FullName, name);
            }
            return f;
        }

        private static MethodInfo/*!*/ Method(Type/*!*/ type, string/*!*/ name, params Type[]/*!*/ parameters) {
            var m = type.GetMethod(name, AnyInstance, null, parameters, null);
            if (m == null) {
                throw new MissingMethodException(type.FullName, name);
            }
            return m;
        }

        /// <summary>task.GetAwaiter().GetResult() - the ValueTask of a synchronous call is already complete.</summary>
        private static Expression/*!*/ Await(Expression/*!*/ task) {
            var getAwaiter = task.Type.GetMethod("GetAwaiter", Type.EmptyTypes);
            var awaiter = Expression.Call(task, getAwaiter);
            return Expression.Call(awaiter, awaiter.Type.GetMethod("GetResult", Type.EmptyTypes));
        }

        private static void Bind() {
            var asm = typeof(MySqlConnection).Assembly;
            var sessionProperty = Property(typeof(MySqlConnection), "Session");
            Type sessionType = sessionProperty.PropertyType;
            Type payloadType = asm.GetType("MySqlConnector.Protocol.PayloadData", true);
            Type ioBehaviorType = asm.GetType("MySqlConnector.Protocol.Serialization.IOBehavior", true);
            object synchronous = Enum.Parse(ioBehaviorType, "Synchronous");

            var payloadCtor = payloadType.GetConstructor(AnyInstance, null, new[] { typeof(ReadOnlyMemory<byte>), typeof(bool) }, null);
            if (payloadCtor == null) {
                throw new MissingMethodException(payloadType.FullName, ".ctor");
            }

            var connection = Expression.Parameter(typeof(MySqlConnection), "connection");
            _getSession = Expression.Lambda<Func<MySqlConnection, object>>(
                Expression.Convert(Expression.Property(connection, sessionProperty), typeof(object)), connection
            ).Compile();

            var session = Expression.Parameter(typeof(object), "session");
            var data = Expression.Parameter(typeof(ReadOnlyMemory<byte>), "data");
            var typedSession = Expression.Convert(session, sessionType);
            var io = Expression.Constant(synchronous, ioBehaviorType);
            var none = Expression.Constant(CancellationToken.None);

            foreach (var name in new[] { "SendAsync", "SendReplyAsync" }) {
                var send = Method(sessionType, name, payloadType, ioBehaviorType, typeof(CancellationToken));
                var call = Expression.Call(typedSession, send, Expression.New(payloadCtor, data, Expression.Constant(false)), io, none);
                var lambda = Expression.Lambda<Action<object, ReadOnlyMemory<byte>>>(Await(call), session, data).Compile();
                if (name == "SendAsync") {
                    _send = lambda;
                } else {
                    _sendReply = lambda;
                }
            }

            var receive = Method(sessionType, "ReceiveReplyAsync", ioBehaviorType, typeof(CancellationToken));
            _receive = Expression.Lambda<Func<object, ReadOnlyMemory<byte>>>(
                Expression.Property(Await(Expression.Call(typedSession, receive, io, none)), Property(payloadType, "Memory")), session
            ).Compile();

            _deprecateEof = BoolProperty(sessionType, "SupportsDeprecateEof");
            _queryAttributes = BoolProperty(sessionType, "SupportsQueryAttributes");
            _cacheMetadata = BoolProperty(sessionType, "SupportsCachedPreparedMetadata");
            _sessionTrack = BoolProperty(sessionType, "SupportsSessionTrack");

            _socket = Expression.Lambda<Func<object, Socket>>(
                Expression.Field(typedSession, Field(sessionType, "m_socket")), session
            ).Compile();
            _stream = Expression.Lambda<Func<object, Stream>>(
                Expression.Convert(Expression.Field(typedSession, Field(sessionType, "m_stream")), typeof(Stream)), session
            ).Compile();

            // Optional: connection attributes beyond program_name.  Without it they are simply not sent.
            try {
                var getSettings = Method(typeof(MySqlConnection), "GetConnectionSettings");
                var attributes = Property(getSettings.ReturnType, "ConnectionAttributes");
                var value = Expression.Parameter(typeof(byte[]), "value");
                _setAttributes = Expression.Lambda<Action<MySqlConnection, byte[]>>(
                    Expression.Assign(Expression.Property(Expression.Call(connection, getSettings), attributes), value), connection, value
                ).Compile();
            } catch (Exception) {
                _setAttributes = null;
            }
        }

        private static Func<object, bool>/*!*/ BoolProperty(Type/*!*/ sessionType, string/*!*/ name) {
            var session = Expression.Parameter(typeof(object), "session");
            return Expression.Lambda<Func<object, bool>>(
                Expression.Property(Expression.Convert(session, sessionType), Property(sessionType, name)), session
            ).Compile();
        }

        public static object/*!*/ GetSession(MySqlConnection/*!*/ connection) { return _getSession(connection); }
        public static void Send(object/*!*/ session, ReadOnlyMemory<byte> payload) { _send(session, payload); }
        public static void SendReply(object/*!*/ session, ReadOnlyMemory<byte> payload) { _sendReply(session, payload); }
        public static ReadOnlyMemory<byte> Receive(object/*!*/ session) { return _receive(session); }
        public static bool DeprecateEof(object/*!*/ session) { return _deprecateEof(session); }
        public static bool QueryAttributes(object/*!*/ session) { return _queryAttributes(session); }
        public static bool CacheMetadata(object/*!*/ session) { return _cacheMetadata(session); }
        public static bool SessionTrack(object/*!*/ session) { return _sessionTrack(session); }
        public static Socket GetSocket(object/*!*/ session) { return _socket(session); }
        public static Stream GetStream(object/*!*/ session) { return _stream(session); }

        public static bool SetConnectionAttributes(MySqlConnection/*!*/ connection, byte[]/*!*/ attributes) {
            if (_setAttributes == null) {
                return false;
            }
            _setAttributes(connection, attributes);
            return true;
        }
    }

    /// <summary>
    /// One open session.  Every exchange goes through here so that a broken connection is
    /// noticed the way libmysqlclient notices it: an I/O failure ends the session
    /// (end_server()) and is reported as CR_SERVER_LOST or CR_SERVER_GONE_ERROR.
    /// </summary>
    internal sealed class Wire {
        private readonly MySqlConnection/*!*/ _connection;
        private readonly object/*!*/ _session;
        public readonly bool DeprecateEof, QueryAttributes, CacheMetadata, SessionTrack;
        private bool _broken;

        /// <summary>
        /// Every open session, held strongly.  A Mysql2::Client that is dropped without #close is
        /// closed by its finalizer; for COM_QUIT to still reach the server then, the socket, the
        /// TLS stream and MySqlConnector's session must not have been finalized first - and
        /// being reachable from here is what keeps them from it.
        /// </summary>
        private static readonly HashSet<Wire>/*!*/ _open = new HashSet<Wire>();

        public Wire(MySqlConnection/*!*/ connection) {
            _connection = connection;
            _session = Connector.GetSession(connection);
            DeprecateEof = Connector.DeprecateEof(_session);
            QueryAttributes = Connector.QueryAttributes(_session);
            CacheMetadata = Connector.CacheMetadata(_session);
            SessionTrack = Connector.SessionTrack(_session);
            lock (_open) {
                _open.Add(this);
            }
        }

        private void Unregister() {
            lock (_open) {
                _open.Remove(this);
            }
        }

        /// <summary>Lets the session go without closing it (automatic_close = false): its own finalizers end it.</summary>
        public void Abandon() {
            Unregister();
        }

        public MySqlConnection/*!*/ Connection { get { return _connection; } }
        public bool IsBroken { get { return _broken; } }

        public Socket Socket {
            get {
                try {
                    return Connector.GetSocket(_session);
                } catch (Exception) {
                    return null;
                }
            }
        }

        public SslStream SslStream {
            get {
                try {
                    return Connector.GetStream(_session) as SslStream;
                } catch (Exception) {
                    return null;
                }
            }
        }

        /// <summary>Starts a command.</summary>
        public void Send(PacketWriter/*!*/ payload) {
            if (_broken) {
                throw MysqlError.Client(ClientError.ServerGoneError, true);
            }
            try {
                Connector.Send(_session, payload.ToMemory());
            } catch (MySqlException e) when (IsServerError(e)) {
                throw ServerError(e);
            } catch (Exception e) when (!(e is MysqlError)) {
                Break();
                throw MysqlError.Client(ClientError.ServerGoneError, true);
            }
        }

        /// <summary>Continues an exchange (LOAD DATA LOCAL INFILE contents).</summary>
        public void SendReply(ReadOnlyMemory<byte> payload) {
            try {
                Connector.SendReply(_session, payload);
            } catch (Exception e) when (!(e is MysqlError)) {
                Break();
                throw MysqlError.Client(ClientError.ServerLost, true);
            }
        }

        /// <summary>The next payload, copied.  An ERR packet becomes a MysqlError.</summary>
        public byte[]/*!*/ Receive() {
            if (_broken) {
                throw MysqlError.Client(ClientError.ServerLost, true);
            }
            try {
                return Connector.Receive(_session).ToArray();
            } catch (MySqlException e) when (IsServerError(e)) {
                throw ServerError(e);
            } catch (Exception e) when (!(e is MysqlError)) {
                Break();
                throw MysqlError.Client(ClientError.ServerLost, true);
            }
        }

        private static bool IsServerError(MySqlException/*!*/ e) {
            return e.SqlState != null && e.InnerException == null && e.Number > 0 && e.Number < 65536;
        }

        private MysqlError/*!*/ ServerError(MySqlException/*!*/ e) {
            // A server that shuts a connection down may say why first (ER_CONNECTION_KILLED,
            // ER_CLIENT_INTERACTION_TIMEOUT, ER_SERVER_SHUTDOWN).  The client library does not
            // treat that as the end of the connection: it is the next command that finds the
            // socket gone ("Lost connection to server during query"), and reconnects then when
            // reconnect is on.  So an error packet never ends the session here either.
            return new MysqlError(e.Number, e.SqlState, e.Message, false);
        }

        /// <summary>libmysqlclient's end_server(): the socket is closed, the session is over.</summary>
        public void Break() {
            if (_broken) {
                return;
            }
            _broken = true;
            try {
                var socket = Socket;
                if (socket != null) {
                    socket.Close();
                }
            } catch (Exception) {
            }
            try {
                _connection.Dispose();
            } catch (Exception) {
            }
            Unregister();
        }

        /// <summary>COM_QUIT and close.</summary>
        public void Close() {
            if (_broken) {
                return;
            }
            _broken = true;
            try {
                _connection.Close();
            } catch (Exception) {
            }
            try {
                _connection.Dispose();
            } catch (Exception) {
            }
            Unregister();
        }

        /// <summary>
        /// Waits until the server has started answering, the way mysql2 waits on the socket
        /// before reading a query result: in short slices, so that Thread#raise and Timeout
        /// can interrupt a long query, and no longer than <paramref name="timeoutSeconds"/>.
        /// Returns false on timeout.  Without a socket (a named pipe) it cannot wait and
        /// answers true at once; the read then blocks.
        /// </summary>
        public bool WaitReadable(int? timeoutSeconds, Action/*!*/ checkInterrupts) {
            var socket = Socket;
            if (socket == null) {
                return true;
            }
            DateTime deadline = timeoutSeconds.HasValue ? DateTime.UtcNow.AddSeconds(timeoutSeconds.Value) : DateTime.MaxValue;
            while (true) {
                int sliceMicroseconds = 50000;
                if (timeoutSeconds.HasValue) {
                    double left = (deadline - DateTime.UtcNow).TotalMilliseconds * 1000;
                    if (left <= 0) {
                        return socket.Poll(0, SelectMode.SelectRead);
                    }
                    sliceMicroseconds = (int)Math.Min(sliceMicroseconds, left);
                }
                bool readable;
                try {
                    readable = socket.Poll(sliceMicroseconds, SelectMode.SelectRead);
                } catch (Exception) {
                    return true; // let the read report it
                }
                if (readable) {
                    return true;
                }
                checkInterrupts();
            }
        }
    }

    #endregion
}
