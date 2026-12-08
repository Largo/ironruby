/* ****************************************************************************
 *
 * IronRuby's implementation of the mysql2 gem's C extension (mysql2/mysql2.so).
 *
 * The gem is two halves: a C extension over libmysqlclient - Mysql2::Client,
 * Mysql2::Result and Mysql2::Statement - and a little Ruby on top (client.rb's option
 * handling, Mysql2::Error and its subclasses, Mysql2::Field).  The Ruby half is vendored
 * unchanged under Src/StdLib/ironruby/mysql2; this is the C half, written against the
 * MySQL protocol over MySqlConnector (see Protocol.cs for why at that level).
 *
 * The structure follows the C extension closely - client.c, result.c and statement.c -
 * and so do the answers: the same casts from the same bytes, the same encodings on the
 * same strings, the same errors with the same messages and error numbers, and the same
 * state machine for multiple result sets that libmysqlclient keeps (MYSQL_STATUS_READY,
 * GET_RESULT, USE_RESULT, "Commands out of sync").  Where libmysqlclient and MariaDB
 * Connector/C - the two libraries mysql2 is built against - disagree, this follows
 * Connector/C 3.4, which is what Debian and Ubuntu build it with.
 *
 * What is not the same, and why:
 *
 *   - Mysql2::Client.info reports the client library, which is MySqlConnector (2.6.2 is
 *     {id: 20602, version: "2.6.2"}), the way mysql2 on Connector/C reports that.
 *   - TLS defaults to SSL_MODE_PREFERRED, as with libmysqlclient 8; Connector/C only uses
 *     TLS when asked, so #ssl_cipher is nil there and a cipher name here.  :sslcapath and
 *     :sslcipher are not supported by MySqlConnector and are ignored; :sslkey, :sslcert,
 *     :sslca, :sslverify and :ssl_mode are honoured.
 *   - MySqlConnector's handshake asks for utf8mb4 (general_ci); another :encoding is set
 *     with SET NAMES right after connecting.  :write_timeout has no equivalent and does
 *     nothing; :read_timeout bounds the wait for a query's first response, as mysql2's own
 *     select does, but not the reads of the rows after it.
 *   - :default_file reads the [client] and :default_group sections for host, user,
 *     password, port, socket, database, default-character-set, init-command, ssl-ca,
 *     ssl-cert, ssl-key and connect-timeout - not every option libmysqlclient knows.
 *     :default_auth and :enable_cleartext_plugin are accepted; MySqlConnector picks the
 *     authentication plugin the server asks for (and sends a clear-text password only over
 *     TLS).  Custom :connect_attrs are sent after MySqlConnector's own _client_* ones.
 *   - #socket is the socket's descriptor, but IronRuby's IO.select does not wait on an
 *     IO.for_fd over it: a select loop on it returns at once and #async_result then
 *     blocks.  query(async: true) + async_result themselves work.
 *   - Thread#raise and Timeout reach a query while it waits for the server's first answer
 *     (mysql2 waits in select there too); a query interrupted then leaves the connection
 *     closed, as in mysql2.  Reading rows is not interruptible.
 *   - With no fork on IronRuby, automatic_close = false only means a collected client is
 *     not sent COM_QUIT; its socket is still closed.
 *   - Mysql2::EM needs eventmachine, which does not run here.
 *   - A streamed prepared statement reads its cursor 256 rows per COM_STMT_FETCH instead of
 *     libmysqlclient's one; the rows are the same.
 *   - Error text arrives decoded by MySqlConnector as UTF-8: bytes that are not UTF-8 come
 *     out as '?', which is what Mysql2::Error#clean_message makes of them anyway, but a
 *     connection with a non-UTF-8 :encoding gets its non-ASCII error text mangled.
 *
 * This source code is subject to terms and conditions of the Apache License,
 * Version 2.0. A copy of the license can be found in the License.html file at
 * the root of this distribution.
 *
 * ***************************************************************************/

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using IronRuby.Builtins;
using IronRuby.Runtime;
using IronRuby.Runtime.Calls;
using Microsoft.Scripting.Runtime;
using MySqlConnector;

namespace IronRuby.StandardLibrary.Mysql2 {

    [RubyModule("Mysql2")]
    public static partial class Mysql2 {

        #region Dynamic calls and shared lookups

        /// <summary>rb_funcall, through call sites cached per runtime.</summary>
        internal sealed class Sites {
            private readonly RubyContext/*!*/ _context;
            private readonly ConcurrentDictionary<string, CallSite<Func<CallSite, object, object>>> _sites0 =
                new ConcurrentDictionary<string, CallSite<Func<CallSite, object, object>>>();
            private readonly ConcurrentDictionary<string, CallSite<Func<CallSite, object, object, object>>> _sites1 =
                new ConcurrentDictionary<string, CallSite<Func<CallSite, object, object, object>>>();
            private readonly ConcurrentDictionary<string, CallSite<Func<CallSite, object, object, object, object>>> _sites2 =
                new ConcurrentDictionary<string, CallSite<Func<CallSite, object, object, object, object>>>();
            private readonly ConcurrentDictionary<string, CallSite<Func<CallSite, object, object, object, object, object, object>>> _sites4 =
                new ConcurrentDictionary<string, CallSite<Func<CallSite, object, object, object, object, object, object>>>();
            private readonly ConcurrentDictionary<string, CallSite<Func<CallSite, object, object, object>>> _splat =
                new ConcurrentDictionary<string, CallSite<Func<CallSite, object, object, object>>>();

            private Sites(RubyContext/*!*/ context) {
                _context = context;
            }

            private static readonly object _key = new object();

            internal static Sites/*!*/ Get(RubyContext/*!*/ context) {
                return (Sites)context.GetOrCreateLibraryData(_key, () => new Sites(context));
            }

            internal object Call(object target, string/*!*/ name) {
                var site = _sites0.GetOrAdd(name, n => CallSite<Func<CallSite, object, object>>.Create(
                    RubyCallAction.Make(_context, n, RubyCallSignature.WithImplicitSelf(0))));
                return site.Target(site, target);
            }

            internal object Call(object target, string/*!*/ name, object arg1) {
                var site = _sites1.GetOrAdd(name, n => CallSite<Func<CallSite, object, object, object>>.Create(
                    RubyCallAction.Make(_context, n, RubyCallSignature.WithImplicitSelf(1))));
                return site.Target(site, target, arg1);
            }

            internal object Call(object target, string/*!*/ name, object arg1, object arg2) {
                var site = _sites2.GetOrAdd(name, n => CallSite<Func<CallSite, object, object, object, object>>.Create(
                    RubyCallAction.Make(_context, n, RubyCallSignature.WithImplicitSelf(2))));
                return site.Target(site, target, arg1, arg2);
            }

            internal object Call(object target, string/*!*/ name, object arg1, object arg2, object arg3, object arg4) {
                var site = _sites4.GetOrAdd(name, n => CallSite<Func<CallSite, object, object, object, object, object, object>>.Create(
                    RubyCallAction.Make(_context, n, RubyCallSignature.WithImplicitSelf(4))));
                return site.Target(site, target, arg1, arg2, arg3, arg4);
            }

            internal object CallN(object target, string/*!*/ name, params object[]/*!*/ args) {
                var site = _splat.GetOrAdd(name, n => CallSite<Func<CallSite, object, object, object>>.Create(
                    RubyCallAction.Make(_context, n, RubyCallSignature.WithSplat(0))));
                var list = new RubyArray(args.Length);
                list.AddRange(args);
                return site.Target(site, target, list);
            }

            private object _mysql2, _error, _timeoutError, _time, _date, _dateTime, _fiber;

            internal object Constant(ref object cache, RubyModule/*!*/ owner, string/*!*/ name) {
                object value = cache;
                if (value == null) {
                    if (!owner.TryGetConstant(null, name, out value) || value == null) {
                        throw RubyExceptions.CreateNameError(String.Format("uninitialized constant {0}", name));
                    }
                    cache = value;
                }
                return value;
            }

            internal RubyModule/*!*/ Mysql2Module { get { return (RubyModule)Constant(ref _mysql2, _context.ObjectClass, "Mysql2"); } }
            internal RubyClass/*!*/ ErrorClass { get { return (RubyClass)Constant(ref _error, Mysql2Module, "Error"); } }
            internal RubyClass/*!*/ TimeoutErrorClass { get { return (RubyClass)Constant(ref _timeoutError, ErrorClass, "TimeoutError"); } }
            internal object TimeClass { get { return Constant(ref _time, _context.ObjectClass, "Time"); } }
            internal object DateClass { get { return Constant(ref _date, _context.ObjectClass, "Date"); } }
            internal object DateTimeClass { get { return Constant(ref _dateTime, _context.ObjectClass, "DateTime"); } }
            internal object FiberClass { get { return Constant(ref _fiber, _context.ObjectClass, "Fiber"); } }
        }

        /// <summary>NUM2INT.</summary>
        internal static int ToInt(RubyContext/*!*/ context, object value) {
            if (value is int) {
                return (int)value;
            }
            if (value is long) {
                return checked((int)(long)value);
            }
            if (value is System.Numerics.BigInteger) {
                var big = (System.Numerics.BigInteger)value;
                if (big < int.MinValue || big > int.MaxValue) {
                    throw RubyExceptions.CreateRangeError("integer {0} too big to convert to 'int'", big);
                }
                return (int)big;
            }
            if (value is double) {
                return checked((int)(double)value);
            }
            if (value == null) {
                throw RubyExceptions.CreateTypeError("no implicit conversion from nil to integer");
            }
            return ToInt(context, Sites.Get(context).Call(value, "to_int"));
        }

        /// <summary>NUM2DBL.</summary>
        internal static double ToDouble(RubyContext/*!*/ context, object value) {
            if (value is double) {
                return (double)value;
            }
            if (value is int) {
                return (int)value;
            }
            if (value is long) {
                return (long)value;
            }
            if (value is System.Numerics.BigInteger) {
                return (double)(System.Numerics.BigInteger)value;
            }
            return ToDouble(context, Sites.Get(context).Call(value, "to_f"));
        }

        internal static bool IsWindows {
            get { return RuntimeInformation.IsOSPlatform(OSPlatform.Windows); }
        }

        #endregion

        #region Errors

        /// <summary>rb_raise(cMysql2Error, message): error_number and sql_state stay nil.</summary>
        internal static Exception/*!*/ MakeError(RubyContext/*!*/ context, string/*!*/ message) {
            var sites = Sites.Get(context);
            return (Exception)sites.Call(sites.ErrorClass, "new", MutableString.Create(message, RubyEncoding.UTF8));
        }

        internal static Exception/*!*/ MakeError(RubyContext/*!*/ context, RubyClass/*!*/ errorClass, string/*!*/ message) {
            var sites = Sites.Get(context);
            return (Exception)sites.Call(errorClass, "new", MutableString.Create(message, RubyEncoding.UTF8));
        }

        /// <summary>Mysql2::Error.new_with_args(message, server_version, error_number, sql_state).</summary>
        internal static Exception/*!*/ MakeError(RubyContext/*!*/ context, MutableString/*!*/ message, long serverVersion,
            int errorNumber, MutableString/*!*/ sqlState) {
            var sites = Sites.Get(context);
            return (Exception)sites.Call(sites.ErrorClass, "new_with_args", message, message == null ? null : (object)Protocols.Normalize(serverVersion),
                ScriptingRuntimeHelpers.Int32ToObject(errorNumber), sqlState);
        }

        /// <summary>
        /// The message of an ERR packet, as bytes again.  MySqlConnector decoded it as UTF-8,
        /// replacing what was not UTF-8 with U+FFFD; mysql2's Error#clean_message would have
        /// replaced those bytes with '?', so that is what they become.
        /// </summary>
        internal static byte[]/*!*/ MessageBytes(string/*!*/ message) {
            return Encoding.UTF8.GetBytes(message.Replace('�', '?'));
        }

        internal static Exception/*!*/ CheckTypeError(RubyContext/*!*/ context, object value, string/*!*/ expected) {
            return RubyExceptions.CreateTypeError("wrong argument type {0} (expected {1})", TypeName(context, value), expected);
        }

        /// <summary>The class name Check_Type prints.</summary>
        internal static string/*!*/ TypeName(RubyContext/*!*/ context, object value) {
            if (value == null) {
                return "nil";
            }
            if (value is bool) {
                return (bool)value ? "true" : "false";
            }
            return context.GetClassOf(value).Name;
        }

        #endregion

        #region Strings and encodings

        /// <summary>
        /// rb_str_export_to_enc: <paramref name="str"/> in <paramref name="target"/>, or
        /// <paramref name="str"/> itself when it cannot be (or need not be) converted.
        /// </summary>
        internal static MutableString/*!*/ ExportTo(RubyContext/*!*/ context, MutableString/*!*/ str, RubyEncoding/*!*/ target) {
            RubyEncoding from = str.Encoding;
            if (from == target) {
                return str;
            }
            if ((target.IsAsciiIdentity && str.IsAscii()) || target == RubyEncoding.Binary) {
                var copy = str.Clone();
                copy.ForceEncoding(target);
                return copy;
            }
            if (from == RubyEncoding.Binary) {
                return str;
            }
            try {
                var sites = Sites.Get(context);
                var converted = sites.Call(str, "encode", target) as MutableString;
                return converted ?? str;
            } catch (Exception) {
                return str;
            }
        }

        internal static MutableString/*!*/ Tagged(byte[]/*!*/ bytes, RubyEncoding/*!*/ encoding) {
            return MutableString.CreateBinary(bytes, encoding);
        }

        #endregion

        #region Mysql2::Client

        [RubyClass("Client")]
        public sealed partial class Client : RubyObject {
            public Client(RubyClass/*!*/ rubyClass) : base(rubyClass) {
            }

            protected override RubyObject/*!*/ CreateInstance() {
                return new Client(ImmediateClass.NominalClass);
            }

            /// <summary>
            /// A client the program dropped is closed when it is collected, with COM_QUIT, the
            /// way mysql2's free function does it - unless automatic_close is off.
            /// </summary>
            ~Client() {
                try {
                    var wire = _wire;
                    if (wire != null && !wire.IsBroken) {
                        if (_automaticClose) {
                            wire.Close();
                        } else {
                            wire.Abandon();
                        }
                    }
                } catch (Exception) {
                }
            }

            internal RubyContext/*!*/ Context {
                get { return ImmediateClass.Context; }
            }

            #region The wrapper (mysql_client_wrapper) and the MYSQL struct

            // mysql_client_wrapper
            internal RubyEncoding _encoding;              // nil until charset_name=
            internal bool _automaticClose = true;
            internal long _serverVersion;
            internal bool _reconnectEnabled;
            internal int _connectTimeout;
            internal bool _initialized;
            internal bool _closed = true;
            internal long _wrapperAffectedRows = -1;      // captured when a query's result is read
            internal object _activeFiber;                 // the Fiber that owns the connection
            internal Thread _activeThread;

            // mysql_options
            internal string _charsetName = "utf8mb4";
            internal int _readTimeoutOption;
            internal bool _localInfile;
            internal string _defaultFile, _defaultGroup, _initCommand, _defaultAuth;
            internal bool _getServerPublicKey, _enableCleartextPlugin;
            internal string _sslKey, _sslCert, _sslCa, _sslCapath, _sslCipher;
            internal int _sslMode;

            // what was passed to mysql_real_connect, for reconnecting
            private string _user, _password, _host, _database, _unixSocket;
            private int _port;
            private long _flags;
            private List<KeyValuePair<string, string>> _connectAttributes;

            // MYSQL
            internal Wire _wire;
            internal enum Status { Ready, GetResult, UseResult }
            internal Status _status = Status.Ready;
            internal int _serverStatus;
            internal ulong _affectedRows = ulong.MaxValue;
            internal ulong _insertId;
            internal int _warningCount;
            internal byte[] _info;
            internal List<KeyValuePair<int, byte[]>> _sessionState;
            internal byte[] _db;
            internal string _serverInfo;
            internal long _threadId;
            internal FieldDefinition[] _fields;            // the pending result set's columns
            internal bool _multiStatements;
            internal Result _useResult;                    // the unbuffered result reading the connection

            // mysql_errno/mysql_error/mysql_sqlstate of the last command
            internal int _errno;
            internal string _error = "";
            internal string _sqlState = "00000";

            /// <summary>CONNECTED(wrapper): a live socket.</summary>
            internal bool IsConnected {
                get { return _wire != null && !_wire.IsBroken; }
            }

            #endregion

            #region Raising

            private void RequireInitialized() {
                if (!_initialized) {
                    throw MakeError(Context, "MySQL client is not initialized");
                }
            }

            internal void RequireConnected() {
                RequireInitialized();
                if (!IsConnected && !_reconnectEnabled) {
                    throw MakeError(Context, "MySQL client is not connected");
                }
            }

            private void RequireNotConnected() {
                RequireInitialized();
                if (IsConnected) {
                    throw MakeError(Context, "MySQL connection is already open");
                }
            }

            internal RubyEncoding/*!*/ ConnectionEncoding {
                get { return _encoding ?? RubyEncoding.UTF8; }
            }

            /// <summary>Records an error as mysql_errno/mysql_error would.</summary>
            internal void SetError(MysqlError/*!*/ e) {
                _errno = e.Number;
                _error = e.Message;
                _sqlState = e.SqlState;
                // libmysqlclient forgets pending results on an error packet
                _serverStatus &= ~StatusFlags.MoreResultsExist;
            }

            internal void ClearError() {
                _errno = 0;
                _error = "";
                _sqlState = "00000";
            }

            /// <summary>rb_raise_mysql2_error: the connection's last error, as Mysql2::Error.new_with_args.</summary>
            internal Exception/*!*/ LastError() {
                return MakeError(Context,
                    Tagged(MessageBytes(_error), RubyEncoding.UTF8),
                    _serverVersion, _errno,
                    Tagged(Encoding.ASCII.GetBytes(_sqlState), RubyEncoding.Ascii));
            }

            internal Exception/*!*/ Raise(MysqlError/*!*/ e) {
                SetError(e);
                return LastError();
            }

            #endregion

            #region Wire helpers

            /// <summary>
            /// Starts a command the way cli_advanced_command does: refused while a result is
            /// pending (CR_COMMANDS_OUT_OF_SYNC); reconnects first when the connection is gone and
            /// reconnect is on.
            /// </summary>
            internal void StartCommand(PacketWriter/*!*/ payload) {
                if (_status != Status.Ready || (_serverStatus & StatusFlags.MoreResultsExist) != 0) {
                    throw MysqlError.Client(ClientError.CommandsOutOfSync, false);
                }
                if (!IsConnected) {
                    if (!_reconnectEnabled || _connectAttributes == null) {
                        throw MysqlError.Client(ClientError.ServerGoneError, true);
                    }
                    Reconnect();
                }
                ClearError();
                _info = null;
                try {
                    _wire.Send(payload);
                } catch (MysqlError e) {
                    if (e.Disconnected && _reconnectEnabled) {
                        Reconnect();
                        _wire.Send(payload);
                    } else {
                        throw;
                    }
                }
            }

            /// <summary>An OK packet's effect on the MYSQL struct.</summary>
            internal void ApplyOk(OkPacket/*!*/ ok) {
                _affectedRows = ok.AffectedRows;
                _insertId = ok.InsertId;
                _serverStatus = ok.ServerStatus;
                _warningCount = ok.WarningCount;
                _info = ok.Info;
                ApplySessionState(ok.SessionState);
            }

            internal void ApplySessionState(List<KeyValuePair<int, byte[]>> state) {
                _sessionState = state;
                if (state != null) {
                    foreach (var entry in state) {
                        if (entry.Key == 1) { // SESSION_TRACK_SCHEMA
                            _db = entry.Value;
                        }
                    }
                }
            }

            /// <summary>Is this payload the end of a result set's rows (EOF, or the OK that replaces it)?</summary>
            internal bool IsEndOfRows(byte[]/*!*/ payload) {
                if (payload.Length == 0 || payload[0] != 0xFE) {
                    return false;
                }
                return _wire.DeprecateEof ? payload.Length < 0xFFFFFF : payload.Length < 9;
            }

            /// <summary>The terminating packet's server status and warnings.</summary>
            internal void ApplyEndOfRows(byte[]/*!*/ payload) {
                OkPacket ok = _wire.DeprecateEof ? OkPacket.Parse(payload, _wire.SessionTrack) : OkPacket.ParseEof(payload);
                _serverStatus = ok.ServerStatus;
                _warningCount = ok.WarningCount;
            }

            /// <summary>
            /// mysql_read_query_result: the first packets of a response.  Either an OK (the
            /// statement had no result set) or a column count and the column definitions,
            /// after which the rows are waiting (MYSQL_STATUS_GET_RESULT).
            /// </summary>
            internal void ReadQueryResult() {
                _fields = null;
                _info = null;
                while (true) {
                    byte[] payload = _wire.Receive();
                    if (payload.Length == 0) {
                        throw MysqlError.Client(ClientError.MalformedPacket, false);
                    }
                    if (payload[0] == 0x00) {
                        ApplyOk(OkPacket.Parse(payload, _wire.SessionTrack));
                        _status = Status.Ready;
                        return;
                    }
                    if (payload[0] == 0xFB) {
                        SendLocalInfile(payload);
                        continue;
                    }
                    var reader = new PacketReader(payload);
                    int count = checked((int)reader.ReadLengthEncodedInteger());
                    bool metadataFollows = true;
                    if (_wire.CacheMetadata && !reader.AtEnd) {
                        metadataFollows = reader.ReadByte() != 0;
                    }
                    var fields = new FieldDefinition[count];
                    if (metadataFollows) {
                        for (int i = 0; i < count; i++) {
                            fields[i] = FieldDefinition.Parse(_wire.Receive());
                        }
                        if (!_wire.DeprecateEof) {
                            ApplyEndOfRows(_wire.Receive());
                        }
                    }
                    _fields = fields;
                    _affectedRows = ulong.MaxValue;
                    _status = Status.GetResult;
                    return;
                }
            }

            /// <summary>
            /// LOAD DATA LOCAL INFILE: the server asked for a file.  mysql2's own infile
            /// handler (infile.c) decides what may be read and words the errors.
            /// </summary>
            private void SendLocalInfile(byte[]/*!*/ request) {
                string fileName = Encoding.UTF8.GetString(request, 1, request.Length - 1);
                string error = null;
                byte[] contents = null;
                if (!_localInfile) {
                    // libmysqlclient refuses with an empty packet; the server then reports ER_NOT_ALLOWED_COMMAND
                    error = null;
                } else if (Directory.Exists(fileName)) {
                    error = "Is a directory: " + fileName; // open() works on a directory, read() does not
                } else {
                    try {
                        contents = File.ReadAllBytes(fileName);
                    } catch (FileNotFoundException) {
                        error = "No such file or directory: " + fileName;
                    } catch (DirectoryNotFoundException) {
                        error = "No such file or directory: " + fileName;
                    } catch (UnauthorizedAccessException) {
                        error = "Permission denied: " + fileName;
                    } catch (IOException e) {
                        error = e.Message + ": " + fileName;
                    }
                }
                if (contents != null) {
                    const int chunk = 1 << 20;
                    for (int offset = 0; offset < contents.Length; offset += chunk) {
                        _wire.SendReply(new ReadOnlyMemory<byte>(contents, offset, Math.Min(chunk, contents.Length - offset)));
                    }
                }
                _wire.SendReply(ReadOnlyMemory<byte>.Empty);
                if (error != null) {
                    // mysql2's infile handler reports its own error (CR_UNKNOWN_ERROR-like, errno 2)
                    // after the server has answered the empty packet.
                    try {
                        byte[] reply = _wire.Receive();
                        if (reply.Length > 0 && reply[0] == 0x00) {
                            ApplyOk(OkPacket.Parse(reply, _wire.SessionTrack));
                        }
                    } catch (MysqlError) {
                    }
                    _status = Status.Ready;
                    // mysql2_local_infile_error: the text is strerror(errno) and the file, the number CR_UNKNOWN_ERROR
                    throw new MysqlError(ClientError.UnknownError, "HY000", error, false);
                }
            }

            /// <summary>One row of the pending result set, or null at its end.</summary>
            internal byte[] ReadRow() {
                byte[] payload;
                try {
                    payload = _wire.Receive();
                } catch (MysqlError) {
                    // An error packet in place of a row (an INSERT ... RETURNING whose row fails a
                    // constraint, a query killed half way) ends the result set; the connection is
                    // ready for the next command, as libmysqlclient leaves it.
                    _status = Status.Ready;
                    _useResult = null;
                    throw;
                }
                if (IsEndOfRows(payload)) {
                    ApplyEndOfRows(payload);
                    _status = Status.Ready;
                    return null;
                }
                return payload;
            }

            /// <summary>mysql_store_result: all rows of the pending result set.</summary>
            internal List<byte[]> StoreRows() {
                if (_status != Status.GetResult) {
                    if (_fields == null) {
                        return null;
                    }
                    throw MysqlError.Client(ClientError.CommandsOutOfSync, false);
                }
                var rows = new List<byte[]>();
                byte[] row;
                while ((row = ReadRow()) != null) {
                    rows.Add(row);
                }
                _affectedRows = (ulong)rows.Count;
                return rows;
            }

            /// <summary>mysql_free_result on an unbuffered result: the rest of its rows are read and dropped.</summary>
            internal void FlushUseResult() {
                if (_status == Status.UseResult && IsConnected) {
                    try {
                        while (ReadRow() != null) {
                        }
                    } catch (MysqlError e) {
                        SetError(e);
                        _status = Status.Ready;
                    }
                }
                _useResult = null;
            }

            #endregion

            #region Connecting

            [RubyMethod("initialize_ext", RubyMethodAttributes.PrivateInstance)]
            public static Client/*!*/ InitializeExt(Client/*!*/ self) {
                self._initialized = true;
                return self;
            }

            [RubyMethod("connect", RubyMethodAttributes.PrivateInstance)]
            public static Client/*!*/ Connect(Client/*!*/ self, object user, object pass, object host, object port,
                object database, object socket, object flags, object connAttrs) {

                self._user = StringArg(self.Context, user);
                self._password = StringArg(self.Context, pass);
                self._host = StringArg(self.Context, host);
                self._port = (port == null) ? 0 : ToInt(self.Context, port);
                self._database = StringArg(self.Context, database);
                self._unixSocket = StringArg(self.Context, socket);
                self._flags = ToInt64(self.Context, flags);
                self._connectAttributes = new List<KeyValuePair<string, string>>();
                var attrs = connAttrs as IDictionary<object, object>;
                if (attrs != null) {
                    foreach (var entry in attrs) {
                        self._connectAttributes.Add(new KeyValuePair<string, string>(
                            ExportTo(self.Context, (MutableString)entry.Key, self.ConnectionEncoding).ToString(),
                            ExportTo(self.Context, (MutableString)entry.Value, self.ConnectionEncoding).ToString()));
                    }
                }

                try {
                    self.RealConnect();
                } catch (MysqlError e) {
                    throw self.Raise(e);
                }
                return self;
            }

            private static long ToInt64(RubyContext/*!*/ context, object value) {
                if (value == null) {
                    return 0;
                }
                if (value is int) {
                    return (int)value;
                }
                if (value is long) {
                    return (long)value;
                }
                if (value is System.Numerics.BigInteger) {
                    return (long)(System.Numerics.BigInteger)value;
                }
                return ToInt(context, value);
            }

            private static string StringArg(RubyContext/*!*/ context, object value) {
                if (value == null) {
                    return null;
                }
                var str = value as MutableString;
                if (str == null) {
                    throw CheckTypeError(context, value, "String");
                }
                return str.ToString();
            }

            /// <summary>mysql_real_connect with what was recorded: the connection itself, then the session setup libmysqlclient does.</summary>
            private void RealConnect() {
                Connector.EnsureBound();
                ReadDefaultsFile();

                var builder = new MySqlConnectionStringBuilder();
                string host = _host;
                bool useUnixSocket = !IsWindows && (_unixSocket != null || host == null || host == "localhost");
                string socketPath = null;
                if (useUnixSocket) {
                    // libmysqlclient's rule: no host, or "localhost", means the Unix socket - the
                    // one given, else $MYSQL_UNIX_PORT, else the client library's default, which
                    // for Connector/C (and Debian's MySQL) is /run/mysqld/mysqld.sock.
                    socketPath = _unixSocket ?? Environment.GetEnvironmentVariable("MYSQL_UNIX_PORT") ?? "/run/mysqld/mysqld.sock";
                    builder.Server = socketPath;
                    builder.ConnectionProtocol = MySqlConnectionProtocol.UnixSocket;
                } else {
                    builder.Server = host ?? "localhost";
                    int port = _port;
                    if (port == 0) {
                        string envPort = Environment.GetEnvironmentVariable("MYSQL_TCP_PORT");
                        if (envPort == null || !Int32.TryParse(envPort, out port)) {
                            port = 3306;
                        }
                    }
                    builder.Port = (uint)port;
                }
                builder.UserID = _user ?? Environment.GetEnvironmentVariable("USER") ?? Environment.UserName ?? "";
                if (_password != null) {
                    builder.Password = _password;
                }
                if (!String.IsNullOrEmpty(_database)) {
                    builder.Database = _database;
                }
                builder.Pooling = false;
                builder.AutoEnlist = false;
                builder.ConnectionReset = false;
                builder.UseAffectedRows = (_flags & ClientFlag.FoundRows) == 0;
                builder.UseCompression = (_flags & ClientFlag.Compress) != 0;
                builder.InteractiveSession = (_flags & ClientFlag.Interactive) != 0;
                builder.AllowLoadLocalInfile = _localInfile || (_flags & ClientFlag.LocalFiles) != 0;
                builder.AllowPublicKeyRetrieval = _getServerPublicKey;
                builder.ConnectionTimeout = (uint)(_connectTimeout > 0 ? _connectTimeout : 0);
                builder.DefaultCommandTimeout = 0;
                builder.GuidFormat = MySqlGuidFormat.None;

                int sslMode = _sslMode;
                if ((_flags & ClientFlag.SslVerifyServerCert) != 0 && sslMode < 5) {
                    sslMode = 5;
                }
                switch (sslMode) {
                    case 1: builder.SslMode = MySqlSslMode.Disabled; break;
                    case 3: builder.SslMode = MySqlSslMode.Required; break;
                    case 4: builder.SslMode = MySqlSslMode.VerifyCA; break;
                    case 5: builder.SslMode = MySqlSslMode.VerifyFull; break;
                    default: builder.SslMode = MySqlSslMode.Preferred; break;
                }
                if (_sslCa != null) {
                    builder.SslCa = _sslCa;
                }
                if (_sslCert != null) {
                    builder.SslCert = _sslCert;
                }
                if (_sslKey != null) {
                    builder.SslKey = _sslKey;
                }

                string programName = null;
                foreach (var entry in _connectAttributes) {
                    if (entry.Key == "program_name") {
                        programName = entry.Value;
                    }
                }
                if (programName != null) {
                    builder.ApplicationName = programName;
                }

                var connection = new MySqlConnection(builder.ConnectionString);
                try {
                    if (_connectAttributes.Count > 0) {
                        Connector.SetConnectionAttributes(connection, ConnectionAttributesPayload());
                    }
                    connection.Open();
                } catch (MySqlException e) {
                    connection.Dispose();
                    throw TranslateConnectError(e, useUnixSocket ? socketPath : (host ?? "localhost"), useUnixSocket);
                } catch (Exception e) {
                    connection.Dispose();
                    throw new MysqlError(ClientError.ConnectionError, "HY000", e.Message, true);
                }

                _wire = new Wire(connection);
                _closed = false;
                _status = Status.Ready;
                _serverStatus = 0;
                _fields = null;
                _useResult = null;
                _serverInfo = StripMariaDbPrefix(connection.ServerVersion);
                _serverVersion = ParseServerVersion(_serverInfo);
                _threadId = connection.ServerThread;
                _db = String.IsNullOrEmpty(_database) ? null : Encoding.UTF8.GetBytes(_database);
                _insertId = 0;
                _affectedRows = ulong.MaxValue;
                _warningCount = 0;
                _info = null;
                _sessionState = null;

                // MySqlConnector always asks for CLIENT_MULTI_STATEMENTS; mysql2 only with the flag.
                _multiStatements = true;
                if ((_flags & ClientFlag.MultiStatements) == 0) {
                    SetMultiStatements(false);
                }
                // MySqlConnector's handshake asks for utf8mb4; any other :encoding is set here.
                if (_charsetName != "utf8mb4") {
                    RunSilently(Encoding.ASCII.GetBytes("SET NAMES " + _charsetName));
                }
                if (_initCommand != null) {
                    RunSilently(ExportTo(Context, MutableString.Create(_initCommand, RubyEncoding.UTF8), ConnectionEncoding).ToByteArray());
                }
                ClearError();
                _info = null;
            }

            private static string/*!*/ StripMariaDbPrefix(string version) {
                if (version == null) {
                    return "";
                }
                return version.StartsWith("5.5.5-", StringComparison.Ordinal) ? version.Substring(6) : version;
            }

            /// <summary>mysql_get_server_version: major*10000 + minor*100 + patch.</summary>
            private static long ParseServerVersion(string/*!*/ version) {
                long result = 0;
                int part = 0, i = 0;
                long current = 0;
                bool digits = false;
                while (part < 3) {
                    if (i < version.Length && Char.IsDigit(version[i])) {
                        current = current * 10 + (version[i] - '0');
                        digits = true;
                        i++;
                        continue;
                    }
                    result = result * 100 + current;
                    part++;
                    current = 0;
                    if (i >= version.Length || version[i] != '.' || !digits) {
                        for (; part < 3; part++) {
                            result *= 100;
                        }
                        break;
                    }
                    digits = false;
                    i++;
                }
                return result;
            }

            /// <summary>
            /// The handshake's connection attributes: the ones MySqlConnector itself sends about
            /// the client, then mysql2's (program_name and whatever :connect_attrs adds).
            /// </summary>
            private byte[]/*!*/ ConnectionAttributesPayload() {
                var w = new PacketWriter();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var entry in _connectAttributes) {
                    seen.Add(entry.Key);
                }
                Action<string, string> add = (key, value) => {
                    w.WriteLengthEncodedBytes(Encoding.UTF8.GetBytes(key));
                    w.WriteLengthEncodedBytes(Encoding.UTF8.GetBytes(value));
                };
                add("_client_name", "MySqlConnector");
                add("_client_version", ConnectorVersion.ToString(3));
                add("_os", IsWindows ? "Windows" : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "macOS" : "Linux");
                add("_os_details", RuntimeInformation.OSDescription);
                add("_platform", RuntimeInformation.ProcessArchitecture.ToString());
                if (!seen.Contains("_pid")) {
                    add("_pid", Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
                }
                foreach (var entry in _connectAttributes) {
                    add(entry.Key, entry.Value);
                }
                var block = w.ToMemory().ToArray();
                return new PacketWriter().WriteLengthEncodedBytes(block).ToMemory().ToArray();
            }

            private MysqlError/*!*/ TranslateConnectError(MySqlException/*!*/ e, string/*!*/ where, bool unixSocket) {
                if (e.SqlState != null && e.InnerException == null && e.Number > 0 && e.Number < 65536 && e.Number != (int)MySqlErrorCode.UnableToConnectToHost) {
                    return new MysqlError(e.Number, e.SqlState, e.Message, true);
                }
                SocketException socketError = null;
                for (Exception inner = e; inner != null; inner = inner.InnerException) {
                    socketError = inner as SocketException;
                    if (socketError != null) {
                        break;
                    }
                }
                if (socketError != null && (socketError.SocketErrorCode == SocketError.HostNotFound || socketError.SocketErrorCode == SocketError.NoData ||
                    socketError.SocketErrorCode == SocketError.TryAgain)) {
                    return new MysqlError(ClientError.UnknownHost, "HY000",
                        String.Format("Unknown server host '{0}' ({1})", where, socketError.ErrorCode), true);
                }
                int osError = socketError != null ? SocketErrno(socketError) : Diagnose(where, unixSocket);
                if (osError == HostNotFound) {
                    return new MysqlError(ClientError.UnknownHost, "HY000",
                        String.Format("Unknown server host '{0}' (-2)", where), true);
                }
                if (unixSocket) {
                    return new MysqlError(ClientError.ConnectionError, "HY000",
                        String.Format("Can't connect to local server through socket '{0}' ({1})", where, osError), true);
                }
                if (socketError != null || e.ErrorCode == MySqlErrorCode.UnableToConnectToHost) {
                    return new MysqlError(ClientError.ConnectionError, "HY000",
                        String.Format("Can't connect to server on '{0}' ({1})", where, osError), true);
                }
                if (e.Message.IndexOf("SSL", StringComparison.OrdinalIgnoreCase) >= 0 || e.Message.IndexOf("TLS", StringComparison.OrdinalIgnoreCase) >= 0) {
                    return new MysqlError(2026, "HY000", "SSL connection error: " + e.Message, true);
                }
                return new MysqlError(ClientError.ConnectionError, "HY000", e.Message, true);
            }

            private const int HostNotFound = -2;

            /// <summary>The errno a socket error stands for (on Windows, the WSA code).</summary>
            private static int SocketErrno(SocketException/*!*/ e) {
                if (!IsWindows) {
                    switch (e.SocketErrorCode) {
                        case SocketError.ConnectionRefused: return 111;
                        case SocketError.TimedOut: return 110;
                        case SocketError.HostUnreachable: return 113;
                        case SocketError.NetworkUnreachable: return 101;
                        case SocketError.AddressNotAvailable: return 99;
                        case SocketError.AccessDenied: return 13;
                        case SocketError.HostNotFound:
                        case SocketError.NoData:
                        case SocketError.TryAgain: return HostNotFound;
                    }
                }
                return e.ErrorCode;
            }

            /// <summary>
            /// MySqlConnector reports only that no host could be reached.  libmysqlclient says why,
            /// with the errno; this finds it out the same way, with one more attempt.
            /// </summary>
            private int Diagnose(string/*!*/ where, bool unixSocket) {
                try {
                    if (unixSocket) {
                        if (!File.Exists(where)) {
                            return 2; // ENOENT
                        }
                        using (var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)) {
                            socket.Connect(new UnixDomainSocketEndPoint(where));
                        }
                        return 0;
                    }
                    System.Net.IPAddress[] addresses;
                    System.Net.IPAddress literal;
                    if (System.Net.IPAddress.TryParse(where, out literal)) {
                        addresses = new[] { literal };
                    } else {
                        try {
                            addresses = System.Net.Dns.GetHostAddresses(where);
                        } catch (SocketException) {
                            return HostNotFound;
                        }
                    }
                    int port = _port != 0 ? _port : 3306;
                    if (port < 0 || port > 65535) {
                        return 22; // EINVAL
                    }
                    foreach (var address in addresses) {
                        using (var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)) {
                            var connecting = socket.BeginConnect(address, port, null, null);
                            if (!connecting.AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(Math.Max(1, Math.Min(_connectTimeout > 0 ? _connectTimeout : 5, 5))))) {
                                return 110; // ETIMEDOUT
                            }
                            socket.EndConnect(connecting);
                        }
                    }
                    return 0;
                } catch (SocketException e) {
                    return SocketErrno(e);
                } catch (Exception) {
                    return 0;
                }
            }

            /// <summary>
            /// The [client] and default_group sections of default_file, as libmysqlclient reads
            /// them: they fill in what mysql_real_connect was not given.
            /// </summary>
            private void ReadDefaultsFile() {
                if (_defaultFile == null) {
                    return;
                }
                string[] lines;
                try {
                    lines = File.ReadAllLines(_defaultFile);
                } catch (Exception) {
                    return;
                }
                var groups = new HashSet<string>(StringComparer.Ordinal) { "client", "client-server", "client-mariadb" };
                if (_defaultGroup != null) {
                    groups.Add(_defaultGroup);
                }
                bool active = false;
                foreach (var raw in lines) {
                    string line = raw.Trim();
                    if (line.Length == 0 || line[0] == '#' || line[0] == ';') {
                        continue;
                    }
                    if (line[0] == '[') {
                        int close = line.IndexOf(']');
                        active = close > 0 && groups.Contains(line.Substring(1, close - 1).Trim());
                        continue;
                    }
                    if (!active) {
                        continue;
                    }
                    int eq = line.IndexOf('=');
                    string key = (eq < 0 ? line : line.Substring(0, eq)).Trim().Replace('_', '-');
                    string value = eq < 0 ? "" : line.Substring(eq + 1).Trim();
                    if (value.Length >= 2 && (value[0] == '"' || value[0] == '\'') && value[value.Length - 1] == value[0]) {
                        value = value.Substring(1, value.Length - 2);
                    }
                    switch (key) {
                        case "host": if (_host == null) _host = value; break;
                        case "user": if (_user == null) _user = value; break;
                        case "password": if (_password == null) _password = value; break;
                        case "port": if (_port == 0) Int32.TryParse(value, out _port); break;
                        case "socket": if (_unixSocket == null) _unixSocket = value; break;
                        case "database": if (_database == null) _database = value; break;
                        case "default-character-set": if (Charsets.NameToRuby.ContainsKey(value)) _charsetName = value; break;
                        case "init-command": if (_initCommand == null) _initCommand = value; break;
                        case "ssl-ca": if (_sslCa == null) _sslCa = value; break;
                        case "ssl-cert": if (_sslCert == null) _sslCert = value; break;
                        case "ssl-key": if (_sslKey == null) _sslKey = value; break;
                        case "connect-timeout": if (_connectTimeout == 0) Int32.TryParse(value, out _connectTimeout); break;
                    }
                }
            }

            /// <summary>COM_SET_OPTION: what mysql_set_server_option sends.</summary>
            internal bool SetMultiStatements(bool on) {
                var payload = new PacketWriter().Write(Command.SetOption).WriteUInt16(on ? 0 : 1);
                StartCommand(payload);
                byte[] reply = _wire.Receive();
                if (reply.Length > 0 && reply[0] == 0x00 && !IsEndOfRows(reply)) {
                    ApplyOk(OkPacket.Parse(reply, _wire.SessionTrack));
                } else if (reply.Length > 0 && reply[0] == 0xFE) {
                    ApplyEndOfRows(reply);
                }
                _multiStatements = on;
                return true;
            }

            /// <summary>A statement whose results nobody wants (SET NAMES, init_command): run, then drained.</summary>
            private void RunSilently(byte[]/*!*/ sql) {
                SendQuery(sql);
                while (true) {
                    ReadQueryResult();
                    if (_status == Status.GetResult) {
                        StoreRows();
                    }
                    if ((_serverStatus & StatusFlags.MoreResultsExist) == 0) {
                        break;
                    }
                }
            }

            /// <summary>COM_QUERY.  With query attributes negotiated, an empty attribute set comes first.</summary>
            internal void SendQuery(byte[]/*!*/ sql) {
                var payload = new PacketWriter().Write(Command.Query);
                if (_wire != null && _wire.QueryAttributes) {
                    payload.WriteLengthEncodedInteger(0).WriteLengthEncodedInteger(1);
                }
                payload.Write(sql);
                StartCommand(payload);
            }

            /// <summary>mysql_reconnect: a fresh connection with the same options; statements do not survive it.</summary>
            internal void Reconnect() {
                var old = _wire;
                _wire = null;
                if (old != null) {
                    old.Break();
                }
                _status = Status.Ready;
                _serverStatus = 0;
                _useResult = null;
                RealConnect();
                _statementGeneration++;
            }

            /// <summary>Bumped on every reconnect: statements prepared on an older connection are gone.</summary>
            internal int _statementGeneration;

            #endregion

            #region Options (mysql_options)

            private bool SetOption(object value, Action/*!*/ apply) {
                RequireNotConnected();
                if (value == null) {
                    return false;
                }
                apply();
                return true;
            }

            private static int CheckTimeout(Client/*!*/ self, object value, string/*!*/ name) {
                if (!(value is int)) {
                    throw CheckTypeError(self.Context, value, "Integer");
                }
                int sec = (int)value;
                if (sec < 0) {
                    throw MakeError(self.Context, String.Format("{0} must be a positive integer, you passed {1}", name, sec));
                }
                return sec;
            }

            [RubyMethod("reconnect=")]
            public static bool SetReconnect(Client/*!*/ self, object value) {
                return self.SetOption(value, () => self._reconnectEnabled = !(value is bool) || (bool)value);
            }

            [RubyMethod("connect_timeout=", RubyMethodAttributes.PrivateInstance)]
            public static bool SetConnectTimeout(Client/*!*/ self, object value) {
                int sec = CheckTimeout(self, value, "connect_timeout");
                return self.SetOption(value, () => self._connectTimeout = sec);
            }

            [RubyMethod("read_timeout=", RubyMethodAttributes.PrivateInstance)]
            public static bool SetReadTimeout(Client/*!*/ self, object value) {
                int sec = CheckTimeout(self, value, "read_timeout");
                self.Context.SetInstanceVariable(self, "@read_timeout", value);
                return self.SetOption(value, () => self._readTimeoutOption = sec);
            }

            [RubyMethod("write_timeout=", RubyMethodAttributes.PrivateInstance)]
            public static bool SetWriteTimeout(Client/*!*/ self, object value) {
                CheckTimeout(self, value, "write_timeout");
                // MySqlConnector has no write timeout; the value is accepted and has no effect.
                return self.SetOption(value, () => { });
            }

            [RubyMethod("local_infile=", RubyMethodAttributes.PrivateInstance)]
            public static bool SetLocalInfile(Client/*!*/ self, object value) {
                return self.SetOption(value, () => self._localInfile = !(value is bool) || (bool)value);
            }

            [RubyMethod("charset_name=", RubyMethodAttributes.PrivateInstance)]
            public static object SetCharsetName(Client/*!*/ self, object value) {
                var name = value as MutableString;
                if (name == null) {
                    throw CheckTypeError(self.Context, value, "String");
                }
                string rubyName;
                if (!Charsets.NameToRuby.TryGetValue(name.ToString(), out rubyName) || rubyName == null) {
                    var inspect = self.Context.Inspect(name);
                    throw MakeError(self.Context, String.Format("Unsupported charset: '{0}'", inspect.ToString()));
                }
                self._encoding = self.Context.GetRubyEncoding(rubyName);
                self._charsetName = name.ToString();
                return value;
            }

            [RubyMethod("secure_auth=", RubyMethodAttributes.PrivateInstance)]
            public static bool SetSecureAuth(Client/*!*/ self, object value) {
                // MYSQL_SECURE_AUTH was removed in MySQL 8.0; mysql2 answers false there too.
                return false;
            }

            [RubyMethod("default_file=", RubyMethodAttributes.PrivateInstance)]
            public static bool SetDefaultFile(Client/*!*/ self, object value) {
                return self.SetOption(value, () => self._defaultFile = StringArg(self.Context, value));
            }

            [RubyMethod("default_group=", RubyMethodAttributes.PrivateInstance)]
            public static bool SetDefaultGroup(Client/*!*/ self, object value) {
                return self.SetOption(value, () => self._defaultGroup = StringArg(self.Context, value));
            }

            [RubyMethod("init_command=", RubyMethodAttributes.PrivateInstance)]
            public static bool SetInitCommand(Client/*!*/ self, object value) {
                return self.SetOption(value, () => self._initCommand = StringArg(self.Context, value));
            }

            [RubyMethod("get_server_public_key=", RubyMethodAttributes.PrivateInstance)]
            public static bool SetGetServerPublicKey(Client/*!*/ self, object value) {
                return self.SetOption(value, () => self._getServerPublicKey = !(value is bool) || (bool)value);
            }

            [RubyMethod("default_auth=", RubyMethodAttributes.PrivateInstance)]
            public static bool SetDefaultAuth(Client/*!*/ self, object value) {
                // MySqlConnector picks the plugin the server asks for; the hint is not needed.
                return self.SetOption(value, () => self._defaultAuth = StringArg(self.Context, value));
            }

            [RubyMethod("enable_cleartext_plugin=", RubyMethodAttributes.PrivateInstance)]
            public static bool SetEnableCleartextPlugin(Client/*!*/ self, object value) {
                return self.SetOption(value, () => self._enableCleartextPlugin = !(value is bool) || (bool)value);
            }

            [RubyMethod("ssl_set", RubyMethodAttributes.PrivateInstance)]
            public static Client/*!*/ SslSet(Client/*!*/ self, object key, object cert, object ca, object capath, object cipher) {
                self._sslKey = StringArg(self.Context, key);
                self._sslCert = StringArg(self.Context, cert);
                self._sslCa = StringArg(self.Context, ca);
                self._sslCapath = StringArg(self.Context, capath);
                self._sslCipher = StringArg(self.Context, cipher);
                return self;
            }

            [RubyMethod("ssl_mode=", RubyMethodAttributes.PrivateInstance)]
            public static object SetSslMode(Client/*!*/ self, object setting) {
                int val = ToInt(self.Context, setting);
                if (val < 1 || val > 5) {
                    throw MakeError(self.Context, String.Format("ssl_mode= takes DISABLED, PREFERRED, REQUIRED, VERIFY_CA, VERIFY_IDENTITY, you passed: {0}", val));
                }
                self._sslMode = val;
                return 0;
            }

            [RubyMethod("automatic_close?")]
            public static bool GetAutomaticClose(Client/*!*/ self) {
                return self._automaticClose;
            }

            [RubyMethod("automatic_close=")]
            public static object SetAutomaticClose(RubyContext/*!*/ context, Client/*!*/ self, object value) {
                if (Protocols.IsTrue(value)) {
                    self._automaticClose = true;
                } else if (IsWindows) {
                    context.ReportWarning("Connections are always closed by garbage collector on Windows");
                } else {
                    self._automaticClose = false;
                }
                return value;
            }

            #endregion

            #region Closing

            [RubyMethod("close")]
            public static object Close(Client/*!*/ self) {
                if (self._initialized && !self._closed) {
                    if (self._wire != null) {
                        self._wire.Close();
                    }
                    self._closed = true;
                    self._reconnectEnabled = false;
                    self._activeFiber = null;
                    self._activeThread = null;
                    self._status = Status.Ready;
                    self._useResult = null;
                }
                return null;
            }

            [RubyMethod("closed?")]
            public static bool IsClosed(Client/*!*/ self) {
                return !self.IsConnected;
            }

            /// <summary>
            /// mysql2's disconnect_and_raise / invalidate_fd: a query was abandoned half way,
            /// so the connection can no longer be trusted.  Unlike a close, reconnect stays on.
            /// </summary>
            internal void Invalidate() {
                _activeFiber = null;
                _activeThread = null;
                if (_wire != null) {
                    _wire.Break();
                }
                _status = Status.Ready;
                _serverStatus = 0;
                _useResult = null;
            }

            #endregion

            #region Queries

            /// <summary>rb_mysql_client_set_active_fiber.</summary>
            internal void SetActiveFiber() {
                var sites = Sites.Get(Context);
                object current = sites.Call(sites.FiberClass, "current");
                if (_activeFiber == null) {
                    _activeFiber = current;
                    _activeThread = Thread.CurrentThread;
                } else if (_activeFiber == current) {
                    throw MakeError(Context, "This connection is still waiting for a result, try again once you have the result");
                } else {
                    var inspect = Context.Inspect(_activeFiber);
                    throw MakeError(Context, "This connection is in use by: " + inspect.ToString());
                }
            }

            /// <summary>What Thread#raise and Timeout get to interrupt while a query is waiting.</summary>
            internal static void CheckInterrupts() {
                RubyUtils.CheckAsyncException(true);
            }

            [RubyMethod("_query", RubyMethodAttributes.PrivateInstance)]
            public static object Query(RubyContext/*!*/ context, Client/*!*/ self, object sql, object current) {
                self.RequireConnected();
                if (!(current is Hash)) {
                    throw CheckTypeError(context, current, "Hash");
                }
                context.SetInstanceVariable(self, "@current_query_options", current);
                var sqlString = sql as MutableString;
                if (sqlString == null) {
                    throw CheckTypeError(context, sql, "String");
                }
                byte[] bytes = ExportTo(context, sqlString, self.ConnectionEncoding).ToByteArray();

                self.SetActiveFiber();

                // do_send_query, under disconnect_and_raise
                try {
                    self.SendQuery(bytes);
                } catch (MysqlError e) {
                    self.SetError(e);
                    self.Invalidate();
                    throw self.LastError();
                } catch (Exception) {
                    self.Invalidate();
                    throw;
                }

                var options = (Hash)current;
                object async;
                if (options.TryGetValue(context.CreateAsciiSymbol("async"), out async) && async is bool && (bool)async) {
                    return null;
                }

                // do_query: wait for the answer, under disconnect_and_raise
                object readTimeout;
                context.TryGetInstanceVariable(self, "@read_timeout", out readTimeout);
                int? timeout = null;
                if (readTimeout != null) {
                    if (!(readTimeout is int)) {
                        self.Invalidate();
                        throw CheckTypeError(context, readTimeout, "Integer");
                    }
                    if ((int)readTimeout < 0) {
                        self.Invalidate();
                        throw MakeError(context, String.Format("read_timeout must be a positive integer, you passed {0}", readTimeout));
                    }
                    timeout = (int)readTimeout;
                }
                bool ready;
                try {
                    ready = self._wire.WaitReadable(timeout, CheckInterrupts);
                } catch (Exception) {
                    self.Invalidate();
                    throw;
                }
                if (!ready) {
                    self.Invalidate();
                    throw MakeError(context, Sites.Get(context).TimeoutErrorClass,
                        String.Format("Timeout waiting for a response from the last query. (waited {0} seconds)", timeout));
                }

                // rb_ensure(rb_mysql_client_async_result, disconnect_and_mark_inactive)
                try {
                    return AsyncResult(context, self);
                } finally {
                    if (self._activeFiber != null) {
                        self.Invalidate();
                    }
                }
            }

            [RubyMethod("async_result")]
            public static object AsyncResult(RubyContext/*!*/ context, Client/*!*/ self) {
                if (self._activeFiber == null) {
                    return null;
                }
                self.RequireConnected();
                try {
                    self.ReadQueryResult();
                } catch (MysqlError e) {
                    self._activeFiber = null;
                    self._activeThread = null;
                    throw self.Raise(e);
                }
                self._wrapperAffectedRows = self._affectedRows == ulong.MaxValue ? -1 : (long)self._affectedRows;

                object currentOptions;
                context.TryGetInstanceVariable(self, "@current_query_options", out currentOptions);
                var options = currentOptions as Hash;
                object stream = null;
                if (options != null) {
                    options.TryGetValue(context.CreateAsciiSymbol("stream"), out stream);
                }
                bool streaming = stream is bool && (bool)stream;

                Result result;
                try {
                    result = self.MakeResult(context, options, streaming);
                } catch (MysqlError e) {
                    self._activeFiber = null;
                    self._activeThread = null;
                    throw self.Raise(e);
                }
                self._activeFiber = null;
                self._activeThread = null;
                return result;
            }

            /// <summary>
            /// nogvl_store_result / nogvl_use_result, then rb_mysql_result_to_obj.  null when the
            /// statement had no result set.
            /// </summary>
            internal Result MakeResult(RubyContext/*!*/ context, Hash options, bool streaming) {
                if (_status != Status.GetResult) {
                    return null;
                }
                var fields = _fields;
                List<byte[]> rows = null;
                if (streaming) {
                    _status = Status.UseResult;
                } else {
                    rows = StoreRows();
                }
                var copy = options != null ? new Hash(options) : new Hash(context);
                var result = new Result(context, this, null, fields, rows, copy, streaming, false);
                if (streaming) {
                    _useResult = result;
                }
                SetServerFlags(context, result);
                return result;
            }

            /// <summary>rb_mysql_set_server_query_flags.</summary>
            internal void SetServerFlags(RubyContext/*!*/ context, RubyObject/*!*/ result) {
                var flags = new Hash(context);
                flags[context.CreateAsciiSymbol("no_good_index_used")] = (_serverStatus & StatusFlags.NoGoodIndexUsed) != 0;
                flags[context.CreateAsciiSymbol("no_index_used")] = (_serverStatus & StatusFlags.NoIndexUsed) != 0;
                flags[context.CreateAsciiSymbol("query_was_slow")] = (_serverStatus & StatusFlags.QueryWasSlow) != 0;
                context.SetInstanceVariable(result, "@server_flags", flags);
            }

            [RubyMethod("abandon_results!")]
            public static object AbandonResults(RubyContext/*!*/ context, Client/*!*/ self) {
                while ((self._serverStatus & StatusFlags.MoreResultsExist) != 0) {
                    try {
                        int ret = self.NextResultInternal();
                        if (ret > 0) {
                            throw self.LastError();
                        }
                        self.StoreRows();
                    } catch (MysqlError e) {
                        throw self.Raise(e);
                    }
                }
                return null;
            }

            /// <summary>mysql_next_result: 0 read another result, -1 there is none, >0 an error.</summary>
            internal int NextResultInternal() {
                if (_status != Status.Ready) {
                    SetError(MysqlError.Client(ClientError.CommandsOutOfSync, false));
                    return 1;
                }
                ClearError();
                _affectedRows = ulong.MaxValue;
                if ((_serverStatus & StatusFlags.MoreResultsExist) == 0) {
                    return -1;
                }
                if (!IsConnected) {
                    SetError(MysqlError.Client(ClientError.ServerLost, true));
                    return 1;
                }
                try {
                    ReadQueryResult();
                } catch (MysqlError e) {
                    SetError(e);
                    return 1;
                }
                return 0;
            }

            [RubyMethod("more_results?")]
            public static bool MoreResults(Client/*!*/ self) {
                return (self._serverStatus & StatusFlags.MoreResultsExist) != 0;
            }

            [RubyMethod("next_result")]
            public static bool NextResult(Client/*!*/ self) {
                int ret = self.NextResultInternal();
                if (ret > 0) {
                    throw self.LastError();
                }
                return ret == 0;
            }

            [RubyMethod("store_result")]
            public static object StoreResult(RubyContext/*!*/ context, Client/*!*/ self) {
                object currentOptions;
                context.TryGetInstanceVariable(self, "@current_query_options", out currentOptions);
                if (self._status != Status.GetResult) {
                    if (self._status == Status.UseResult) {
                        throw self.Raise(MysqlError.Client(ClientError.CommandsOutOfSync, false));
                    }
                    return null;
                }
                if (!(currentOptions is Hash)) {
                    throw CheckTypeError(context, currentOptions, "Hash");
                }
                try {
                    var fields = self._fields;
                    var rows = self.StoreRows();
                    return new Result(context, self, null, fields, rows, new Hash((Hash)currentOptions), false, false);
                } catch (MysqlError e) {
                    throw self.Raise(e);
                }
            }

            #endregion

            #region Escaping

            /// <summary>mysql_escape_string / mysql_real_escape_string.</summary>
            internal static byte[]/*!*/ Escape(byte[]/*!*/ from, string charset, bool noBackslashEscapes, out bool changed) {
                var to = new List<byte>(from.Length + 8);
                changed = false;
                int multibyte = MultibyteKind(charset);
                for (int i = 0; i < from.Length; i++) {
                    byte b = from[i];
                    int mb = (multibyte != 0) ? MultibyteLength(multibyte, from, i) : 0;
                    if (mb > 1) {
                        for (int k = 0; k < mb; k++) {
                            to.Add(from[i + k]);
                        }
                        i += mb - 1;
                        continue;
                    }
                    if (noBackslashEscapes) {
                        if (b == (byte)'\'') {
                            to.Add(b);
                            changed = true;
                        }
                        to.Add(b);
                        continue;
                    }
                    byte escape = 0;
                    switch (b) {
                        case 0: escape = (byte)'0'; break;
                        case (byte)'\n': escape = (byte)'n'; break;
                        case (byte)'\r': escape = (byte)'r'; break;
                        case (byte)'\\': escape = (byte)'\\'; break;
                        case (byte)'\'': escape = (byte)'\''; break;
                        case (byte)'"': escape = (byte)'"'; break;
                        case 0x1A: escape = (byte)'Z'; break;
                    }
                    if (escape != 0) {
                        to.Add((byte)'\\');
                        to.Add(escape);
                        changed = true;
                    } else {
                        to.Add(b);
                    }
                }
                return to.ToArray();
            }

            // Character sets whose multibyte characters can contain an ASCII byte (0x5C, 0x27, ...)
            // after the lead byte; mysql_real_escape_string must not split those.
            private static int MultibyteKind(string charset) {
                switch (charset) {
                    case "big5": return 1;
                    case "sjis": case "cp932": return 2;
                    case "gbk": return 3;
                    case "gb18030": return 4;
                    default: return 0;
                }
            }

            private static int MultibyteLength(int kind, byte[]/*!*/ s, int i) {
                int lead = s[i];
                if (i + 1 >= s.Length) {
                    return 0;
                }
                int trail = s[i + 1];
                switch (kind) {
                    case 1: // big5
                        return (lead >= 0xA1 && lead <= 0xF9 && ((trail >= 0x40 && trail <= 0x7E) || (trail >= 0xA1 && trail <= 0xFE))) ? 2 : 0;
                    case 2: // sjis, cp932
                        return (((lead >= 0x81 && lead <= 0x9F) || (lead >= 0xE0 && lead <= 0xFC)) &&
                            ((trail >= 0x40 && trail <= 0x7E) || (trail >= 0x80 && trail <= 0xFC))) ? 2 : 0;
                    case 3: // gbk
                        return (lead >= 0x81 && lead <= 0xFE && trail >= 0x40 && trail <= 0xFE && trail != 0x7F) ? 2 : 0;
                    case 4: // gb18030
                        if (lead < 0x81 || lead > 0xFE) {
                            return 0;
                        }
                        if (trail >= 0x30 && trail <= 0x39) {
                            return (i + 3 < s.Length && s[i + 2] >= 0x81 && s[i + 2] <= 0xFE && s[i + 3] >= 0x30 && s[i + 3] <= 0x39) ? 4 : 0;
                        }
                        return (trail >= 0x40 && trail <= 0xFE && trail != 0x7F) ? 2 : 0;
                    default:
                        return 0;
                }
            }

            [RubyMethod("escape", RubyMethodAttributes.PublicSingleton)]
            public static MutableString/*!*/ EscapeString(RubyContext/*!*/ context, RubyClass/*!*/ self, object str) {
                var s = str as MutableString;
                if (s == null) {
                    throw CheckTypeError(context, str, "String");
                }
                bool changed;
                byte[] escaped = Escape(s.ToByteArray(), null, false, out changed);
                if (!changed) {
                    return s;
                }
                return MutableString.CreateBinary(escaped, s.Encoding);
            }

            [RubyMethod("escape")]
            public static MutableString/*!*/ RealEscape(RubyContext/*!*/ context, Client/*!*/ self, object str) {
                self.RequireConnected();
                var s = str as MutableString;
                if (s == null) {
                    throw CheckTypeError(context, str, "String");
                }
                RubyEncoding defaultInternal = context.DefaultInternalEncoding;
                RubyEncoding connectionEncoding = self.ConnectionEncoding;
                s = ExportTo(context, s, connectionEncoding);
                bool changed;
                byte[] escaped = Escape(s.ToByteArray(), self._charsetName,
                    (self._serverStatus & StatusFlags.NoBackslashEscapes) != 0, out changed);
                if (!changed) {
                    return defaultInternal != null ? ExportTo(context, s, defaultInternal) : s;
                }
                var result = MutableString.CreateBinary(escaped, connectionEncoding);
                return defaultInternal != null ? ExportTo(context, result, defaultInternal) : result;
            }

            #endregion

            #region Information

            [RubyMethod("info", RubyMethodAttributes.PublicSingleton)]
            public static Hash/*!*/ Info(RubyContext/*!*/ context, RubyClass/*!*/ self) {
                // The client library is MySqlConnector; its version is what this reports, the way
                // mysql2 built on MariaDB Connector/C reports that library's version.
                var version = ConnectorVersion;
                string text = version.ToString(3);
                var info = new Hash(context);
                info[context.CreateAsciiSymbol("id")] = Protocols.Normalize((long)version.Major * 10000 + version.Minor * 100 + version.Build);
                info[context.CreateAsciiSymbol("version")] = MutableString.CreateBinary(Encoding.ASCII.GetBytes(text), RubyEncoding.Ascii);
                info[context.CreateAsciiSymbol("header_version")] = MutableString.CreateBinary(Encoding.ASCII.GetBytes(text), RubyEncoding.Ascii);
                return info;
            }

            /// <summary>MySqlConnector's package version (its assembly version stays 2.0.0.0 across 2.x).</summary>
            internal static Version/*!*/ ConnectorVersion {
                get {
                    var assembly = typeof(MySqlConnection).Assembly;
                    var informational = (System.Reflection.AssemblyInformationalVersionAttribute)Attribute.GetCustomAttribute(
                        assembly, typeof(System.Reflection.AssemblyInformationalVersionAttribute));
                    if (informational != null) {
                        string text = informational.InformationalVersion;
                        int end = 0;
                        while (end < text.Length && (Char.IsDigit(text[end]) || text[end] == '.')) {
                            end++;
                        }
                        Version parsed;
                        if (Version.TryParse(text.Substring(0, end), out parsed)) {
                            return new Version(parsed.Major, parsed.Minor, Math.Max(parsed.Build, 0));
                        }
                    }
                    var v = assembly.GetName().Version;
                    return new Version(v.Major, v.Minor, Math.Max(v.Build, 0));
                }
            }

            [RubyMethod("server_info")]
            public static Hash/*!*/ ServerInfo(RubyContext/*!*/ context, Client/*!*/ self) {
                self.RequireConnected();
                var version = new Hash(context);
                version[context.CreateAsciiSymbol("id")] = Protocols.Normalize(self._serverVersion);
                var info = MutableString.CreateBinary(Encoding.UTF8.GetBytes(self._serverInfo ?? ""), self.ConnectionEncoding);
                if (context.DefaultInternalEncoding != null) {
                    info = ExportTo(context, info, context.DefaultInternalEncoding);
                }
                version[context.CreateAsciiSymbol("version")] = info;
                return version;
            }

            [RubyMethod("socket")]
            public static object Socket(Client/*!*/ self) {
                if (IsWindows) {
                    throw MakeError(self.Context, "Raw access to the mysql file descriptor isn't supported on Windows");
                }
                self.RequireConnected();
                var socket = self._wire != null ? self._wire.Socket : null;
                if (socket == null) {
                    throw MakeError(self.Context, "MySQL client is not connected");
                }
                return Protocols.Normalize(socket.Handle.ToInt64());
            }

            [RubyMethod("last_id")]
            public static object LastId(Client/*!*/ self) {
                self.RequireConnected();
                return Protocols.Normalize(self._insertId);
            }

            [RubyMethod("affected_rows")]
            public static object AffectedRows(Client/*!*/ self) {
                self.RequireConnected();
                if (self._wrapperAffectedRows == -1) {
                    throw self.LastError();
                }
                return Protocols.Normalize((ulong)self._wrapperAffectedRows);
            }

            [RubyMethod("thread_id")]
            public static object ThreadId(Client/*!*/ self) {
                self.RequireConnected();
                return Protocols.Normalize(self._threadId);
            }

            [RubyMethod("warning_count")]
            public static int WarningCount(Client/*!*/ self) {
                return self._warningCount;
            }

            [RubyMethod("query_info_string")]
            public static MutableString QueryInfoString(Client/*!*/ self) {
                return self._info == null ? null : MutableString.CreateBinary(self._info, RubyEncoding.UTF8);
            }

            [RubyMethod("ssl_cipher")]
            public static MutableString SslCipher(Client/*!*/ self) {
                var ssl = self._wire != null && !self._wire.IsBroken ? self._wire.SslStream : null;
                if (ssl == null) {
                    return null;
                }
                string name;
                try {
                    name = OpenSslCipherName(ssl.NegotiatedCipherSuite.ToString());
                } catch (Exception) {
                    return null;
                }
                return MutableString.CreateBinary(Encoding.UTF8.GetBytes(name), RubyEncoding.UTF8);
            }

            /// <summary>
            /// .NET names cipher suites the IANA way; OpenSSL (and the server's Ssl_cipher) the
            /// OpenSSL way.  TLS 1.3 suites are spelled alike; the TLS 1.2 ones are translated.
            /// </summary>
            internal static string/*!*/ OpenSslCipherName(string/*!*/ iana) {
                if (iana.StartsWith("TLS_AES_", StringComparison.Ordinal) || iana.StartsWith("TLS_CHACHA20_", StringComparison.Ordinal)) {
                    return iana;
                }
                string s = iana;
                if (s.StartsWith("TLS_", StringComparison.Ordinal)) {
                    s = s.Substring(4);
                }
                s = s.Replace("_WITH_", "_");
                s = s.Replace("ECDHE_ECDSA", "ECDHE-ECDSA").Replace("ECDHE_RSA", "ECDHE-RSA").Replace("DHE_RSA", "DHE-RSA");
                s = s.Replace("AES_128_GCM", "AES128-GCM").Replace("AES_256_GCM", "AES256-GCM")
                    .Replace("AES_128_CBC", "AES128").Replace("AES_256_CBC", "AES256")
                    .Replace("CHACHA20_POLY1305", "CHACHA20-POLY1305");
                s = s.Replace("RSA_AES", "AES");
                return s.Replace('_', '-');
            }

            [RubyMethod("encoding")]
            public static RubyEncoding GetEncoding(Client/*!*/ self) {
                return self._encoding;
            }

            [RubyMethod("session_track")]
            public static object SessionTrack(RubyContext/*!*/ context, Client/*!*/ self, [DefaultProtocol]int type) {
                self.RequireConnected();
                if (self._sessionState == null) {
                    return null;
                }
                RubyArray result = null;
                foreach (var entry in self._sessionState) {
                    if (entry.Key == type) {
                        if (result == null) {
                            result = new RubyArray();
                        }
                        result.Add(MutableString.CreateBinary(entry.Value));
                    }
                }
                return result;
            }

            [RubyMethod("database")]
            public static MutableString Database(Client/*!*/ self) {
                return self._db == null ? null : MutableString.CreateBinary(self._db);
            }

            [RubyMethod("ping")]
            public static bool Ping(Client/*!*/ self) {
                if (!self.IsConnected) {
                    return false;
                }
                for (int attempt = 0; attempt < 2; attempt++) {
                    try {
                        self.StartCommand(new PacketWriter().Write(Command.Ping));
                        byte[] reply = self._wire.Receive();
                        if (reply.Length > 0 && reply[0] == 0x00) {
                            self.ApplyOk(OkPacket.Parse(reply, self._wire.SessionTrack));
                        }
                        return true;
                    } catch (MysqlError e) {
                        self.SetError(e);
                        if (!(e.Disconnected && self._reconnectEnabled)) {
                            return false;
                        }
                    }
                }
                return false;
            }

            [RubyMethod("select_db")]
            public static object SelectDb(RubyContext/*!*/ context, Client/*!*/ self, object db) {
                self.RequireConnected();
                var name = db as MutableString;
                if (name == null) {
                    name = Sites.Get(context).Call(db, "to_str") as MutableString;
                    if (name == null) {
                        throw CheckTypeError(context, db, "String");
                    }
                }
                byte[] bytes = name.ToByteArray();
                try {
                    self.StartCommand(new PacketWriter().Write(Command.InitDb).Write(bytes));
                    byte[] reply = self._wire.Receive();
                    self.ApplyOk(OkPacket.Parse(reply, self._wire.SessionTrack));
                    self._db = bytes;
                } catch (MysqlError e) {
                    throw self.Raise(e);
                }
                return db;
            }

            [RubyMethod("set_server_option")]
            public static bool SetServerOption(Client/*!*/ self, [DefaultProtocol]int value) {
                try {
                    if (value == 0 || value == 1) {
                        return self.SetMultiStatements(value == 0);
                    }
                    // Anything else is an unknown option to the server (ER_UNKNOWN_COM_ERROR).
                    var payload = new PacketWriter().Write(Command.SetOption).WriteUInt16(value);
                    self.StartCommand(payload);
                    self._wire.Receive();
                    return true;
                } catch (MysqlError e) {
                    self.SetError(e);
                    return false;
                }
            }

            [RubyMethod("prepare")]
            public static Statement/*!*/ Prepare(RubyContext/*!*/ context, Client/*!*/ self, object sql) {
                self.RequireConnected();
                return Statement.Create(context, self, sql);
            }

            #endregion

            #region Constants

            [RubyConstant("LONG_PASSWORD")] public const int LONG_PASSWORD = 0; // as mysql2 built on MariaDB Connector/C has it
            [RubyConstant("FOUND_ROWS")] public const int FOUND_ROWS = (int)ClientFlag.FoundRows;
            [RubyConstant("LONG_FLAG")] public const int LONG_FLAG = (int)ClientFlag.LongFlag;
            [RubyConstant("CONNECT_WITH_DB")] public const int CONNECT_WITH_DB = (int)ClientFlag.ConnectWithDb;
            [RubyConstant("NO_SCHEMA")] public const int NO_SCHEMA = (int)ClientFlag.NoSchema;
            [RubyConstant("COMPRESS")] public const int COMPRESS = (int)ClientFlag.Compress;
            [RubyConstant("ODBC")] public const int ODBC = (int)ClientFlag.Odbc;
            [RubyConstant("LOCAL_FILES")] public const int LOCAL_FILES = (int)ClientFlag.LocalFiles;
            [RubyConstant("IGNORE_SPACE")] public const int IGNORE_SPACE = (int)ClientFlag.IgnoreSpace;
            [RubyConstant("PROTOCOL_41")] public const int PROTOCOL_41 = (int)ClientFlag.Protocol41;
            [RubyConstant("INTERACTIVE")] public const int INTERACTIVE = (int)ClientFlag.Interactive;
            [RubyConstant("SSL")] public const int SSL = (int)ClientFlag.Ssl;
            [RubyConstant("IGNORE_SIGPIPE")] public const int IGNORE_SIGPIPE = (int)ClientFlag.IgnoreSigpipe;
            [RubyConstant("TRANSACTIONS")] public const int TRANSACTIONS = (int)ClientFlag.Transactions;
            [RubyConstant("RESERVED")] public const int RESERVED = (int)ClientFlag.Reserved;
            [RubyConstant("SECURE_CONNECTION")] public const int SECURE_CONNECTION = (int)ClientFlag.SecureConnection;
            [RubyConstant("OPTION_MULTI_STATEMENTS_ON")] public const int OPTION_MULTI_STATEMENTS_ON = 0;
            [RubyConstant("OPTION_MULTI_STATEMENTS_OFF")] public const int OPTION_MULTI_STATEMENTS_OFF = 1;
            [RubyConstant("MULTI_STATEMENTS")] public const int MULTI_STATEMENTS = (int)ClientFlag.MultiStatements;
            [RubyConstant("PS_MULTI_RESULTS")] public const int PS_MULTI_RESULTS = (int)ClientFlag.PsMultiResults;
            [RubyConstant("SSL_VERIFY_SERVER_CERT")] public const int SSL_VERIFY_SERVER_CERT = (int)ClientFlag.SslVerifyServerCert;
            // REMEMBER_OPTIONS (1 << 31) is set in mysql2/mysql2.rb: it does not fit an int.
            [RubyConstant("CONNECT_ATTRS")] public const int CONNECT_ATTRS = (int)ClientFlag.ConnectAttrs;
            [RubyConstant("SESSION_TRACK")] public const int SESSION_TRACK = (int)ClientFlag.SessionTrack;
            [RubyConstant("SESSION_TRACK_SYSTEM_VARIABLES")] public const int SESSION_TRACK_SYSTEM_VARIABLES = 0;
            [RubyConstant("SESSION_TRACK_SCHEMA")] public const int SESSION_TRACK_SCHEMA = 1;
            [RubyConstant("SESSION_TRACK_STATE_CHANGE")] public const int SESSION_TRACK_STATE_CHANGE = 2;
            [RubyConstant("SESSION_TRACK_GTIDS")] public const int SESSION_TRACK_GTIDS = 3;
            [RubyConstant("SESSION_TRACK_TRANSACTION_CHARACTERISTICS")] public const int SESSION_TRACK_TRANSACTION_CHARACTERISTICS = 4;
            [RubyConstant("SESSION_TRACK_TRANSACTION_STATE")] public const int SESSION_TRACK_TRANSACTION_STATE = 5;
            [RubyConstant("SSL_MODE_DISABLED")] public const int SSL_MODE_DISABLED = 1;
            [RubyConstant("SSL_MODE_PREFERRED")] public const int SSL_MODE_PREFERRED = 2;
            [RubyConstant("SSL_MODE_REQUIRED")] public const int SSL_MODE_REQUIRED = 3;
            [RubyConstant("SSL_MODE_VERIFY_CA")] public const int SSL_MODE_VERIFY_CA = 4;
            [RubyConstant("SSL_MODE_VERIFY_IDENTITY")] public const int SSL_MODE_VERIFY_IDENTITY = 5;

            #endregion
        }

        #endregion
    }
}
