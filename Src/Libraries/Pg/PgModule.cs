/* ****************************************************************************
 *
 * IronRuby's pg gem: the PG module's own functions (pg.c) and PG::CancelConnection
 * (pg_cancel_connection.c).
 *
 * pg is the Ruby interface to libpq; IronRuby has no libpq, and emulates its API over
 * Npgsql instead (PgConn.cs).  PG.library_version reports the libpq API level that is
 * emulated - libpq 18's connection options and libpq 17's cancel and chunked-rows
 * functions - not a libpq that is present.
 *
 * This source code is subject to terms and conditions of the Apache License,
 * Version 2.0. A copy of the license can be found in the License.html file at
 * the root of this distribution.
 *
 * ***************************************************************************/

using System;
using System.Net.Sockets;
using IronRuby.Builtins;
using IronRuby.Runtime;
using Microsoft.Scripting.Runtime;
using static IronRuby.StandardLibrary.Pg.PgModule;

namespace IronRuby.StandardLibrary.Pg {

    [RubyModule("PG")]
    public static partial class PgModule {

        internal const int LibraryVersion = 180000;

        [RubyMethod("library_version", RubyMethodAttributes.PublicSingleton)]
        public static int GetLibraryVersion(RubyModule/*!*/ self) {
            return LibraryVersion;
        }

        [RubyMethod("isthreadsafe", RubyMethodAttributes.PublicSingleton)]
        [RubyMethod("is_threadsafe?", RubyMethodAttributes.PublicSingleton)]
        [RubyMethod("threadsafe?", RubyMethodAttributes.PublicSingleton)]
        public static bool IsThreadSafe(RubyModule/*!*/ self) {
            return true;
        }

        private static void ToBoolInt(RubyContext/*!*/ context, object value) {
            if (!(value is bool)) {
                PgRuby.ToInt(context, value);
            }
        }

        /// <summary>PQinitOpenSSL: TLS is .NET's here, nothing to initialize.</summary>
        [RubyMethod("init_openssl", RubyMethodAttributes.PublicSingleton)]
        public static object InitOpenSsl(RubyContext/*!*/ context, RubyModule/*!*/ self, object doSsl, object doCrypto) {
            ToBoolInt(context, doSsl);
            ToBoolInt(context, doCrypto);
            return null;
        }

        [RubyMethod("init_ssl", RubyMethodAttributes.PublicSingleton)]
        public static object InitSsl(RubyContext/*!*/ context, RubyModule/*!*/ self, object doSsl) {
            ToBoolInt(context, doSsl);
            return null;
        }

        /// <summary>
        /// PG::CancelConnection over libpq 17's PQcancel* API.  The cancel request goes out
        /// over a socket of its own, like libpq's; start sends it and waits for the server to
        /// close the socket, so #poll reports PGRES_POLLING_OK straight away.
        /// </summary>
        [RubyClass("CancelConnection")]
        public sealed class PgCancelConnection : RubyObject {
            private PgConn _conn;          // the connection whose command is to be cancelled
            private bool _open;
            private const int ConnectionAllocated = 14;   // CONNECTION_ALLOCATED: PQcancelCreate's status before PQcancelStart
            private int _status = ConnectionAllocated;
            private string _error = "";
            private Socket _socket;
            private RubyIO _socketIO;

            public PgCancelConnection(RubyClass/*!*/ rubyClass)
                : base(rubyClass) {
            }

            protected override RubyObject/*!*/ CreateInstance() {
                return new PgCancelConnection(ImmediateClass.NominalClass);
            }

            private static Exception/*!*/ Error(RubyContext/*!*/ context, object self, string/*!*/ message) {
                return PgRuby.MakeError(context, PgRuby.ErrorClass(context, "ConnectionBad"), MutableString.Create(message, RubyEncoding.UTF8), self, null, false);
            }

            private void Check(RubyContext/*!*/ context) {
                if (!_open) {
                    throw Error(context, this, "PG::CancelConnection is closed");
                }
            }

            private void CloseSocketIO() {
                if (_socketIO != null) {
                    try {
                        _socketIO.Close();
                    } catch (Exception) {
                    }
                    _socketIO = null;
                }
            }

            private void CloseSocket() {
                CloseSocketIO();
                if (_socket != null) {
                    try {
                        _socket.Dispose();
                    } catch (Exception) {
                    }
                    _socket = null;
                }
            }

            /// <summary>Sends the cancel request; false with the error message set on failure.</summary>
            private bool Send() {
                CloseSocket();
                try {
                    _socket = _conn.OpenCancelSocket();
                    var packet = new byte[16];
                    PgConn.WriteInt32(packet, 0, 16);
                    PgConn.WriteInt32(packet, 4, 80877102);
                    PgConn.WriteInt32(packet, 8, _conn.BackendPid);
                    PgConn.WriteInt32(packet, 12, _conn.BackendKey);
                    _socket.Send(packet);
                    var buffer = new byte[1];
                    try {
                        _socket.Receive(buffer);
                    } catch (SocketException) {
                    }
                    _status = PgConn.ConnectionOk;
                    _error = "";
                    return true;
                } catch (Exception e) {
                    _status = PgConn.ConnectionBad;
                    _error = e.Message + "\n";
                    return false;
                }
            }

            [RubyMethod("initialize", RubyMethodAttributes.PrivateInstance)]
            public static PgCancelConnection/*!*/ Initialize(RubyContext/*!*/ context, PgCancelConnection/*!*/ self, object connection) {
                var conn = connection as PgConnection;
                if (conn == null) {
                    throw RubyExceptions.CreateTypeError(String.Format("wrong argument type {0} (expected PG::Connection)", PgRuby.TypeName(context, connection)));
                }
                self._conn = PgConnection.GetConn(conn);
                self._open = true;
                self._status = ConnectionAllocated;
                return self;
            }

            [RubyMethod("sync_cancel")]
            public static object SyncCancel(RubyContext/*!*/ context, PgCancelConnection/*!*/ self) {
                self.Check(context);
                self.CloseSocketIO();
                if (!self.Send()) {
                    throw Error(context, self, "PQcancelBlocking " + self._error);
                }
                return null;
            }

            [RubyMethod("start")]
            public static object Start(RubyContext/*!*/ context, PgCancelConnection/*!*/ self) {
                self.Check(context);
                self.CloseSocketIO();
                if (!self.Send()) {
                    throw Error(context, self, "PQcancelStart " + self._error);
                }
                return null;
            }

            [RubyMethod("error_message")]
            public static object ErrorMessage(RubyContext/*!*/ context, PgCancelConnection/*!*/ self) {
                self.Check(context);
                return MutableString.CreateBinary(System.Text.Encoding.UTF8.GetBytes(self._error), RubyEncoding.Binary);
            }

            [RubyMethod("poll")]
            public static int Poll(RubyContext/*!*/ context, PgCancelConnection/*!*/ self) {
                self.Check(context);
                self.CloseSocketIO();
                return self._status == PgConn.ConnectionOk ? 3 : 0;
            }

            [RubyMethod("status")]
            public static int Status(RubyContext/*!*/ context, PgCancelConnection/*!*/ self) {
                self.Check(context);
                return self._status;
            }

            [RubyMethod("socket_io")]
            public static object GetSocketIO(RubyContext/*!*/ context, PgCancelConnection/*!*/ self) {
                if (self._socketIO == null) {
                    if (self._socket == null) {
                        throw Error(context, self, "PQcancelSocket() can't get socket descriptor");
                    }
                    self._socketIO = PgConnection.WrapSocket(context, self._socket);
                }
                return self._socketIO;
            }

            [RubyMethod("reset")]
            public static object Reset(RubyContext/*!*/ context, PgCancelConnection/*!*/ self) {
                self.Check(context);
                self.CloseSocket();
                self._status = ConnectionAllocated;
                self._error = "";
                return null;
            }

            [RubyMethod("finish")]
            public static object Finish(PgCancelConnection/*!*/ self) {
                self.CloseSocket();
                self._open = false;
                return null;
            }
        }
    }
}
