/* ****************************************************************************
 *
 * IronRuby's pg gem: libpq's connection-option handling (fe-connect.c's
 * PQconninfoOptions table, conninfo_parse, conninfo_uri_parse and
 * conninfo_add_defaults), and the translation of a parsed libpq option set into an
 * Npgsql connection string.
 *
 * The option table and the parser's error messages are libpq 18's, so that
 * PG::Connection.conndefaults, .conninfo_parse and #conninfo answer the same as the
 * binary pg gem does.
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
using System.Text;

namespace IronRuby.StandardLibrary.Pg {

    internal sealed class PgConnOption {
        internal readonly string Keyword;
        internal readonly string EnvVar;
        internal readonly string Compiled;
        internal readonly string Label;
        internal readonly string DispChar;
        internal readonly int DispSize;
        internal string Value;

        internal PgConnOption(string keyword, string envVar, string compiled, string label, string dispChar, int dispSize) {
            Keyword = keyword;
            EnvVar = envVar;
            Compiled = compiled;
            Label = label;
            DispChar = dispChar;
            DispSize = dispSize;
        }

        internal PgConnOption Clone() {
            var result = new PgConnOption(Keyword, EnvVar, Compiled, Label, DispChar, DispSize);
            result.Value = Value;
            return result;
        }
    }

    internal sealed class PgConnInfoException : Exception {
        internal PgConnInfoException(string message) : base(message) { }
    }

    internal static class PgConnInfo {
        internal const int DefaultPort = 5432;

        private static PgConnOption O(string keyword, string envVar, string compiled, string label, string dispChar, int dispSize) {
            return new PgConnOption(keyword, envVar, compiled, label, dispChar, dispSize);
        }

        // libpq 18's PQconninfoOptions, in its order.
        private static readonly PgConnOption[] _table = new[] {
            O("service", "PGSERVICE", null, "Database-Service", "", 20),
            O("user", "PGUSER", null, "Database-User", "", 20),
            O("password", "PGPASSWORD", null, "Database-Password", "*", 20),
            O("passfile", "PGPASSFILE", null, "Database-Password-File", "", 64),
            O("channel_binding", "PGCHANNELBINDING", "prefer", "Channel-Binding", "", 8),
            O("connect_timeout", "PGCONNECT_TIMEOUT", null, "Connect-timeout", "", 10),
            O("dbname", "PGDATABASE", null, "Database-Name", "", 20),
            O("host", "PGHOST", null, "Database-Host", "", 40),
            O("hostaddr", "PGHOSTADDR", null, "Database-Host-IP-Address", "", 45),
            O("port", "PGPORT", "5432", "Database-Port", "", 6),
            O("client_encoding", "PGCLIENTENCODING", null, "Client-Encoding", "", 10),
            O("options", "PGOPTIONS", "", "Backend-Options", "", 40),
            O("application_name", "PGAPPNAME", null, "Application-Name", "", 64),
            O("fallback_application_name", null, null, "Fallback-Application-Name", "", 64),
            O("keepalives", null, null, "TCP-Keepalives", "", 1),
            O("keepalives_idle", null, null, "TCP-Keepalives-Idle", "", 10),
            O("keepalives_interval", null, null, "TCP-Keepalives-Interval", "", 10),
            O("keepalives_count", null, null, "TCP-Keepalives-Count", "", 10),
            O("tcp_user_timeout", null, null, "TCP-User-Timeout", "", 10),
            O("sslmode", "PGSSLMODE", "prefer", "SSL-Mode", "", 12),
            O("sslnegotiation", "PGSSLNEGOTIATION", "postgres", "SSL-Negotiation", "", 9),
            O("sslcompression", "PGSSLCOMPRESSION", "0", "SSL-Compression", "", 1),
            O("sslcert", "PGSSLCERT", null, "SSL-Client-Cert", "", 64),
            O("sslkey", "PGSSLKEY", null, "SSL-Client-Key", "", 64),
            O("sslcertmode", "PGSSLCERTMODE", null, "SSL-Client-Cert-Mode", "", 8),
            O("sslpassword", null, null, "SSL-Client-Key-Password", "*", 20),
            O("sslrootcert", "PGSSLROOTCERT", null, "SSL-Root-Certificate", "", 64),
            O("sslcrl", "PGSSLCRL", null, "SSL-Revocation-List", "", 64),
            O("sslcrldir", "PGSSLCRLDIR", null, "SSL-Revocation-List-Dir", "", 64),
            O("sslsni", "PGSSLSNI", "1", "SSL-SNI", "", 1),
            O("requirepeer", "PGREQUIREPEER", null, "Require-Peer", "", 10),
            O("require_auth", "PGREQUIREAUTH", null, "Require-Auth", "", 14),
            O("min_protocol_version", "PGMINPROTOCOLVERSION", null, "Min-Protocol-Version", "", 6),
            O("max_protocol_version", "PGMAXPROTOCOLVERSION", null, "Max-Protocol-Version", "", 6),
            O("ssl_min_protocol_version", "PGSSLMINPROTOCOLVERSION", "TLSv1.2", "SSL-Minimum-Protocol-Version", "", 8),
            O("ssl_max_protocol_version", "PGSSLMAXPROTOCOLVERSION", null, "SSL-Maximum-Protocol-Version", "", 8),
            O("gssencmode", "PGGSSENCMODE", "prefer", "GSSENC-Mode", "", 8),
            O("krbsrvname", "PGKRBSRVNAME", "postgres", "Kerberos-service-name", "", 20),
            O("gsslib", "PGGSSLIB", null, "GSS-library", "", 7),
            O("gssdelegation", "PGGSSDELEGATION", "0", "GSS-delegation", "", 1),
            O("replication", null, null, "Replication", "D", 5),
            O("target_session_attrs", "PGTARGETSESSIONATTRS", "any", "Target-Session-Attrs", "", 15),
            O("load_balance_hosts", "PGLOADBALANCEHOSTS", "disable", "Load-Balance-Hosts", "", 8),
            O("scram_client_key", null, null, "SCRAM-Client-Key", "D", 64),
            O("scram_server_key", null, null, "SCRAM-Server-Key", "D", 64),
            O("oauth_issuer", null, null, "OAuth-Issuer", "", 40),
            O("oauth_client_id", null, null, "OAuth-Client-ID", "", 40),
            O("oauth_client_secret", null, null, "OAuth-Client-Secret", "*", 40),
            O("oauth_scope", null, null, "OAuth-Scope", "", 15),
            O("sslkeylogfile", null, null, "SSL-Key-Log-File", "D", 64),
        };

        internal static PgConnOption[] NewOptions() {
            var result = new PgConnOption[_table.Length];
            for (int i = 0; i < _table.Length; i++) {
                result[i] = _table[i].Clone();
            }
            return result;
        }

        internal static PgConnOption Find(PgConnOption[] options, string keyword) {
            foreach (var option in options) {
                if (option.Keyword == keyword) {
                    return option;
                }
            }
            return null;
        }

        internal static string Get(PgConnOption[] options, string keyword) {
            var option = Find(options, keyword);
            return option != null ? option.Value : null;
        }

        /// <summary>PQconndefaults: the table with environment and compiled-in defaults.</summary>
        internal static PgConnOption[] Defaults() {
            var options = NewOptions();
            AddDefaults(options);
            return options;
        }

        /// <summary>PQconninfoParse: a keyword/value string or a URI, without defaults.</summary>
        internal static PgConnOption[] Parse(string conninfo) {
            var options = NewOptions();
            if (UriPrefixLength(conninfo) != 0) {
                ParseUri(conninfo, options);
            } else {
                ParseKeywordValue(conninfo, options);
            }
            return options;
        }

        private static int UriPrefixLength(string s) {
            if (s.StartsWith("postgresql://", StringComparison.Ordinal)) {
                return "postgresql://".Length;
            }
            if (s.StartsWith("postgres://", StringComparison.Ordinal)) {
                return "postgres://".Length;
            }
            return 0;
        }

        private static bool IsSpace(char c) {
            return c == ' ' || c == '\t' || c == '\n' || c == '\r' || c == '\f' || c == '\v';
        }

        private static void ParseKeywordValue(string conninfo, PgConnOption[] options) {
            int i = 0;
            int n = conninfo.Length;
            while (i < n) {
                if (IsSpace(conninfo[i])) {
                    i++;
                    continue;
                }

                var name = new StringBuilder();
                while (i < n) {
                    char c = conninfo[i];
                    if (c == '=') {
                        break;
                    }
                    if (IsSpace(c)) {
                        i++;
                        while (i < n && IsSpace(conninfo[i])) {
                            i++;
                        }
                        break;
                    }
                    name.Append(c);
                    i++;
                }
                if (i >= n || conninfo[i] != '=') {
                    throw new PgConnInfoException(String.Format("missing \"=\" after \"{0}\" in connection info string\n", name));
                }
                i++; // '='

                while (i < n && IsSpace(conninfo[i])) {
                    i++;
                }

                var value = new StringBuilder();
                if (i >= n || conninfo[i] != '\'') {
                    while (i < n) {
                        char c = conninfo[i];
                        if (IsSpace(c)) {
                            i++;
                            break;
                        }
                        if (c == '\\') {
                            i++;
                            if (i < n) {
                                value.Append(conninfo[i++]);
                            }
                        } else {
                            value.Append(c);
                            i++;
                        }
                    }
                } else {
                    i++;
                    while (true) {
                        if (i >= n) {
                            throw new PgConnInfoException("unterminated quoted string in connection info string\n");
                        }
                        char c = conninfo[i];
                        if (c == '\\') {
                            i++;
                            if (i < n) {
                                value.Append(conninfo[i++]);
                            }
                            continue;
                        }
                        if (c == '\'') {
                            i++;
                            break;
                        }
                        value.Append(c);
                        i++;
                    }
                }

                StoreValue(options, name.ToString(), value.ToString(), false);
            }
        }

        /// <summary>conninfo_storeval.  Returns false (without raising) only for ignoreMissing.</summary>
        private static bool StoreValue(PgConnOption[] options, string keyword, string value, bool ignoreMissing) {
            // "requiressl" is libpq's deprecated spelling of sslmode=require / prefer.
            if (keyword == "requiressl") {
                keyword = "sslmode";
                value = (value.Length > 0 && value[0] == '1') ? "require" : "prefer";
            }
            var option = Find(options, keyword);
            if (option == null) {
                if (ignoreMissing) {
                    return false;
                }
                throw new PgConnInfoException(String.Format("invalid connection option \"{0}\"\n", keyword));
            }
            option.Value = value;
            return true;
        }

        private static void ParseUri(string uri, PgConnOption[] options) {
            int prefixLength = UriPrefixLength(uri);
            string buf = uri;
            int p = prefixLength;
            int start = p;
            int n = buf.Length;

            // user[:password]@
            while (p < n && buf[p] != '@' && buf[p] != '/') {
                p++;
            }
            if (p < n && buf[p] == '@') {
                int userStart = start;
                p = userStart;
                while (buf[p] != ':' && buf[p] != '@') {
                    p++;
                }
                string user = buf.Substring(userStart, p - userStart);
                if (user.Length > 0) {
                    StoreValue(options, "user", UriDecode(user), false);
                }
                if (buf[p] == ':') {
                    int passwordStart = p + 1;
                    while (buf[p] != '@') {
                        p++;
                    }
                    string password = buf.Substring(passwordStart, p - passwordStart);
                    if (password.Length > 0) {
                        StoreValue(options, "password", UriDecode(password), false);
                    }
                }
                p++;
            } else {
                p = start;
            }

            var hosts = new StringBuilder();
            var ports = new StringBuilder();
            char prevchar;
            while (true) {
                string host;
                if (p < n && buf[p] == '[') {
                    int hostStart = ++p;
                    while (p < n && buf[p] != ']') {
                        p++;
                    }
                    if (p >= n) {
                        throw new PgConnInfoException(String.Format("end of string reached when looking for matching \"]\" in IPv6 host address in URI: \"{0}\"\n", uri));
                    }
                    if (p == hostStart) {
                        throw new PgConnInfoException(String.Format("IPv6 host address may not be empty in URI: \"{0}\"\n", uri));
                    }
                    host = buf.Substring(hostStart, p - hostStart);
                    p++;
                    if (p < n && buf[p] != ':' && buf[p] != '/' && buf[p] != '?' && buf[p] != ',') {
                        throw new PgConnInfoException(String.Format(
                            "unexpected character \"{0}\" at position {1} in URI (expected \":\" or \"/\"): \"{2}\"\n", buf[p], p + 1, uri));
                    }
                } else {
                    int hostStart = p;
                    while (p < n && buf[p] != ':' && buf[p] != '/' && buf[p] != '?' && buf[p] != ',') {
                        p++;
                    }
                    host = buf.Substring(hostStart, p - hostStart);
                }

                prevchar = p < n ? buf[p] : '\0';
                hosts.Append(host);

                if (prevchar == ':') {
                    int portStart = ++p;
                    while (p < n && buf[p] != '/' && buf[p] != '?' && buf[p] != ',') {
                        p++;
                    }
                    ports.Append(buf.Substring(portStart, p - portStart));
                    prevchar = p < n ? buf[p] : '\0';
                }

                if (prevchar != ',') {
                    break;
                }
                p++;
                hosts.Append(',');
                ports.Append(',');
            }

            if (hosts.Length > 0) {
                StoreValue(options, "host", UriDecode(hosts.ToString()), false);
            }
            if (ports.Length > 0) {
                StoreValue(options, "port", UriDecode(ports.ToString()), false);
            }

            if (prevchar != '\0' && prevchar != '?') {
                int dbStart = ++p;
                while (p < n && buf[p] != '?') {
                    p++;
                }
                string dbname = buf.Substring(dbStart, p - dbStart);
                prevchar = p < n ? buf[p] : '\0';
                if (dbname.Length > 0) {
                    StoreValue(options, "dbname", UriDecode(dbname), false);
                }
            }

            if (prevchar != '\0') {
                p++;
                ParseUriParams(buf.Substring(Math.Min(p, n)), options);
            }
        }

        private static void ParseUriParams(string parameters, PgConnOption[] options) {
            int i = 0;
            int n = parameters.Length;
            while (i < n) {
                int keywordStart = i;
                int keywordEnd = -1;
                int valueStart = -1;
                int valueEnd;
                while (true) {
                    char c = i < n ? parameters[i] : '\0';
                    if (c == '=') {
                        if (valueStart >= 0) {
                            throw new PgConnInfoException(String.Format(
                                "extra key/value separator \"=\" in URI query parameter: \"{0}\"\n",
                                parameters.Substring(keywordStart, keywordEnd - keywordStart)));
                        }
                        keywordEnd = i;
                        i++;
                        valueStart = i;
                    } else if (c == '&' || c == '\0') {
                        valueEnd = i;
                        if (c != '\0') {
                            i++;
                        }
                        if (valueStart < 0) {
                            throw new PgConnInfoException(String.Format(
                                "missing key/value separator \"=\" in URI query parameter: \"{0}\"\n",
                                parameters.Substring(keywordStart, valueEnd - keywordStart)));
                        }
                        break;
                    } else {
                        i++;
                    }
                }

                string keyword = UriDecode(parameters.Substring(keywordStart, keywordEnd - keywordStart));
                string value = UriDecode(parameters.Substring(valueStart, valueEnd - valueStart));

                if (keyword == "ssl" && value == "true") {
                    keyword = "sslmode";
                    value = "require";
                }

                if (!StoreValue(options, keyword, value, true)) {
                    throw new PgConnInfoException(String.Format("invalid URI query parameter: \"{0}\"\n", keyword));
                }
                if (i >= n) {
                    break;
                }
            }
        }

        private static int HexValue(char c) {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return -1;
        }

        /// <summary>conninfo_uri_decode: percent-decoding, bytes reassembled as UTF-8.</summary>
        private static string UriDecode(string s) {
            if (s.IndexOf('%') < 0) {
                return s;
            }
            var bytes = new List<byte>(s.Length);
            for (int i = 0; i < s.Length; i++) {
                char c = s[i];
                if (c != '%') {
                    bytes.AddRange(Encoding.UTF8.GetBytes(c.ToString()));
                    continue;
                }
                if (i + 2 >= s.Length || HexValue(s[i + 1]) < 0 || HexValue(s[i + 2]) < 0) {
                    throw new PgConnInfoException(String.Format("invalid percent-encoded token: \"{0}\"\n", s));
                }
                int b = HexValue(s[i + 1]) * 16 + HexValue(s[i + 2]);
                if (b == 0) {
                    throw new PgConnInfoException(String.Format("forbidden value %00 in percent-encoded value: \"{0}\"\n", s));
                }
                bytes.Add((byte)b);
                i += 2;
            }
            return Encoding.UTF8.GetString(bytes.ToArray());
        }

        /// <summary>conninfo_add_defaults (without service-file support).</summary>
        internal static void AddDefaults(PgConnOption[] options) {
            foreach (var option in options) {
                if (option.Value != null) {
                    continue;
                }
                if (option.EnvVar != null) {
                    string env = Environment.GetEnvironmentVariable(option.EnvVar);
                    if (env != null) {
                        option.Value = env;
                        continue;
                    }
                }
                if (option.Keyword == "sslmode") {
                    string requireSsl = Environment.GetEnvironmentVariable("PGREQUIRESSL");
                    if (requireSsl != null && requireSsl.Length > 0 && requireSsl[0] == '1') {
                        option.Value = "require";
                        continue;
                    }
                }
                if (option.Compiled != null) {
                    option.Value = option.Compiled;
                    continue;
                }
                if (option.Keyword == "user") {
                    option.Value = OsUserName();
                }
            }
        }

        /// <summary>pg_fe_getauthname: the operating system user.</summary>
        internal static string OsUserName() {
            try {
                return Environment.UserName;
            } catch (Exception) {
                return null;
            }
        }

        /// <summary>The comma-separated elements of a host, hostaddr or port list.</summary>
        internal static string[] SplitList(string value) {
            if (value == null) {
                return new string[0];
            }
            return value.Split(',');
        }

        /// <summary>DEFAULT_PGSOCKET_DIR as Debian's and most distributions' libpq have it.</summary>
        internal static string DefaultSocketDirectory {
            get {
                if (Path.DirectorySeparatorChar == '\\') {
                    return null; // no Unix-socket default on Windows: libpq uses localhost there
                }
                return "/var/run/postgresql";
            }
        }

        internal static bool IsUnixSocketPath(string host) {
            return host.Length > 0 && (host[0] == '/' || host[0] == '@' ||
                (Path.DirectorySeparatorChar == '\\' && host.Length > 2 && host[1] == ':' && (host[2] == '\\' || host[2] == '/')));
        }

        internal static string Quote(string value) {
            // Npgsql connection string values: quoted with double quotes, "" doubles.
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }
    }
}
