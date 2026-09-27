/* ****************************************************************************
 *
 * The mysql2 gem's two character set tables: mysql_enc_to_ruby.h (a column's charsetnr,
 * i.e. its collation id, to the Ruby encoding its strings are tagged with) and
 * mysql_enc_name_to_ruby.h (the :encoding option to the Ruby encoding of the connection).
 * Both are generated from the gem's own headers (mysql2 0.5.7, support/*.rb), so the
 * answers are the same ones the C extension gives.
 *
 * This source code is subject to terms and conditions of the Apache License,
 * Version 2.0. A copy of the license can be found in the License.html file at
 * the root of this distribution.
 *
 * ***************************************************************************/

using System.Collections.Generic;

namespace IronRuby.StandardLibrary.Mysql2 {

    internal static class Charsets {
        /// <summary>
        /// mysql2_mysql_enc_to_rb: index charsetnr - 1.  null where Ruby has no such encoding;
        /// mysql2 then tags the string with the connection's encoding.
        /// </summary>
        public static readonly string[] CollationToRuby = new string[] {
            "Big5", "ISO-8859-2", null, "CP850", "ISO-8859-1", null,
            "KOI8-R", "ISO-8859-1", "ISO-8859-2", null, "US-ASCII", "eucJP-ms",
            "Shift_JIS", "Windows-1251", "ISO-8859-1", "ISO-8859-8", null, "TIS-620",
            "EUC-KR", "ISO-8859-13", "ISO-8859-2", "KOI8-R", "Windows-1251", "GB2312",
            "ISO-8859-7", "Windows-1250", "ISO-8859-2", "GBK", "Windows-1257", "ISO-8859-9",
            "ISO-8859-1", null, "UTF-8", "Windows-1250", "UTF-16BE", "IBM866",
            null, "macCentEuro", "macRoman", "CP852", "ISO-8859-13", "ISO-8859-13",
            "macCentEuro", "Windows-1250", "UTF-8", "UTF-8", "ISO-8859-1", "ISO-8859-1",
            "ISO-8859-1", "Windows-1251", "Windows-1251", "Windows-1251", "macRoman", "UTF-16",
            "UTF-16", "UTF-16LE", "Windows-1256", "Windows-1257", "Windows-1257", "UTF-32",
            "UTF-32", "UTF-16LE", "ASCII-8BIT", null, "US-ASCII", "Windows-1250",
            "Windows-1256", "IBM866", null, "ISO-8859-7", "ISO-8859-8", null,
            null, "KOI8-R", "KOI8-R", "UTF-8", "ISO-8859-2", "ISO-8859-9",
            "ISO-8859-13", "CP850", "CP852", null, "UTF-8", "Big5",
            "EUC-KR", "GB2312", "GBK", "Shift_JIS", "TIS-620", "UTF-16BE",
            "eucJP-ms", null, null, "ISO-8859-1", "Windows-31J", "Windows-31J",
            "eucJP-ms", "eucJP-ms", "Windows-1250", null, "UTF-16", "UTF-16",
            "UTF-16", "UTF-16", "UTF-16", "UTF-16", "UTF-16", "UTF-16",
            "UTF-16", "UTF-16", "UTF-16", "UTF-16", "UTF-16", "UTF-16",
            "UTF-16", "UTF-16", "UTF-16", "UTF-16", "UTF-16", "UTF-16",
            "UTF-16", "UTF-16", "UTF-16", "UTF-16", null, null,
            null, "UTF-16BE", "UTF-16BE", "UTF-16BE", "UTF-16BE", "UTF-16BE",
            "UTF-16BE", "UTF-16BE", "UTF-16BE", "UTF-16BE", "UTF-16BE", "UTF-16BE",
            "UTF-16BE", "UTF-16BE", "UTF-16BE", "UTF-16BE", "UTF-16BE", "UTF-16BE",
            "UTF-16BE", "UTF-16BE", "UTF-16BE", "UTF-16BE", "UTF-16BE", "UTF-16BE",
            "UTF-16BE", null, null, null, null, null,
            null, null, "UTF-16BE", "UTF-32", "UTF-32", "UTF-32",
            "UTF-32", "UTF-32", "UTF-32", "UTF-32", "UTF-32", "UTF-32",
            "UTF-32", "UTF-32", "UTF-32", "UTF-32", "UTF-32", "UTF-32",
            "UTF-32", "UTF-32", "UTF-32", "UTF-32", "UTF-32", "UTF-32",
            "UTF-32", "UTF-32", "UTF-32", null, null, null,
            null, null, null, null, null, "UTF-8",
            "UTF-8", "UTF-8", "UTF-8", "UTF-8", "UTF-8", "UTF-8",
            "UTF-8", "UTF-8", "UTF-8", "UTF-8", "UTF-8", "UTF-8",
            "UTF-8", "UTF-8", "UTF-8", "UTF-8", "UTF-8", "UTF-8",
            "UTF-8", "UTF-8", "UTF-8", "UTF-8", "UTF-8", null,
            null, null, null, null, null, null,
            "UTF-8", "UTF-8", "UTF-8", "UTF-8", "UTF-8", "UTF-8",
            "UTF-8", "UTF-8", "UTF-8", "UTF-8", "UTF-8", "UTF-8",
            "UTF-8", "UTF-8", "UTF-8", "UTF-8", "UTF-8", "UTF-8",
            "UTF-8", "UTF-8", "UTF-8", "UTF-8", "UTF-8", "UTF-8",
            "UTF-8", "GB18030", "GB18030", "GB18030", null, null,
            null, null, "UTF-8", "UTF-8", "UTF-8", "UTF-8",
            "UTF-8", "UTF-8", "UTF-8", "UTF-8", "UTF-8", "UTF-8",
            "UTF-8", "UTF-8", "UTF-8", "UTF-8", "UTF-8", "UTF-8",
            "UTF-8", null, "UTF-8", "UTF-8", "UTF-8", null,
            "UTF-8", "UTF-8", "UTF-8", "UTF-8", "UTF-8", "UTF-8",
            "UTF-8", "UTF-8", "UTF-8", "UTF-8", "UTF-8", "UTF-8",
            "UTF-8", "UTF-8", "UTF-8", "UTF-8", "UTF-8", "UTF-8",
            null, "UTF-8", "UTF-8", "UTF-8", null, "UTF-8",
            null, null, "UTF-8", "UTF-8", "UTF-8", "UTF-8",
            "UTF-8", "UTF-8", "UTF-8", "UTF-8", "UTF-8", "UTF-8",
            "UTF-8", "UTF-8", "UTF-8", "UTF-8", "UTF-8", "UTF-8",
            "UTF-8", "UTF-8", "UTF-8", "UTF-8", "UTF-8"
        };

        /// <summary>mysql2_mysql_enc_name_to_rb: a MySQL character set name (exact, case-sensitive) to a Ruby encoding name.</summary>
        public static readonly Dictionary<string, string> NameToRuby = new Dictionary<string, string>(System.StringComparer.Ordinal) {
            { "armscii8", null },
            { "ascii", "US-ASCII" },
            { "big5", "Big5" },
            { "binary", "ASCII-8BIT" },
            { "cp1250", "Windows-1250" },
            { "cp1251", "Windows-1251" },
            { "cp1256", "Windows-1256" },
            { "cp1257", "Windows-1257" },
            { "cp850", "CP850" },
            { "cp852", "CP852" },
            { "cp866", "IBM866" },
            { "cp932", "Windows-31J" },
            { "dec8", null },
            { "eucjpms", "eucJP-ms" },
            { "euckr", "EUC-KR" },
            { "gb18030", "GB18030" },
            { "gb2312", "GB2312" },
            { "gbk", "GBK" },
            { "geostd8", null },
            { "greek", "ISO-8859-7" },
            { "hebrew", "ISO-8859-8" },
            { "hp8", null },
            { "keybcs2", null },
            { "koi8r", "KOI8-R" },
            { "koi8u", "KOI8-R" },
            { "latin1", "ISO-8859-1" },
            { "latin2", "ISO-8859-2" },
            { "latin5", "ISO-8859-9" },
            { "latin7", "ISO-8859-13" },
            { "macce", "macCentEuro" },
            { "macroman", "macRoman" },
            { "sjis", "Shift_JIS" },
            { "swe7", null },
            { "tis620", "TIS-620" },
            { "ucs2", "UTF-16BE" },
            { "ujis", "eucJP-ms" },
            { "utf16", "UTF-16" },
            { "utf16le", "UTF-16LE" },
            { "utf32", "UTF-32" },
            { "utf8", "UTF-8" },
            { "utf8mb3", "UTF-8" },
            { "utf8mb4", "UTF-8" }
        };

        public static string RubyEncodingForCollation(int charsetNr) {
            return (charsetNr >= 1 && charsetNr - 1 < CollationToRuby.Length) ? CollationToRuby[charsetNr - 1] : null;
        }
    }
}
