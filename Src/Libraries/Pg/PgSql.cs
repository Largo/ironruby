/* ****************************************************************************
 *
 * IronRuby's pg gem: the parts of libpq and of the server's simple-query protocol
 * that are about SQL text rather than about the wire.
 *
 *   PgSqlLexer    - splits a query string into statements where the server would
 *                   (psql's lexer rules: quotes, E'' strings, dollar quotes, nested
 *                   comments, and BEGIN ATOMIC bodies), and recognizes COPY.
 *   PgCommandTag  - the command tag of a statement Npgsql reports as "Other".
 *   PgErrorFormat - pqBuildErrorMessage3 and reportErrorPosition (fe-protocol3.c).
 *   PgEscape      - PQescapeStringConn, PQescapeLiteral, PQescapeIdentifier,
 *                   PQescapeBytea(Conn), PQunescapeBytea (fe-exec.c).
 *   PgPassword    - PQencryptPassword(Conn): md5 and SCRAM-SHA-256 verifiers.
 *
 * This source code is subject to terms and conditions of the Apache License,
 * Version 2.0. A copy of the license can be found in the License.html file at
 * the root of this distribution.
 *
 * ***************************************************************************/

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace IronRuby.StandardLibrary.Pg {

    internal struct PgStatement {
        internal int Start;      // offset of the statement in the query string
        internal string Text;    // the statement, without the terminating ';'
    }

    internal sealed class PgCopyInfo {
        internal bool FromStdin;   // COPY ... FROM STDIN (else TO STDOUT)
        internal bool Binary;
        internal bool Csv;
        internal char Quote = '"';
        internal char Escape = '"';
    }

    internal static class PgSqlLexer {

        private static bool IsIdentStart(char c) {
            return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '_' || c >= 0x80;
        }

        private static bool IsIdentCont(char c) {
            return IsIdentStart(c) || (c >= '0' && c <= '9') || c == '$';
        }

        private static bool IsSpace(char c) {
            return c == ' ' || c == '\t' || c == '\n' || c == '\r' || c == '\f' || c == '\v';
        }

        /// <summary>A token of a statement, for the few decisions made on keywords.</summary>
        internal struct Token {
            internal int Start;
            internal int Length;
            internal bool IsWord;      // an unquoted identifier or keyword
            internal bool IsQuoted;    // a string literal or quoted identifier
        }

        /// <summary>
        /// Splits <paramref name="query"/> at the semicolons that end statements.  Statements
        /// that are empty (only whitespace and comments) are dropped, as the server drops them.
        /// </summary>
        internal static List<PgStatement> Split(string query, bool standardConformingStrings) {
            var result = new List<PgStatement>();
            int n = query.Length;
            int stmtStart = 0;
            int parenDepth = 0;
            int beginDepth = 0;
            bool hasContent = false;
            // psql's CREATE [OR REPLACE] {FUNCTION|PROCEDURE} detection: the first letters
            // of the leading words of interest.
            var idents = new char[4];
            int identCount = 0;

            int i = 0;
            while (i < n) {
                char c = query[i];
                if (IsSpace(c)) {
                    i++;
                    continue;
                }
                if (c == '-' && i + 1 < n && query[i + 1] == '-') {
                    while (i < n && query[i] != '\n' && query[i] != '\r') {
                        i++;
                    }
                    continue;
                }
                if (c == '/' && i + 1 < n && query[i + 1] == '*') {
                    i = SkipBlockComment(query, i);
                    continue;
                }
                if (c == ';') {
                    if (parenDepth == 0 && beginDepth == 0) {
                        if (hasContent) {
                            result.Add(new PgStatement { Start = stmtStart, Text = query.Substring(stmtStart, i - stmtStart) });
                        }
                        i++;
                        stmtStart = i;
                        hasContent = false;
                        identCount = 0;
                        Array.Clear(idents, 0, idents.Length);
                        continue;
                    }
                    i++;
                    continue;
                }

                hasContent = true;

                if (c == '(') {
                    parenDepth++;
                    i++;
                    continue;
                }
                if (c == ')') {
                    if (parenDepth > 0) {
                        parenDepth--;
                    }
                    i++;
                    continue;
                }
                if (c == '\'') {
                    i = SkipString(query, i, !standardConformingStrings);
                    continue;
                }
                if (c == '"') {
                    i = SkipQuotedIdentifier(query, i);
                    continue;
                }
                if (c == '$') {
                    int end = TrySkipDollarQuote(query, i);
                    if (end > 0) {
                        i = end;
                        continue;
                    }
                    i++;
                    while (i < n && query[i] >= '0' && query[i] <= '9') {
                        i++;
                    }
                    continue;
                }
                if (IsIdentStart(c)) {
                    int start = i;
                    i++;
                    while (i < n && IsIdentCont(query[i])) {
                        i++;
                    }
                    int len = i - start;
                    // E'...', U&'...', B'...', X'...', N'...' string prefixes
                    if (i < n && query[i] == '\'' && len == 1) {
                        char p = Char.ToLowerInvariant(c);
                        if (p == 'e') {
                            i = SkipString(query, i, true);
                            continue;
                        }
                        if (p == 'b' || p == 'x' || p == 'n') {
                            i = SkipString(query, i, !standardConformingStrings && p == 'n');
                            continue;
                        }
                    }
                    if (len == 1 && (c == 'u' || c == 'U') && i + 1 < n && query[i] == '&' && (query[i + 1] == '\'' || query[i + 1] == '"')) {
                        i++;
                        i = query[i] == '\'' ? SkipString(query, i, false) : SkipQuotedIdentifier(query, i);
                        continue;
                    }

                    string word = query.Substring(start, len);
                    if (identCount == 0) {
                        Array.Clear(idents, 0, idents.Length);
                    }
                    if (EqualsIgnoreCase(word, "create") || EqualsIgnoreCase(word, "function") || EqualsIgnoreCase(word, "procedure") ||
                        EqualsIgnoreCase(word, "or") || EqualsIgnoreCase(word, "replace")) {
                        if (identCount < idents.Length) {
                            idents[identCount] = Char.ToLowerInvariant(word[0]);
                        }
                    }
                    identCount++;

                    if (idents[0] == 'c' &&
                        (idents[1] == 'f' || idents[1] == 'p' || (idents[1] == 'o' && idents[2] == 'r' && (idents[3] == 'f' || idents[3] == 'p'))) &&
                        parenDepth == 0) {
                        if (EqualsIgnoreCase(word, "begin")) {
                            beginDepth++;
                        } else if (EqualsIgnoreCase(word, "case")) {
                            if (beginDepth >= 1) {
                                beginDepth++;
                            }
                        } else if (EqualsIgnoreCase(word, "end")) {
                            if (beginDepth > 0) {
                                beginDepth--;
                            }
                        }
                    }
                    continue;
                }
                if (c >= '0' && c <= '9') {
                    i++;
                    while (i < n && (Char.IsLetterOrDigit(query[i]) || query[i] == '.' || query[i] == '_')) {
                        i++;
                    }
                    continue;
                }
                i++;
            }

            if (hasContent) {
                result.Add(new PgStatement { Start = stmtStart, Text = query.Substring(stmtStart) });
            }
            return result;
        }

        private static bool EqualsIgnoreCase(string a, string b) {
            return String.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        private static int SkipBlockComment(string s, int i) {
            int depth = 0;
            int n = s.Length;
            while (i < n) {
                if (s[i] == '/' && i + 1 < n && s[i + 1] == '*') {
                    depth++;
                    i += 2;
                } else if (s[i] == '*' && i + 1 < n && s[i + 1] == '/') {
                    depth--;
                    i += 2;
                    if (depth == 0) {
                        return i;
                    }
                } else {
                    i++;
                }
            }
            return n;
        }

        private static int SkipString(string s, int i, bool backslashEscapes) {
            int n = s.Length;
            i++; // opening quote
            while (i < n) {
                char c = s[i];
                if (c == '\\' && backslashEscapes) {
                    i += 2;
                    continue;
                }
                if (c == '\'') {
                    if (i + 1 < n && s[i + 1] == '\'') {
                        i += 2;
                        continue;
                    }
                    i++;
                    // SQL-standard continuation: 'foo'\n'bar' is one literal; treating it
                    // as two is harmless for splitting.
                    return i;
                }
                i++;
            }
            return n;
        }

        private static int SkipQuotedIdentifier(string s, int i) {
            int n = s.Length;
            i++;
            while (i < n) {
                if (s[i] == '"') {
                    if (i + 1 < n && s[i + 1] == '"') {
                        i += 2;
                        continue;
                    }
                    return i + 1;
                }
                i++;
            }
            return n;
        }

        /// <summary>The index after a dollar-quoted string starting at i, or -1.</summary>
        private static int TrySkipDollarQuote(string s, int i) {
            int n = s.Length;
            int j = i + 1;
            if (j < n && s[j] != '$') {
                if (!(IsIdentStart(s[j]))) {
                    return -1;
                }
                j++;
                while (j < n && (IsIdentStart(s[j]) || (s[j] >= '0' && s[j] <= '9'))) {
                    j++;
                }
                if (j >= n || s[j] != '$') {
                    return -1;
                }
            } else if (j >= n) {
                return -1;
            }
            string delimiter = s.Substring(i, j - i + 1);
            int end = s.IndexOf(delimiter, j + 1, StringComparison.Ordinal);
            if (end < 0) {
                return n;
            }
            return end + delimiter.Length;
        }

        /// <summary>The tokens of one statement: words, quoted things, punctuation.</summary>
        internal static List<Token> Tokenize(string sql, bool standardConformingStrings) {
            var tokens = new List<Token>();
            int n = sql.Length;
            int i = 0;
            while (i < n) {
                char c = sql[i];
                if (IsSpace(c)) {
                    i++;
                    continue;
                }
                if (c == '-' && i + 1 < n && sql[i + 1] == '-') {
                    while (i < n && sql[i] != '\n' && sql[i] != '\r') {
                        i++;
                    }
                    continue;
                }
                if (c == '/' && i + 1 < n && sql[i + 1] == '*') {
                    i = SkipBlockComment(sql, i);
                    continue;
                }
                int start = i;
                if (c == '\'') {
                    i = SkipString(sql, i, !standardConformingStrings);
                    tokens.Add(new Token { Start = start, Length = i - start, IsQuoted = true });
                    continue;
                }
                if (c == '"') {
                    i = SkipQuotedIdentifier(sql, i);
                    tokens.Add(new Token { Start = start, Length = i - start, IsQuoted = true });
                    continue;
                }
                if (c == '$') {
                    int end = TrySkipDollarQuote(sql, i);
                    if (end > 0) {
                        i = end;
                        tokens.Add(new Token { Start = start, Length = i - start, IsQuoted = true });
                        continue;
                    }
                }
                if (IsIdentStart(c)) {
                    i++;
                    while (i < n && IsIdentCont(sql[i])) {
                        i++;
                    }
                    if (i < n && sql[i] == '\'' && i - start == 1 && (c == 'e' || c == 'E')) {
                        i = SkipString(sql, i, true);
                        tokens.Add(new Token { Start = start, Length = i - start, IsQuoted = true });
                        continue;
                    }
                    tokens.Add(new Token { Start = start, Length = i - start, IsWord = true });
                    continue;
                }
                i++;
                tokens.Add(new Token { Start = start, Length = 1 });
            }
            return tokens;
        }

        internal static string Text(string sql, Token token) {
            return sql.Substring(token.Start, token.Length);
        }

        internal static bool IsWord(string sql, Token token, string word) {
            return token.IsWord && token.Length == word.Length &&
                String.Compare(sql, token.Start, word, 0, word.Length, StringComparison.OrdinalIgnoreCase) == 0;
        }

        /// <summary>
        /// Recognizes COPY ... FROM STDIN and COPY ... TO STDOUT, and reads the options
        /// that decide how the data stream is framed.  Null for anything else.
        /// </summary>
        internal static PgCopyInfo ParseCopy(string sql, bool standardConformingStrings) {
            var tokens = Tokenize(sql, standardConformingStrings);
            if (tokens.Count < 3 || !IsWord(sql, tokens[0], "copy")) {
                return null;
            }
            int directionIndex = -1;
            bool fromStdin = false;
            int depth = 0;
            for (int i = 1; i + 1 < tokens.Count; i++) {
                var t = tokens[i];
                if (!t.IsWord && t.Length == 1) {
                    char c = sql[t.Start];
                    if (c == '(') depth++;
                    else if (c == ')') depth--;
                    continue;
                }
                if (depth != 0) {
                    continue;
                }
                if (IsWord(sql, t, "from") && IsWord(sql, tokens[i + 1], "stdin")) {
                    directionIndex = i;
                    fromStdin = true;
                    break;
                }
                if (IsWord(sql, t, "to") && IsWord(sql, tokens[i + 1], "stdout")) {
                    directionIndex = i;
                    fromStdin = false;
                    break;
                }
            }
            if (directionIndex < 0) {
                return null;
            }

            var info = new PgCopyInfo { FromStdin = fromStdin };
            // The pre-9.0 "COPY BINARY table" form.
            if (IsWord(sql, tokens[1], "binary")) {
                info.Binary = true;
            }
            bool quoteGiven = false, escapeGiven = false;
            for (int i = directionIndex + 2; i < tokens.Count; i++) {
                var t = tokens[i];
                string value = null;
                if (t.IsWord) {
                    value = Text(sql, t).ToLowerInvariant();
                } else if (t.IsQuoted && sql[t.Start] == '\'') {
                    value = Unquote(Text(sql, t)).ToLowerInvariant();
                }
                if (value == null) {
                    continue;
                }
                if (value == "binary") {
                    info.Binary = true;
                } else if (value == "csv") {
                    info.Csv = true;
                } else if (value == "format" && i + 1 < tokens.Count) {
                    var next = tokens[i + 1];
                    string format = next.IsQuoted ? Unquote(Text(sql, next)) : Text(sql, next);
                    format = format.ToLowerInvariant();
                    if (format == "binary") info.Binary = true;
                    else if (format == "csv") info.Csv = true;
                } else if ((value == "quote" || value == "escape") && i + 1 < tokens.Count) {
                    int k = i + 1;
                    if (IsWord(sql, tokens[k], "as") && k + 1 < tokens.Count) {
                        k++;
                    }
                    var next = tokens[k];
                    if (next.IsQuoted && sql[next.Start] == '\'') {
                        string ch = Unquote(Text(sql, next));
                        if (ch.Length == 1) {
                            if (value == "quote") {
                                info.Quote = ch[0];
                                quoteGiven = true;
                            } else {
                                info.Escape = ch[0];
                                escapeGiven = true;
                            }
                        }
                    }
                }
            }
            if (quoteGiven && !escapeGiven) {
                info.Escape = info.Quote;
            }
            return info;
        }

        private static string Unquote(string literal) {
            if (literal.Length >= 2 && literal[0] == '\'' && literal[literal.Length - 1] == '\'') {
                return literal.Substring(1, literal.Length - 2).Replace("''", "'");
            }
            if (literal.Length >= 3 && (literal[0] == 'e' || literal[0] == 'E') && literal[1] == '\'') {
                return literal.Substring(2, literal.Length - 3).Replace("''", "'").Replace("\\\\", "\\");
            }
            return literal;
        }
    }

    /// <summary>
    /// The command tag of a statement whose CommandComplete Npgsql reduces to
    /// StatementType.Other.  Npgsql keeps the tag's row count and type for SELECT, INSERT,
    /// UPDATE, DELETE, MERGE, COPY, MOVE, FETCH and CALL, and discards the text of all
    /// others; for those the tag is rebuilt from the statement's leading keywords, the
    /// way the server derives it (cmdtaglist.h).
    /// </summary>
    internal static class PgCommandTag {

        private static readonly string[][] _objectTypes = new[] {
            // longest first
            new[] { "materialized", "view" },
            new[] { "foreign", "data", "wrapper" },
            new[] { "foreign", "table" },
            new[] { "event", "trigger" },
            new[] { "access", "method" },
            new[] { "operator", "class" },
            new[] { "operator", "family" },
            new[] { "text", "search", "configuration" },
            new[] { "text", "search", "dictionary" },
            new[] { "text", "search", "parser" },
            new[] { "text", "search", "template" },
            new[] { "user", "mapping" },
            new[] { "default", "privileges" },
            new[] { "table" }, new[] { "index" }, new[] { "view" }, new[] { "sequence" },
            new[] { "function" }, new[] { "procedure" }, new[] { "routine" }, new[] { "trigger" },
            new[] { "type" }, new[] { "domain" }, new[] { "schema" }, new[] { "extension" },
            new[] { "database" }, new[] { "role" }, new[] { "user" }, new[] { "group" },
            new[] { "aggregate" }, new[] { "operator" }, new[] { "cast" }, new[] { "collation" },
            new[] { "conversion" }, new[] { "server" }, new[] { "policy" }, new[] { "publication" },
            new[] { "subscription" }, new[] { "rule" }, new[] { "tablespace" }, new[] { "statistics" },
            new[] { "language" }, new[] { "transform" }, new[] { "owned" }, new[] { "system" },
            new[] { "large", "object" },
        };

        private static readonly HashSet<string> _createModifiers = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "or", "replace", "temp", "temporary", "unlogged", "global", "local", "unique", "constraint",
            "recursive", "trusted", "procedural", "default",
        };

        internal static string Infer(string sql, bool standardConformingStrings, char transactionStatusBefore) {
            var tokens = PgSqlLexer.Tokenize(sql, standardConformingStrings);
            var words = new List<string>();
            foreach (var t in tokens) {
                if (!t.IsWord) {
                    break;
                }
                words.Add(PgSqlLexer.Text(sql, t).ToLowerInvariant());
                if (words.Count == 8) {
                    break;
                }
            }
            if (words.Count == 0) {
                return "";
            }
            string first = words[0];
            switch (first) {
                case "begin":
                    return "BEGIN";
                case "start":
                    return "START TRANSACTION";
                case "commit":
                case "end":
                    if (words.Count > 1 && words[1] == "prepared") {
                        return "COMMIT PREPARED";
                    }
                    return transactionStatusBefore == 'E' ? "ROLLBACK" : "COMMIT";
                case "abort":
                case "rollback":
                    if (words.Count > 1 && words[1] == "prepared") {
                        return "ROLLBACK PREPARED";
                    }
                    return "ROLLBACK";
                case "savepoint":
                    return "SAVEPOINT";
                case "release":
                    return "RELEASE";
                case "prepare":
                    if (words.Count > 1 && words[1] == "transaction") {
                        return "PREPARE TRANSACTION";
                    }
                    return "PREPARE";
                case "deallocate":
                    for (int i = 1; i < words.Count; i++) {
                        if (words[i] == "all") return "DEALLOCATE ALL";
                    }
                    return "DEALLOCATE";
                case "declare":
                    return "DECLARE CURSOR";
                case "close":
                    if (words.Count > 1 && words[1] == "all") {
                        return "CLOSE CURSOR ALL";
                    }
                    return "CLOSE CURSOR";
                case "set":
                    if (words.Count > 1 && words[1] == "constraints") {
                        return "SET CONSTRAINTS";
                    }
                    return "SET";
                case "reset":
                    return "RESET";
                case "show":
                    return "SHOW";
                case "listen":
                    return "LISTEN";
                case "unlisten":
                    return "UNLISTEN";
                case "notify":
                    return "NOTIFY";
                case "vacuum":
                    return "VACUUM";
                case "analyze":
                case "analyse":
                    return "ANALYZE";
                case "truncate":
                    return "TRUNCATE TABLE";
                case "lock":
                    return "LOCK TABLE";
                case "do":
                    return "DO";
                case "grant":
                    return "GRANT";
                case "revoke":
                    return "REVOKE";
                case "comment":
                    return "COMMENT";
                case "security":
                    return "SECURITY LABEL";
                case "explain":
                    return "EXPLAIN";
                case "checkpoint":
                    return "CHECKPOINT";
                case "discard":
                    if (words.Count > 1) {
                        return "DISCARD " + words[1].ToUpperInvariant();
                    }
                    return "DISCARD";
                case "cluster":
                    return "CLUSTER";
                case "reindex":
                    return "REINDEX";
                case "refresh":
                    return "REFRESH MATERIALIZED VIEW";
                case "load":
                    return "LOAD";
                case "reassign":
                    return "REASSIGN OWNED";
                case "import":
                    return "IMPORT FOREIGN SCHEMA";
                case "call":
                    return "CALL";
                case "create":
                case "drop":
                case "alter": {
                    int i = 1;
                    while (i < words.Count && _createModifiers.Contains(words[i])) {
                        // "default" only modifies CREATE DEFAULT CONVERSION
                        if (words[i] == "default" && !(i + 1 < words.Count && words[i + 1] == "conversion")) {
                            break;
                        }
                        i++;
                    }
                    foreach (var type in _objectTypes) {
                        if (i + type.Length > words.Count) {
                            continue;
                        }
                        bool match = true;
                        for (int k = 0; k < type.Length; k++) {
                            if (words[i + k] != type[k]) {
                                match = false;
                                break;
                            }
                        }
                        if (!match) {
                            continue;
                        }
                        string obj = String.Join(" ", type).ToUpperInvariant();
                        if (obj == "USER" || obj == "GROUP") {
                            if (i + 1 < words.Count && words[i + 1] == "mapping") {
                                obj = "USER MAPPING";
                            } else {
                                obj = "ROLE";
                            }
                        }
                        if (obj == "OWNED") {
                            return "DROP OWNED";
                        }
                        if (obj == "SYSTEM") {
                            return "ALTER SYSTEM";
                        }
                        if (obj == "DEFAULT PRIVILEGES") {
                            return "ALTER DEFAULT PRIVILEGES";
                        }
                        return first.ToUpperInvariant() + " " + obj;
                    }
                    return first.ToUpperInvariant();
                }
                default:
                    return first.ToUpperInvariant();
            }
        }
    }

    /// <summary>fe-protocol3.c's error-message construction.</summary>
    internal static class PgErrorFormat {
        internal const int Terse = 0, Default = 1, Verbose = 2, SqlState = 3;
        internal const int ContextNever = 0, ContextErrors = 1, ContextAlways = 2;

        internal static string Build(PgResultData res, int verbosity, int showContext) {
            var fields = res.ErrorFields;
            if (fields == null) {
                return !String.IsNullOrEmpty(res.ErrorMessage) ? res.ErrorMessage : "no error message available\n";
            }
            var msg = new StringBuilder();
            string val;
            string querytext = null;
            int querypos = 0;

            if ((val = Field(fields, 'S')) != null) {
                msg.Append(val).Append(":  ");
            }
            if (verbosity == SqlState) {
                if ((val = Field(fields, 'C')) != null) {
                    msg.Append(val).Append('\n');
                    return msg.ToString();
                }
                verbosity = Terse;
            }
            if (verbosity == Verbose) {
                if ((val = Field(fields, 'C')) != null) {
                    msg.Append(val).Append(": ");
                }
            }
            if ((val = Field(fields, 'M')) != null) {
                msg.Append(val);
            }
            if ((val = Field(fields, 'P')) != null) {
                if (verbosity != Terse && res.ErrorQuery != null) {
                    querytext = res.ErrorQuery;
                    querypos = ParseInt(val);
                } else {
                    msg.Append(" at character ").Append(val);
                }
            } else if ((val = Field(fields, 'p')) != null) {
                querytext = Field(fields, 'q');
                if (verbosity != Terse && querytext != null) {
                    querypos = ParseInt(val);
                } else {
                    msg.Append(" at character ").Append(val);
                }
            }
            msg.Append('\n');
            if (verbosity != Terse) {
                if (querytext != null && querypos > 0) {
                    ReportErrorPosition(msg, querytext, querypos);
                }
                if ((val = Field(fields, 'D')) != null) {
                    msg.Append("DETAIL:  ").Append(val).Append('\n');
                }
                if ((val = Field(fields, 'H')) != null) {
                    msg.Append("HINT:  ").Append(val).Append('\n');
                }
                if ((val = Field(fields, 'q')) != null) {
                    msg.Append("QUERY:  ").Append(val).Append('\n');
                }
                if (showContext == ContextAlways || (showContext == ContextErrors && res.Status == PgExecStatus.FatalError)) {
                    if ((val = Field(fields, 'W')) != null) {
                        msg.Append("CONTEXT:  ").Append(val).Append('\n');
                    }
                }
            }
            if (verbosity == Verbose) {
                if ((val = Field(fields, 's')) != null) msg.Append("SCHEMA NAME:  ").Append(val).Append('\n');
                if ((val = Field(fields, 't')) != null) msg.Append("TABLE NAME:  ").Append(val).Append('\n');
                if ((val = Field(fields, 'c')) != null) msg.Append("COLUMN NAME:  ").Append(val).Append('\n');
                if ((val = Field(fields, 'd')) != null) msg.Append("DATATYPE NAME:  ").Append(val).Append('\n');
                if ((val = Field(fields, 'n')) != null) msg.Append("CONSTRAINT NAME:  ").Append(val).Append('\n');

                string valf = Field(fields, 'F');
                string vall = Field(fields, 'L');
                val = Field(fields, 'R');
                if (val != null || valf != null || vall != null) {
                    msg.Append("LOCATION:  ");
                    if (val != null) {
                        msg.Append(val).Append(", ");
                    }
                    if (valf != null && vall != null) {
                        msg.Append(valf).Append(':').Append(vall);
                    }
                    msg.Append('\n');
                }
            }
            return msg.ToString();
        }

        private static string Field(Dictionary<char, string> fields, char code) {
            string value;
            return fields.TryGetValue(code, out value) ? value : null;
        }

        private static int ParseInt(string s) {
            int result;
            return Int32.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out result) ? result : 0;
        }

        private const int DisplaySize = 60;
        private const int MinRightCut = 10;

        /// <summary>
        /// reportErrorPosition: "LINE n: ..." and a caret under the character at 1-based
        /// <paramref name="loc"/>, counting characters (code points) as the server does.
        /// </summary>
        internal static void ReportErrorPosition(StringBuilder msg, string query, int loc) {
            loc--;
            if (loc < 0) {
                return;
            }
            // Code points of the query, with tabs as spaces.
            var chars = new List<string>();
            for (int k = 0; k < query.Length; k++) {
                if (Char.IsHighSurrogate(query[k]) && k + 1 < query.Length && Char.IsLowSurrogate(query[k + 1])) {
                    chars.Add(query.Substring(k, 2));
                    k++;
                } else {
                    chars.Add(query[k] == '\t' ? " " : query[k].ToString());
                }
            }

            int slen = chars.Count + 1;
            var scridx = new int[slen];
            int scroffset = 0;
            int locLine = 1;
            int ibeg = 0;
            int iend = -1;
            int cno;
            for (cno = 0; cno < chars.Count; cno++) {
                string ch = chars[cno];
                scridx[cno] = scroffset;
                if (ch == "\r" || ch == "\n") {
                    if (cno < loc) {
                        if (ch == "\r" || cno == 0 || chars[cno - 1] != "\r") {
                            locLine++;
                        }
                        ibeg = cno + 1;
                    } else {
                        iend = cno;
                        break;
                    }
                }
                int w = DisplayWidth(ch);
                if (w <= 0) {
                    w = 1;
                }
                scroffset += w;
            }
            if (iend < 0) {
                iend = cno;
                scridx[iend] = scroffset;
            }

            if (loc <= cno) {
                bool begTrunc = false;
                bool endTrunc = false;
                if (scridx[iend] - scridx[ibeg] > DisplaySize) {
                    if (scridx[ibeg] + DisplaySize >= scridx[loc] + MinRightCut) {
                        while (scridx[iend] - scridx[ibeg] > DisplaySize) {
                            iend--;
                        }
                        endTrunc = true;
                    } else {
                        while (scridx[loc] + MinRightCut < scridx[iend]) {
                            iend--;
                            endTrunc = true;
                        }
                        while (scridx[iend] - scridx[ibeg] > DisplaySize) {
                            ibeg++;
                            begTrunc = true;
                        }
                    }
                }

                string prefix = "LINE " + locLine.ToString(CultureInfo.InvariantCulture) + ": ";
                if (begTrunc) {
                    prefix += "...";
                }
                msg.Append(prefix);
                int prefixWidth = prefix.Length;
                for (int k = ibeg; k < iend; k++) {
                    msg.Append(chars[k]);
                }
                if (endTrunc) {
                    msg.Append("...");
                }
                msg.Append('\n');

                int caret = prefixWidth + scridx[loc] - scridx[ibeg];
                msg.Append(' ', caret);
                msg.Append("^\n");
            }
        }

        /// <summary>ucs_wcwidth as libpq's pg_encoding_dsplen uses it for UTF8.</summary>
        private static int DisplayWidth(string ch) {
            int cp = Char.ConvertToUtf32(ch, 0);
            if (cp == 0) return 0;
            if (cp < 0x20 || (cp >= 0x7f && cp < 0xa0)) return -1;
            var category = CharUnicodeInfo.GetUnicodeCategory(cp);
            if (category == UnicodeCategory.NonSpacingMark || category == UnicodeCategory.EnclosingMark || category == UnicodeCategory.Format) {
                return 0;
            }
            if (cp >= 0x1100 &&
                (cp <= 0x115f || cp == 0x2329 || cp == 0x232a ||
                 (cp >= 0x2e80 && cp <= 0xa4cf && cp != 0x303f) ||
                 (cp >= 0xac00 && cp <= 0xd7a3) ||
                 (cp >= 0xf900 && cp <= 0xfaff) ||
                 (cp >= 0xfe30 && cp <= 0xfe6f) ||
                 (cp >= 0xff00 && cp <= 0xff5f) ||
                 (cp >= 0xffe0 && cp <= 0xffe6) ||
                 (cp >= 0x1f300 && cp <= 0x1f64f) ||
                 (cp >= 0x1f900 && cp <= 0x1f9ff) ||
                 (cp >= 0x20000 && cp <= 0x2fffd) ||
                 (cp >= 0x30000 && cp <= 0x3fffd))) {
                return 2;
            }
            return 1;
        }
    }

    internal static class PgEscape {

        /// <summary>Length of the UTF-8 sequence led by b, or 1 for a stray byte.</summary>
        private static int Utf8Length(byte b) {
            if (b < 0x80) return 1;
            if ((b & 0xe0) == 0xc0) return 2;
            if ((b & 0xf0) == 0xe0) return 3;
            if ((b & 0xf8) == 0xf0) return 4;
            return 1;
        }

        /// <summary>pg_utf8_islegal.</summary>
        private static bool Utf8IsLegal(byte[] s, int start, int length) {
            byte a;
            switch (length) {
                default:
                    return false;
                case 4:
                    a = s[start + 3];
                    if (a < 0x80 || a > 0xBF) return false;
                    goto case 3;
                case 3:
                    a = s[start + 2];
                    if (a < 0x80 || a > 0xBF) return false;
                    goto case 2;
                case 2:
                    a = s[start + 1];
                    switch (s[start]) {
                        case 0xE0: if (a < 0xA0 || a > 0xBF) return false; break;
                        case 0xED: if (a < 0x80 || a > 0x9F) return false; break;
                        case 0xF0: if (a < 0x90 || a > 0xBF) return false; break;
                        case 0xF4: if (a < 0x80 || a > 0x8F) return false; break;
                        default: if (a < 0x80 || a > 0xBF) return false; break;
                    }
                    goto case 1;
                case 1:
                    a = s[start];
                    if (a >= 0x80 && a < 0xC2) return false;
                    if (a > 0xF4) return false;
                    break;
            }
            return true;
        }

        /// <summary>
        /// The byte length of the character at <paramref name="i"/>, or -1 (invalid) / -2
        /// (incomplete).  <paramref name="multibyte"/> false treats every byte as a character.
        /// </summary>
        private static int CharLength(byte[] s, int i, int end, bool multibyte) {
            if (!multibyte || s[i] < 0x80) {
                return 1;
            }
            int len = Utf8Length(s[i]);
            if (end - i < len) {
                return -2;
            }
            for (int k = 1; k < len; k++) {
                if (s[i + k] == 0) {
                    return -1;
                }
            }
            return Utf8IsLegal(s, i, len) ? len : -1;
        }

        private static int StrnLen(byte[] s) {
            int n = Array.IndexOf(s, (byte)0);
            return n < 0 ? s.Length : n;
        }

        /// <summary>PQescapeStringInternal.  error is null, "incomplete..." or "invalid...".</summary>
        internal static byte[] EscapeString(byte[] from, bool multibyte, bool standardConformingStrings, out string error) {
            error = null;
            int remaining = StrnLen(from);
            var target = new List<byte>(remaining * 2 + 1);
            int i = 0;
            while (i < remaining) {
                byte c = from[i];
                if (c < 0x80) {
                    if (c == '\'' || (c == '\\' && !standardConformingStrings)) {
                        target.Add(c);
                    }
                    target.Add(c);
                    i++;
                    continue;
                }
                int len = CharLength(from, i, remaining, multibyte);
                if (len < 0) {
                    if (error == null) {
                        error = len == -2 ? "incomplete multibyte character\n" : "invalid multibyte character\n";
                    }
                    // pg_encoding_set_invalid for UTF8: 0xC0 0x80 can never be valid
                    target.Add(0xC0);
                    target.Add(0x80);
                    i++;
                } else {
                    for (int k = 0; k < len; k++) {
                        target.Add(from[i++]);
                    }
                }
            }
            return target.ToArray();
        }

        /// <summary>PQescapeInternal: PQescapeLiteral (asIdent false) and PQescapeIdentifier.</summary>
        internal static byte[] EscapeInternal(byte[] str, bool multibyte, bool asIdent, out string error) {
            error = null;
            byte quote = (byte)(asIdent ? '"' : '\'');
            int length = StrnLen(str);
            int numQuotes = 0, numBackslashes = 0;
            int i = 0;
            while (i < length) {
                byte c = str[i];
                if (c == quote) {
                    numQuotes++;
                } else if (c == '\\') {
                    numBackslashes++;
                } else if (c >= 0x80) {
                    int len = CharLength(str, i, length, multibyte);
                    if (len == -2) {
                        error = "incomplete multibyte character\n";
                        return null;
                    }
                    if (len == -1) {
                        error = "invalid multibyte character\n";
                        return null;
                    }
                    i += len;
                    continue;
                }
                i++;
            }

            var result = new List<byte>(length + numQuotes + numBackslashes + 5);
            if (!asIdent && numBackslashes > 0) {
                result.Add((byte)' ');
                result.Add((byte)'E');
            }
            result.Add(quote);
            for (i = 0; i < length; i++) {
                byte c = str[i];
                if (c == quote || (!asIdent && c == '\\')) {
                    result.Add(c);
                }
                result.Add(c);
            }
            result.Add(quote);
            return result.ToArray();
        }

        private const string HexTable = "0123456789abcdef";

        /// <summary>PQescapeByteaInternal.</summary>
        internal static byte[] EscapeBytea(byte[] from, bool standardConformingStrings, bool useHex) {
            var result = new List<byte>(from.Length * 2 + 3);
            if (useHex) {
                if (!standardConformingStrings) {
                    result.Add((byte)'\\');
                }
                result.Add((byte)'\\');
                result.Add((byte)'x');
            }
            foreach (byte c in from) {
                if (useHex) {
                    result.Add((byte)HexTable[(c >> 4) & 0xf]);
                    result.Add((byte)HexTable[c & 0xf]);
                } else if (c < 0x20 || c > 0x7e) {
                    if (!standardConformingStrings) {
                        result.Add((byte)'\\');
                    }
                    result.Add((byte)'\\');
                    result.Add((byte)((c >> 6) + '0'));
                    result.Add((byte)(((c >> 3) & 7) + '0'));
                    result.Add((byte)((c & 7) + '0'));
                } else if (c == '\'') {
                    result.Add((byte)'\'');
                    result.Add((byte)'\'');
                } else if (c == '\\') {
                    if (!standardConformingStrings) {
                        result.Add((byte)'\\');
                        result.Add((byte)'\\');
                    }
                    result.Add((byte)'\\');
                    result.Add((byte)'\\');
                } else {
                    result.Add(c);
                }
            }
            return result.ToArray();
        }

        private static int GetHex(byte c) {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return -1;
        }

        /// <summary>PQunescapeBytea.</summary>
        internal static byte[] UnescapeBytea(byte[] text, int offset, int count) {
            // strlen: the value ends at the first NUL
            int end = offset;
            int limit = offset + count;
            while (end < limit && text[end] != 0) {
                end++;
            }
            int len = end - offset;
            if (len >= 2 && text[offset] == '\\' && text[offset + 1] == 'x') {
                var buffer = new byte[Math.Max((len - 2) / 2, 0)];
                int p = 0;
                int s = offset + 2;
                while (s < end) {
                    int v1 = GetHex(text[s++]);
                    if (s >= end || v1 == -1) {
                        continue;
                    }
                    int v2 = GetHex(text[s++]);
                    if (v2 != -1) {
                        buffer[p++] = (byte)((v1 << 4) | v2);
                    }
                }
                if (p != buffer.Length) {
                    Array.Resize(ref buffer, p);
                }
                return buffer;
            } else {
                var buffer = new byte[len];
                int j = 0;
                int i = offset;
                while (i < end) {
                    if (text[i] == '\\') {
                        i++;
                        if (i < end && text[i] == '\\') {
                            buffer[j++] = text[i++];
                        } else if (i + 2 < end && text[i] >= '0' && text[i] <= '3' &&
                                   text[i + 1] >= '0' && text[i + 1] <= '7' &&
                                   text[i + 2] >= '0' && text[i + 2] <= '7') {
                            int b = text[i++] - '0';
                            b = (b << 3) + (text[i++] - '0');
                            b = (b << 3) + (text[i++] - '0');
                            buffer[j++] = (byte)b;
                        }
                    } else {
                        buffer[j++] = text[i++];
                    }
                }
                if (j != buffer.Length) {
                    Array.Resize(ref buffer, j);
                }
                return buffer;
            }
        }
    }

    internal static class PgPassword {

        private static string Hex(byte[] bytes) {
            var sb = new StringBuilder(bytes.Length * 2);
            foreach (byte b in bytes) {
                sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        /// <summary>pg_md5_encrypt: "md5" + md5(password || user).</summary>
        internal static string Md5(byte[] password, byte[] user) {
            var input = new byte[password.Length + user.Length];
            Buffer.BlockCopy(password, 0, input, 0, password.Length);
            Buffer.BlockCopy(user, 0, input, password.Length, user.Length);
            using (var md5 = MD5.Create()) {
                return "md5" + Hex(md5.ComputeHash(input));
            }
        }

        /// <summary>pg_fe_scram_build_secret.</summary>
        internal static string Scram(byte[] password, int iterations) {
            var salt = new byte[16];
            using (var rng = RandomNumberGenerator.Create()) {
                rng.GetBytes(salt);
            }
            byte[] salted;
            using (var kdf = new Rfc2898DeriveBytes(password, salt, iterations, HashAlgorithmName.SHA256)) {
                salted = kdf.GetBytes(32);
            }
            byte[] clientKey, serverKey, storedKey;
            using (var hmac = new HMACSHA256(salted)) {
                clientKey = hmac.ComputeHash(Encoding.ASCII.GetBytes("Client Key"));
                serverKey = hmac.ComputeHash(Encoding.ASCII.GetBytes("Server Key"));
            }
            using (var sha = SHA256.Create()) {
                storedKey = sha.ComputeHash(clientKey);
            }
            return "SCRAM-SHA-256$" + iterations.ToString(CultureInfo.InvariantCulture) + ":" + Convert.ToBase64String(salt) +
                "$" + Convert.ToBase64String(storedKey) + ":" + Convert.ToBase64String(serverKey);
        }
    }
}
