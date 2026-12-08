/* ****************************************************************************
 *
 * IronRuby's pg gem: PG::Connection (pg_connection.c) over PgConn.
 *
 * The methods follow pg_connection.c one by one, down to the messages of the errors
 * they raise; where libpq would be asked something, PgConn answers.  lib/pg/connection.rb
 * (vendored unchanged) builds the connect/exec/reset/cancel flows on top of these.
 *
 * This source code is subject to terms and conditions of the Apache License,
 * Version 2.0. A copy of the license can be found in the License.html file at
 * the root of this distribution.
 *
 * ***************************************************************************/

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using IronRuby.Builtins;
using IronRuby.Runtime;
using IronRuby.StandardLibrary.Sockets;
using Microsoft.Scripting.Runtime;
using static IronRuby.StandardLibrary.Pg.PgModule;

namespace IronRuby.StandardLibrary.Pg {

    public static partial class PgModule {

        [RubyClass("Connection")]
        public class PgConnection : RubyObject, IMemorySized {
            long IMemorySized.ExtraMemorySize {
                get { return 152; }   // sizeof(t_pg_connection), as pgconn_memsize reports it
            }

            internal PgConn Conn;
            internal RubyIO SocketIO;
            internal Proc NoticeReceiver;
            internal Proc NoticeProcessor;
            internal PgTypeMap TypeMapForQueries;
            internal PgTypeMap TypeMapForResults;
            internal object EncoderForPutCopyData;
            internal object DecoderForGetCopyData;
            internal RubyEncoding Encoding = RubyEncoding.UTF8;
            internal int FieldNameFlags;
            internal bool FlushData;
            internal object TraceStream;

            public PgConnection(RubyClass/*!*/ rubyClass)
                : base(rubyClass) {
                var context = rubyClass.Context;
                TypeMapForQueries = PgTypeMapAllStrings.Instance(context);
                TypeMapForResults = PgTypeMapAllStrings.Instance(context);
                context.SetInstanceVariable(this, "@calls_to_put_copy_data", ScriptingRuntimeHelpers.Int32ToObject(0));
                context.SetInstanceVariable(this, "@iopts_for_reset", null);
                if (PgEncodings.Resolver == null) {
                    PgEncodings.Resolver = name => context.GetEncodingByRubyName(name);
                }
            }

            protected override RubyObject/*!*/ CreateInstance() {
                return new PgConnection(ImmediateClass.NominalClass);
            }

            internal RubyContext/*!*/ Context {
                get { return ImmediateClass.Context; }
            }

            #region helpers

            private static Exception/*!*/ ConnError(RubyContext/*!*/ context, string/*!*/ className, object self, string/*!*/ message) {
                return PgRuby.MakeError(context, PgRuby.ErrorClass(context, className), MutableString.Create(message, RubyEncoding.UTF8), self, null, false);
            }

            /// <summary>pg_get_pgconn.</summary>
            internal static PgConn/*!*/ GetConn(PgConnection/*!*/ self) {
                if (self.Conn == null) {
                    throw ConnError(self.Context, "ConnectionBad", self, "connection is closed");
                }
                return self.Conn;
            }

            /// <summary>pg_get_connection_safe.</summary>
            internal static PgConn/*!*/ GetConnSafe(PgConnection/*!*/ self) {
                PgCoder.CheckFrozen(self);
                return GetConn(self);
            }

            /// <summary>A C string from libpq, as rb_str_new2 makes it: ASCII-8BIT.</summary>
            private static MutableString/*!*/ Bin(string s) {
                return MutableString.CreateBinary(System.Text.Encoding.UTF8.GetBytes(s ?? ""), RubyEncoding.Binary);
            }

            /// <summary>A string from libpq tagged with the connection's encoding.</summary>
            private MutableString/*!*/ Enc(string s) {
                byte[] bytes = Conn != null && Conn.ClientEncoding.DotNet != null ? Conn.ClientEncoding.DotNet.GetBytes(s ?? "") : System.Text.Encoding.UTF8.GetBytes(s ?? "");
                return MutableString.CreateBinary(bytes, Encoding);
            }

            /// <summary>pg_cstr_enc: the string in the connection's encoding, as PgConn takes text.</summary>
            private string CStrEnc(RubyContext/*!*/ context, object str) {
                var s = PgRuby.StringValueCStr(context, str);
                if (s.Encoding != Encoding) {
                    s = PgRuby.ExportToEnc(s, Encoding);
                }
                byte[] bytes = s.ToByteArray();
                return Conn != null ? Conn.DecodeClientBytes(bytes) : System.Text.Encoding.UTF8.GetString(bytes);
            }

            /// <summary>Hands pending notices to the notice receiver or processor.</summary>
            internal void RunNotices(RubyContext/*!*/ context) {
                if (Conn == null) {
                    return;
                }
                PgResultData notice;
                while ((notice = Conn.NextNotice()) != null) {
                    if (NoticeReceiver != null) {
                        var result = PgResult.CreateAutoClear(context, notice, this);
                        try {
                            PgRuby.Call(context, NoticeReceiver, "call", result);
                        } finally {
                            result.Data = null;
                        }
                    } else if (NoticeProcessor != null) {
                        PgRuby.Call(context, NoticeProcessor, "call", Enc(notice.ErrorMessage));
                    } else {
                        try {
                            Console.Error.Write(notice.ErrorMessage);
                            Console.Error.Flush();
                        } catch (IOException) {
                        }
                    }
                }
            }

            private PgResult/*!*/ NewResult(RubyContext/*!*/ context, PgResultData data) {
                return PgResult.Create(context, data, this);
            }

            private static object YieldAndClear(BlockParam block, PgResult/*!*/ result) {
                if (block == null) {
                    return result;
                }
                try {
                    object blockResult;
                    block.Yield(result, out blockResult);
                    return blockResult;
                } finally {
                    PgResult.Clear(result);
                }
            }

            private void CloseSocketIO() {
                if (SocketIO != null) {
                    try {
                        SocketIO.Close();
                    } catch (Exception) {
                    }
                    SocketIO = null;
                }
            }

            #endregion

            #region connecting

            private static object ParseConnectArgs(RubyContext/*!*/ context, RubyClass/*!*/ klass, object[]/*!*/ args) {
                // parse_connect_args(*args), through a helper pg_ext.rb defines
                return PgRuby.Call(context, klass, "__ir_parse_connect_args", new RubyArray(args));
            }

            [RubyMethod("connect_start", RubyMethodAttributes.PublicSingleton)]
            public static object ConnectStart(RubyContext/*!*/ context, BlockParam block, RubyClass/*!*/ self, params object[]/*!*/ args) {
                var conn = (PgConnection)PgRuby.Call(context, self, "allocate");
                var conninfo = PgRuby.StringValueCStr(context, ParseConnectArgs(context, self, args));
                conn.Conn = PgConn.ConnectStart(conninfo.ToString());
                if (conn.Conn.Status == PgConn.ConnectionBad) {
                    string message = conn.Conn.ErrorMessage;
                    throw ConnError(context, "ConnectionBad", conn, message);
                }
                if (block != null) {
                    try {
                        object blockResult;
                        block.Yield(conn, out blockResult);
                        return blockResult;
                    } finally {
                        Finish(conn);
                    }
                }
                return conn;
            }

            [RubyMethod("sync_connect", RubyMethodAttributes.PublicSingleton)]
            public static object SyncConnect(RubyContext/*!*/ context, BlockParam block, RubyClass/*!*/ self, params object[]/*!*/ args) {
                var conn = (PgConnection)PgRuby.Call(context, self, "allocate");
                var conninfo = PgRuby.StringValueCStr(context, ParseConnectArgs(context, self, args));
                conn.Conn = PgConn.ConnectStart(conninfo.ToString());
                conn.Conn.Poll();
                if (conn.Conn.Status == PgConn.ConnectionBad) {
                    throw ConnError(context, "ConnectionBad", conn, conn.Conn.ErrorMessage);
                }
                SetDefaultEncoding(context, conn);
                if (block != null) {
                    try {
                        object blockResult;
                        block.Yield(conn, out blockResult);
                        return blockResult;
                    } finally {
                        Finish(conn);
                    }
                }
                return conn;
            }

            [RubyMethod("sync_ping", RubyMethodAttributes.PublicSingleton)]
            public static int SyncPing(RubyContext/*!*/ context, RubyClass/*!*/ self, params object[]/*!*/ args) {
                var conninfo = PgRuby.StringValueCStr(context, ParseConnectArgs(context, self, args));
                return PgConn.Ping(conninfo.ToString());
            }

            private static RubyArray/*!*/ ConninfoArray(RubyContext/*!*/ context, PgConnOption[]/*!*/ options) {
                var result = new RubyArray();
                foreach (var option in options) {
                    var hash = new Hash(context);
                    hash[context.CreateAsciiSymbol("keyword")] = Bin(option.Keyword);
                    if (option.EnvVar != null) {
                        hash[context.CreateAsciiSymbol("envvar")] = Bin(option.EnvVar);
                    }
                    if (option.Compiled != null) {
                        hash[context.CreateAsciiSymbol("compiled")] = Bin(option.Compiled);
                    }
                    if (option.Value != null) {
                        hash[context.CreateAsciiSymbol("val")] = Bin(option.Value);
                    }
                    if (option.Label != null) {
                        hash[context.CreateAsciiSymbol("label")] = Bin(option.Label);
                    }
                    if (option.DispChar != null) {
                        hash[context.CreateAsciiSymbol("dispchar")] = Bin(option.DispChar);
                    }
                    hash[context.CreateAsciiSymbol("dispsize")] = ScriptingRuntimeHelpers.Int32ToObject(option.DispSize);
                    result.Add(hash);
                }
                return result;
            }

            [RubyMethod("conndefaults", RubyMethodAttributes.PublicSingleton)]
            public static RubyArray/*!*/ ConnDefaults(RubyContext/*!*/ context, RubyClass/*!*/ self) {
                return ConninfoArray(context, PgConnInfo.Defaults());
            }

            [RubyMethod("conninfo_parse", RubyMethodAttributes.PublicSingleton)]
            public static RubyArray/*!*/ ConninfoParse(RubyContext/*!*/ context, RubyClass/*!*/ self, object conninfo) {
                var str = PgRuby.StringValueCStr(context, conninfo);
                PgConnOption[] options;
                try {
                    options = PgConnInfo.Parse(str.ToString());
                } catch (PgConnInfoException e) {
                    throw PgRuby.MakeError(context, PgRuby.ErrorClass(context, "Error"), MutableString.Create(e.Message, RubyEncoding.UTF8), null, null, false);
                }
                return ConninfoArray(context, options);
            }

            [RubyMethod("connect_poll")]
            public static int ConnectPoll(PgConnection/*!*/ self) {
                // The connection was made synchronously by connect_start.
                self.CloseSocketIO();
                return GetConn(self).Poll();
            }

            [RubyMethod("finish")]
            [RubyMethod("close")]
            public static object Finish(PgConnection/*!*/ self) {
                var conn = GetConnSafe(self);
                self.CloseSocketIO();
                conn.Finish();
                self.Conn = null;
                return null;
            }

            [RubyMethod("finished?")]
            public static bool IsFinished(PgConnection/*!*/ self) {
                return self.Conn == null;
            }

            [RubyMethod("sync_reset")]
            public static PgConnection/*!*/ SyncReset(RubyContext/*!*/ context, PgConnection/*!*/ self) {
                self.CloseSocketIO();
                var conn = GetConn(self);
                conn.Reset();
                conn.Poll();
                return self;
            }

            [RubyMethod("reset_start")]
            public static object ResetStart(RubyContext/*!*/ context, PgConnection/*!*/ self) {
                self.CloseSocketIO();
                GetConn(self).Reset();
                return null;
            }

            [RubyMethod("reset_start2", RubyMethodAttributes.PrivateInstance)]
            public static object ResetStart2(RubyContext/*!*/ context, PgConnection/*!*/ self, object conninfo) {
                self.CloseSocketIO();
                if (self.Conn != null) {
                    self.Conn.Finish();
                }
                var str = PgRuby.StringValueCStr(context, conninfo);
                self.Conn = PgConn.ConnectStart(str.ToString());
                if (self.Conn.Status == PgConn.ConnectionBad) {
                    throw ConnError(context, "ConnectionBad", self, self.Conn.ErrorMessage);
                }
                return null;
            }

            [RubyMethod("reset_poll")]
            public static int ResetPoll(PgConnection/*!*/ self) {
                self.CloseSocketIO();
                return GetConn(self).Poll();
            }

            #endregion

            #region connection status

            [RubyMethod("db")]
            public static MutableString Db(PgConnection/*!*/ self) {
                return Bin(GetConn(self).Db);
            }

            [RubyMethod("user")]
            public static MutableString User(PgConnection/*!*/ self) {
                return Bin(GetConn(self).User);
            }

            [RubyMethod("pass")]
            public static MutableString Pass(PgConnection/*!*/ self) {
                string pass = GetConn(self).Pass;
                return pass == null ? null : Bin(pass);
            }

            [RubyMethod("host")]
            public static MutableString Host(PgConnection/*!*/ self) {
                string host = GetConn(self).Host;
                return host == null ? null : Bin(host);
            }

            [RubyMethod("hostaddr")]
            public static MutableString HostAddr(PgConnection/*!*/ self) {
                string addr = GetConn(self).HostAddr;
                return addr == null ? null : Bin(addr);
            }

            [RubyMethod("port")]
            public static int Port(PgConnection/*!*/ self) {
                string port = GetConn(self).Port;
                int result;
                if (String.IsNullOrEmpty(port) || !Int32.TryParse(port, NumberStyles.Integer, CultureInfo.InvariantCulture, out result)) {
                    return PgConnInfo.DefaultPort;
                }
                return result;
            }

            [RubyMethod("tty")]
            public static MutableString Tty(PgConnection/*!*/ self) {
                return Bin("");
            }

            [RubyMethod("options")]
            public static MutableString Options(PgConnection/*!*/ self) {
                string options = GetConn(self).BackendOptions;
                return options == null ? null : Bin(options);
            }

            [RubyMethod("conninfo")]
            public static RubyArray/*!*/ ConnInfo(RubyContext/*!*/ context, PgConnection/*!*/ self) {
                return ConninfoArray(context, GetConn(self).ConnInfoOptions());
            }

            [RubyMethod("status")]
            public static int Status(PgConnection/*!*/ self) {
                return GetConn(self).CurrentStatus;
            }

            [RubyMethod("transaction_status")]
            public static int TransactionStatus(PgConnection/*!*/ self) {
                return GetConn(self).TransactionStatus;
            }

            [RubyMethod("parameter_status")]
            public static MutableString ParameterStatus(RubyContext/*!*/ context, PgConnection/*!*/ self, object name) {
                var conn = GetConn(self);
                string value = conn.ParameterStatus(PgRuby.StringValueCStr(context, name).ToString());
                return value == null ? null : Bin(value);
            }

            [RubyMethod("protocol_version")]
            public static int ProtocolVersion(RubyContext/*!*/ context, PgConnection/*!*/ self) {
                var conn = GetConn(self);
                if (conn.CurrentStatus != PgConn.ConnectionOk) {
                    throw ConnError(context, "ConnectionBad", self, "PQprotocolVersion() can't get protocol version");
                }
                return 3;
            }

            [RubyMethod("server_version")]
            public static int ServerVersion(RubyContext/*!*/ context, PgConnection/*!*/ self) {
                var conn = GetConn(self);
                int version = conn.CurrentStatus == PgConn.ConnectionOk ? conn.ServerVersion : 0;
                if (version == 0) {
                    throw ConnError(context, "ConnectionBad", self, "PQserverVersion() can't get server version");
                }
                return version;
            }

            [RubyMethod("error_message")]
            public static MutableString/*!*/ ErrorMessage(PgConnection/*!*/ self) {
                return Bin(GetConn(self).ErrorMessage);
            }

            [RubyMethod("socket")]
            public static int Socket(RubyContext/*!*/ context, PgConnection/*!*/ self) {
                var conn = GetConn(self);
                var socket = conn.Socket;
                if (socket == null) {
                    throw ConnError(context, "ConnectionBad", self, "PQsocket() can't get socket descriptor");
                }
                return socket.Handle.ToInt32();
            }

            /// <summary>
            /// The connection's socket as a Ruby BasicSocket.  It does not own the descriptor
            /// (as the C extension sets autoclose = false): closing it leaves Npgsql's socket open.
            /// </summary>
            [RubyMethod("socket_io")]
            public static object GetSocketIO(RubyContext/*!*/ context, PgConnection/*!*/ self) {
                var conn = GetConnSafe(self);
                if (self.SocketIO == null || self.SocketIO.Closed) {
                    var socket = conn.Socket;
                    if (socket == null) {
                        throw ConnError(context, "ConnectionBad", self, "PQsocket() can't get socket descriptor");
                    }
                    self.SocketIO = WrapSocket(context, socket);
                }
                return self.SocketIO;
            }

            internal static RubyIO/*!*/ WrapSocket(RubyContext/*!*/ context, System.Net.Sockets.Socket/*!*/ socket) {
                var borrowed = new System.Net.Sockets.Socket(new SafeSocketHandle(socket.Handle, false));
                object basicSocket = PgRuby.Constant(context, context.ObjectClass, "BasicSocket");
                var klass = basicSocket as RubyClass ?? context.GetClass(typeof(RubyBasicSocket));
                return RubyBasicSocket.CreateForClass(klass, borrowed);
            }

            [RubyMethod("backend_pid")]
            public static int BackendPid(PgConnection/*!*/ self) {
                return GetConn(self).BackendPid;
            }

            [RubyMethod("connection_needs_password")]
            public static bool ConnectionNeedsPassword(PgConnection/*!*/ self) {
                GetConn(self);
                return false;
            }

            [RubyMethod("connection_used_password")]
            public static bool ConnectionUsedPassword(PgConnection/*!*/ self) {
                return GetConn(self).UsedPassword;
            }

            #endregion

            #region query parameters

            private static readonly object _symType = new object();

            /// <summary>alloc_query_params: each parameter through the type map to bytes, format and OID.</summary>
            private PgRawParam[]/*!*/ AllocQueryParams(RubyContext/*!*/ context, object parameters, object typeMap, bool withTypes) {
                var array = parameters as RubyArray;
                if (array == null) {
                    throw RubyExceptions.CreateTypeError(String.Format("wrong argument type {0} (expected Array)", PgRuby.TypeName(context, parameters)));
                }
                PgTypeMap tm;
                if (typeMap == null) {
                    tm = TypeMapForQueries;
                } else {
                    tm = PgTypeMap.Check(context, typeMap);
                }
                tm.FitToQuery(context, array);

                var symFormat = context.CreateAsciiSymbol("format");
                var symType = context.CreateAsciiSymbol("type");
                var symValue = context.CreateAsciiSymbol("value");
                var result = new PgRawParam[array.Count];
                for (int i = 0; i < array.Count; i++) {
                    object value = array[i];
                    int format = 0;
                    uint oid = 0;
                    PgCoder conv = tm.TypecastQueryParam(context, value, i);
                    if (conv != null) {
                        format = conv.Format;
                        if (withTypes) {
                            oid = conv.Oid;
                        }
                    } else {
                        var hash = value as Hash;
                        if (hash != null) {
                            object f;
                            if (hash.TryGetValue(symFormat, out f) && f != null) {
                                format = PgRuby.ToInt(context, f);
                            }
                            if (withTypes) {
                                object t;
                                if (hash.TryGetValue(symType, out t) && t != null) {
                                    oid = PgRuby.ToUInt(context, t);
                                }
                            }
                            object v;
                            value = hash.TryGetValue(symValue, out v) ? v : null;
                        }
                    }
                    if (value == null) {
                        result[i] = new PgRawParam(oid, format, null);
                        continue;
                    }
                    var encoded = PgCodecs.Encode(context, conv, value, Encoding);
                    if (format == 0 && encoded.IndexOf((byte)0) >= 0) {
                        throw RubyExceptions.CreateArgumentError("string contains null byte");
                    }
                    byte[] bytes = encoded.ToByteArray();
                    if (format == 0 && Conn != null && Conn.ClientEncoding.DotNet != null) {
                        // the wire is UTF-8 whatever client_encoding is emulated
                        bytes = System.Text.Encoding.UTF8.GetBytes(Conn.ClientEncoding.DotNet.GetString(bytes));
                    }
                    result[i] = new PgRawParam(oid, format, bytes);
                }
                return result;
            }

            private static uint[] ParamTypes(RubyContext/*!*/ context, object inParamTypes) {
                if (inParamTypes == null) {
                    return new uint[0];
                }
                var array = inParamTypes as RubyArray;
                if (array == null) {
                    throw RubyExceptions.CreateTypeError(String.Format("wrong argument type {0} (expected Array)", PgRuby.TypeName(context, inParamTypes)));
                }
                var types = new uint[array.Count];
                for (int i = 0; i < array.Count; i++) {
                    types[i] = array[i] == null ? 0 : PgRuby.ToUInt(context, array[i]);
                }
                return types;
            }

            private static int ResultFormat(RubyContext/*!*/ context, object inResFmt) {
                return inResFmt == null ? 0 : PgRuby.ToInt(context, inResFmt);
            }

            #endregion

            #region synchronous command execution (PQexec and friends)

            /// <summary>The last result of the command just sent, as PQexec collects it.</summary>
            private PgResultData ExecFinish(RubyContext/*!*/ context, PgConn/*!*/ conn) {
                PgResultData last = null;
                PgResultData res;
                while ((res = conn.GetResult()) != null) {
                    if (res.ConnectionLost) {
                        // libpq makes an error result from the connection's message
                        res = new PgResultData(PgExecStatus.FatalError) { ErrorMessage = res.ErrorMessage, Encoding = res.Encoding };
                    }
                    if (last != null && last.Status == PgExecStatus.FatalError && res.Status == PgExecStatus.FatalError) {
                        // libpq concatenates the messages of consecutive errors
                        res.ErrorMessage = last.ErrorMessage + res.ErrorMessage;
                    }
                    last = res;
                    if (res.Status == PgExecStatus.CopyIn || res.Status == PgExecStatus.CopyOut || res.Status == PgExecStatus.CopyBoth) {
                        break;
                    }
                    if (!conn.IsOpen) {
                        break;
                    }
                }
                RunNotices(context);
                return last;
            }

            /// <summary>PQexecStart: drop what is left of the previous command.</summary>
            private bool ExecStart(RubyContext/*!*/ context, PgConn/*!*/ conn) {
                PgResultData res;
                while ((res = conn.GetResult()) != null) {
                    if (res.Status == PgExecStatus.CopyIn) {
                        conn.PutCopyEnd("COPY terminated by new PQexec");
                    } else if (res.Status == PgExecStatus.CopyOut) {
                        conn.SetError("PQexec not allowed during COPY BOTH\n");
                        bool failed;
                        while (conn.GetCopyData(out failed) != null) {
                        }
                    }
                }
                return true;
            }

            [RubyMethod("sync_exec")]
            public static object SyncExec(RubyContext/*!*/ context, BlockParam block, PgConnection/*!*/ self, params object[]/*!*/ args) {
                var conn = GetConnSafe(self);
                if (args.Length == 1 || (args.Length >= 2 && args.Length <= 4 && args[1] == null)) {
                    string query = self.CStrEnc(context, args.Length > 0 ? args[0] : null);
                    self.ExecStart(context, conn);
                    PgResultData data = null;
                    if (conn.SendQuery(query)) {
                        data = self.ExecFinish(context, conn);
                    }
                    var result = self.NewResult(context, data);
                    result.Check();
                    return YieldAndClear(block, result);
                }
                return SyncExecParams(context, block, self, args);
            }

            [RubyMethod("sync_exec_params")]
            public static object SyncExecParams(RubyContext/*!*/ context, BlockParam block, PgConnection/*!*/ self, params object[]/*!*/ args) {
                var conn = GetConnSafe(self);
                if (args.Length < 1 || args.Length > 4) {
                    throw RubyExceptions.CreateArgumentError(String.Format("wrong number of arguments (given {0}, expected 1..4)", args.Length));
                }
                object parameters = args.Length > 1 ? args[1] : null;
                if (parameters == null) {
                    return SyncExec(context, block, self, new object[] { args[0] });
                }
                string command = self.CStrEnc(context, args[0]);
                int resultFormat = ResultFormat(context, args.Length > 2 ? args[2] : null);
                var ps = self.AllocQueryParams(context, parameters, args.Length > 3 ? args[3] : null, true);
                self.ExecStart(context, conn);
                PgResultData data = null;
                if (conn.SendQueryParams(command, ps, resultFormat)) {
                    data = self.ExecFinish(context, conn);
                }
                var result = self.NewResult(context, data);
                result.Check();
                return YieldAndClear(block, result);
            }

            [RubyMethod("sync_prepare")]
            public static object SyncPrepare(RubyContext/*!*/ context, PgConnection/*!*/ self, object name, object command, [Optional]object paramTypes) {
                var conn = GetConnSafe(self);
                string n = self.CStrEnc(context, name);
                string c = self.CStrEnc(context, command);
                var types = ParamTypes(context, paramTypes == Missing.Value ? null : paramTypes);
                self.ExecStart(context, conn);
                PgResultData data = null;
                if (conn.SendPrepare(n, c, types)) {
                    data = self.ExecFinish(context, conn);
                }
                var result = self.NewResult(context, data);
                result.Check();
                return result;
            }

            [RubyMethod("sync_exec_prepared")]
            public static object SyncExecPrepared(RubyContext/*!*/ context, BlockParam block, PgConnection/*!*/ self, params object[]/*!*/ args) {
                var conn = GetConnSafe(self);
                if (args.Length < 1 || args.Length > 4) {
                    throw RubyExceptions.CreateArgumentError(String.Format("wrong number of arguments (given {0}, expected 1..4)", args.Length));
                }
                object parameters = args.Length > 1 ? args[1] : null;
                if (parameters == null) {
                    parameters = new RubyArray();
                }
                int resultFormat = ResultFormat(context, args.Length > 2 ? args[2] : null);
                var ps = self.AllocQueryParams(context, parameters, args.Length > 3 ? args[3] : null, false);
                string name = self.CStrEnc(context, args[0]);
                self.ExecStart(context, conn);
                PgResultData data = null;
                if (conn.SendQueryPrepared(name, ps, resultFormat)) {
                    data = self.ExecFinish(context, conn);
                }
                var result = self.NewResult(context, data);
                result.Check();
                return YieldAndClear(block, result);
            }

            private object SyncDescribeClose(RubyContext/*!*/ context, object name, int kind) {
                var conn = GetConnSafe(this);
                string n = name == null ? null : CStrEnc(context, name);
                ExecStart(context, conn);
                bool sent;
                switch (kind) {
                    case 0: sent = conn.SendDescribePrepared(n); break;
                    case 1: sent = conn.SendDescribePortal(n); break;
                    case 2: sent = conn.SendClose(n, false); break;
                    default: sent = conn.SendClose(n, true); break;
                }
                PgResultData data = sent ? ExecFinish(context, conn) : null;
                var result = NewResult(context, data);
                result.Check();
                return result;
            }

            [RubyMethod("sync_describe_prepared")]
            public static object SyncDescribePrepared(RubyContext/*!*/ context, PgConnection/*!*/ self, object name) {
                return self.SyncDescribeClose(context, name, 0);
            }

            [RubyMethod("sync_describe_portal")]
            public static object SyncDescribePortal(RubyContext/*!*/ context, PgConnection/*!*/ self, object name) {
                return self.SyncDescribeClose(context, name, 1);
            }

            [RubyMethod("sync_close_prepared")]
            public static object SyncClosePrepared(RubyContext/*!*/ context, PgConnection/*!*/ self, object name) {
                return self.SyncDescribeClose(context, name, 2);
            }

            [RubyMethod("sync_close_portal")]
            public static object SyncClosePortal(RubyContext/*!*/ context, PgConnection/*!*/ self, object name) {
                return self.SyncDescribeClose(context, name, 3);
            }

            #endregion

            #region asynchronous command execution

            private void RaiseUnableToSend(RubyContext/*!*/ context, string function) {
                throw ConnError(context, "UnableToSend", this, function + " " + GetConn(this).ErrorMessage);
            }

            [RubyMethod("send_query")]
            public static object SendQuery(RubyContext/*!*/ context, PgConnection/*!*/ self, params object[]/*!*/ args) {
                var conn = GetConnSafe(self);
                if (args.Length == 1 || (args.Length >= 2 && args.Length <= 4 && args[1] == null)) {
                    string query = self.CStrEnc(context, args[0]);
                    if (!conn.SendQuery(query)) {
                        self.RaiseUnableToSend(context, "PQsendQuery");
                    }
                    self.RunNotices(context);
                    return null;
                }
                return SendQueryParams(context, self, args);
            }

            [RubyMethod("send_query_params")]
            public static object SendQueryParams(RubyContext/*!*/ context, PgConnection/*!*/ self, params object[]/*!*/ args) {
                var conn = GetConnSafe(self);
                if (args.Length < 2 || args.Length > 4) {
                    throw RubyExceptions.CreateArgumentError(String.Format("wrong number of arguments (given {0}, expected 2..4)", args.Length));
                }
                string command = self.CStrEnc(context, args[0]);
                int resultFormat = ResultFormat(context, args.Length > 2 ? args[2] : null);
                var ps = self.AllocQueryParams(context, args[1], args.Length > 3 ? args[3] : null, true);
                if (!conn.SendQueryParams(command, ps, resultFormat)) {
                    self.RaiseUnableToSend(context, "PQsendQueryParams");
                }
                self.RunNotices(context);
                return null;
            }

            [RubyMethod("send_prepare")]
            public static object SendPrepare(RubyContext/*!*/ context, PgConnection/*!*/ self, object name, object command, [Optional]object paramTypes) {
                var conn = GetConnSafe(self);
                string n = self.CStrEnc(context, name);
                string c = self.CStrEnc(context, command);
                var types = ParamTypes(context, paramTypes == Missing.Value ? null : paramTypes);
                if (!conn.SendPrepare(n, c, types)) {
                    self.RaiseUnableToSend(context, "PQsendPrepare");
                }
                self.RunNotices(context);
                return null;
            }

            [RubyMethod("send_query_prepared")]
            public static object SendQueryPrepared(RubyContext/*!*/ context, PgConnection/*!*/ self, params object[]/*!*/ args) {
                var conn = GetConnSafe(self);
                if (args.Length < 1 || args.Length > 4) {
                    throw RubyExceptions.CreateArgumentError(String.Format("wrong number of arguments (given {0}, expected 1..4)", args.Length));
                }
                object parameters = args.Length > 1 && args[1] != null ? args[1] : new RubyArray();
                int resultFormat = ResultFormat(context, args.Length > 2 ? args[2] : null);
                var ps = self.AllocQueryParams(context, parameters, args.Length > 3 ? args[3] : null, false);
                string name = self.CStrEnc(context, args[0]);
                if (!conn.SendQueryPrepared(name, ps, resultFormat)) {
                    self.RaiseUnableToSend(context, "PQsendQueryPrepared");
                }
                self.RunNotices(context);
                return null;
            }

            private object SendDescribeClose(RubyContext/*!*/ context, object name, int kind, string function) {
                var conn = GetConnSafe(this);
                string n = name == null ? null : CStrEnc(context, name);
                bool sent;
                switch (kind) {
                    case 0: sent = conn.SendDescribePrepared(n); break;
                    case 1: sent = conn.SendDescribePortal(n); break;
                    case 2: sent = conn.SendClose(n, false); break;
                    default: sent = conn.SendClose(n, true); break;
                }
                if (!sent) {
                    RaiseUnableToSend(context, function);
                }
                RunNotices(context);
                return null;
            }

            [RubyMethod("send_describe_prepared")]
            public static object SendDescribePrepared(RubyContext/*!*/ context, PgConnection/*!*/ self, object name) {
                return self.SendDescribeClose(context, name, 0, "PQsendDescribePrepared");
            }

            [RubyMethod("send_describe_portal")]
            public static object SendDescribePortal(RubyContext/*!*/ context, PgConnection/*!*/ self, object name) {
                return self.SendDescribeClose(context, name, 1, "PQsendDescribePortal");
            }

            [RubyMethod("send_close_prepared")]
            public static object SendClosePrepared(RubyContext/*!*/ context, PgConnection/*!*/ self, object name) {
                return self.SendDescribeClose(context, name, 2, "PQsendClosePrepared");
            }

            [RubyMethod("send_close_portal")]
            public static object SendClosePortal(RubyContext/*!*/ context, PgConnection/*!*/ self, object name) {
                return self.SendDescribeClose(context, name, 3, "PQsendClosePortal");
            }

            /// <summary>
            /// The next result of the async API, raising what wait_socket_readable raises when the
            /// connection turned out to be gone while the command ran.
            /// </summary>
            private PgResultData AsyncGetResult(RubyContext/*!*/ context, PgConn/*!*/ conn) {
                var res = conn.GetResult();
                if (res != null && res.ConnectionLost) {
                    CloseSocketIO();
                    RunNotices(context);
                    throw ConnError(context, "ConnectionBad", this, "PQconsumeInput() " + res.ErrorMessage);
                }
                return res;
            }

            [RubyMethod("sync_get_result")]
            public static object SyncGetResult(RubyContext/*!*/ context, BlockParam block, PgConnection/*!*/ self) {
                var conn = GetConn(self);
                var data = conn.GetResult();
                self.RunNotices(context);
                if (data == null) {
                    return null;
                }
                if (data.ConnectionLost) {
                    data = new PgResultData(PgExecStatus.FatalError) { ErrorMessage = data.ErrorMessage, Encoding = data.Encoding };
                }
                return YieldAndClear(block, self.NewResult(context, data));
            }

            [RubyMethod("consume_input")]
            public static object ConsumeInput(RubyContext/*!*/ context, PgConnection/*!*/ self) {
                var conn = GetConn(self);
                if (!conn.ConsumeInput()) {
                    self.CloseSocketIO();
                    self.RunNotices(context);
                    throw ConnError(context, "ConnectionBad", self, conn.ErrorMessage);
                }
                self.RunNotices(context);
                return null;
            }

            [RubyMethod("is_busy")]
            public static bool IsBusy(PgConnection/*!*/ self) {
                return GetConn(self).IsBusy;
            }

            [RubyMethod("sync_setnonblocking")]
            public static object SyncSetNonBlocking(RubyContext/*!*/ context, PgConnection/*!*/ self, object state) {
                var conn = GetConn(self);
                PgCoder.CheckFrozen(self);
                if (!(state is bool)) {
                    throw RubyExceptions.CreateArgumentError("Boolean value expected");
                }
                conn.NonBlocking = (bool)state;
                return null;
            }

            [RubyMethod("sync_isnonblocking")]
            public static bool SyncIsNonBlocking(PgConnection/*!*/ self) {
                return GetConn(self).NonBlocking;
            }

            [RubyMethod("sync_flush")]
            public static bool SyncFlush(PgConnection/*!*/ self) {
                GetConn(self);
                return true;
            }

            [RubyMethod("flush")]
            [RubyMethod("async_flush")]
            public static bool AsyncFlush(PgConnection/*!*/ self) {
                GetConn(self);
                return true;
            }

            [RubyMethod("flush_data=", RubyMethodAttributes.PrivateInstance)]
            public static object SetFlushData(PgConnection/*!*/ self, object enabled) {
                PgCoder.CheckFrozen(self);
                self.FlushData = Protocols.IsTrue(enabled);
                return enabled;
            }

            [RubyMethod("discard_results")]
            public static object DiscardResults(RubyContext/*!*/ context, PgConnection/*!*/ self) {
                var conn = GetConn(self);
                int status = conn.TransactionStatus;
                if (status == PgConn.TransIdle || status == PgConn.TransInTrans || status == PgConn.TransInError) {
                    return null;
                }
                GetSocketIO(context, self);
                while (true) {
                    var res = conn.GetResult();
                    if (res == null) {
                        break;
                    }
                    if (res.ConnectionLost) {
                        self.CloseSocketIO();
                        self.RunNotices(context);
                        return ScriptingRuntimeHelpers.False;
                    }
                    if (res.Status == PgExecStatus.CopyIn) {
                        conn.PutCopyEnd("COPY terminated by new query or discard_results");
                    }
                    if (res.Status == PgExecStatus.CopyOut) {
                        bool failed;
                        while (conn.GetCopyData(out failed) != null) {
                        }
                    }
                }
                self.RunNotices(context);
                return ScriptingRuntimeHelpers.True;
            }

            /// <summary>pgconn_async_get_last_result.</summary>
            [RubyMethod("get_last_result")]
            [RubyMethod("async_get_last_result")]
            public static object AsyncGetLastResult(RubyContext/*!*/ context, PgConnection/*!*/ self) {
                var conn = GetConn(self);
                PgResultData prev = null;
                while (true) {
                    var cur = self.AsyncGetResult(context, conn);
                    if (cur == null) {
                        break;
                    }
                    prev = cur;
                    if (cur.Status == PgExecStatus.CopyOut || cur.Status == PgExecStatus.CopyIn || cur.Status == PgExecStatus.CopyBoth) {
                        break;
                    }
                }
                self.RunNotices(context);
                if (prev == null) {
                    return null;
                }
                var result = self.NewResult(context, prev);
                result.Check();
                return result;
            }

            [RubyMethod("sync_get_last_result")]
            public static object SyncGetLastResult(RubyContext/*!*/ context, PgConnection/*!*/ self) {
                var conn = GetConn(self);
                PgResultData prev = null;
                PgResultData cur;
                while ((cur = conn.GetResult()) != null) {
                    if (cur.ConnectionLost) {
                        cur = new PgResultData(PgExecStatus.FatalError) { ErrorMessage = cur.ErrorMessage, Encoding = cur.Encoding };
                    }
                    prev = cur;
                    if (cur.Status == PgExecStatus.CopyOut || cur.Status == PgExecStatus.CopyIn || cur.Status == PgExecStatus.CopyBoth) {
                        break;
                    }
                }
                self.RunNotices(context);
                if (prev == null) {
                    return null;
                }
                var result = self.NewResult(context, prev);
                result.Check();
                return result;
            }

            [RubyMethod("exec")]
            [RubyMethod("async_exec")]
            [RubyMethod("async_query")]
            public static object AsyncExec(RubyContext/*!*/ context, BlockParam block, PgConnection/*!*/ self, params object[]/*!*/ args) {
                DiscardResults(context, self);
                SendQuery(context, self, args);
                var result = AsyncGetLastResult(context, self);
                return block != null && result != null ? YieldAndClear(block, (PgResult)result) : result;
            }

            [RubyMethod("exec_params")]
            [RubyMethod("async_exec_params")]
            public static object AsyncExecParams(RubyContext/*!*/ context, BlockParam block, PgConnection/*!*/ self, params object[]/*!*/ args) {
                DiscardResults(context, self);
                if (args.Length == 1 || (args.Length >= 2 && args.Length <= 4 && args[1] == null)) {
                    SendQuery(context, self, args);
                } else {
                    SendQueryParams(context, self, args);
                }
                var result = AsyncGetLastResult(context, self);
                return block != null && result != null ? YieldAndClear(block, (PgResult)result) : result;
            }

            [RubyMethod("prepare")]
            [RubyMethod("async_prepare")]
            public static object AsyncPrepare(RubyContext/*!*/ context, BlockParam block, PgConnection/*!*/ self, object name, object command, [Optional]object paramTypes) {
                DiscardResults(context, self);
                SendPrepare(context, self, name, command, paramTypes);
                var result = AsyncGetLastResult(context, self);
                return block != null && result != null ? YieldAndClear(block, (PgResult)result) : result;
            }

            [RubyMethod("exec_prepared")]
            [RubyMethod("async_exec_prepared")]
            public static object AsyncExecPrepared(RubyContext/*!*/ context, BlockParam block, PgConnection/*!*/ self, params object[]/*!*/ args) {
                DiscardResults(context, self);
                SendQueryPrepared(context, self, args);
                var result = AsyncGetLastResult(context, self);
                return block != null && result != null ? YieldAndClear(block, (PgResult)result) : result;
            }

            private object AsyncDescribeClose(RubyContext/*!*/ context, BlockParam block, object name, int kind, string function) {
                DiscardResults(context, this);
                SendDescribeClose(context, name, kind, function);
                var result = AsyncGetLastResult(context, this);
                return block != null && result != null ? YieldAndClear(block, (PgResult)result) : result;
            }

            [RubyMethod("describe_portal")]
            [RubyMethod("async_describe_portal")]
            public static object AsyncDescribePortal(RubyContext/*!*/ context, BlockParam block, PgConnection/*!*/ self, object name) {
                return self.AsyncDescribeClose(context, block, name, 1, "PQsendDescribePortal");
            }

            [RubyMethod("describe_prepared")]
            [RubyMethod("async_describe_prepared")]
            public static object AsyncDescribePrepared(RubyContext/*!*/ context, BlockParam block, PgConnection/*!*/ self, object name) {
                return self.AsyncDescribeClose(context, block, name, 0, "PQsendDescribePrepared");
            }

            [RubyMethod("close_prepared")]
            [RubyMethod("async_close_prepared")]
            public static object AsyncClosePrepared(RubyContext/*!*/ context, BlockParam block, PgConnection/*!*/ self, object name) {
                return self.AsyncDescribeClose(context, block, name, 2, "PQsendClosePrepared");
            }

            [RubyMethod("close_portal")]
            [RubyMethod("async_close_portal")]
            public static object AsyncClosePortal(RubyContext/*!*/ context, BlockParam block, PgConnection/*!*/ self, object name) {
                return self.AsyncDescribeClose(context, block, name, 3, "PQsendClosePortal");
            }

            [RubyMethod("make_empty_pgresult")]
            public static object MakeEmptyPgResult(RubyContext/*!*/ context, PgConnection/*!*/ self, object status) {
                var conn = GetConn(self);
                int s = PgRuby.ToInt(context, status);
                var data = new PgResultData((PgExecStatus)s) { Encoding = conn.ClientEncoding };
                if (s == (int)PgExecStatus.FatalError || s == (int)PgExecStatus.NonfatalError || s == (int)PgExecStatus.BadResponse) {
                    data.ErrorMessage = conn.ErrorMessage;
                }
                var result = self.NewResult(context, data);
                result.Check();
                return result;
            }

            [RubyMethod("set_single_row_mode")]
            public static PgConnection/*!*/ SetSingleRowMode(RubyContext/*!*/ context, PgConnection/*!*/ self) {
                var conn = GetConn(self);
                PgCoder.CheckFrozen(self);
                if (!conn.SetRowsMode(1)) {
                    throw ConnError(context, "Error", self, "PQsetSingleRowMode " + conn.ErrorMessage);
                }
                return self;
            }

            [RubyMethod("set_chunked_rows_mode")]
            public static PgConnection/*!*/ SetChunkedRowsMode(RubyContext/*!*/ context, PgConnection/*!*/ self, object chunkSize) {
                var conn = GetConn(self);
                PgCoder.CheckFrozen(self);
                if (!conn.SetRowsMode(PgRuby.ToInt(context, chunkSize))) {
                    throw ConnError(context, "Error", self, "PQsetChunkedRowsMode " + conn.ErrorMessage);
                }
                return self;
            }

            [RubyMethod("block")]
            public static object Block(RubyContext/*!*/ context, PgConnection/*!*/ self, [Optional]object timeout) {
                // Waits for the command in flight (PgConn.StartCommand); true once it is done.
                var conn = GetConn(self);
                long timeoutMs = -1;
                if (timeout != Missing.Value && timeout != null) {
                    timeoutMs = (long)(PgRuby.ToDouble(context, timeout) * 1000);
                    if (timeoutMs < 0) {
                        timeoutMs = 0;
                    }
                }
                return conn.WaitInflight(timeoutMs) ? ScriptingRuntimeHelpers.True : ScriptingRuntimeHelpers.False;
            }

            #endregion

            #region notifications and notices

            private Hash/*!*/ NotifyHash(RubyContext/*!*/ context, PgNotify/*!*/ n) {
                var hash = new Hash(context);
                hash[context.CreateAsciiSymbol("relname")] = Enc(n.RelName);
                hash[context.CreateAsciiSymbol("be_pid")] = ScriptingRuntimeHelpers.Int32ToObject(n.BePid);
                hash[context.CreateAsciiSymbol("extra")] = Enc(n.Extra);
                return hash;
            }

            [RubyMethod("notifies")]
            public static object Notifies(RubyContext/*!*/ context, PgConnection/*!*/ self) {
                var conn = GetConnSafe(self);
                var n = conn.Notifies();
                return n == null ? null : self.NotifyHash(context, n);
            }

            [RubyMethod("wait_for_notify")]
            [RubyMethod("notifies_wait")]
            public static object WaitForNotify(RubyContext/*!*/ context, BlockParam block, PgConnection/*!*/ self, [Optional]object timeout) {
                var conn = GetConnSafe(self);
                long timeoutMs = -1;
                if (timeout != Missing.Value && timeout != null && Protocols.IsTrue(timeout)) {
                    double seconds = PgRuby.ToDouble(context, timeout);
                    timeoutMs = (long)(seconds * 1000);
                    if (timeoutMs < 0) {
                        timeoutMs = 0;
                    }
                }
                long deadline = timeoutMs < 0 ? Int64.MaxValue : Environment.TickCount64 + timeoutMs;
                PgNotify n;
                while ((n = conn.Notifies()) == null) {
                    long remaining = timeoutMs < 0 ? -1 : deadline - Environment.TickCount64;
                    if (timeoutMs >= 0 && remaining <= 0) {
                        self.RunNotices(context);
                        return null;
                    }
                    bool got;
                    try {
                        got = conn.WaitForAsyncMessage(remaining, () => RubyUtils.CheckAsyncException());
                    } catch (Exception e) when (!(e is System.Threading.ThreadInterruptedException) && !IsRubyException(e)) {
                        self.CloseSocketIO();
                        throw ConnError(context, "ConnectionBad", self, "PQconsumeInput() " + conn.ErrorMessage);
                    }
                    self.RunNotices(context);
                    if (!got && timeoutMs >= 0 && deadline - Environment.TickCount64 <= 0) {
                        return null;
                    }
                }
                self.RunNotices(context);
                var relname = self.Enc(n.RelName);
                object extra = String.IsNullOrEmpty(n.Extra) ? null : self.Enc(n.Extra);
                if (block != null) {
                    object blockResult;
                    block.Yield(relname, ScriptingRuntimeHelpers.Int32ToObject(n.BePid), extra, out blockResult);
                }
                return relname;
            }

            private static bool IsRubyException(Exception e) {
                return !(e is Npgsql.NpgsqlException) && !(e is System.IO.IOException) && !(e is SocketException) &&
                    !(e is InvalidOperationException && e.Message == "closed") && !(e is ObjectDisposedException);
            }

            [RubyMethod("set_notice_receiver")]
            public static object SetNoticeReceiver(RubyContext/*!*/ context, BlockParam block, PgConnection/*!*/ self) {
                GetConnSafe(self);
                PgCoder.CheckFrozen(self);
                var old = self.NoticeReceiver;
                self.NoticeReceiver = block != null ? block.Proc : null;
                return old;
            }

            [RubyMethod("set_notice_processor")]
            public static object SetNoticeProcessor(RubyContext/*!*/ context, BlockParam block, PgConnection/*!*/ self) {
                GetConnSafe(self);
                PgCoder.CheckFrozen(self);
                var old = self.NoticeProcessor;
                self.NoticeProcessor = block != null ? block.Proc : null;
                return old;
            }

            [RubyMethod("set_error_verbosity")]
            public static int SetErrorVerbosity(RubyContext/*!*/ context, PgConnection/*!*/ self, object verbosity) {
                var conn = GetConn(self);
                int old = conn.Verbosity;
                conn.Verbosity = PgRuby.ToInt(context, verbosity);
                return old;
            }

            [RubyMethod("set_error_context_visibility")]
            public static int SetErrorContextVisibility(RubyContext/*!*/ context, PgConnection/*!*/ self, object visibility) {
                var conn = GetConn(self);
                int old = conn.ShowContext;
                conn.ShowContext = PgRuby.ToInt(context, visibility);
                return old;
            }

            /// <summary>PQtrace writes libpq's protocol log; Npgsql has no equivalent stream to tap.</summary>
            [RubyMethod("trace")]
            public static object Trace(RubyContext/*!*/ context, PgConnection/*!*/ self, object stream) {
                GetConnSafe(self);
                PgCoder.CheckFrozen(self);
                if (!PgRuby.RespondTo(context, stream, "fileno")) {
                    throw RubyExceptions.CreateArgumentError("stream does not respond to method: fileno");
                }
                if (PgRuby.Call(context, stream, "fileno") == null) {
                    throw RubyExceptions.CreateArgumentError("can't get file descriptor from stream");
                }
                self.TraceStream = stream;
                return null;
            }

            [RubyMethod("untrace")]
            public static object Untrace(PgConnection/*!*/ self) {
                GetConnSafe(self);
                self.TraceStream = null;
                return null;
            }

            #endregion

            #region COPY

            [RubyMethod("sync_put_copy_data")]
            public static bool SyncPutCopyData(RubyContext/*!*/ context, PgConnection/*!*/ self, object value, [Optional]object encoder) {
                var conn = GetConnSafe(self);
                PgCoder coder = null;
                object buffer = null;
                if (encoder == Missing.Value || encoder == null) {
                    if (self.EncoderForPutCopyData == null) {
                        buffer = value;
                    } else {
                        coder = (PgCoder)self.EncoderForPutCopyData;
                    }
                } else {
                    coder = encoder as PgCoder;
                    if (coder == null) {
                        throw RubyExceptions.CreateTypeError(String.Format("wrong argument type {0} (expected PG::Coder)", PgRuby.TypeName(context, encoder)));
                    }
                }
                if (coder != null) {
                    buffer = PgCodecs.Encode(context, coder, value, self.Encoding);
                }
                var str = PgRuby.CheckString(context, buffer);
                byte[] bytes = str.ToByteArray();
                if (conn.ClientEncoding.DotNet != null && !conn.CopyIsBinary) {
                    bytes = System.Text.Encoding.UTF8.GetBytes(conn.ClientEncoding.DotNet.GetString(bytes));
                }
                int ret = conn.PutCopyData(bytes);
                self.RunNotices(context);
                if (ret == -1) {
                    throw ConnError(context, "Error", self, conn.ErrorMessage);
                }
                return ret != 0;
            }

            [RubyMethod("sync_put_copy_end")]
            public static bool SyncPutCopyEnd(RubyContext/*!*/ context, PgConnection/*!*/ self, params object[]/*!*/ args) {
                var conn = GetConnSafe(self);
                if (args.Length > 1) {
                    throw RubyExceptions.CreateArgumentError(String.Format("wrong number of arguments (given {0}, expected 0..1)", args.Length));
                }
                string errorMessage = args.Length == 0 ? null : self.CStrEnc(context, args[0]);
                int ret = conn.PutCopyEnd(errorMessage);
                self.RunNotices(context);
                if (ret == -1) {
                    throw ConnError(context, "Error", self, conn.ErrorMessage);
                }
                return ret != 0;
            }

            [RubyMethod("sync_get_copy_data")]
            public static object SyncGetCopyData(RubyContext/*!*/ context, PgConnection/*!*/ self, [Optional]object asyncIn, [Optional]object decoder) {
                var conn = GetConnSafe(self);
                PgCoder coder = null;
                if (decoder == Missing.Value || decoder == null) {
                    if (self.DecoderForGetCopyData != null) {
                        coder = (PgCoder)self.DecoderForGetCopyData;
                    }
                } else {
                    coder = decoder as PgCoder;
                    if (coder == null) {
                        throw RubyExceptions.CreateTypeError(String.Format("wrong argument type {0} (expected PG::Coder)", PgRuby.TypeName(context, decoder)));
                    }
                }
                bool failed;
                byte[] data = conn.GetCopyData(out failed);
                self.RunNotices(context);
                if (failed) {
                    throw ConnError(context, "Error", self, conn.ErrorMessage);
                }
                if (data == null) {
                    return null;
                }
                if (coder != null) {
                    var decode = PgCodecs.DecFuncOf(coder, coder.Format);
                    return decode(context, coder, data, 0, data.Length, 0, 0, self.Encoding);
                }
                return MutableString.CreateBinary(data, RubyEncoding.Binary);
            }

            [RubyMethod("encoder_for_put_copy_data=")]
            public static object SetEncoderForPutCopyData(RubyContext/*!*/ context, PgConnection/*!*/ self, object encoder) {
                PgCoder.CheckFrozen(self);
                if (encoder != null && !(encoder is PgCoder)) {
                    throw RubyExceptions.CreateTypeError(String.Format("wrong argument type {0} (expected PG::Coder)", PgRuby.TypeName(context, encoder)));
                }
                self.EncoderForPutCopyData = encoder;
                return encoder;
            }

            [RubyMethod("encoder_for_put_copy_data")]
            public static object GetEncoderForPutCopyData(PgConnection/*!*/ self) {
                return self.EncoderForPutCopyData;
            }

            [RubyMethod("decoder_for_get_copy_data=")]
            public static object SetDecoderForGetCopyData(RubyContext/*!*/ context, PgConnection/*!*/ self, object decoder) {
                PgCoder.CheckFrozen(self);
                if (decoder != null && !(decoder is PgCoder)) {
                    throw RubyExceptions.CreateTypeError(String.Format("wrong argument type {0} (expected PG::Coder)", PgRuby.TypeName(context, decoder)));
                }
                self.DecoderForGetCopyData = decoder;
                return decoder;
            }

            [RubyMethod("decoder_for_get_copy_data")]
            public static object GetDecoderForGetCopyData(PgConnection/*!*/ self) {
                return self.DecoderForGetCopyData;
            }

            #endregion

            #region escaping

            [RubyMethod("escape_string")]
            [RubyMethod("escape")]
            public static MutableString/*!*/ EscapeString(RubyContext/*!*/ context, PgConnection/*!*/ self, object str) {
                var s = PgRuby.StringValueCStr(context, str);
                var enc = self.Encoding;
                if (s.Encoding != enc) {
                    s = PgRuby.ExportToEnc(s, enc);
                }
                var conn = GetConn(self);
                string error;
                byte[] escaped = PgEscape.EscapeString(s.ToByteArray(), IsMultibyte(enc), conn.StdStrings, out error);
                if (error != null) {
                    conn.SetError(error);
                    throw ConnError(context, "Error", self, conn.ErrorMessage);
                }
                return MutableString.CreateBinary(escaped, enc);
            }

            [RubyMethod("escape_string", RubyMethodAttributes.PublicSingleton)]
            [RubyMethod("escape", RubyMethodAttributes.PublicSingleton)]
            public static MutableString/*!*/ EscapeStringStatic(RubyContext/*!*/ context, RubyClass/*!*/ self, object str) {
                var s = PgRuby.StringValueCStr(context, str);
                string error;
                // PQescapeString: the static encoding is SQL_ASCII (single-byte), the static
                // standard_conforming_strings the last server's.
                byte[] escaped = PgEscape.EscapeString(s.ToByteArray(), false, PgConn.StaticStdStrings, out error);
                return MutableString.CreateBinary(escaped, s.Encoding);
            }

            internal static bool IsMultibyte(RubyEncoding/*!*/ enc) {
                return enc == RubyEncoding.UTF8 || (enc != RubyEncoding.Binary && enc.MaxBytesPerChar > 1);
            }

            [RubyMethod("escape_literal")]
            public static MutableString/*!*/ EscapeLiteral(RubyContext/*!*/ context, PgConnection/*!*/ self, object str) {
                var conn = GetConnSafe(self);
                var s = PgRuby.StringValueCStr(context, str);
                var enc = self.Encoding;
                if (s.Encoding != enc) {
                    s = PgRuby.ExportToEnc(s, enc);
                }
                string error;
                byte[] escaped = PgEscape.EscapeInternal(s.ToByteArray(), IsMultibyte(enc), false, out error);
                if (escaped == null) {
                    conn.SetError(error);
                    throw ConnError(context, "Error", self, conn.ErrorMessage);
                }
                return MutableString.CreateBinary(escaped, enc);
            }

            [RubyMethod("escape_identifier")]
            public static MutableString/*!*/ EscapeIdentifier(RubyContext/*!*/ context, PgConnection/*!*/ self, object str) {
                var conn = GetConnSafe(self);
                var s = PgRuby.StringValueCStr(context, str);
                var enc = self.Encoding;
                if (s.Encoding != enc) {
                    s = PgRuby.ExportToEnc(s, enc);
                }
                string error;
                byte[] escaped = PgEscape.EscapeInternal(s.ToByteArray(), IsMultibyte(enc), true, out error);
                if (escaped == null) {
                    conn.SetError(error);
                    throw ConnError(context, "Error", self, conn.ErrorMessage);
                }
                return MutableString.CreateBinary(escaped, enc);
            }

            [RubyMethod("escape_bytea")]
            public static MutableString/*!*/ EscapeBytea(RubyContext/*!*/ context, PgConnection/*!*/ self, object str) {
                var s = PgRuby.CheckString(context, str);
                var conn = GetConn(self);
                return MutableString.CreateBinary(PgEscape.EscapeBytea(s.ToByteArray(), conn.StdStrings, conn.ServerVersion >= 90000), RubyEncoding.Binary);
            }

            [RubyMethod("escape_bytea", RubyMethodAttributes.PublicSingleton)]
            public static MutableString/*!*/ EscapeByteaStatic(RubyContext/*!*/ context, RubyClass/*!*/ self, object str) {
                var s = PgRuby.CheckString(context, str);
                return MutableString.CreateBinary(PgEscape.EscapeBytea(s.ToByteArray(), PgConn.StaticStdStrings, false), RubyEncoding.Binary);
            }

            [RubyMethod("unescape_bytea")]
            public static MutableString/*!*/ UnescapeBytea(RubyContext/*!*/ context, PgConnection/*!*/ self, object str) {
                return UnescapeByteaStatic(context, null, str);
            }

            [RubyMethod("unescape_bytea", RubyMethodAttributes.PublicSingleton)]
            public static MutableString/*!*/ UnescapeByteaStatic(RubyContext/*!*/ context, RubyClass self, object str) {
                var s = PgRuby.CheckString(context, str);
                PgRuby.StringValueCStr(context, s);
                byte[] bytes = s.ToByteArray();
                return MutableString.CreateBinary(PgEscape.UnescapeBytea(bytes, 0, bytes.Length), RubyEncoding.Binary);
            }

            [RubyMethod("quote_ident")]
            public static MutableString/*!*/ QuoteIdent(RubyContext/*!*/ context, PgConnection/*!*/ self, object strOrArray) {
                return PgCodecs.TextEncodeIdentifier(context, null, strOrArray, self.Encoding);
            }

            [RubyMethod("quote_ident", RubyMethodAttributes.PublicSingleton)]
            public static MutableString/*!*/ QuoteIdentStatic(RubyContext/*!*/ context, RubyClass/*!*/ self, object strOrArray) {
                var str = strOrArray as MutableString;
                RubyEncoding enc = str != null ? str.Encoding : RubyEncoding.Binary;
                return PgCodecs.TextEncodeIdentifier(context, null, strOrArray, enc);
            }

            [RubyMethod("encrypt_password", RubyMethodAttributes.PublicSingleton)]
            public static MutableString/*!*/ EncryptPasswordStatic(RubyContext/*!*/ context, RubyClass/*!*/ self, object password, object username) {
                var p = PgRuby.CheckString(context, password);
                var u = PgRuby.CheckString(context, username);
                PgRuby.StringValueCStr(context, p);
                PgRuby.StringValueCStr(context, u);
                return Bin(PgPassword.Md5(p.ToByteArray(), u.ToByteArray()));
            }

            [RubyMethod("sync_encrypt_password")]
            public static MutableString/*!*/ SyncEncryptPassword(RubyContext/*!*/ context, PgConnection/*!*/ self, object password, object username, [Optional]object algorithm) {
                var conn = GetConn(self);
                var p = PgRuby.CheckString(context, password);
                var u = PgRuby.CheckString(context, username);
                PgRuby.StringValueCStr(context, p);
                PgRuby.StringValueCStr(context, u);
                string algo;
                if (algorithm == Missing.Value || !Protocols.IsTrue(algorithm)) {
                    // PQencryptPasswordConn asks the server
                    var res = conn.ExecDirect("SHOW password_encryption", new PgRawParam[0], 0);
                    self.RunNotices(context);
                    if (res.Status != PgExecStatus.TuplesOk || res.Rows.Count != 1) {
                        throw ConnError(context, "Error", self, conn.ErrorMessage);
                    }
                    algo = System.Text.Encoding.UTF8.GetString(res.Rows[0][0]);
                } else {
                    algo = PgRuby.StringValueCStr(context, algorithm).ToString();
                }
                if (algo == "on" || algo == "off" || algo == "md5") {
                    return Bin(PgPassword.Md5(p.ToByteArray(), u.ToByteArray()));
                }
                if (algo == "scram-sha-256") {
                    int iterations = 4096;
                    string configured = conn.ParameterStatus("scram_iterations");
                    int parsed;
                    if (configured != null && Int32.TryParse(configured, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) && parsed > 0) {
                        iterations = parsed;
                    }
                    return Bin(PgPassword.Scram(p.ToByteArray(), iterations));
                }
                conn.SetError(String.Format("unrecognized password encryption algorithm \"{0}\"\n", algo));
                throw ConnError(context, "Error", self, conn.ErrorMessage);
            }

            #endregion

            #region encodings

            [RubyMethod("get_client_encoding")]
            public static MutableString/*!*/ GetClientEncoding(PgConnection/*!*/ self) {
                return Bin(GetConn(self).ClientEncoding.PgName);
            }

            private void SetInternalEncodingIndex(RubyContext/*!*/ context) {
                var conn = GetConnSafe(this);
                Encoding = PgEncodings.ToRubyEncoding(context, conn.ClientEncoding.PgName);
            }

            [RubyMethod("sync_set_client_encoding")]
            public static object SyncSetClientEncoding(RubyContext/*!*/ context, PgConnection/*!*/ self, object encodingName) {
                var conn = GetConn(self);
                PgCoder.CheckFrozen(self);
                var str = PgRuby.CheckString(context, encodingName);
                string error = conn.SetClientEncoding(PgRuby.StringValueCStr(context, str).ToString());
                self.RunNotices(context);
                if (error != null) {
                    throw ConnError(context, "Error", self, conn.ErrorMessage);
                }
                self.SetInternalEncodingIndex(context);
                return null;
            }

            [RubyMethod("set_client_encoding")]
            [RubyMethod("async_set_client_encoding")]
            [RubyMethod("client_encoding=")]
            public static object AsyncSetClientEncoding(RubyContext/*!*/ context, PgConnection/*!*/ self, object encodingName) {
                PgCoder.CheckFrozen(self);
                PgRuby.CheckString(context, encodingName);
                var query = PgRuby.Call(context, MutableString.CreateAscii("set client_encoding to '%s'"), "%", encodingName);
                AsyncExec(context, null, self, new object[] { query });
                self.SetInternalEncodingIndex(context);
                return null;
            }

            [RubyMethod("internal_encoding")]
            public static object InternalEncoding(RubyContext/*!*/ context, PgConnection/*!*/ self) {
                var conn = GetConn(self);
                return PgEncodings.ToRubyEncoding(context, conn.ClientEncoding.PgName);
            }

            [RubyMethod("internal_encoding=")]
            public static object SetInternalEncoding(RubyContext/*!*/ context, PgConnection/*!*/ self, object enc) {
                PgCoder.CheckFrozen(self);
                if (enc == null) {
                    SyncSetClientEncoding(context, self, MutableString.CreateAscii("SQL_ASCII"));
                    return enc;
                }
                var str = enc as MutableString;
                if (str != null && String.Equals(str.ToString(), "JOHAB", StringComparison.OrdinalIgnoreCase)) {
                    SyncSetClientEncoding(context, self, MutableString.CreateAscii("JOHAB"));
                    return enc;
                }
                var rubyEnc = PgRuby.ToEncoding(context, enc);
                string name = PgEncodings.RubyToPg(rubyEnc.Name);
                var conn = GetConn(self);
                if (conn.SetClientEncoding(name) != null) {
                    var serverEncoding = ExternalEncoding(context, self);
                    throw RubyExceptions.CreateEncodingCompatibilityError(serverEncoding as RubyEncoding ?? RubyEncoding.Binary, rubyEnc);
                }
                self.RunNotices(context);
                self.SetInternalEncodingIndex(context);
                return enc;
            }

            [RubyMethod("external_encoding")]
            public static object ExternalEncoding(RubyContext/*!*/ context, PgConnection/*!*/ self) {
                var conn = GetConnSafe(self);
                return PgEncodings.ToRubyEncoding(context, conn.ParameterStatus("server_encoding") ?? "SQL_ASCII");
            }

            [RubyMethod("set_default_encoding")]
            public static object SetDefaultEncoding(RubyContext/*!*/ context, PgConnection/*!*/ self) {
                var conn = GetConn(self);
                PgCoder.CheckFrozen(self);
                var rbEnc = context.DefaultInternalEncoding;
                if (rbEnc != null) {
                    var connEncoding = PgEncodings.ToRubyEncoding(context, conn.ClientEncoding.PgName);
                    if (connEncoding != rbEnc) {
                        string encname = PgEncodings.RubyToPg(rbEnc.Name);
                        try {
                            AsyncSetClientEncoding(context, self, MutableString.CreateAscii(encname));
                        } catch (Exception) {
                            context.ReportWarning(String.Format("Failed to set the default_internal encoding to {0}: '{1}'", encname, conn.ErrorMessage));
                        }
                    }
                    self.SetInternalEncodingIndex(context);
                    return rbEnc;
                }
                self.SetInternalEncodingIndex(context);
                return null;
            }

            #endregion

            #region type maps and field names

            [RubyMethod("type_map_for_queries=")]
            public static object SetTypeMapForQueries(RubyContext/*!*/ context, PgConnection/*!*/ self, object typeMap) {
                PgCoder.CheckFrozen(self);
                self.TypeMapForQueries = PgTypeMap.Check(context, typeMap);
                return typeMap;
            }

            [RubyMethod("type_map_for_queries")]
            public static object GetTypeMapForQueries(PgConnection/*!*/ self) {
                return self.TypeMapForQueries;
            }

            [RubyMethod("type_map_for_results=")]
            public static object SetTypeMapForResults(RubyContext/*!*/ context, PgConnection/*!*/ self, object typeMap) {
                PgCoder.CheckFrozen(self);
                self.TypeMapForResults = PgTypeMap.Check(context, typeMap);
                return typeMap;
            }

            [RubyMethod("type_map_for_results")]
            public static object GetTypeMapForResults(PgConnection/*!*/ self) {
                return self.TypeMapForResults;
            }

            internal static int ParseFieldNameType(RubyContext/*!*/ context, object sym) {
                var symbol = sym as RubySymbol;
                string name = symbol != null ? symbol.ToString() : null;
                if (name == "symbol") return PgResult.FieldNamesSymbol;
                if (name == "static_symbol") return PgResult.FieldNamesStaticSymbol;
                if (name == "string") return 0;
                throw RubyExceptions.CreateArgumentError(String.Format("invalid argument {0}", context.Inspect(sym)));
            }

            internal static RubySymbol/*!*/ FieldNameTypeSymbol(RubyContext/*!*/ context, int flags) {
                if ((flags & PgResult.FieldNamesSymbol) != 0) return context.CreateAsciiSymbol("symbol");
                if ((flags & PgResult.FieldNamesStaticSymbol) != 0) return context.CreateAsciiSymbol("static_symbol");
                return context.CreateAsciiSymbol("string");
            }

            [RubyMethod("field_name_type=")]
            public static object SetFieldNameType(RubyContext/*!*/ context, PgConnection/*!*/ self, object sym) {
                PgCoder.CheckFrozen(self);
                self.FieldNameFlags = (self.FieldNameFlags & ~PgResult.FieldNamesMask) | ParseFieldNameType(context, sym);
                return sym;
            }

            [RubyMethod("field_name_type")]
            public static RubySymbol/*!*/ GetFieldNameType(RubyContext/*!*/ context, PgConnection/*!*/ self) {
                return FieldNameTypeSymbol(context, self.FieldNameFlags);
            }

            #endregion

            #region SSL

            [RubyMethod("ssl_in_use?")]
            public static bool SslInUse(PgConnection/*!*/ self) {
                return GetConn(self).SslInUse;
            }

            [RubyMethod("ssl_attribute")]
            public static MutableString SslAttribute(RubyContext/*!*/ context, PgConnection/*!*/ self, object name) {
                var conn = GetConn(self);
                string value = conn.SslAttribute(PgRuby.StringValueCStr(context, name).ToString());
                return value == null ? null : MutableString.Create(value, RubyEncoding.UTF8);
            }

            [RubyMethod("ssl_attribute_names")]
            public static RubyArray/*!*/ SslAttributeNames(PgConnection/*!*/ self) {
                GetConn(self);
                var result = new RubyArray();
                foreach (string name in PgConn.SslAttributeNames) {
                    result.Add(MutableString.Create(name, RubyEncoding.UTF8));
                }
                return result;
            }

            #endregion

            #region pipeline mode

            [RubyMethod("pipeline_status")]
            public static int PipelineStatus(PgConnection/*!*/ self) {
                return GetConn(self).PipelineStatus;
            }

            [RubyMethod("enter_pipeline_mode")]
            public static object EnterPipelineMode(RubyContext/*!*/ context, PgConnection/*!*/ self) {
                var conn = GetConn(self);
                if (!conn.EnterPipelineMode()) {
                    throw ConnError(context, "Error", self, conn.ErrorMessage);
                }
                return null;
            }

            [RubyMethod("exit_pipeline_mode")]
            public static object ExitPipelineMode(RubyContext/*!*/ context, PgConnection/*!*/ self) {
                var conn = GetConn(self);
                if (!conn.ExitPipelineMode()) {
                    throw ConnError(context, "Error", self, conn.ErrorMessage);
                }
                return null;
            }

            [RubyMethod("sync_pipeline_sync")]
            public static object SyncPipelineSync(RubyContext/*!*/ context, PgConnection/*!*/ self) {
                var conn = GetConn(self);
                if (!conn.PipelineSync()) {
                    throw ConnError(context, "Error", self, conn.ErrorMessage);
                }
                self.RunNotices(context);
                return null;
            }

            [RubyMethod("send_pipeline_sync")]
            public static object SendPipelineSync(RubyContext/*!*/ context, PgConnection/*!*/ self) {
                var conn = GetConn(self);
                if (!conn.PipelineSync()) {
                    throw ConnError(context, "Error", self, conn.ErrorMessage);
                }
                self.RunNotices(context);
                return null;
            }

            [RubyMethod("send_flush_request")]
            public static object SendFlushRequest(RubyContext/*!*/ context, PgConnection/*!*/ self) {
                var conn = GetConn(self);
                if (!conn.SendFlushRequest()) {
                    throw ConnError(context, "Error", self, conn.ErrorMessage);
                }
                self.RunNotices(context);
                return null;
            }

            #endregion

            #region large objects

            private const int InvRead = 0x40000;
            private const int InvWrite = 0x20000;

            private PgResultData LoCall(RubyContext/*!*/ context, string sql, int resultFormat, params PgRawParam[] parameters) {
                var conn = GetConn(this);
                var res = conn.ExecDirect(sql, parameters, resultFormat);
                RunNotices(context);
                return res.Status == PgExecStatus.TuplesOk && res.Rows.Count == 1 && res.Rows[0][0] != null ? res : null;
            }

            private static PgRawParam Int4Param(long value) {
                return new PgRawParam(23, 0, System.Text.Encoding.ASCII.GetBytes(value.ToString(CultureInfo.InvariantCulture)));
            }

            private static PgRawParam OidParam(uint value) {
                return new PgRawParam(26, 0, System.Text.Encoding.ASCII.GetBytes(value.ToString(CultureInfo.InvariantCulture)));
            }

            private static long LoNumber(PgResultData res) {
                return Int64.Parse(System.Text.Encoding.ASCII.GetString(res.Rows[0][0]), CultureInfo.InvariantCulture);
            }

            private Exception LoError(RubyContext/*!*/ context, string message) {
                return ConnError(context, "Error", this, message);
            }

            [RubyMethod("lo_creat")]
            [RubyMethod("locreat")]
            public static object LoCreat(RubyContext/*!*/ context, PgConnection/*!*/ self, [Optional]object mode) {
                int m = mode == Missing.Value ? InvRead : PgRuby.ToInt(context, mode);
                var res = self.LoCall(context, "SELECT pg_catalog.lo_creat($1)", 0, Int4Param(m));
                long oid = res != null ? LoNumber(res) : 0;
                if (oid == 0) {
                    throw self.LoError(context, "lo_creat failed");
                }
                return PgRuby.Integer(oid);
            }

            [RubyMethod("lo_create")]
            [RubyMethod("locreate")]
            public static object LoCreate(RubyContext/*!*/ context, PgConnection/*!*/ self, object loOid) {
                uint oid = PgRuby.ToUInt(context, loOid);
                var res = self.LoCall(context, "SELECT pg_catalog.lo_create($1)", 0, OidParam(oid));
                long ret = res != null ? LoNumber(res) : 0;
                if (ret == 0) {
                    throw self.LoError(context, "lo_create failed");
                }
                return PgRuby.Integer(ret);
            }

            [RubyMethod("lo_import")]
            [RubyMethod("loimport")]
            public static object LoImport(RubyContext/*!*/ context, PgConnection/*!*/ self, object filename) {
                var name = PgRuby.CheckString(context, filename);
                var conn = GetConn(self);
                byte[] content;
                try {
                    content = File.ReadAllBytes(name.ToString());
                } catch (Exception e) {
                    conn.SetError(String.Format("could not open file \"{0}\": {1}\n", name.ToString(), e.Message));
                    throw self.LoError(context, conn.ErrorMessage);
                }
                var res = self.LoCall(context, "SELECT pg_catalog.lo_from_bytea(0, $1)", 0, new PgRawParam(17, 1, content));
                if (res == null) {
                    throw self.LoError(context, conn.ErrorMessage);
                }
                return PgRuby.Integer(LoNumber(res));
            }

            [RubyMethod("lo_export")]
            [RubyMethod("loexport")]
            public static object LoExport(RubyContext/*!*/ context, PgConnection/*!*/ self, object loOid, object filename) {
                var name = PgRuby.CheckString(context, filename);
                uint oid = PgRuby.ToUInt(context, loOid);
                var conn = GetConn(self);
                var res = self.LoCall(context, "SELECT pg_catalog.lo_get($1)", 1, OidParam(oid));
                if (res == null) {
                    throw self.LoError(context, conn.ErrorMessage);
                }
                try {
                    File.WriteAllBytes(name.ToString(), res.Rows[0][0]);
                } catch (Exception e) {
                    conn.SetError(String.Format("could not open file \"{0}\": {1}\n", name.ToString(), e.Message));
                    throw self.LoError(context, conn.ErrorMessage);
                }
                return null;
            }

            [RubyMethod("lo_open")]
            [RubyMethod("loopen")]
            public static object LoOpen(RubyContext/*!*/ context, PgConnection/*!*/ self, object loOid, [Optional]object mode) {
                uint oid = PgRuby.ToUInt(context, loOid);
                int m = (mode == Missing.Value || mode == null) ? InvRead : PgRuby.ToInt(context, mode);
                var conn = GetConn(self);
                var res = self.LoCall(context, "SELECT pg_catalog.lo_open($1, $2)", 0, OidParam(oid), Int4Param(m));
                long fd = res != null ? LoNumber(res) : -1;
                if (fd < 0) {
                    throw self.LoError(context, "can't open large object: " + conn.ErrorMessage);
                }
                return PgRuby.Integer(fd);
            }

            [RubyMethod("lo_write")]
            [RubyMethod("lowrite")]
            public static object LoWrite(RubyContext/*!*/ context, PgConnection/*!*/ self, object loDesc, object buffer) {
                int fd = PgRuby.ToInt(context, loDesc);
                var str = PgRuby.CheckString(context, buffer);
                var conn = GetConn(self);
                var res = self.LoCall(context, "SELECT pg_catalog.lowrite($1, $2)", 0, Int4Param(fd), new PgRawParam(17, 1, str.ToByteArray()));
                long n = res != null ? LoNumber(res) : -1;
                if (n < 0) {
                    throw self.LoError(context, "lo_write failed: " + conn.ErrorMessage);
                }
                return PgRuby.Integer(n);
            }

            [RubyMethod("lo_read")]
            [RubyMethod("loread")]
            public static object LoRead(RubyContext/*!*/ context, PgConnection/*!*/ self, object loDesc, object len) {
                int length = PgRuby.ToInt(context, len);
                int fd = PgRuby.ToInt(context, loDesc);
                if (length < 0) {
                    throw self.LoError(context, String.Format("negative length {0} given", length));
                }
                var res = self.LoCall(context, "SELECT pg_catalog.loread($1, $2)", 1, Int4Param(fd), Int4Param(length));
                if (res == null) {
                    throw self.LoError(context, "lo_read failed");
                }
                byte[] data = res.Rows[0][0];
                if (data.Length == 0) {
                    return null;
                }
                return MutableString.CreateBinary(data, RubyEncoding.Binary);
            }

            [RubyMethod("lo_lseek")]
            [RubyMethod("lolseek")]
            [RubyMethod("lo_seek")]
            [RubyMethod("loseek")]
            public static object LoLseek(RubyContext/*!*/ context, PgConnection/*!*/ self, object loDesc, object offset, object whence) {
                int fd = PgRuby.ToInt(context, loDesc);
                int off = PgRuby.ToInt(context, offset);
                int w = PgRuby.ToInt(context, whence);
                var res = self.LoCall(context, "SELECT pg_catalog.lo_lseek($1, $2, $3)", 0, Int4Param(fd), Int4Param(off), Int4Param(w));
                long ret = res != null ? LoNumber(res) : -1;
                if (ret < 0) {
                    throw self.LoError(context, "lo_lseek failed");
                }
                return PgRuby.Integer(ret);
            }

            [RubyMethod("lo_tell")]
            [RubyMethod("lotell")]
            public static object LoTell(RubyContext/*!*/ context, PgConnection/*!*/ self, object loDesc) {
                int fd = PgRuby.ToInt(context, loDesc);
                var res = self.LoCall(context, "SELECT pg_catalog.lo_tell($1)", 0, Int4Param(fd));
                long ret = res != null ? LoNumber(res) : -1;
                if (ret < 0) {
                    throw self.LoError(context, "lo_tell failed");
                }
                return PgRuby.Integer(ret);
            }

            [RubyMethod("lo_truncate")]
            [RubyMethod("lotruncate")]
            public static object LoTruncate(RubyContext/*!*/ context, PgConnection/*!*/ self, object loDesc, object len) {
                int fd = PgRuby.ToInt(context, loDesc);
                int length = PgRuby.ToInt(context, len);
                var res = self.LoCall(context, "SELECT pg_catalog.lo_truncate($1, $2)", 0, Int4Param(fd), Int4Param(length));
                long ret = res != null ? LoNumber(res) : -1;
                if (ret < 0) {
                    throw self.LoError(context, "lo_truncate failed");
                }
                return null;
            }

            [RubyMethod("lo_close")]
            [RubyMethod("loclose")]
            public static object LoClose(RubyContext/*!*/ context, PgConnection/*!*/ self, object loDesc) {
                int fd = PgRuby.ToInt(context, loDesc);
                var res = self.LoCall(context, "SELECT pg_catalog.lo_close($1)", 0, Int4Param(fd));
                long ret = res != null ? LoNumber(res) : -1;
                if (ret < 0) {
                    throw self.LoError(context, "lo_close failed");
                }
                return null;
            }

            [RubyMethod("lo_unlink")]
            [RubyMethod("lounlink")]
            public static object LoUnlink(RubyContext/*!*/ context, PgConnection/*!*/ self, object loOid) {
                uint oid = PgRuby.ToUInt(context, loOid);
                var res = self.LoCall(context, "SELECT pg_catalog.lo_unlink($1)", 0, OidParam(oid));
                long ret = res != null ? LoNumber(res) : -1;
                if (ret < 0) {
                    throw self.LoError(context, "lo_unlink failed");
                }
                return null;
            }

            #endregion
        }
    }
}
