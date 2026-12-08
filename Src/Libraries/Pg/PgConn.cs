/* ****************************************************************************
 *
 * IronRuby's pg gem: a libpq look-alike over Npgsql.
 *
 * PgConn is shaped like libpq's PGconn so that Src/Libraries/Pg/PgConnection.cs can
 * follow pg_connection.c function by function.  How the libpq model maps onto Npgsql:
 *
 *  - A command runs as a whole on a thread of its own: PQsendQuery and friends start it and
 *    return, as libpq's do, and it reads all of its PGresults into a queue; PQisBusy is
 *    true until it is done, and PQgetResult waits for it, then hands the results out.
 *    The server-side effects, the results, their order and the errors are libpq's; what
 *    is lost is streaming - the first row of a big result is there only once the last is.
 *
 *  - A query string is split into statements the way the server splits a simple Query
 *    (PgSqlLexer) and sent as one Npgsql batch: Parse/Bind/Execute per statement and a
 *    single Sync, which gives the same implicit-transaction behaviour.  Results come
 *    back in text format, as the simple protocol returns them.
 *
 *  - Named prepared statements are server-side SQL prepared statements: PQprepare(name)
 *    runs PREPARE name AS ..., PQexecPrepared runs EXECUTE name(...), and DEALLOCATE,
 *    EXECUTE and pg_prepared_statements see them as they would see libpq's.  Text
 *    parameters go into the EXECUTE as literals of type unknown, which the server feeds
 *    to the parameter types' input functions as Bind would; binary ones are sent typed,
 *    with the statement's parameter types from pg_prepared_statements.
 *
 *  - COPY runs on Npgsql's raw copy streams; CopyData messages are split apart again
 *    so PQgetCopyData returns one row per call.
 *
 *  - The Ruby thread waits for a command in a managed wait, which Thread#raise and
 *    Thread#kill can interrupt (IronRuby nudges a waiting thread with Thread.Interrupt;
 *    one inside Npgsql's I/O would break the connection).  An interrupted command goes
 *    on running and the connection stays busy - PQTRANS_ACTIVE, is_busy - until its
 *    results are fetched, just as a libpq command goes on when the Ruby thread waiting
 *    on its socket is interrupted; #cancel stops it.
 *
 *  - The wire client_encoding is always UTF8.  A different PQsetClientEncoding is
 *    emulated here: text is transcoded between UTF-8 and the client encoding at the
 *    boundary, and parameter_status reports the emulated value.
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
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using IronRuby.Runtime;
using Npgsql;

namespace IronRuby.StandardLibrary.Pg {

    internal enum PgExecStatus {
        EmptyQuery = 0,
        CommandOk = 1,
        TuplesOk = 2,
        CopyOut = 3,
        CopyIn = 4,
        BadResponse = 5,
        NonfatalError = 6,
        FatalError = 7,
        CopyBoth = 8,
        SingleTuple = 9,
        PipelineSync = 10,
        PipelineAborted = 11,
        TuplesChunk = 12,
    }

    internal sealed class PgField {
        internal string Name;
        internal uint TableOid;
        internal int ColumnId;
        internal uint TypeOid;
        internal int TypLen;
        internal int TypMod;
        internal int Format;
    }

    /// <summary>What libpq keeps in a PGresult.</summary>
    internal sealed class PgResultData {
        internal static readonly PgField[] NoFields = new PgField[0];

        internal PgExecStatus Status;
        internal PgField[] Fields = NoFields;
        internal List<byte[][]> Rows = new List<byte[][]>();
        internal string CmdStatus = "";
        internal Dictionary<char, string> ErrorFields;
        internal string ErrorQuery;
        internal string ErrorMessage = "";
        internal uint[] ParamTypes = new uint[0];
        internal int BinaryTuples;
        internal RubyEncodingInfo Encoding;   // client encoding at creation
        internal bool ConnectionLost;         // not a server result: the connection went away

        /// <summary>In pipeline mode: the NULL PQgetResult returns after each command's results.</summary>
        internal static readonly PgResultData EndOfCommand = new PgResultData(PgExecStatus.CommandOk);

        internal PgResultData(PgExecStatus status) {
            Status = status;
        }

        /// <summary>PQcmdTuples, as the digits after the command tag's last space.</summary>
        internal string CmdTuples {
            get {
                string tag = CmdStatus;
                if (tag.StartsWith("INSERT ", StringComparison.Ordinal)) {
                    int space = tag.IndexOf(' ', 7);
                    return space < 0 ? "" : tag.Substring(space + 1);
                }
                if (tag.StartsWith("DELETE ", StringComparison.Ordinal) || tag.StartsWith("UPDATE ", StringComparison.Ordinal) ||
                    tag.StartsWith("SELECT ", StringComparison.Ordinal) || tag.StartsWith("MERGE ", StringComparison.Ordinal) ||
                    tag.StartsWith("FETCH ", StringComparison.Ordinal) || tag.StartsWith("MOVE ", StringComparison.Ordinal) ||
                    tag.StartsWith("COPY ", StringComparison.Ordinal)) {
                    return tag.Substring(tag.IndexOf(' ') + 1);
                }
                return "";
            }
        }

        /// <summary>PQoidValue.</summary>
        internal uint OidValue {
            get {
                if (CmdStatus.StartsWith("INSERT ", StringComparison.Ordinal)) {
                    int space = CmdStatus.IndexOf(' ', 7);
                    uint oid;
                    if (space > 7 && UInt32.TryParse(CmdStatus.Substring(7, space - 7), NumberStyles.None, CultureInfo.InvariantCulture, out oid)) {
                        return oid;
                    }
                }
                return 0;
            }
        }

        internal string GetErrorField(char code) {
            string value;
            return ErrorFields != null && ErrorFields.TryGetValue(code, out value) ? value : null;
        }
    }

    internal sealed class PgNotify {
        internal string RelName;
        internal int BePid;
        internal string Extra;
    }

    /// <summary>The client encoding: its PostgreSQL name, and the .NET encoding for it (null for UTF8 and SQL_ASCII).</summary>
    internal sealed class RubyEncodingInfo {
        internal readonly string PgName;
        internal readonly Encoding DotNet;

        internal RubyEncodingInfo(string pgName, Encoding dotNet) {
            PgName = pgName;
            DotNet = dotNet;
        }

        internal static readonly RubyEncodingInfo Utf8 = new RubyEncodingInfo("UTF8", null);
    }

    internal sealed class PgConn {
        internal const int ConnectionOk = 0, ConnectionBad = 1;
        internal const int TransIdle = 0, TransActive = 1, TransInTrans = 2, TransInError = 3, TransUnknown = 4;

        // PQescapeString's notion of the last server's standard_conforming_strings.
        internal static volatile bool StaticStdStrings;

        private static readonly UTF8Encoding _strictUtf8 = new UTF8Encoding(false, true);

        internal PgConnOption[] Options;
        private NpgsqlConnection _npg;
        internal int Status = ConnectionBad;

        // PQconnectStart fails at once only on bad options; a server that cannot be reached
        // shows up in PQconnectPoll.  The connection attempt here is synchronous, so its
        // failure is held back: the status stays CONNECTION_STARTED until connect_poll.
        internal const int ConnectionStarted = 2;
        private bool _attempted;
        private Socket _pollSocket;
        private StringBuilder _errorMessage = new StringBuilder();
        internal int Verbosity = PgErrorFormat.Default;
        internal int ShowContext = PgErrorFormat.ContextErrors;
        internal bool NonBlocking;

        // where we are connected
        internal string ConnHost = "";
        internal string ConnHostAddr = "";
        internal string ConnPort = "";
        internal bool ConnViaSocket;
        internal bool SslInUse;
        internal bool UsedPassword;

        private int _backendPid;
        private int _backendKey;
        private string _serverVersionString;

        // the async state
        private readonly Queue<PgResultData> _pending = new Queue<PgResultData>();
        private bool _busy;               // a command was sent; PQgetResult has not yet returned NULL
        private bool _freshResults;       // no result of the last command has been fetched yet
        private readonly Queue<PgNotify> _notifies = new Queue<PgNotify>();
        private CopyState _copy;
        private List<PgStatement> _afterCopy;
        private string _afterCopyQuery;
        private string _unnamedStatementSql;
        private uint[] _unnamedStatementTypes;
        private readonly List<PgResultData> _deferredNotices = new List<PgResultData>();
        private string _currentQuery;
        private string _serverRejectedWith;
        private int _currentQueryOffset;

        internal RubyEncodingInfo ClientEncoding = RubyEncodingInfo.Utf8;

        private sealed class CopyState {
            internal bool In;
            internal PgCopyInfo Info;
            internal NpgsqlRawCopyStream Stream;
            internal IDisposable Owner;
            internal long Rows;
            internal CopyRowCounter Counter;
            internal bool Finished;
            internal bool SawFirstMessage;
        }

        #region connecting

        internal static PgConn ConnectStart(string conninfo) {
            PgDataSources.Initialize();
            var conn = new PgConn();
            try {
                conn.Options = PgConnInfo.Parse(conninfo);
            } catch (PgConnInfoException e) {
                conn.Options = PgConnInfo.NewOptions();
                conn.SetError(e.Message);
                return conn;
            }
            PgConnInfo.AddDefaults(conn.Options);
            conn.Connect();
            conn.DeferFailure();
            return conn;
        }

        /// <summary>A failed connection attempt (not bad options) waits for connect_poll.</summary>
        internal void DeferFailure() {
            if (Status == ConnectionBad && _attempted) {
                Status = ConnectionStarted;
            }
        }

        /// <summary>PQconnectPoll / PQresetPoll: PGRES_POLLING_OK or PGRES_POLLING_FAILED.</summary>
        internal int Poll() {
            if (Status == ConnectionStarted) {
                Status = ConnectionBad;
                ClosePollSocket();
            }
            return Status == ConnectionOk ? 3 : 0;
        }

        private void ClosePollSocket() {
            if (_pollSocket != null) {
                try {
                    _pollSocket.Dispose();
                } catch (Exception) {
                }
                _pollSocket = null;
            }
        }

        private string Opt(string keyword) {
            return PgConnInfo.Get(Options, keyword);
        }

        private sealed class Target {
            internal string Host;
            internal string HostAddr;
            internal string Port;
        }

        private List<Target> Targets(out string error) {
            error = null;
            string[] hosts = PgConnInfo.SplitList(Opt("host"));
            string[] addrs = PgConnInfo.SplitList(Opt("hostaddr"));
            string[] ports = PgConnInfo.SplitList(Opt("port"));
            if (String.IsNullOrEmpty(Opt("host"))) hosts = new string[0];
            if (String.IsNullOrEmpty(Opt("hostaddr"))) addrs = new string[0];
            if (String.IsNullOrEmpty(Opt("port"))) ports = new string[0];

            int count = Math.Max(Math.Max(hosts.Length, addrs.Length), 1);
            if (hosts.Length > 0 && addrs.Length > 0 && hosts.Length != addrs.Length) {
                error = String.Format("could not match {0} host names to {1} hostaddr values\n", hosts.Length, addrs.Length);
                return null;
            }
            if (ports.Length > 1 && ports.Length != count) {
                error = String.Format("could not match {0} port numbers to {1} hosts\n", ports.Length, count);
                return null;
            }
            var result = new List<Target>();
            for (int i = 0; i < count; i++) {
                var t = new Target {
                    Host = i < hosts.Length ? hosts[i] : "",
                    HostAddr = i < addrs.Length ? addrs[i] : "",
                    Port = ports.Length == 0 ? "" : (ports.Length == 1 ? ports[0] : ports[i]),
                };
                if (t.Port.Length == 0) {
                    t.Port = PgConnInfo.DefaultPort.ToString(CultureInfo.InvariantCulture);
                }
                result.Add(t);
            }
            if (Opt("load_balance_hosts") == "random") {
                var rng = new Random();
                for (int i = result.Count - 1; i > 0; i--) {
                    int j = rng.Next(i + 1);
                    var tmp = result[i];
                    result[i] = result[j];
                    result[j] = tmp;
                }
            }
            return result;
        }

        private void Connect() {
            string error;
            var targets = Targets(out error);
            if (targets == null) {
                SetError(error);
                return;
            }
            string portError = ValidatePorts(targets);
            if (portError != null) {
                SetError(portError);
                return;
            }

            string attrs = Opt("target_session_attrs") ?? "any";
            var validAttrs = new[] { "any", "read-write", "read-only", "primary", "standby", "prefer-standby" };
            if (Array.IndexOf(validAttrs, attrs) < 0) {
                SetError(String.Format("invalid target_session_attrs value: \"{0}\"\n", attrs));
                return;
            }
            string sslmode = Opt("sslmode") ?? "prefer";
            var validSsl = new[] { "disable", "allow", "prefer", "require", "verify-ca", "verify-full" };
            if (Array.IndexOf(validSsl, sslmode) < 0) {
                SetError(String.Format("invalid sslmode value: \"{0}\"\n", sslmode));
                return;
            }

            var errors = new StringBuilder();
            _attempted = true;
            // prefer-standby: a first pass for standbys only, then anything.
            string[] passes = attrs == "prefer-standby" ? new[] { "standby", "any" } : new[] { attrs };
            foreach (string pass in passes) {
                foreach (var target in targets) {
                    if (TryConnect(target, pass, errors)) {
                        _errorMessage.Clear();
                        return;
                    }
                }
            }
            SetError(errors.ToString());
        }

        private static string ValidatePorts(List<Target> targets) {
            foreach (var t in targets) {
                int port;
                if (!Int32.TryParse(t.Port, NumberStyles.Integer, CultureInfo.InvariantCulture, out port) || port < 1 || port > 65535) {
                    return String.Format("invalid integer value \"{0}\" for connection option \"port\"\n", t.Port);
                }
            }
            return null;
        }

        private string DescribeTarget(Target t, string connectedHost) {
            if (t.HostAddr.Length == 0 && PgConnInfo.IsUnixSocketPath(connectedHost)) {
                string path = connectedHost.EndsWith("/", StringComparison.Ordinal) ? connectedHost : connectedHost + "/";
                return String.Format("connection to server on socket \"{0}.s.PGSQL.{1}\" failed: ", path, t.Port);
            }
            if (t.HostAddr.Length > 0 && t.Host.Length > 0 && t.Host != t.HostAddr) {
                return String.Format("connection to server at \"{0}\" ({1}), port {2} failed: ", t.Host, t.HostAddr, t.Port);
            }
            return String.Format("connection to server at \"{0}\", port {1} failed: ", t.HostAddr.Length > 0 ? t.HostAddr : connectedHost, t.Port);
        }

        private bool TryConnect(Target target, string sessionAttrs, StringBuilder errors) {
            string host = target.HostAddr.Length > 0 ? target.HostAddr : target.Host;
            if (host.Length == 0) {
                host = PgConnInfo.DefaultSocketDirectory ?? "localhost";
            }
            bool viaSocket = target.HostAddr.Length == 0 && PgConnInfo.IsUnixSocketPath(host);

            string prefix = DescribeTarget(target, host);

            if (viaSocket && Path.DirectorySeparatorChar == '/' && host[0] == '/') {
                string socketPath = Path.Combine(host, ".s.PGSQL." + target.Port);
                if (!File.Exists(socketPath)) {
                    errors.Append(prefix).Append("No such file or directory\n\tIs the server running locally and accepting connections on that socket?\n");
                    return false;
                }
            }

            string cs = BuildConnectionString(target, host);
            NpgsqlConnection npg = null;
            try {
                var source = PgDataSources.Get(cs);
                npg = source.CreateConnection();
                npg.Notice += OnNotice;
                npg.Notification += OnNotification;
                npg.Open();
            } catch (PostgresException e) {
                CloseQuietly(npg);
                _serverRejectedWith = e.SqlState;
                errors.Append(prefix).Append(e.Severity).Append(":  ").Append(e.MessageText).Append('\n');
                return false;
            } catch (Exception e) {
                CloseQuietly(npg);
                errors.Append(prefix).Append(DescribeConnectFailure(e, viaSocket));
                return false;
            }

            if (sessionAttrs != "any") {
                string failure = CheckSessionAttrs(npg, sessionAttrs);
                if (failure != null) {
                    CloseQuietly(npg);
                    errors.Append(prefix).Append(failure).Append('\n');
                    return false;
                }
            }

            _npg = npg;
            Status = ConnectionOk;
            ConnHost = target.Host.Length > 0 ? target.Host : (target.HostAddr.Length > 0 ? target.HostAddr : host);
            ConnHostAddr = target.HostAddr;
            if (ConnHostAddr.Length == 0 && !viaSocket) {
                try {
                    var socket = PgReflect.GetSocket(npg);
                    var remote = socket != null ? socket.RemoteEndPoint as IPEndPoint : null;
                    if (remote != null) {
                        ConnHostAddr = remote.Address.ToString();
                    }
                } catch (Exception) {
                }
            }
            ConnPort = target.Port;
            ConnViaSocket = viaSocket;
            _backendPid = npg.ProcessID;
            _backendKey = PgReflect.GetBackendSecretKey(npg);
            _serverVersionString = ParameterStatus("server_version");
            StaticStdStrings = ParameterStatus("standard_conforming_strings") == "on";
            SslInUse = false;
            try {
                SslInUse = npg.GetType().GetProperty("IsSecure") != null && (bool)npg.GetType().GetProperty("IsSecure").GetValue(npg);
            } catch (Exception) {
            }
            UsedPassword = !String.IsNullOrEmpty(Opt("password"));

            string clientEncoding = Opt("client_encoding");
            if (!String.IsNullOrEmpty(clientEncoding) && clientEncoding != "auto") {
                string setError = SetClientEncoding(clientEncoding);
                if (setError != null) {
                    // libpq fails the connection when the startup packet's client_encoding is refused
                    CloseQuietly(npg);
                    _npg = null;
                    Status = ConnectionBad;
                    errors.Append(prefix).Append(setError);
                    return false;
                }
            }
            return true;
        }

        private static string CheckSessionAttrs(NpgsqlConnection npg, string attrs) {
            try {
                using (var cmd = new NpgsqlCommand(attrs == "read-write" || attrs == "read-only" ? "SHOW transaction_read_only" : "SELECT pg_catalog.pg_is_in_recovery()", npg)) {
                    cmd.AllResultTypesAreUnknown = true;
                    string value = Convert.ToString(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
                    switch (attrs) {
                        case "read-write": return value == "on" ? "session is read-only" : null;
                        case "read-only": return value == "on" ? null : "session is not read-only";
                        case "primary": return value == "t" ? "server is in hot standby mode" : null;
                        case "standby": return value == "t" ? null : "server is not in hot standby mode";
                    }
                }
            } catch (Exception e) {
                return e.Message;
            }
            return null;
        }

        private static string DescribeConnectFailure(Exception e, bool viaSocket) {
            for (Exception inner = e; inner != null; inner = inner.InnerException) {
                var se = inner as SocketException;
                if (se != null) {
                    switch (se.SocketErrorCode) {
                        case SocketError.ConnectionRefused:
                            return viaSocket
                                ? "Connection refused\n\tIs the server running locally and accepting connections on that socket?\n"
                                : "Connection refused\n\tIs the server running on that host and accepting TCP/IP connections?\n";
                        case SocketError.HostNotFound:
                        case SocketError.NoData:
                        case SocketError.TryAgain:
                            return "could not translate host name to address: Name or service not known\n";
                        case SocketError.TimedOut:
                            return "timeout expired\n";
                        case SocketError.NetworkUnreachable:
                            return "Network is unreachable\n\tIs the server running on that host and accepting TCP/IP connections?\n";
                        case SocketError.HostUnreachable:
                            return "No route to host\n\tIs the server running on that host and accepting TCP/IP connections?\n";
                        case SocketError.AddressNotAvailable:
                            return "Cannot assign requested address\n\tIs the server running on that host and accepting TCP/IP connections?\n";
                    }
                    return se.Message + "\n";
                }
                if (inner is TimeoutException) {
                    return "timeout expired\n";
                }
                var pe = inner as PostgresException;
                if (pe != null) {
                    return pe.Severity + ":  " + pe.MessageText + "\n";
                }
            }
            string message = e.Message;
            if (e is NpgsqlException && e.InnerException != null && !(e.InnerException is NpgsqlException)) {
                message = e.InnerException.Message;
            }
            return message + "\n";
        }

        private string BuildConnectionString(Target target, string host) {
            var cs = new StringBuilder();
            Action<string, string> add = (key, value) => {
                if (value != null) {
                    cs.Append(key).Append('=').Append(PgConnInfo.Quote(value)).Append(';');
                }
            };
            add("Host", host);
            add("Port", target.Port);
            string user = Opt("user");
            if (String.IsNullOrEmpty(user)) {
                user = PgConnInfo.OsUserName() ?? "";
            }
            add("Username", user);
            string dbname = Opt("dbname");
            add("Database", String.IsNullOrEmpty(dbname) ? user : dbname);
            string password = Opt("password");
            if (!String.IsNullOrEmpty(password)) {
                add("Password", password);
            }
            string passfile = Opt("passfile");
            if (!String.IsNullOrEmpty(passfile)) {
                add("Passfile", passfile);
            }
            string timeout = Opt("connect_timeout");
            int seconds = 0;
            if (!String.IsNullOrEmpty(timeout) && Int32.TryParse(timeout, NumberStyles.Integer, CultureInfo.InvariantCulture, out seconds) && seconds > 0) {
                if (seconds < 2) {
                    seconds = 2;   // libpq's minimum
                }
                add("Timeout", Math.Min(seconds, 1024).ToString(CultureInfo.InvariantCulture));
            } else {
                add("Timeout", "0");
            }
            string appName = Opt("application_name");
            if (String.IsNullOrEmpty(appName)) {
                appName = Opt("fallback_application_name");
            }
            if (!String.IsNullOrEmpty(appName)) {
                add("Application Name", appName);
            }
            string options = Opt("options") ?? "";
            string dateStyle = Environment.GetEnvironmentVariable("PGDATESTYLE");
            if (!String.IsNullOrEmpty(dateStyle) && !String.Equals(dateStyle, "default", StringComparison.OrdinalIgnoreCase)) {
                options = (options + " -c datestyle=" + dateStyle.Replace(" ", "\\ ")).Trim();
            }
            string geqo = Environment.GetEnvironmentVariable("PGGEQO");
            if (!String.IsNullOrEmpty(geqo) && !String.Equals(geqo, "default", StringComparison.OrdinalIgnoreCase)) {
                options = (options + " -c geqo=" + geqo.Replace(" ", "\\ ")).Trim();
            }
            if (options.Length > 0) {
                add("Options", options);
            }

            switch (Opt("sslmode") ?? "prefer") {
                case "disable": add("SSL Mode", "Disable"); break;
                case "allow": add("SSL Mode", "Allow"); break;
                case "prefer": add("SSL Mode", "Prefer"); break;
                case "require": add("SSL Mode", "Require"); break;
                case "verify-ca": add("SSL Mode", "VerifyCA"); break;
                case "verify-full": add("SSL Mode", "VerifyFull"); break;
            }
            string sslcert = Opt("sslcert");
            if (!String.IsNullOrEmpty(sslcert)) add("SSL Certificate", sslcert);
            string sslkey = Opt("sslkey");
            if (!String.IsNullOrEmpty(sslkey)) add("SSL Key", sslkey);
            string sslpassword = Opt("sslpassword");
            if (!String.IsNullOrEmpty(sslpassword)) add("SSL Password", sslpassword);
            string sslrootcert = Opt("sslrootcert");
            if (!String.IsNullOrEmpty(sslrootcert) && sslrootcert != "system") add("Root Certificate", sslrootcert);
            if (Opt("sslnegotiation") == "direct") add("SSL Negotiation", "Direct");

            switch (Opt("channel_binding") ?? "prefer") {
                case "disable": add("Channel Binding", "Disable"); break;
                case "require": add("Channel Binding", "Require"); break;
                default: add("Channel Binding", "Prefer"); break;
            }
            string krbsrvname = Opt("krbsrvname");
            if (!String.IsNullOrEmpty(krbsrvname)) add("Kerberos Service Name", krbsrvname);

            if (Opt("keepalives") == "0") {
                add("TCP Keepalive", "false");
            } else {
                string idle = Opt("keepalives_idle");
                string interval = Opt("keepalives_interval");
                if (!String.IsNullOrEmpty(idle) || !String.IsNullOrEmpty(interval)) {
                    add("TCP Keepalive", "true");
                    if (!String.IsNullOrEmpty(idle)) add("TCP Keepalive Time", idle);
                    if (!String.IsNullOrEmpty(interval)) add("TCP Keepalive Interval", interval);
                }
            }

            // What makes Npgsql behave like a single libpq connection.
            add("Client Encoding", "UTF8");
            add("Pooling", "false");
            add("Enlist", "false");
            add("Include Error Detail", "true");
            add("Command Timeout", "0");
            add("Max Auto Prepare", "0");
            add("No Reset On Close", "true");
            add("Server Compatibility Mode", "NoTypeLoading");
            return cs.ToString();
        }

        private static void CloseQuietly(NpgsqlConnection npg) {
            if (npg != null) {
                try {
                    npg.Dispose();
                } catch (Exception) {
                }
            }
        }

        internal void Finish() {
            AbandonInflight();
            if (_copy != null) {
                try {
                    if (_copy.Owner != null) _copy.Owner.Dispose(); else _copy.Stream.Dispose();
                } catch (Exception) {
                }
                _copy = null;
            }
            if (_npg != null) {
                _npg.Notice -= OnNotice;
                _npg.Notification -= OnNotification;
                CloseQuietly(_npg);
                _npg = null;
            }
            ClosePollSocket();
            Status = ConnectionBad;
            _attempted = false;
            _preparedTypes.Clear();
            _pending.Clear();
            _busy = false;
        }

        /// <summary>PQreset: close and connect again with the same options.</summary>
        internal void Reset() {
            Finish();
            _errorMessage.Clear();
            ClientEncoding = RubyEncodingInfo.Utf8;
            _notifies.Clear();
            Connect();
            DeferFailure();
        }

        #endregion

        #region status

        internal string ErrorMessage {
            get { return _errorMessage.ToString(); }
        }

        internal void SetError(string message) {
            _errorMessage.Clear();
            _errorMessage.Append(message);
        }

        internal bool IsOpen {
            get { return _npg != null && _npg.State != System.Data.ConnectionState.Closed && _npg.State != System.Data.ConnectionState.Broken; }
        }

        internal NpgsqlConnection Npgsql {
            get { return _npg; }
        }

        internal int TransactionStatus {
            get {
                if (Status != ConnectionOk || !IsOpen) {
                    return TransUnknown;
                }
                if (_busy || _copy != null) {
                    return TransActive;
                }
                switch (PgReflect.GetTransactionStatus(_npg)) {
                    case 'I': return TransIdle;
                    case 'T': return TransInTrans;
                    case 'E': return TransInError;
                    default: return TransUnknown;
                }
            }
        }

        private char TransactionStatusChar {
            get { return _npg != null ? PgReflect.GetTransactionStatus(_npg) : '\0'; }
        }

        internal string ParameterStatus(string name) {
            Join();
            if (_npg == null) {
                return null;
            }
            if (name == "client_encoding") {
                return ClientEncoding.PgName;
            }
            string value;
            try {
                return _npg.PostgresParameters.TryGetValue(name, out value) ? value : null;
            } catch (Exception) {
                return null;
            }
        }

        internal bool StdStrings {
            get { return ParameterStatus("standard_conforming_strings") == "on"; }
        }

        /// <summary>PQserverVersion: 170011 for "17.11", 90624 for "9.6.24".</summary>
        internal int ServerVersion {
            get {
                string s = _serverVersionString ?? ParameterStatus("server_version");
                if (String.IsNullOrEmpty(s)) {
                    return 0;
                }
                var parts = new List<int>();
                int i = 0;
                while (i < s.Length && parts.Count < 3) {
                    int start = i;
                    while (i < s.Length && Char.IsDigit(s[i])) {
                        i++;
                    }
                    if (i == start) {
                        break;
                    }
                    parts.Add(Int32.Parse(s.Substring(start, i - start), CultureInfo.InvariantCulture));
                    if (i < s.Length && s[i] == '.') {
                        i++;
                    } else {
                        break;
                    }
                }
                if (parts.Count == 0) {
                    return 0;
                }
                if (parts[0] >= 10) {
                    return parts[0] * 10000 + (parts.Count > 1 ? parts[1] : 0);
                }
                return parts[0] * 10000 + (parts.Count > 1 ? parts[1] : 0) * 100 + (parts.Count > 2 ? parts[2] : 0);
            }
        }

        internal int BackendPid {
            get { return Status == ConnectionOk ? _backendPid : 0; }
        }

        internal int BackendKey {
            get { return _backendKey; }
        }

        internal bool IsBusy {
            get { return InflightRunning; }
        }

        #endregion

        #region encodings

        internal string DecodeClientBytes(byte[] bytes) {
            if (ClientEncoding.DotNet != null) {
                return ClientEncoding.DotNet.GetString(bytes);
            }
            return Encoding.UTF8.GetString(bytes);
        }

        internal bool TryDecodeClientBytes(byte[] bytes, out string text) {
            try {
                text = ClientEncoding.DotNet != null ? ClientEncoding.DotNet.GetString(bytes) : _strictUtf8.GetString(bytes);
                return true;
            } catch (DecoderFallbackException) {
                text = null;
                return false;
            }
        }

        internal byte[] EncodeClientString(string text) {
            if (ClientEncoding.DotNet != null) {
                return ClientEncoding.DotNet.GetBytes(text);
            }
            return Encoding.UTF8.GetBytes(text);
        }

        /// <summary>A text value from the server (UTF-8) in the client encoding.</summary>
        private byte[] ToClientBytes(byte[] utf8) {
            if (ClientEncoding.DotNet == null || utf8 == null) {
                return utf8;
            }
            return ClientEncoding.DotNet.GetBytes(Encoding.UTF8.GetString(utf8));
        }

        /// <summary>
        /// PQsetClientEncoding.  The server validates the name (and converts it to its
        /// canonical spelling); the wire encoding is then put back to UTF8 and the
        /// requested one emulated.  Returns an error message, or null.
        /// </summary>
        internal string SetClientEncoding(string name) {
            Join();
            if (!IsOpen) {
                return "connection pointer is NULL\n";
            }
            string canonical;
            try {
                using (var batch = new NpgsqlBatch(_npg)) {
                    string literal = "'" + name.Replace("'", "''") + "'";
                    batch.BatchCommands.Add(new NpgsqlBatchCommand("SET client_encoding TO " + literal));
                    batch.BatchCommands.Add(new NpgsqlBatchCommand("SELECT pg_catalog.pg_encoding_to_char(pg_catalog.pg_char_to_encoding(" + literal + "))"));
                    batch.BatchCommands.Add(new NpgsqlBatchCommand("SET client_encoding TO 'UTF8'"));
                    PgReflect.SetAllResultTypesAreUnknown(batch, true);
                    canonical = Convert.ToString(batch.ExecuteScalar(), CultureInfo.InvariantCulture);
                }
            } catch (PostgresException e) {
                var res = MakeErrorResult(e, null, 0);
                SetError(res.ErrorMessage);
                return res.ErrorMessage;
            } catch (Exception e) {
                string message = ConnectionLost(e);
                return message;
            }
            ClientEncoding = MakeEncodingInfo(canonical);
            return null;
        }

        internal static RubyEncodingInfo MakeEncodingInfo(string pgName) {
            if (pgName == "UTF8" || pgName == "SQL_ASCII") {
                return pgName == "UTF8" ? RubyEncodingInfo.Utf8 : new RubyEncodingInfo(pgName, null);
            }
            Encoding dotNet = null;
            string rubyName = PgEncodings.PgToRuby(pgName);
            if (rubyName != null) {
                try {
                    dotNet = PgEncodings.GetDotNetEncoding(rubyName);
                } catch (Exception) {
                    dotNet = null;
                }
            }
            return new RubyEncodingInfo(pgName, dotNet);
        }

        #endregion

        #region notices and notifications

        // Npgsql raises these on the thread that reads: the command thread, see StartCommand.
        private void OnNotice(object sender, NpgsqlNoticeEventArgs e) {
            var notice = MakeNoticeResult(e.Notice);
            lock (_deferredNotices) {
                _deferredNotices.Add(notice);
            }
        }

        private void OnNotification(object sender, NpgsqlNotificationEventArgs e) {
            lock (_notifies) {
                _notifies.Enqueue(new PgNotify { RelName = e.Channel, BePid = e.PID, Extra = e.Payload });
            }
        }

        /// <summary>
        /// Notices are collected while Npgsql reads and handed out afterwards (PgConnection
        /// passes them to the notice receiver), so that a receiver block runs on a quiet
        /// connection and an exception it raises cannot unwind through Npgsql's protocol state.
        /// </summary>
        internal PgResultData NextNotice() {
            lock (_deferredNotices) {
                if (_deferredNotices.Count == 0) {
                    return null;
                }
                var res = _deferredNotices[0];
                _deferredNotices.RemoveAt(0);
                return res;
            }
        }

        private PgResultData MakeNoticeResult(PostgresNotice notice) {
            var res = new PgResultData(PgExecStatus.NonfatalError);
            res.Encoding = ClientEncoding;
            var fields = new Dictionary<char, string>();
            AddField(fields, 'S', notice.Severity);
            AddField(fields, 'V', notice.InvariantSeverity);
            AddField(fields, 'C', notice.SqlState);
            AddField(fields, 'M', notice.MessageText);
            AddField(fields, 'D', notice.Detail);
            AddField(fields, 'H', notice.Hint);
            if (notice.Position > 0) {
                AddField(fields, 'P', (notice.Position + _currentQueryOffset).ToString(CultureInfo.InvariantCulture));
                res.ErrorQuery = _currentQuery;
            }
            if (notice.InternalPosition > 0) {
                AddField(fields, 'p', notice.InternalPosition.ToString(CultureInfo.InvariantCulture));
            }
            AddField(fields, 'q', notice.InternalQuery);
            AddField(fields, 'W', notice.Where);
            AddField(fields, 's', notice.SchemaName);
            AddField(fields, 't', notice.TableName);
            AddField(fields, 'c', notice.ColumnName);
            AddField(fields, 'd', notice.DataTypeName);
            AddField(fields, 'n', notice.ConstraintName);
            AddField(fields, 'F', notice.File);
            AddField(fields, 'L', notice.Line);
            AddField(fields, 'R', notice.Routine);
            res.ErrorFields = fields;
            res.ErrorMessage = PgErrorFormat.Build(res, Verbosity, ShowContext);
            return res;
        }

        private static void AddField(Dictionary<char, string> fields, char code, string value) {
            if (value != null) {
                fields[code] = value;
            }
        }

        internal PgNotify Notifies() {
            lock (_notifies) {
                return _notifies.Count > 0 ? _notifies.Dequeue() : null;
            }
        }

        internal bool HasNotifies {
            get {
                lock (_notifies) {
                    return _notifies.Count > 0;
                }
            }
        }

        /// <summary>
        /// PQconsumeInput: parse whatever the server has sent without blocking.  Only
        /// asynchronous messages (notifications, notices, parameter changes) can be
        /// waiting on an idle connection.  False (with the error message set) when the
        /// connection turns out to be gone.
        /// </summary>
        internal bool ConsumeInput() {
            if (!IsOpen) {
                SetError("connection pointer is NULL\n");
                return false;
            }
            if (_copy != null || _busy || InflightRunning) {
                return true;
            }
            try {
                while (DataAvailable()) {
                    if (!_npg.Wait(1)) {
                        break;
                    }
                }
            } catch (Exception e) {
                ConnectionLost(e);
                return false;
            }
            return true;
        }

        private bool DataAvailable() {
            if (PgReflect.GetBufferedBytes(_npg) > 0) {
                return true;
            }
            var socket = PgReflect.GetSocket(_npg);
            if (socket == null) {
                return false;
            }
            try {
                return socket.Poll(0, SelectMode.SelectRead);
            } catch (ObjectDisposedException) {
                return true;
            }
        }

        /// <summary>
        /// Waits up to <paramref name="timeoutMs"/> (negative: forever) for one asynchronous
        /// message.  <paramref name="checkInterrupts"/> runs between slices of the wait so a
        /// Ruby Thread#raise or #kill is not held off indefinitely.
        /// </summary>
        internal bool WaitForAsyncMessage(long timeoutMs, Action checkInterrupts) {
            Join();
            if (!IsOpen) {
                SetError("connection pointer is NULL\n");
                throw new InvalidOperationException("closed");
            }
            long deadline = timeoutMs < 0 ? Int64.MaxValue : Environment.TickCount64 + timeoutMs;
            while (true) {
                long remaining = deadline - Environment.TickCount64;
                if (remaining <= 0) {
                    return false;
                }
                int slice = (int)Math.Min(remaining, 200);
                if (slice < 1) slice = 1;
                if (_npg.Wait(slice)) {
                    return true;
                }
                if (checkInterrupts != null) {
                    checkInterrupts();
                }
            }
        }

        #endregion

        #region sending queries

        private bool CheckSend(string function) {
            if (Status != ConnectionOk || !IsOpen) {
                SetError("no connection to the server\n");
                return false;
            }
            if (_busy || _copy != null) {
                SetError("another command is already in progress\n");
                return false;
            }
            return true;
        }

        /// <summary>PQsendQuery.</summary>
        internal bool SendQuery(string query) {
            if (_pipelineMode != PipelineOff) {
                SetError("PQsendQuery not allowed in pipeline mode\n");
                return false;
            }
            if (!CheckSend("PQsendQuery")) {
                return false;
            }
            ForgetPreparedTypes(query);
            _busy = true;
            _freshResults = true;
            var statements = PgSqlLexer.Split(query, StdStrings);
            StartCommand(() => RunStatements(statements, query));
            return true;
        }

        private void RunStatements(List<PgStatement> statements, string query) {
            if (statements.Count == 0) {
                // An empty query still makes a round trip, as libpq's does: it is how a
                // dead connection is noticed (ActiveRecord's #active? sends ";").
                var results = ExecuteBatch(new List<PgStatement> { new PgStatement { Start = 0, Text = " " } }, query, null, true, true);
                foreach (var r in results) {
                    _pending.Enqueue(r);
                }
                return;
            }

            // A COPY statement splits the batch: what precedes it runs first, the rest
            // runs once the COPY is over.
            int copyIndex = -1;
            PgCopyInfo copyInfo = null;
            for (int i = 0; i < statements.Count; i++) {
                if (statements[i].Text.IndexOf("copy", StringComparison.OrdinalIgnoreCase) >= 0) {
                    copyInfo = PgSqlLexer.ParseCopy(statements[i].Text, StdStrings);
                    if (copyInfo != null) {
                        copyIndex = i;
                        break;
                    }
                }
            }

            var before = copyIndex < 0 ? statements : statements.GetRange(0, copyIndex);
            if (before.Count > 0) {
                var results = ExecuteBatch(before, query, null, true, false);
                bool failed = false;
                foreach (var r in results) {
                    _pending.Enqueue(r);
                    if (r.Status == PgExecStatus.FatalError) {
                        failed = true;
                    }
                }
                if (failed) {
                    return;
                }
            }
            if (copyIndex >= 0) {
                StartCopy(statements[copyIndex], copyInfo, query);
                if (_copy != null && copyIndex + 1 < statements.Count) {
                    _afterCopy = statements.GetRange(copyIndex + 1, statements.Count - copyIndex - 1);
                    _afterCopyQuery = query;
                }
            }
        }

        /// <summary>
        /// Runs a command made by one of the PQsend* functions below, or queues it in
        /// pipeline mode until pipeline_sync or send_flush_request.
        /// </summary>
        private bool Dispatch(PipelineItem item) {
            if (_pipelineMode != PipelineOff) {
                _pipelineQueue.Add(item);
                _busy = true;
                return true;
            }
            _busy = true;
            _freshResults = true;
            StartCommand(() => Run(item));
            return true;
        }

        private void Run(PipelineItem item) {
            if (item.Special != null) {
                _pending.Enqueue(item.Special());
                return;
            }
            var statement = new List<PgStatement> { new PgStatement { Start = item.ErrorOffset, Text = item.Sql.Length == 0 ? " " : item.Sql } };
            foreach (var r in ExecuteBatch(statement, item.ErrorQuery, item.Params, item.TextResults, false)) {
                if (item.ClearTag && r.Status == PgExecStatus.CommandOk) {
                    r.CmdStatus = "";
                }
                _pending.Enqueue(r);
            }
        }

        #region interruptible execution

        private sealed class Inflight {
            internal readonly ManualResetEventSlim Done = new ManualResetEventSlim(false, 0);
            internal Exception Error;
        }

        private Inflight _inflight;   // the command running on the command thread, until its caller has seen it end

        [ThreadStatic]
        private static PgConn t_running;   // on a command thread: the connection whose command it runs

        /// <summary>
        /// Starts <paramref name="work"/> - Npgsql I/O and nothing that calls Ruby - on the
        /// command thread.  Whatever touches the connection next waits for it first (Join), in a wait
        /// that Thread#raise or Thread#kill ends with their exception while the work goes on.
        /// </summary>
        private void StartCommand(Action work) {
            Join();
            var inflight = new Inflight();
            _inflight = inflight;
            _worker.Run(() => {
                t_running = this;
                try {
                    work();
                } catch (Exception e) {
                    inflight.Error = e;
                } finally {
                    t_running = null;
                    inflight.Done.Set();
                }
            });
        }

        private readonly CommandThread _worker = new CommandThread();

        /// <summary>
        /// The connection's own thread for commands: handing a command to a waiting thread costs
        /// less than the thread pool's dispatch, and nothing spins.  It holds on to nothing of the
        /// connection between commands and ends after a while without one.
        /// </summary>
        private sealed class CommandThread {
            private readonly object _lock = new object();
            private Action _work;
            private bool _running;

            internal void Run(Action work) {
                lock (_lock) {
                    _work = work;
                    if (_running) {
                        Monitor.Pulse(_lock);
                        return;
                    }
                    _running = true;
                }
                var thread = new Thread(Loop) { IsBackground = true, Name = "pg command" };
                thread.Start();
            }

            private void Loop() {
                while (true) {
                    Action work;
                    lock (_lock) {
                        while (_work == null) {
                            if (!Monitor.Wait(_lock, 30000) && _work == null) {
                                _running = false;
                                return;
                            }
                        }
                        work = _work;
                        _work = null;
                    }
                    work();
                }
            }
        }

        internal bool InflightRunning {
            get {
                var inflight = _inflight;
                return inflight != null && !inflight.Done.IsSet;
            }
        }

        /// <summary>Waits (interruptibly) for the command in flight, if any, to end.</summary>
        private void Join() {
            if (_inflight != null) {
                WaitInflight(-1);
            }
        }

        /// <summary>
        /// Waits up to <paramref name="timeoutMs"/> (negative: forever) for the command in
        /// flight; false if it is still running.  A Ruby Thread#raise or #kill ends the wait
        /// with its exception.
        /// </summary>
        internal bool WaitInflight(long timeoutMs) {
            var inflight = _inflight;
            if (inflight == null || t_running == this) {
                // (the command itself calls methods that join when called from Ruby)
                return true;
            }
            long deadline = timeoutMs < 0 ? Int64.MaxValue : Environment.TickCount64 + timeoutMs;
            while (true) {
                try {
                    long remaining = deadline - Environment.TickCount64;
                    if (!inflight.Done.Wait(timeoutMs < 0 ? -1 : (int)Math.Max(0, Math.Min(remaining, Int32.MaxValue)))) {
                        return false;
                    }
                    break;
                } catch (ThreadInterruptedException) {
                    // Thread#raise / #kill: their exception is thrown; any other interrupt resumes the wait
                    RubyUtils.TranslateThreadInterrupt();
                }
            }
            if (_inflight == inflight) {
                _inflight = null;
            }
            inflight.Done.Dispose();
            if (inflight.Error != null) {
                ExceptionDispatchInfo.Capture(inflight.Error).Throw();
            }
            return true;
        }

        /// <summary>
        /// PQfinish with a command still running: the socket is shut down under it, so Npgsql
        /// gives up at once, and the command thread is given a moment to finish.
        /// </summary>
        private void AbandonInflight() {
            var inflight = _inflight;
            if (inflight == null) {
                return;
            }
            if (!inflight.Done.IsSet) {
                try {
                    var socket = PgReflect.GetSocket(_npg);
                    if (socket != null) {
                        socket.Shutdown(SocketShutdown.Both);
                    }
                } catch (Exception) {
                }
                inflight.Done.Wait(5000);
            }
            _inflight = null;
        }

        #endregion

        private bool CheckSendParams(string function) {
            if (Status != ConnectionOk || !IsOpen) {
                SetError("no connection to the server\n");
                return false;
            }
            if (_pipelineMode == PipelineOff && (_busy || _copy != null)) {
                SetError("another command is already in progress\n");
                return false;
            }
            return true;
        }

        /// <summary>PQsendQueryParams.</summary>
        internal bool SendQueryParams(string command, PgRawParam[] parameters, int resultFormat) {
            if (!CheckSendParams("PQsendQueryParams")) {
                return false;
            }
            ForgetPreparedTypes(command);
            return Dispatch(new PipelineItem { Sql = command, Params = parameters, TextResults = resultFormat == 0, ErrorQuery = command });
        }

        // Parameter types of named prepared statements, for EXECUTE with binary parameters.
        private readonly Dictionary<string, uint[]> _preparedTypes = new Dictionary<string, uint[]>(StringComparer.Ordinal);

        /// <summary>SQL that may drop or redefine prepared statements invalidates what is known of them.</summary>
        private void ForgetPreparedTypes(string sql) {
            if (_preparedTypes.Count > 0 && sql != null &&
                (sql.IndexOf("DEALLOCATE", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 sql.IndexOf("DISCARD", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 sql.IndexOf("PREPARE", StringComparison.OrdinalIgnoreCase) >= 0)) {
                _preparedTypes.Clear();
            }
        }

        /// <summary>The parameter types of prepared statement <paramref name="name"/>, null if unknown.</summary>
        private uint[] PreparedTypes(string name) {
            uint[] types;
            if (_preparedTypes.TryGetValue(name, out types)) {
                return types;
            }
            try {
                using (var cmd = new NpgsqlCommand("SELECT parameter_types::pg_catalog.oid[] FROM pg_catalog.pg_prepared_statements WHERE name = $1", _npg)) {
                    cmd.AllResultTypesAreUnknown = true;
                    cmd.Parameters.Add(new NpgsqlParameter { Value = new PgRawParam(0, 0, Encoding.UTF8.GetBytes(name)) });
                    using (var reader = cmd.ExecuteReader()) {
                        if (reader.Read()) {
                            types = ParseOidArray(reader.GetString(0));
                        }
                    }
                }
            } catch (Exception) {
                // an aborted transaction, say: the EXECUTE reports it
                return null;
            }
            if (types != null) {
                _preparedTypes[name] = types;
            }
            return types;
        }

        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        /// <summary>A text parameter as an E'' literal; false if it is not valid UTF-8.</summary>
        private static bool AppendLiteral(StringBuilder sql, byte[] data) {
            string text;
            try {
                text = StrictUtf8.GetString(data);
            } catch (DecoderFallbackException) {
                return false;
            }
            sql.Append("E'");
            foreach (char c in text) {
                if (c == '\\' || c == '\'') {
                    sql.Append(c);
                }
                sql.Append(c);
            }
            sql.Append('\'');
            return true;
        }

        private static string QuoteIdentifier(string name) {
            return "\"" + name.Replace("\"", "\"\"") + "\"";
        }

        /// <summary>PQsendPrepare.</summary>
        internal bool SendPrepare(string name, string query, uint[] types) {
            if (!CheckSendParams("PQsendPrepare")) {
                return false;
            }
            if (String.IsNullOrEmpty(name)) {
                // The unnamed statement: validated with a describe, kept client-side.
                return Dispatch(new PipelineItem {
                    Special = () => {
                        var res = DescribeStatement(query, types);
                        if (res.Status == PgExecStatus.FatalError) {
                            return res;
                        }
                        _unnamedStatementSql = query;
                        _unnamedStatementTypes = types;
                        return new PgResultData(PgExecStatus.CommandOk) { Encoding = ClientEncoding };
                    },
                });
            }

            _preparedTypes.Remove(name);
            var sql = new StringBuilder("PREPARE ");
            sql.Append(QuoteIdentifier(name));
            if (types != null && types.Length > 0) {
                string[] typeNames;
                string error = TypeNames(types, out typeNames);
                if (error != null) {
                    return Dispatch(new PipelineItem {
                        Special = () => {
                            SetError(error);
                            return new PgResultData(PgExecStatus.FatalError) { ErrorMessage = error, Encoding = ClientEncoding };
                        },
                    });
                }
                sql.Append(" (").Append(String.Join(", ", typeNames)).Append(')');
            }
            sql.Append(" AS ");
            int prefix = sql.Length;
            sql.Append(query);
            return Dispatch(new PipelineItem { Sql = sql.ToString(), ErrorOffset = -prefix, ErrorQuery = query, ClearTag = true });
        }

        private string TypeNames(uint[] types, out string[] names) {
            names = new string[types.Length];
            var ids = new StringBuilder();
            for (int i = 0; i < types.Length; i++) {
                if (i > 0) ids.Append(',');
                ids.Append(types[i].ToString(CultureInfo.InvariantCulture));
            }
            try {
                using (var cmd = new NpgsqlCommand("SELECT CASE WHEN t.oid = 0 THEN 'unknown' ELSE pg_catalog.format_type(t.oid, NULL) END FROM pg_catalog.unnest('{" + ids + "}'::pg_catalog.oid[]) WITH ORDINALITY AS t(oid, n) ORDER BY n", _npg)) {
                    cmd.AllResultTypesAreUnknown = true;
                    using (var reader = cmd.ExecuteReader()) {
                        int i = 0;
                        while (reader.Read()) {
                            names[i++] = reader.GetString(0);
                        }
                    }
                }
            } catch (Exception e) {
                return e.Message + "\n";
            }
            return null;
        }

        /// <summary>A Parse+Describe of <paramref name="query"/>, as PQdescribePrepared answers it.</summary>
        private PgResultData DescribeStatement(string query, uint[] types) {
            var parameters = new PgRawParam[types != null ? types.Length : 0];
            for (int i = 0; i < parameters.Length; i++) {
                parameters[i] = new PgRawParam(types[i], 0, null);
            }
            var results = ExecuteBatch(new List<PgStatement> { new PgStatement { Start = 0, Text = query.Length == 0 ? " " : query } }, query, parameters, true, false, schemaOnly: true);
            return results[results.Count - 1];
        }

        /// <summary>PQsendQueryPrepared.</summary>
        internal bool SendQueryPrepared(string name, PgRawParam[] parameters, int resultFormat) {
            if (!CheckSendParams("PQsendQueryPrepared")) {
                return false;
            }
            if (String.IsNullOrEmpty(name)) {
                return Dispatch(new PipelineItem {
                    Special = () => {
                        if (_unnamedStatementSql == null) {
                            return ServerStyleError("26000", "unnamed prepared statement does not exist");
                        }
                        // The types were fixed when the statement was prepared.
                        var typed = new PgRawParam[parameters.Length];
                        for (int i = 0; i < parameters.Length; i++) {
                            uint oid = _unnamedStatementTypes != null && i < _unnamedStatementTypes.Length ? _unnamedStatementTypes[i] : 0;
                            typed[i] = new PgRawParam(oid, parameters[i].Format, parameters[i].Data);
                        }
                        var statement = new List<PgStatement> { new PgStatement { Start = 0, Text = _unnamedStatementSql.Length == 0 ? " " : _unnamedStatementSql } };
                        var results = ExecuteBatch(statement, null, typed, resultFormat == 0, false);
                        return results[results.Count - 1];
                    },
                });
            }
            // EXECUTE name('text', NULL, ...): the literals are of type unknown, so each goes
            // through its parameter type's input function, as a text parameter of Bind does.
            // The server's error positions point into this EXECUTE, which libpq never shows:
            // the offset drops them.
            var sql = new StringBuilder("EXECUTE ");
            sql.Append(QuoteIdentifier(name));
            bool typed = false;
            if (parameters.Length > 0) {
                sql.Append('(');
                for (int i = 0; i < parameters.Length && !typed; i++) {
                    if (i > 0) sql.Append(", ");
                    var p = parameters[i];
                    if (p.Data == null) {
                        sql.Append("NULL");
                    } else if (p.Format != 0 || !AppendLiteral(sql, p.Data)) {
                        typed = true;
                    }
                }
                sql.Append(')');
            }
            if (!typed) {
                string text = sql.ToString();
                return Dispatch(new PipelineItem { Sql = text, TextResults = resultFormat == 0, ErrorOffset = -text.Length - 1 });
            }

            // Binary (or not UTF-8) parameters: EXECUTE name($1, ...) with the statement's
            // parameter types, looked up when the command runs.
            sql.Length = 0;
            sql.Append("EXECUTE ").Append(QuoteIdentifier(name)).Append('(');
            for (int i = 0; i < parameters.Length; i++) {
                if (i > 0) sql.Append(", ");
                sql.Append('$').Append((i + 1).ToString(CultureInfo.InvariantCulture));
            }
            sql.Append(')');
            string command = sql.ToString();
            return Dispatch(new PipelineItem {
                Special = () => {
                    uint[] types = PreparedTypes(name);
                    var withTypes = new PgRawParam[parameters.Length];
                    for (int i = 0; i < parameters.Length; i++) {
                        uint oid = types != null && i < types.Length ? types[i] : parameters[i].Oid;
                        withTypes[i] = new PgRawParam(oid, parameters[i].Format, parameters[i].Data);
                    }
                    var statement = new List<PgStatement> { new PgStatement { Start = -command.Length - 1, Text = command } };
                    var results = ExecuteBatch(statement, null, withTypes, resultFormat == 0, false);
                    return results[results.Count - 1];
                },
            });
        }

        /// <summary>PQsendDescribePrepared.</summary>
        internal bool SendDescribePrepared(string name) {
            if (!CheckSendParams("PQsendDescribePrepared")) {
                return false;
            }
            return Dispatch(new PipelineItem { Special = () => DescribePrepared(name) });
        }

        private PgResultData DescribePrepared(string name) {
            if (String.IsNullOrEmpty(name)) {
                if (_unnamedStatementSql == null) {
                    return ServerStyleError("26000", "unnamed prepared statement does not exist");
                }
                var res = DescribeStatement(_unnamedStatementSql, _unnamedStatementTypes);
                if (res.Status != PgExecStatus.FatalError) {
                    res.Status = PgExecStatus.CommandOk;
                    res.CmdStatus = "";
                    res.ParamTypes = _unnamedStatementTypes ?? new uint[0];
                }
                return res;
            }

            uint[] paramTypes = null;
            try {
                using (var cmd = new NpgsqlCommand("SELECT parameter_types::pg_catalog.oid[] FROM pg_catalog.pg_prepared_statements WHERE name = $1", _npg)) {
                    cmd.AllResultTypesAreUnknown = true;
                    cmd.Parameters.Add(new NpgsqlParameter { Value = new PgRawParam(0, 0, Encoding.UTF8.GetBytes(name)) });
                    using (var reader = cmd.ExecuteReader()) {
                        if (reader.Read()) {
                            paramTypes = ParseOidArray(reader.GetString(0));
                        }
                    }
                }
            } catch (PostgresException e) when (IsOpen) {
                return MakeErrorResult(e, null, 0);
            } catch (Exception e) {
                return ConnectionLostResult(e);
            }
            if (paramTypes == null) {
                return ServerStyleError("26000", String.Format("prepared statement \"{0}\" does not exist", name));
            }

            var sql = new StringBuilder("EXECUTE ").Append(QuoteIdentifier(name));
            if (paramTypes.Length > 0) {
                sql.Append('(');
                for (int i = 0; i < paramTypes.Length; i++) {
                    if (i > 0) sql.Append(", ");
                    sql.Append("NULL");
                }
                sql.Append(')');
            }
            var results = ExecuteBatch(new List<PgStatement> { new PgStatement { Start = 0, Text = sql.ToString() } }, null, null, true, false, schemaOnly: true);
            var last = results[results.Count - 1];
            if (last.Status != PgExecStatus.FatalError) {
                last.Status = PgExecStatus.CommandOk;
                last.CmdStatus = "";
                last.ParamTypes = paramTypes;
            }
            return last;
        }

        private static uint[] ParseOidArray(string text) {
            text = text.Trim('{', '}');
            if (text.Length == 0) {
                return new uint[0];
            }
            var parts = text.Split(',');
            var result = new uint[parts.Length];
            for (int i = 0; i < parts.Length; i++) {
                result[i] = UInt32.Parse(parts[i], CultureInfo.InvariantCulture);
            }
            return result;
        }

        /// <summary>PQsendDescribePortal: the columns of a cursor.</summary>
        internal bool SendDescribePortal(string name) {
            if (!CheckSendParams("PQsendDescribePortal")) {
                return false;
            }
            return Dispatch(new PipelineItem {
                Special = () => {
                    if (String.IsNullOrEmpty(name)) {
                        return ServerStyleError("34000", "portal \"\" does not exist");
                    }
                    var results = ExecuteBatch(new List<PgStatement> { new PgStatement { Start = 0, Text = "FETCH ALL FROM " + QuoteIdentifier(name) } }, null, null, true, false, schemaOnly: true);
                    var last = results[results.Count - 1];
                    if (last.Status != PgExecStatus.FatalError) {
                        last.Status = PgExecStatus.CommandOk;
                        last.CmdStatus = "";
                    } else if (last.GetErrorField('C') == "34000") {
                        last = ServerStyleError("34000", String.Format("portal \"{0}\" does not exist", name));
                    }
                    return last;
                },
            });
        }

        /// <summary>PQsendClosePrepared / PQsendClosePortal: closing a missing one is not an error.</summary>
        internal bool SendClose(string name, bool portal) {
            if (!CheckSendParams(portal ? "PQsendClosePortal" : "PQsendClosePrepared")) {
                return false;
            }
            return Dispatch(new PipelineItem { Special = () => Close(name, portal) });
        }

        private PgResultData Close(string name, bool portal) {
            if (String.IsNullOrEmpty(name)) {
                if (!portal) {
                    _unnamedStatementSql = null;
                    _unnamedStatementTypes = null;
                }
                return new PgResultData(PgExecStatus.CommandOk) { Encoding = ClientEncoding };
            }
            string sql = portal
                ? "DO $pg_close$ BEGIN IF EXISTS (SELECT 1 FROM pg_catalog.pg_cursors WHERE name = " + Literal(name) + ") THEN EXECUTE 'CLOSE ' || pg_catalog.quote_ident(" + Literal(name) + "); END IF; END $pg_close$"
                : null;
            if (!portal) {
                bool exists;
                try {
                    using (var cmd = new NpgsqlCommand("SELECT 1 FROM pg_catalog.pg_prepared_statements WHERE name = $1", _npg)) {
                        cmd.AllResultTypesAreUnknown = true;
                        cmd.Parameters.Add(new NpgsqlParameter { Value = new PgRawParam(0, 0, Encoding.UTF8.GetBytes(name)) });
                        exists = cmd.ExecuteScalar() != null;
                    }
                } catch (PostgresException e) when (IsOpen) {
                    return MakeErrorResult(e, null, 0);
                } catch (Exception e) {
                    return ConnectionLostResult(e);
                }
                if (!exists) {
                    return new PgResultData(PgExecStatus.CommandOk) { Encoding = ClientEncoding };
                }
                sql = "DEALLOCATE " + QuoteIdentifier(name);
            }
            var results = ExecuteBatch(new List<PgStatement> { new PgStatement { Start = 0, Text = sql } }, null, null, true, false);
            var last = results[results.Count - 1];
            if (last.Status == PgExecStatus.CommandOk) {
                last.CmdStatus = "";
            }
            return last;
        }

        private static string Literal(string s) {
            return "'" + s.Replace("'", "''") + "'";
        }

        /// <summary>An error result made here, for a condition the server would have reported.</summary>
        private PgResultData ServerStyleError(string sqlstate, string message) {
            var res = new PgResultData(PgExecStatus.FatalError) { Encoding = ClientEncoding };
            res.ErrorFields = new Dictionary<char, string> {
                { 'S', "ERROR" }, { 'V', "ERROR" }, { 'C', sqlstate }, { 'M', message },
            };
            res.ErrorMessage = PgErrorFormat.Build(res, Verbosity, ShowContext);
            SetError(res.ErrorMessage);
            return res;
        }

        #endregion

        #region executing

        /// <summary>
        /// Runs <paramref name="statements"/> as one batch and returns a result per statement
        /// that ran: the ones before a failing statement, then the failing one's error.
        /// Statement offsets map the server's error positions back into <paramref name="query"/>.
        /// </summary>
        private List<PgResultData> ExecuteBatch(List<PgStatement> statements, string query, PgRawParam[] parameters,
            bool textResults, bool emptyQuery, bool schemaOnly = false) {
            PgRawParam[][] perStatement = null;
            if (parameters != null) {
                perStatement = new PgRawParam[statements.Count][];
                for (int i = 0; i < perStatement.Length; i++) {
                    perStatement[i] = parameters;
                }
            }
            return ExecuteBatchMulti(statements, query, perStatement, textResults, emptyQuery, schemaOnly);
        }

        private List<PgResultData> ExecuteBatchMulti(List<PgStatement> statements, string query, PgRawParam[][] parameters,
            bool textResults, bool emptyQuery, bool schemaOnly) {

            var results = new List<PgResultData>();
            var slots = new PgResultData[statements.Count];
            NpgsqlBatch batch = null;
            char txBefore = TransactionStatusChar;
            _currentQuery = query;
            _currentQueryOffset = statements.Count > 0 ? statements[0].Start : 0;
            try {
                batch = new NpgsqlBatch(_npg);
                for (int k = 0; k < statements.Count; k++) {
                    var command = new NpgsqlBatchCommand(statements[k].Text);
                    if (parameters != null && parameters[k] != null) {
                        foreach (var p in parameters[k]) {
                            command.Parameters.Add(new NpgsqlParameter { Value = p });
                        }
                    }
                    batch.BatchCommands.Add(command);
                }
                PgReflect.SetAllResultTypesAreUnknown(batch, textResults);

                using (var reader = batch.ExecuteReader(schemaOnly ? System.Data.CommandBehavior.SchemaOnly : System.Data.CommandBehavior.Default)) {
                    int sequential = 0;
                    do {
                        int index = PgReflect.GetStatementIndex(reader);
                        if (index < 0 || index >= slots.Length) {
                            index = Math.Min(sequential, slots.Length - 1);
                        }
                        sequential = index + 1;
                        _currentQueryOffset = statements[index].Start;
                        if (reader.FieldCount == 0 && !schemaOnly) {
                            continue;
                        }
                        var res = new PgResultData(PgExecStatus.TuplesOk) { Encoding = ClientEncoding };
                        res.Fields = PgReflect.GetFields(reader, textResults);
                        if (ClientEncoding.DotNet != null) {
                            // field names are text too
                            foreach (var f in res.Fields) {
                                f.Name = ClientEncoding.DotNet.GetString(ClientEncoding.DotNet.GetBytes(f.Name));
                            }
                        }
                        if (!schemaOnly) {
                            int n = res.Fields.Length;
                            bool transcode = ClientEncoding.DotNet != null;
                            while (reader.Read()) {
                                var row = new byte[n][];
                                for (int i = 0; i < n; i++) {
                                    if (reader.IsDBNull(i)) {
                                        continue;
                                    }
                                    byte[] data = reader.GetFieldValue<PgRawValue>(i).Data;
                                    if (transcode && res.Fields[i].Format == 0) {
                                        data = ToClientBytes(data);
                                    }
                                    row[i] = data;
                                }
                                res.Rows.Add(row);
                            }
                        }
                        slots[index] = res;
                    } while (reader.NextResult());
                }

                for (int i = 0; i < statements.Count; i++) {
                    var bc = batch.BatchCommands[i];
                    var res = slots[i];
                    if (res == null) {
                        res = new PgResultData(emptyQuery ? PgExecStatus.EmptyQuery : PgExecStatus.CommandOk) { Encoding = ClientEncoding };
                    }
                    if (!emptyQuery) {
                        res.CmdStatus = CommandTag(bc, statements[i].Text, i == 0 ? txBefore : 'I', res);
                    }
                    results.Add(res);
                }
            } catch (PostgresException e) when (!IsOpen) {
                // A FATAL error: the server has closed the connection.
                results.Add(ConnectionLostResult(e));
            } catch (PostgresException e) {
                int failed = FailedIndex(batch, e, slots);
                for (int i = 0; i < failed; i++) {
                    var res = slots[i] ?? new PgResultData(PgExecStatus.CommandOk) { Encoding = ClientEncoding };
                    res.CmdStatus = CommandTag(batch.BatchCommands[i], statements[i].Text, i == 0 ? txBefore : 'I', res);
                    results.Add(res);
                }
                int offset = failed < statements.Count ? statements[failed].Start : 0;
                var error = MakeErrorResult(e, query, offset);
                results.Add(error);
            } catch (Exception e) {
                results.Add(ConnectionLostResult(e));
            } finally {
                if (batch != null) {
                    batch.Dispose();
                }
                _currentQuery = null;
                _currentQueryOffset = 0;
            }
            return results;
        }

        internal bool HasDeferredNotices {
            get {
                lock (_deferredNotices) {
                    return _deferredNotices.Count > 0;
                }
            }
        }

        private static int FailedIndex(NpgsqlBatch batch, PostgresException e, PgResultData[] slots) {
            if (batch != null && e.BatchCommand != null) {
                int index = batch.BatchCommands.IndexOf(e.BatchCommand);
                if (index >= 0) {
                    return index;
                }
            }
            for (int i = 0; i < slots.Length; i++) {
                if (slots[i] == null) {
                    return i;
                }
            }
            return slots.Length - 1;
        }

        private string CommandTag(NpgsqlBatchCommand bc, string sql, char txBefore, PgResultData res) {
            ulong rows = bc.Rows;
            switch (bc.StatementType) {
                case StatementType.Select:
                case StatementType.CreateTableAs:
                    return "SELECT " + rows.ToString(CultureInfo.InvariantCulture);
                case StatementType.Insert:
                    return "INSERT " + bc.OID.ToString(CultureInfo.InvariantCulture) + " " + rows.ToString(CultureInfo.InvariantCulture);
                case StatementType.Update:
                    return "UPDATE " + rows.ToString(CultureInfo.InvariantCulture);
                case StatementType.Delete:
                    return "DELETE " + rows.ToString(CultureInfo.InvariantCulture);
                case StatementType.Merge:
                    return "MERGE " + rows.ToString(CultureInfo.InvariantCulture);
                case StatementType.Copy:
                    return "COPY " + rows.ToString(CultureInfo.InvariantCulture);
                case StatementType.Move:
                    return "MOVE " + rows.ToString(CultureInfo.InvariantCulture);
                case StatementType.Fetch:
                    return "FETCH " + rows.ToString(CultureInfo.InvariantCulture);
                case StatementType.Call:
                    return "CALL";
                case StatementType.Unknown:
                    return "";
                default:
                    return PgCommandTag.Infer(sql, StdStrings, txBefore);
            }
        }

        internal PgResultData MakeErrorResult(PostgresException e, string query, int offset) {
            var res = new PgResultData(PgExecStatus.FatalError) { Encoding = ClientEncoding };
            var fields = new Dictionary<char, string>();
            AddField(fields, 'S', e.Severity);
            AddField(fields, 'V', e.InvariantSeverity);
            AddField(fields, 'C', e.SqlState);
            AddField(fields, 'M', e.MessageText);
            AddField(fields, 'D', e.Detail);
            AddField(fields, 'H', e.Hint);
            if (e.Position > 0) {
                int position = e.Position + offset;
                if (position > 0) {
                    AddField(fields, 'P', position.ToString(CultureInfo.InvariantCulture));
                    res.ErrorQuery = query;
                }
            }
            if (e.InternalPosition > 0) {
                AddField(fields, 'p', e.InternalPosition.ToString(CultureInfo.InvariantCulture));
            }
            AddField(fields, 'q', e.InternalQuery);
            AddField(fields, 'W', e.Where);
            AddField(fields, 's', e.SchemaName);
            AddField(fields, 't', e.TableName);
            AddField(fields, 'c', e.ColumnName);
            AddField(fields, 'd', e.DataTypeName);
            AddField(fields, 'n', e.ConstraintName);
            AddField(fields, 'F', e.File);
            AddField(fields, 'L', e.Line);
            AddField(fields, 'R', e.Routine);
            res.ErrorFields = fields;
            res.ErrorMessage = PgErrorFormat.Build(res, Verbosity, ShowContext);
            SetError(res.ErrorMessage);
            return res;
        }

        private const string ServerClosed = "server closed the connection unexpectedly\n\tThis probably means the server terminated abnormally\n\tbefore or while processing the request.\n";

        /// <summary>Records a lost connection; returns libpq's message for it.</summary>
        private string ConnectionLost(Exception e) {
            string message;
            var pe = FindPostgresException(e);
            if (pe != null) {
                message = pe.Severity + ":  " + pe.MessageText + "\n" + ServerClosed;
            } else if (e is InvalidOperationException && !IsOpen) {
                message = "no connection to the server\n";
            } else {
                message = ServerClosed;
            }
            if (!IsOpen) {
                Status = ConnectionBad;
            }
            SetError(message);
            return message;
        }

        private static PostgresException FindPostgresException(Exception e) {
            for (; e != null; e = e.InnerException) {
                var pe = e as PostgresException;
                if (pe != null) {
                    return pe;
                }
            }
            return null;
        }

        private PgResultData ConnectionLostResult(Exception e) {
            string message = ConnectionLost(e);
            return new PgResultData(PgExecStatus.FatalError) { ErrorMessage = message, Encoding = ClientEncoding, ConnectionLost = true };
        }

        #endregion

        #region getting results

        /// <summary>PQgetResult.</summary>
        internal PgResultData GetResult() {
            Join();
            if (_pipelineMode != PipelineOff) {
                return GetPipelineResult();
            }
            if (_pending.Count > 0) {
                _freshResults = false;
                return _pending.Dequeue();
            }
            if (_copy != null) {
                _freshResults = false;
                var res = new PgResultData(_copy.In ? PgExecStatus.CopyIn : PgExecStatus.CopyOut) { Encoding = ClientEncoding };
                res.BinaryTuples = _copy.Info.Binary ? 1 : 0;
                return res;
            }
            _busy = false;
            _freshResults = false;
            return null;
        }

        /// <summary>
        /// PQsetSingleRowMode / PQsetChunkedRowsMode: the rows of the command just sent are
        /// handed out <paramref name="chunk"/> at a time (1: PGRES_SINGLE_TUPLE), followed by
        /// a PGRES_TUPLES_OK with none.
        /// </summary>
        internal bool SetRowsMode(int chunk) {
            Join();
            if (!_busy || !_freshResults || chunk < 1) {
                return false;
            }
            var all = new List<PgResultData>(_pending);
            _pending.Clear();
            foreach (var res in all) {
                if (res.Status != PgExecStatus.TuplesOk) {
                    _pending.Enqueue(res);
                    continue;
                }
                for (int start = 0; start < res.Rows.Count; start += chunk) {
                    var part = new PgResultData(chunk == 1 ? PgExecStatus.SingleTuple : PgExecStatus.TuplesChunk) {
                        Fields = res.Fields, Encoding = res.Encoding,
                    };
                    part.Rows = res.Rows.GetRange(start, Math.Min(chunk, res.Rows.Count - start));
                    _pending.Enqueue(part);
                }
                var final = new PgResultData(PgExecStatus.TuplesOk) {
                    Fields = res.Fields, CmdStatus = res.CmdStatus, Encoding = res.Encoding,
                };
                _pending.Enqueue(final);
            }
            return true;
        }

        #endregion

        #region COPY

        private void StartCopy(PgStatement statement, PgCopyInfo info, string query) {
            var state = new CopyState { In = info.FromStdin, Info = info };
            _currentQuery = query;
            _currentQueryOffset = statement.Start;
            try {
                if (info.Binary) {
                    state.Stream = _npg.BeginRawBinaryCopy(statement.Text);
                } else if (info.FromStdin) {
                    var writer = _npg.BeginTextImport(statement.Text);
                    state.Owner = writer;
                    state.Stream = (NpgsqlRawCopyStream)((StreamWriter)writer).BaseStream;
                } else {
                    var reader = _npg.BeginTextExport(statement.Text);
                    state.Owner = reader;
                    state.Stream = (NpgsqlRawCopyStream)((StreamReader)reader).BaseStream;
                }
            } catch (PostgresException e) {
                _pending.Enqueue(MakeErrorResult(e, query, statement.Start));
                if (!IsOpen) {
                    Status = ConnectionBad;
                }
                return;
            } catch (Exception e) {
                _pending.Enqueue(ConnectionLostResult(e));
                return;
            } finally {
                _currentQuery = null;
                _currentQueryOffset = 0;
            }
            if (state.In) {
                state.Counter = new CopyRowCounter(info);
            }
            _copy = state;
        }

        /// <summary>PQputCopyData: 1 on success, -1 on failure (error message set).</summary>
        internal int PutCopyData(byte[] data) {
            Join();
            if (_copy == null || !_copy.In) {
                SetError("no COPY in progress\n");
                return -1;
            }
            try {
                _copy.Stream.Write(data, 0, data.Length);
                _copy.Counter.Feed(data);
            } catch (Exception e) {
                AbortCopy(e);
                return -1;
            }
            return 1;
        }

        /// <summary>PQputCopyEnd: 1 on success, -1 on failure.</summary>
        internal int PutCopyEnd(string errorMessage) {
            Join();
            if (_copy == null || !_copy.In) {
                SetError("no COPY in progress\n");
                return -1;
            }
            var state = _copy;
            _copy = null;
            if (errorMessage != null) {
                try {
                    state.Stream.Cancel();
                } catch (Exception) {
                }
                var res = new PgResultData(PgExecStatus.FatalError) { Encoding = ClientEncoding };
                res.ErrorFields = new Dictionary<char, string> {
                    { 'S', "ERROR" }, { 'V', "ERROR" }, { 'C', "57014" }, { 'M', "COPY from stdin failed: " + errorMessage },
                };
                res.ErrorMessage = PgErrorFormat.Build(res, Verbosity, ShowContext);
                SetError(res.ErrorMessage);
                _pending.Enqueue(res);
                if (!IsOpen) {
                    Status = ConnectionBad;
                }
                return 1;
            }
            try {
                state.Stream.Dispose();
                _pending.Enqueue(new PgResultData(PgExecStatus.CommandOk) {
                    CmdStatus = "COPY " + state.Counter.Rows.ToString(CultureInfo.InvariantCulture), Encoding = ClientEncoding,
                });
            } catch (PostgresException e) {
                _pending.Enqueue(MakeErrorResult(e, null, 0));
                if (!IsOpen) {
                    Status = ConnectionBad;
                }
                return 1;
            } catch (Exception e) {
                _pending.Enqueue(ConnectionLostResult(e));
                return 1;
            }
            RunAfterCopy();
            return 1;
        }

        private void AbortCopy(Exception e) {
            var state = _copy;
            _copy = null;
            try {
                state.Stream.Dispose();
            } catch (Exception) {
            }
            var pe = e as PostgresException;
            _pending.Enqueue(pe != null ? MakeErrorResult(pe, null, 0) : ConnectionLostResult(e));
        }

        private void RunAfterCopy() {
            var after = _afterCopy;
            string query = _afterCopyQuery;
            _afterCopy = null;
            _afterCopyQuery = null;
            if (after != null && after.Count > 0) {
                RunStatements(after, query);
            }
        }

        private readonly byte[] _copyBuffer = new byte[65536];

        /// <summary>
        /// PQgetCopyData: the next row, null at the end of the data (result code -1), or
        /// null with <paramref name="failed"/> set (-2).
        /// </summary>
        internal byte[] GetCopyData(out bool failed) {
            Join();
            failed = false;
            if (_copy == null || _copy.In) {
                SetError("no COPY in progress\n");
                failed = true;
                return null;
            }
            var state = _copy;
            var message = new MemoryStream();
            try {
                while (true) {
                    int n = state.Stream.Read(_copyBuffer, 0, _copyBuffer.Length);
                    if (n == 0) {
                        if (message.Length > 0) {
                            // Could not tell message boundaries; hand out what there is.
                            break;
                        }
                        FinishCopyOut(state);
                        return null;
                    }
                    message.Write(_copyBuffer, 0, n);
                    int left = PgReflect.GetCopyBytesLeftInMessage(state.Stream);
                    if (left == 0) {
                        break;
                    }
                    if (left < 0 && !state.Info.Binary && _copyBuffer[n - 1] == (byte)'\n') {
                        break;
                    }
                }
            } catch (PostgresException e) {
                _copy = null;
                _pending.Enqueue(MakeErrorResult(e, null, 0));
                if (!IsOpen) {
                    Status = ConnectionBad;
                }
                return null;
            } catch (Exception e) {
                _copy = null;
                _pending.Enqueue(ConnectionLostResult(e));
                return null;
            }
            byte[] data = message.ToArray();
            if (!state.Info.Binary) {
                data = ToClientBytes(data);
                state.Rows++;
            } else if (!(data.Length == 2 && data[0] == 0xff && data[1] == 0xff)) {
                // the binary trailer is a message of its own; a row message may carry the header
                if (!(data.Length >= 2 && data[data.Length - 2] == 0xff && data[data.Length - 1] == 0xff && !state.SawFirstMessage && data.Length == 21)) {
                    state.Rows++;
                }
            }
            state.SawFirstMessage = true;
            return data;
        }

        private void FinishCopyOut(CopyState state) {
            _copy = null;
            try {
                state.Stream.Dispose();
            } catch (Exception) {
            }
            _pending.Enqueue(new PgResultData(PgExecStatus.CommandOk) {
                CmdStatus = "COPY " + state.Rows.ToString(CultureInfo.InvariantCulture), Encoding = ClientEncoding,
            });
            RunAfterCopy();
        }

        internal bool InCopy {
            get { return _copy != null; }
        }

        /// <summary>Counts the rows of COPY FROM STDIN data, for the "COPY n" tag Npgsql does not surface.</summary>
        private sealed class CopyRowCounter {
            private readonly PgCopyInfo _info;
            internal long Rows;
            private bool _inQuote;
            private bool _escapeNext;
            private readonly List<byte> _binary;
            private int _binaryPos;
            private bool _headerDone;

            internal CopyRowCounter(PgCopyInfo info) {
                _info = info;
                if (info.Binary) {
                    _binary = new List<byte>();
                }
            }

            internal void Feed(byte[] data) {
                if (_info.Binary) {
                    _binary.AddRange(data);
                    ParseBinary();
                    return;
                }
                foreach (byte b in data) {
                    if (_info.Csv) {
                        if (_inQuote) {
                            if (_escapeNext) {
                                _escapeNext = false;
                                continue;
                            }
                            if (b == _info.Escape && _info.Escape != _info.Quote) {
                                _escapeNext = true;
                                continue;
                            }
                            if (b == _info.Quote) {
                                _inQuote = false;
                            }
                            continue;
                        }
                        if (b == _info.Quote) {
                            _inQuote = true;
                            continue;
                        }
                    }
                    if (b == '\n') {
                        Rows++;
                    }
                }
            }

            private void ParseBinary() {
                while (true) {
                    if (!_headerDone) {
                        if (_binary.Count - _binaryPos < 19) return;
                        int extLen = ReadInt32(_binaryPos + 15);
                        if (_binary.Count - _binaryPos < 19 + extLen) return;
                        _binaryPos += 19 + extLen;
                        _headerDone = true;
                    }
                    if (_binary.Count - _binaryPos < 2) return;
                    int fields = (short)((_binary[_binaryPos] << 8) | _binary[_binaryPos + 1]);
                    if (fields == -1) {
                        _binaryPos += 2;
                        return;
                    }
                    int pos = _binaryPos + 2;
                    for (int i = 0; i < fields; i++) {
                        if (_binary.Count - pos < 4) return;
                        int len = ReadInt32(pos);
                        pos += 4;
                        if (len > 0) {
                            if (_binary.Count - pos < len) return;
                            pos += len;
                        }
                    }
                    _binaryPos = pos;
                    Rows++;
                    if (_binaryPos > 65536) {
                        _binary.RemoveRange(0, _binaryPos);
                        _binaryPos = 0;
                    }
                }
            }

            private int ReadInt32(int pos) {
                return (_binary[pos] << 24) | (_binary[pos + 1] << 16) | (_binary[pos + 2] << 8) | _binary[pos + 3];
            }
        }

        #endregion

        #region discard, cancel

        /// <summary>pgconn_discard_results: drop the rest of a command, ending a COPY if one is open.</summary>
        internal bool DiscardResults() {
            if (TransactionStatus != TransActive) {
                return true;
            }
            while (true) {
                PgResultData res = GetResult();
                if (res == null) {
                    break;
                }
                if (res.Status == PgExecStatus.CopyIn) {
                    PutCopyEnd("COPY terminated by new query or discard_results");
                }
                if (res.Status == PgExecStatus.CopyOut) {
                    bool failed;
                    while (GetCopyData(out failed) != null) {
                    }
                }
            }
            return true;
        }

        /// <summary>
        /// A CancelRequest to the server this connection is on, sent over a connection of its
        /// own the way libpq's PQcancel does.  Returns null on success or an error message.
        /// </summary>
        internal string Cancel() {
            if (Status != ConnectionOk) {
                return "connection pointer is NULL\n";
            }
            Socket socket = null;
            try {
                socket = OpenCancelSocket();
                var packet = new byte[16];
                WriteInt32(packet, 0, 16);
                WriteInt32(packet, 4, 80877102);
                WriteInt32(packet, 8, _backendPid);
                WriteInt32(packet, 12, _backendKey);
                socket.Send(packet);
                var buffer = new byte[1];
                try {
                    socket.Receive(buffer);
                } catch (SocketException) {
                }
                return null;
            } catch (Exception e) {
                return e.Message;
            } finally {
                if (socket != null) {
                    try {
                        socket.Dispose();
                    } catch (Exception) {
                    }
                }
            }
        }

        internal Socket OpenCancelSocket() {
            string host = ConnHostAddr.Length > 0 ? ConnHostAddr : ConnHost;
            int port = Int32.Parse(ConnPort, CultureInfo.InvariantCulture);
            Socket socket;
            if (ConnViaSocket) {
                string path = Path.Combine(host, ".s.PGSQL." + ConnPort);
                socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                socket.Connect(new UnixDomainSocketEndPoint(path));
            } else {
                IPAddress address;
                if (!IPAddress.TryParse(host, out address)) {
                    address = Dns.GetHostAddresses(host)[0];
                }
                socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                socket.Connect(new IPEndPoint(address, port));
            }
            return socket;
        }

        internal static void WriteInt32(byte[] buffer, int offset, int value) {
            buffer[offset] = (byte)(value >> 24);
            buffer[offset + 1] = (byte)(value >> 16);
            buffer[offset + 2] = (byte)(value >> 8);
            buffer[offset + 3] = (byte)value;
        }

        #endregion

        #region simple helpers for the large-object API

        /// <summary>Runs one statement with parameters and returns its single result.</summary>
        internal PgResultData ExecDirect(string sql, PgRawParam[] parameters, int resultFormat) {
            Join();
            var results = ExecuteBatch(new List<PgStatement> { new PgStatement { Start = 0, Text = sql } }, sql, parameters, resultFormat == 0, false);
            return results[results.Count - 1];
        }

        #endregion

        #region connection properties (PQdb, PQhost, PQconninfo, ...)

        internal int CurrentStatus {
            get {
                if (Status == ConnectionStarted) {
                    return ConnectionStarted;
                }
                return Status == ConnectionOk && IsOpen ? ConnectionOk : ConnectionBad;
            }
        }

        internal string Db {
            get {
                string db = Opt("dbname");
                return String.IsNullOrEmpty(db) ? User : db;
            }
        }

        internal string User {
            get {
                string user = Opt("user");
                return String.IsNullOrEmpty(user) ? PgConnInfo.OsUserName() : user;
            }
        }

        internal string Pass {
            get { return Opt("password") ?? ""; }
        }

        /// <summary>PQhost: the host (or socket directory) of the server connected to.</summary>
        internal string Host {
            get {
                if (Status != ConnectionOk && ConnHost.Length == 0) {
                    string host = Opt("host");
                    if (!String.IsNullOrEmpty(host)) {
                        return PgConnInfo.SplitList(host)[0];
                    }
                    return PgConnInfo.DefaultSocketDirectory ?? "localhost";
                }
                return ConnHost;
            }
        }

        /// <summary>PQhostaddr: the IP address connected to ("" over a Unix socket).</summary>
        internal string HostAddr {
            get { return ConnHostAddr ?? ""; }
        }

        internal string Port {
            get {
                if (ConnPort.Length > 0) {
                    return ConnPort;
                }
                string port = Opt("port");
                return String.IsNullOrEmpty(port) ? null : PgConnInfo.SplitList(port)[0];
            }
        }

        internal string BackendOptions {
            get { return Opt("options") ?? ""; }
        }

        /// <summary>PQconninfo: the options this connection was made with.</summary>
        internal PgConnOption[] ConnInfoOptions() {
            var result = new PgConnOption[Options.Length];
            for (int i = 0; i < Options.Length; i++) {
                result[i] = Options[i].Clone();
                if (result[i].Keyword == "sslcertmode" && result[i].Value == null) {
                    result[i].Value = "allow";
                }
            }
            return result;
        }

        internal Socket Socket {
            get {
                if (Status == ConnectionStarted) {
                    // Something for the polling loop to wait on until connect_poll reports the
                    // failure: an unconnected UDP socket is writable at once.
                    if (_pollSocket == null) {
                        _pollSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                    }
                    return _pollSocket;
                }
                return IsOpen ? PgReflect.GetSocket(_npg) : null;
            }
        }

        internal bool CopyIsBinary {
            get { return _copy != null && _copy.Info.Binary; }
        }

        internal static readonly string[] SslAttributeNames = { "library", "key_bits", "cipher", "compression", "protocol" };

        /// <summary>PQsslAttribute, from the SslStream Npgsql negotiated.</summary>
        internal string SslAttribute(string name) {
            if (!SslInUse || !IsOpen) {
                return name == "library" ? "OpenSSL" : null;
            }
            System.Net.Security.SslStream ssl = null;
            try {
                object connector = PgReflect.GetConnector(_npg);
                var field = connector != null ? connector.GetType().GetField("_stream", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic) : null;
                ssl = field != null ? field.GetValue(connector) as System.Net.Security.SslStream : null;
            } catch (Exception) {
            }
            switch (name) {
                case "library":
                    return "OpenSSL";
                case "compression":
                    return "off";
                case "protocol":
                    if (ssl == null) return null;
                    switch (ssl.SslProtocol) {
                        case System.Security.Authentication.SslProtocols.Tls12: return "TLSv1.2";
                        case System.Security.Authentication.SslProtocols.Tls13: return "TLSv1.3";
                        default: return ssl.SslProtocol.ToString();
                    }
                case "cipher":
                    if (ssl == null) return null;
                    try {
                        return ssl.NegotiatedCipherSuite.ToString();
                    } catch (Exception) {
                        return null;
                    }
                case "key_bits":
                    if (ssl == null) return null;
                    try {
#pragma warning disable SYSLIB0058
                        return ssl.CipherStrength.ToString(CultureInfo.InvariantCulture);
#pragma warning restore SYSLIB0058
                    } catch (Exception) {
                        return null;
                    }
                default:
                    return null;
            }
        }

        internal const int PingOk = 0, PingReject = 1, PingNoResponse = 2, PingNoAttempt = 3;

        /// <summary>PQping: connect and report whether the server answered.</summary>
        internal static int Ping(string conninfo) {
            PgDataSources.Initialize();
            var conn = new PgConn();
            try {
                conn.Options = PgConnInfo.Parse(conninfo);
            } catch (PgConnInfoException) {
                return PingNoAttempt;
            }
            PgConnInfo.AddDefaults(conn.Options);
            conn.Connect();
            if (conn.Status == ConnectionOk) {
                conn.Finish();
                return PingOk;
            }
            if (conn._serverRejectedWith != null) {
                return conn._serverRejectedWith == "57P03" ? PingReject : PingOk;
            }
            return PingNoResponse;
        }

        #endregion

        #region pipeline mode

        internal const int PipelineOff = 0, PipelineOn = 1, PipelineAborted = 2;
        private int _pipelineMode;
        private readonly List<PipelineItem> _pipelineQueue = new List<PipelineItem>();
        private readonly Queue<PgResultData> _pipelineResults = new Queue<PgResultData>();

        private sealed class PipelineItem {
            internal bool Sync;
            internal string Sql;            // statement to run
            internal PgRawParam[] Params;
            internal bool TextResults = true;
            internal int ErrorOffset;       // maps the server's error position into ErrorQuery
            internal string ErrorQuery;
            internal bool ClearTag;         // a Parse/Close has no command tag
            internal Func<PgResultData> Special;   // describe and friends
        }

        internal int PipelineStatus {
            get { return _pipelineMode; }
        }

        internal bool EnterPipelineMode() {
            Join();
            if (_pipelineMode != PipelineOff) {
                return true;
            }
            if (_busy || _copy != null || _pending.Count > 0) {
                SetError("cannot enter pipeline mode, connection not idle\n");
                return false;
            }
            _pipelineMode = PipelineOn;
            return true;
        }

        internal bool ExitPipelineMode() {
            Join();
            if (_pipelineMode == PipelineOff) {
                return true;
            }
            if (_pipelineQueue.Count > 0 || _pipelineResults.Count > 0) {
                SetError("cannot exit pipeline mode with uncollected results\n");
                return false;
            }
            _pipelineMode = PipelineOff;
            _busy = false;
            return true;
        }

        internal bool PipelineSync() {
            if (_pipelineMode == PipelineOff) {
                SetError("cannot send pipeline when not in pipeline mode\n");
                return false;
            }
            _pipelineQueue.Add(new PipelineItem { Sync = true });
            StartCommand(RunPipeline);
            return true;
        }

        internal bool SendFlushRequest() {
            if (Status != ConnectionOk || !IsOpen) {
                SetError("no connection to the server\n");
                return false;
            }
            if (_pipelineMode == PipelineOff) {
                if (_busy || _copy != null) {
                    SetError("another command is already in progress\n");
                    return false;
                }
                return true;
            }
            StartCommand(RunPipeline);
            return true;
        }

        private bool QueuePipeline(PipelineItem item) {
            _pipelineQueue.Add(item);
            return true;
        }

        /// <summary>
        /// Runs the queued commands.  Those up to each sync run as one batch - one implicit
        /// transaction, as they would between two Syncs on the wire; after a failure the rest
        /// up to the sync report PGRES_PIPELINE_ABORTED.
        /// </summary>
        private void RunPipeline() {
            bool aborted = _pipelineAborting;
            var group = new List<PipelineItem>();
            foreach (var item in _pipelineQueue) {
                if (item.Sync) {
                    aborted = RunPipelineGroup(group, aborted);
                    group.Clear();
                    _pipelineResults.Enqueue(new PgResultData(PgExecStatus.PipelineSync) { Encoding = ClientEncoding });
                    aborted = false;
                } else {
                    group.Add(item);
                }
            }
            _pipelineQueue.Clear();
            if (group.Count > 0) {
                // a flush request: run what was sent so far
                aborted = RunPipelineGroup(group, aborted);
            }
            _pipelineAborting = aborted;
        }

        private bool _pipelineAborting;

        private bool RunPipelineGroup(List<PipelineItem> group, bool aborted) {
            int i = 0;
            while (i < group.Count) {
                if (aborted) {
                    _pipelineResults.Enqueue(new PgResultData(PgExecStatus.PipelineAborted) { Encoding = ClientEncoding });
                    _pipelineResults.Enqueue(PgResultData.EndOfCommand);
                    i++;
                    continue;
                }
                if (group[i].Special != null) {
                    var res = group[i].Special();
                    _pipelineResults.Enqueue(res);
                    _pipelineResults.Enqueue(PgResultData.EndOfCommand);
                    if (res.Status == PgExecStatus.FatalError) {
                        aborted = true;
                    }
                    i++;
                    continue;
                }
                // consecutive plain statements with the same result format form one batch
                int j = i;
                var statements = new List<PgStatement>();
                var parameters = new List<PgRawParam[]>();
                bool text = group[i].TextResults;
                while (j < group.Count && group[j].Special == null && group[j].TextResults == text) {
                    statements.Add(new PgStatement { Start = group[j].ErrorOffset, Text = group[j].Sql.Length == 0 ? " " : group[j].Sql });
                    parameters.Add(group[j].Params);
                    j++;
                }
                var results = ExecuteBatchMulti(statements, group[i].ErrorQuery, parameters.ToArray(), text, false, false);
                for (int k = 0; k < results.Count; k++) {
                    var res = results[k];
                    if (group[i + k].ClearTag && res.Status == PgExecStatus.CommandOk) {
                        res.CmdStatus = "";
                    }
                    _pipelineResults.Enqueue(res);
                    _pipelineResults.Enqueue(PgResultData.EndOfCommand);
                    if (res.Status == PgExecStatus.FatalError) {
                        aborted = true;
                    }
                }
                i += results.Count;
                if (aborted) {
                    continue;
                }
                i = j;
            }
            return aborted;
        }

        private PgResultData GetPipelineResult() {
            if (_pipelineResults.Count == 0) {
                _busy = false;
                return null;
            }
            var res = _pipelineResults.Dequeue();
            if (res == PgResultData.EndOfCommand) {
                return null;
            }
            if (res.Status == PgExecStatus.FatalError || res.Status == PgExecStatus.PipelineAborted) {
                _pipelineMode = PipelineAborted;
            } else if (res.Status == PgExecStatus.PipelineSync) {
                _pipelineMode = PipelineOn;
            }
            return res;
        }

        #endregion
    }
}
