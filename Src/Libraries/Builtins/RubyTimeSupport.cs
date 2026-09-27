/* ****************************************************************************
 *
 * Support types for IronRuby's Time implementation: exact (rational) arithmetic
 * so that sub-microsecond precision survives, and a minimal TZif reader so that
 * Time#zone / %Z report real zone abbreviations on Unix.
 *
 * ***************************************************************************/

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;

namespace IronRuby.Builtins {

    /// <summary>
    /// An exact non-negative-denominator rational number. Ruby's Time keeps sub-second
    /// precision as a Rational; .NET's DateTime only has 100ns ticks, so the exact value
    /// is tracked here and the DateTime is derived from it for formatting.
    /// </summary>
    public struct ExactNum : IComparable<ExactNum>, IEquatable<ExactNum> {
        public readonly BigInteger Numerator;
        public readonly BigInteger Denominator;

        public static readonly ExactNum Zero = new ExactNum(BigInteger.Zero, BigInteger.One);
        public static readonly ExactNum One = new ExactNum(BigInteger.One, BigInteger.One);

        private ExactNum(BigInteger numerator, BigInteger denominator) {
            Numerator = numerator;
            Denominator = denominator;
        }

        public static ExactNum Make(BigInteger numerator, BigInteger denominator) {
            if (denominator.IsZero) {
                throw new DivideByZeroException();
            }
            if (denominator.Sign < 0) {
                numerator = -numerator;
                denominator = -denominator;
            }
            if (numerator.IsZero) {
                return Zero;
            }
            BigInteger gcd = BigInteger.GreatestCommonDivisor(BigInteger.Abs(numerator), denominator);
            if (!gcd.IsOne) {
                numerator /= gcd;
                denominator /= gcd;
            }
            return new ExactNum(numerator, denominator);
        }

        public static ExactNum FromInteger(BigInteger value) {
            return new ExactNum(value, BigInteger.One);
        }

        /// <summary>
        /// Exact binary expansion of a double, matching Float#to_r.
        /// </summary>
        public static ExactNum FromDouble(double value) {
            if (Double.IsNaN(value) || Double.IsInfinity(value)) {
                throw new OverflowException();
            }
            if (value == 0.0) {
                return Zero;
            }

            long bits = BitConverter.DoubleToInt64Bits(value);
            bool negative = bits < 0;
            int exponent = (int)((bits >> 52) & 0x7FF);
            long mantissa = bits & 0xFFFFFFFFFFFFFL;

            if (exponent == 0) {
                exponent = -1074;
            } else {
                mantissa |= 1L << 52;
                exponent = exponent - 1075;
            }

            BigInteger num = mantissa;
            BigInteger den = BigInteger.One;
            if (exponent > 0) {
                num <<= exponent;
            } else if (exponent < 0) {
                den <<= -exponent;
            }
            if (negative) {
                num = -num;
            }
            return Make(num, den);
        }

        public bool IsZero {
            get { return Numerator.IsZero; }
        }

        public bool IsInteger {
            get { return Denominator.IsOne; }
        }

        public int Sign {
            get { return Numerator.Sign; }
        }

        public static ExactNum operator +(ExactNum x, ExactNum y) {
            return Make(x.Numerator * y.Denominator + y.Numerator * x.Denominator, x.Denominator * y.Denominator);
        }

        public static ExactNum operator -(ExactNum x, ExactNum y) {
            return Make(x.Numerator * y.Denominator - y.Numerator * x.Denominator, x.Denominator * y.Denominator);
        }

        public static ExactNum operator -(ExactNum x) {
            return new ExactNum(-x.Numerator, x.Denominator);
        }

        public static ExactNum operator *(ExactNum x, ExactNum y) {
            return Make(x.Numerator * y.Numerator, x.Denominator * y.Denominator);
        }

        public static ExactNum operator /(ExactNum x, ExactNum y) {
            return Make(x.Numerator * y.Denominator, x.Denominator * y.Numerator);
        }

        /// <summary>Largest integer not greater than this value.</summary>
        public BigInteger Floor() {
            BigInteger rem;
            BigInteger q = BigInteger.DivRem(Numerator, Denominator, out rem);
            if (rem.Sign < 0) {
                q -= BigInteger.One;
            }
            return q;
        }

        public BigInteger Ceiling() {
            BigInteger rem;
            BigInteger q = BigInteger.DivRem(Numerator, Denominator, out rem);
            if (rem.Sign > 0) {
                q += BigInteger.One;
            }
            return q;
        }

        /// <summary>Round half up (away from zero for .5), matching Ruby's Time#round.</summary>
        public BigInteger Round() {
            ExactNum half = Make(BigInteger.One, 2);
            if (Sign >= 0) {
                return (this + half).Floor();
            }
            return (this - half).Ceiling();
        }

        public double ToDouble() {
            if (Denominator.IsOne) {
                return (double)Numerator;
            }
            // Scale to preserve precision for very large numerators.
            return (double)Numerator / (double)Denominator;
        }

        public int CompareTo(ExactNum other) {
            return (Numerator * other.Denominator).CompareTo(other.Numerator * Denominator);
        }

        public bool Equals(ExactNum other) {
            return Numerator == other.Numerator && Denominator == other.Denominator;
        }

        public override bool Equals(object obj) {
            return obj is ExactNum && Equals((ExactNum)obj);
        }

        public override int GetHashCode() {
            return Numerator.GetHashCode() ^ Denominator.GetHashCode();
        }

        public override string ToString() {
            return Numerator.ToString(CultureInfo.InvariantCulture) + "/" + Denominator.ToString(CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// Minimal reader for the TZif (zoneinfo) files shipped on Unix. .NET's TimeZoneInfo
    /// exposes only long names ("Central European Standard Time"), but Ruby's Time#zone and
    /// strftime %Z report the POSIX abbreviation ("CET"/"CEST"), which only the raw file has.
    /// </summary>
    internal sealed class TzFile {
        private readonly long[]/*!*/ _transitions;      // UTC seconds since epoch
        private readonly byte[]/*!*/ _typeIndex;
        private readonly int[]/*!*/ _offsets;           // seconds
        private readonly bool[]/*!*/ _isDst;
        private readonly string[]/*!*/ _abbreviations;
        private readonly int _defaultType;

        // The POSIX rule that takes over after the last transition - the footer of a version 2+
        // file, or a TZ string itself. Null when the zone has no daylight saving time from then on.
        private readonly PosixRule _rule;
        private readonly int _ruleStdType, _ruleDstType;

        private static readonly Dictionary<string, TzFile> _cache = new Dictionary<string, TzFile>();
        private static readonly object _cacheLock = new object();

        private TzFile(long[]/*!*/ transitions, byte[]/*!*/ typeIndex, int[]/*!*/ offsets, bool[]/*!*/ isDst, string[]/*!*/ abbreviations)
            : this(transitions, typeIndex, offsets, isDst, abbreviations, null) {
        }

        private TzFile(long[]/*!*/ transitions, byte[]/*!*/ typeIndex, int[]/*!*/ offsets, bool[]/*!*/ isDst, string[]/*!*/ abbreviations,
            PosixRule rule) {

            if (rule != null) {
                // the rule's two local time types go at the end of the table
                int n = offsets.Length;
                Array.Resize(ref offsets, n + 2);
                Array.Resize(ref isDst, n + 2);
                Array.Resize(ref abbreviations, n + 2);
                offsets[n] = rule.StdOffset; isDst[n] = false; abbreviations[n] = rule.StdName;
                offsets[n + 1] = rule.DstOffset; isDst[n + 1] = true; abbreviations[n + 1] = rule.DstName;
                _rule = rule;
                _ruleStdType = n;
                _ruleDstType = n + 1;
            }

            _transitions = transitions;
            _typeIndex = typeIndex;
            _offsets = offsets;
            _isDst = isDst;
            _abbreviations = abbreviations;

            int def = 0;
            for (int i = 0; i < isDst.Length; i++) {
                if (!isDst[i]) {
                    def = i;
                    break;
                }
            }
            _defaultType = def;
        }

        internal static TzFile TryLoadFile(string/*!*/ path) {
            try {
                return File.Exists(path) ? Parse(File.ReadAllBytes(path)) : null;
            } catch (IOException) {
            } catch (UnauthorizedAccessException) {
            } catch (ArgumentException) {
            }
            return null;
        }

        /// <summary>Returns null if the zone has no zoneinfo file (e.g. on Windows, or a synthetic zone).</summary>
        internal static TzFile TryLoad(string id) {
            if (String.IsNullOrEmpty(id) || id.IndexOf("..", StringComparison.Ordinal) >= 0 || Path.IsPathRooted(id)) {
                return null;
            }

            lock (_cacheLock) {
                TzFile cached;
                if (_cache.TryGetValue(id, out cached)) {
                    return cached;
                }
            }

            TzFile result = null;
            foreach (string root in new[] { "/usr/share/zoneinfo/", "/usr/lib/zoneinfo/", "/etc/zoneinfo/" }) {
                string path = root + id;
                try {
                    if (File.Exists(path)) {
                        result = Parse(File.ReadAllBytes(path));
                        if (result != null) {
                            break;
                        }
                    }
                } catch (IOException) {
                } catch (UnauthorizedAccessException) {
                } catch (ArgumentException) {
                }
            }

            lock (_cacheLock) {
                _cache[id] = result;
            }
            return result;
        }

        /// <summary>
        /// A zone described by a POSIX TZ string with a daylight saving part ("EST5EDT",
        /// "CET-1CEST,M3.5.0,M10.5.0/3"), as glibc reads one when no zoneinfo file has that
        /// name. The transitions are worked out for every year a Time is likely to be asked
        /// about. Offsets are seconds east of UTC; a rule is null when the string gave none,
        /// and then the US rules glibc falls back on apply.
        /// </summary>
        internal static TzFile/*!*/ FromPosixRule(string/*!*/ stdName, int stdOffset, string/*!*/ dstName, int dstOffset,
            string startRule, string endRule) {
            if (startRule == null || endRule == null) {
                startRule = "M3.2.0";
                endRule = "M11.1.0";
            }

            // Evaluated for whatever year is asked about, rather than precomputed for a range of them;
            // a malformed rule still fails here, where the caller expects it to.
            PosixRuleDay(startRule, 2000);
            PosixRuleDay(endRule, 2000);
            var rule = new PosixRule(stdName, stdOffset, dstName, dstOffset, startRule, endRule);
            return new TzFile(new long[0], new byte[0], new[] { stdOffset }, new[] { false }, new[] { stdName }, rule);
        }

        /// <summary>
        /// A POSIX TZ rule with daylight saving time: "CET-1CEST,M3.5.0,M10.5.0/3". The start is
        /// given in standard time, the end in daylight saving time. Offsets are seconds east of UTC.
        /// </summary>
        internal sealed class PosixRule {
            internal readonly string/*!*/ StdName, DstName;
            internal readonly int StdOffset, DstOffset;
            private readonly string/*!*/ _start, _end;

            internal PosixRule(string/*!*/ stdName, int stdOffset, string/*!*/ dstName, int dstOffset, string/*!*/ start, string/*!*/ end) {
                StdName = stdName;
                StdOffset = stdOffset;
                DstName = dstName;
                DstOffset = dstOffset;
                _start = start;
                _end = end;
            }

            // The Gregorian calendar, weekdays included, repeats every 400 years (146097 days,
            // exactly 20871 weeks), so any year's transitions are those of one in 2000..2399 moved
            // by whole cycles - DateTime, which PosixRuleDay works with, stops at 9999.
            private const long CycleSeconds = 146097L * 86400L;

            private long Transition(string/*!*/ rule, long year, int offset) {
                long cycles = RubyTime.FloorDiv(year - 2000, 400);
                int reduced = (int)(year - cycles * 400);
                return PosixRuleDay(rule, reduced) - offset + cycles * CycleSeconds;
            }

            /// <summary>Whether daylight saving time is in force at the instant.</summary>
            internal bool IsDst(long unixSeconds) {
                long days = RubyTime.FloorDiv(unixSeconds + StdOffset, 86400);
                long year;
                int month, day;
                RubyTime.CivilFromDays(days, out year, out month, out day);

                // MRI (guess_local_offset) takes no daylight saving time into account before
                // 1916, the first year anywhere had it.
                if (year < 1916) {
                    return false;
                }

                // The last transition at or before the instant decides; one of the years either
                // side of it has one.
                long best = Int64.MinValue;
                bool dst = false;
                for (long y = year - 1; y <= year + 1; y++) {
                    long start = Transition(_start, y, StdOffset);
                    long end = Transition(_end, y, DstOffset);
                    if (start <= unixSeconds && start > best) {
                        best = start;
                        dst = true;
                    }
                    if (end <= unixSeconds && end > best) {
                        best = end;
                        dst = false;
                    }
                }
                return dst;
            }
        }

        /// <summary>
        /// Parses a TZ string such as a version 2+ zoneinfo file's footer: "CET-1CEST,M3.5.0,M10.5.0/3",
        /// "<+1030>-10:30<+11>-11,M10.1.0,M4.1.0". Returns null for one without daylight saving time
        /// (the last transition's type then holds for good) or one that cannot be read.
        /// </summary>
        internal static PosixRule TryParsePosixRule(string/*!*/ tz) {
            try {
                int i = 0;
                string stdName = ReadPosixName(tz, ref i);
                int? stdValue = ReadPosixOffset(tz, ref i);
                if (stdName == null || stdValue == null || i >= tz.Length) {
                    return null;
                }

                string dstName = ReadPosixName(tz, ref i);
                if (dstName == null) {
                    return null;
                }
                int stdOffset = -stdValue.Value;
                int? dstValue = ReadPosixOffset(tz, ref i);
                int dstOffset = (dstValue != null) ? -dstValue.Value : stdOffset + 3600;

                string startRule = "M3.2.0", endRule = "M11.1.0";
                if (i < tz.Length) {
                    if (tz[i] != ',') {
                        return null;
                    }
                    string[] rules = tz.Substring(i + 1).Split(',');
                    if (rules.Length != 2) {
                        return null;
                    }
                    startRule = rules[0];
                    endRule = rules[1];
                    PosixRuleDay(startRule, 2000);
                    PosixRuleDay(endRule, 2000);
                }
                return new PosixRule(stdName, stdOffset, dstName, dstOffset, startRule, endRule);
            } catch (FormatException) {
            } catch (OverflowException) {
            } catch (ArgumentException) {
            } catch (IndexOutOfRangeException) {
            }
            return null;
        }

        private static string ReadPosixName(string/*!*/ tz, ref int i) {
            int start = i;
            if (i < tz.Length && tz[i] == '<') {
                int close = tz.IndexOf('>', i);
                if (close < 0) {
                    return null;
                }
                i = close + 1;
                return tz.Substring(start + 1, close - start - 1);
            }
            while (i < tz.Length && Char.IsLetter(tz[i])) {
                i++;
            }
            return (i - start >= 3) ? tz.Substring(start, i - start) : null;
        }

        private static int? ReadPosixOffset(string/*!*/ tz, ref int i) {
            int start = i;
            if (i < tz.Length && (tz[i] == '+' || tz[i] == '-')) {
                i++;
            }
            while (i < tz.Length && (Char.IsDigit(tz[i]) || tz[i] == ':')) {
                i++;
            }
            if (i == start || !Char.IsDigit(tz[i - 1])) {
                i = start;
                return null;
            }
            return ParsePosixTime(tz.Substring(start, i - start));
        }

        /// <summary>
        /// The wall-clock second (counted from the epoch as if the wall clock were UTC) at which
        /// a POSIX rule date - "Mm.w.d", "Jn" or "n", with an optional "/time" - falls in a year.
        /// </summary>
        private static long PosixRuleDay(string/*!*/ rule, int year) {
            long time = 2 * 3600;
            int slash = rule.IndexOf('/');
            if (slash >= 0) {
                time = ParsePosixTime(rule.Substring(slash + 1));
                rule = rule.Substring(0, slash);
            }

            DateTime day;
            if (rule.StartsWith("M", StringComparison.Ordinal)) {
                string[] parts = rule.Substring(1).Split('.');
                int month = Int32.Parse(parts[0], CultureInfo.InvariantCulture);
                int week = Int32.Parse(parts[1], CultureInfo.InvariantCulture);
                int weekday = Int32.Parse(parts[2], CultureInfo.InvariantCulture);
                day = new DateTime(year, month, 1, 0, 0, 0, DateTimeKind.Utc);
                day = day.AddDays((weekday - (int)day.DayOfWeek + 7) % 7 + 7 * (week - 1));
                while (day.Month != month) {
                    day = day.AddDays(-7);
                }
            } else if (rule.StartsWith("J", StringComparison.Ordinal)) {
                // 1..365, February 29 is never counted
                int n = Int32.Parse(rule.Substring(1), CultureInfo.InvariantCulture);
                day = new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(n - 1);
                if (DateTime.IsLeapYear(year) && n >= 60) {
                    day = day.AddDays(1);
                }
            } else {
                // 0..365, February 29 is counted
                day = new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(Int32.Parse(rule, CultureInfo.InvariantCulture));
            }

            return (long)(day - RubyTime.Epoch).TotalSeconds + time;
        }

        internal static int ParsePosixTime(string/*!*/ value) {
            int sign = 1;
            if (value.StartsWith("-", StringComparison.Ordinal)) {
                sign = -1;
                value = value.Substring(1);
            } else if (value.StartsWith("+", StringComparison.Ordinal)) {
                value = value.Substring(1);
            }
            string[] parts = value.Split(':');
            int result = 0;
            for (int i = 0; i < 3; i++) {
                result = result * 60 + (i < parts.Length ? Int32.Parse(parts[i], CultureInfo.InvariantCulture) : 0);
            }
            return sign * result;
        }

        private static int ReadInt32(byte[]/*!*/ data, int offset) {
            return (data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3];
        }

        private static long ReadInt64(byte[]/*!*/ data, int offset) {
            long result = 0;
            for (int i = 0; i < 8; i++) {
                result = (result << 8) | data[offset + i];
            }
            return result;
        }

        private static TzFile Parse(byte[]/*!*/ data) {
            if (data.Length < 44 || data[0] != 'T' || data[1] != 'Z' || data[2] != 'i' || data[3] != 'f') {
                return null;
            }

            byte version = data[4];
            int pos = 20;

            int isUtcCount = ReadInt32(data, pos); pos += 4;
            int isStdCount = ReadInt32(data, pos); pos += 4;
            int leapCount = ReadInt32(data, pos); pos += 4;
            int timeCount = ReadInt32(data, pos); pos += 4;
            int typeCount = ReadInt32(data, pos); pos += 4;
            int charCount = ReadInt32(data, pos); pos += 4;

            if (version >= '2') {
                // Skip the 32-bit block entirely and use the 64-bit one, which is authoritative.
                int v1Size = timeCount * 5 + typeCount * 6 + charCount + leapCount * 8 + isStdCount + isUtcCount;
                pos += v1Size;
                if (pos + 44 > data.Length ||
                    data[pos] != 'T' || data[pos + 1] != 'Z' || data[pos + 2] != 'i' || data[pos + 3] != 'f') {
                    return null;
                }
                pos += 20;
                isUtcCount = ReadInt32(data, pos); pos += 4;
                isStdCount = ReadInt32(data, pos); pos += 4;
                leapCount = ReadInt32(data, pos); pos += 4;
                timeCount = ReadInt32(data, pos); pos += 4;
                typeCount = ReadInt32(data, pos); pos += 4;
                charCount = ReadInt32(data, pos); pos += 4;

                // The footer after the 64-bit block is the POSIX TZ string for every time after the
                // last transition. The table stops in 2037 (and a "slim" file stops at the zone's
                // last rule change), so without it daylight saving time ended there for good.
                PosixRule rule = null;
                long footer = (long)pos + (long)timeCount * 9 + (long)typeCount * 6 + charCount + (long)leapCount * 12 + isStdCount + isUtcCount;
                if (footer < data.Length && data[footer] == '\n') {
                    int end = Array.IndexOf(data, (byte)'\n', (int)footer + 1);
                    if (end > footer + 1) {
                        rule = TryParsePosixRule(System.Text.Encoding.ASCII.GetString(data, (int)footer + 1, end - (int)footer - 1));
                    }
                }

                return ParseBlock(data, pos, timeCount, typeCount, charCount, true, rule);
            }

            return ParseBlock(data, pos, timeCount, typeCount, charCount, false, null);
        }

        private static TzFile ParseBlock(byte[]/*!*/ data, int pos, int timeCount, int typeCount, int charCount, bool wide, PosixRule rule) {
            if (timeCount < 0 || typeCount <= 0 || charCount < 0) {
                return null;
            }

            int timeSize = wide ? 8 : 4;
            long needed = (long)timeCount * (timeSize + 1) + (long)typeCount * 6 + charCount;
            if (pos + needed > data.Length) {
                return null;
            }

            long[] transitions = new long[timeCount];
            for (int i = 0; i < timeCount; i++) {
                transitions[i] = wide ? ReadInt64(data, pos) : ReadInt32(data, pos);
                pos += timeSize;
            }

            byte[] typeIndex = new byte[timeCount];
            for (int i = 0; i < timeCount; i++) {
                typeIndex[i] = data[pos++];
            }

            int[] offsets = new int[typeCount];
            bool[] isDst = new bool[typeCount];
            int[] abbrIndex = new int[typeCount];
            for (int i = 0; i < typeCount; i++) {
                offsets[i] = ReadInt32(data, pos); pos += 4;
                isDst[i] = data[pos++] != 0;
                abbrIndex[i] = data[pos++];
            }

            string chars = System.Text.Encoding.ASCII.GetString(data, pos, charCount);
            string[] abbreviations = new string[typeCount];
            for (int i = 0; i < typeCount; i++) {
                int start = abbrIndex[i];
                if (start < 0 || start >= chars.Length) {
                    abbreviations[i] = "";
                    continue;
                }
                int end = chars.IndexOf('\0', start);
                abbreviations[i] = (end < 0) ? chars.Substring(start) : chars.Substring(start, end - start);
            }

            return new TzFile(transitions, typeIndex, offsets, isDst, abbreviations, rule);
        }

        private int FindType(long unixSeconds) {
            if (_rule != null && (_transitions.Length == 0 || unixSeconds >= _transitions[_transitions.Length - 1])) {
                return _rule.IsDst(unixSeconds) ? _ruleDstType : _ruleStdType;
            }

            if (_transitions.Length == 0 || unixSeconds < _transitions[0]) {
                return _defaultType;
            }

            int lo = 0, hi = _transitions.Length - 1;
            while (lo < hi) {
                int mid = lo + (hi - lo + 1) / 2;
                if (_transitions[mid] <= unixSeconds) {
                    lo = mid;
                } else {
                    hi = mid - 1;
                }
            }
            int type = _typeIndex[lo];
            return (type < _offsets.Length) ? type : _defaultType;
        }

        internal int GetOffset(long unixSeconds) {
            return _offsets[FindType(unixSeconds)];
        }

        internal string GetAbbreviation(long unixSeconds) {
            string result = _abbreviations[FindType(unixSeconds)];
            return String.IsNullOrEmpty(result) ? null : result;
        }

        internal bool IsDaylightSavingTime(long unixSeconds) {
            return _isDst[FindType(unixSeconds)];
        }
    }
}

namespace IronRuby.Builtins {

    /// <summary>
    /// A time zone as Ruby sees it. Backed by the zoneinfo file when one exists, because that
    /// carries the DST transitions and the POSIX abbreviations that Ruby reports; otherwise a
    /// plain fixed offset parsed out of a POSIX TZ string.
    /// </summary>
    public sealed class RubyTimeZone {
        private readonly TzFile _file;          // null for a fixed-offset zone
        private readonly long _fixedOffset;     // seconds east of UTC
        private readonly string/*!*/ _name;

        public static readonly RubyTimeZone/*!*/ Utc = new RubyTimeZone(null, 0, "UTC");

        private RubyTimeZone(TzFile file, long fixedOffset, string/*!*/ name) {
            _file = file;
            _fixedOffset = fixedOffset;
            _name = name;
        }

        internal static RubyTimeZone/*!*/ MakeFixed(long offsetSeconds, string/*!*/ name) {
            return new RubyTimeZone(null, offsetSeconds, name);
        }

        internal static RubyTimeZone/*!*/ FromPosixRule(string/*!*/ stdName, long stdOffset, string/*!*/ dstName, long dstOffset,
            string startRule, string endRule) {
            TzFile file = TzFile.FromPosixRule(stdName, (int)stdOffset, dstName, (int)dstOffset, startRule, endRule);
            return new RubyTimeZone(file, 0, stdName);
        }

        internal static RubyTimeZone FromId(string/*!*/ id) {
            TzFile file = TzFile.TryLoad(id);
            return (file != null) ? new RubyTimeZone(file, 0, id) : null;
        }

        /// <summary>The machine's zone, used when TZ is unset.</summary>
        internal static RubyTimeZone/*!*/ Machine() {
            TzFile file = TzFile.TryLoadFile("/etc/localtime");
            if (file != null) {
                return new RubyTimeZone(file, 0, System.TimeZoneInfo.Local.Id);
            }
            var local = System.TimeZoneInfo.Local;
            return MakeFixed((long)local.BaseUtcOffset.TotalSeconds, local.StandardName);
        }

        internal long GetOffset(long unixSeconds) {
            return (_file != null) ? _file.GetOffset(unixSeconds) : _fixedOffset;
        }

        /// <summary>
        /// The offset that applies to a wall-clock reading. The offsets in force a day either side
        /// are the candidates; one fits if the instant it gives has that offset. As in MRI, a
        /// reading that occurs twice (the clocks went back) is the later instant (the earlier, daylight
        /// saving one with <paramref name="preferDst"/>), and one that
        /// never occurs (the clocks went forward) is taken with the offset from before the change.
        /// </summary>
        internal long GetOffsetForWallClock(long wallSeconds, bool preferDst = false) {
            if (_file == null) {
                return _fixedOffset;
            }
            long before = _file.GetOffset(wallSeconds - 86400);
            long after = _file.GetOffset(wallSeconds + 86400);
            bool beforeFits = _file.GetOffset(wallSeconds - before) == before;
            bool afterFits = _file.GetOffset(wallSeconds - after) == after;
            if (beforeFits && afterFits) {
                return preferDst ? Math.Max(before, after) : Math.Min(before, after);
            }
            if (afterFits) {
                return after;
            }
            if (beforeFits) {
                return before;
            }
            // neither fits: a gap, or more than one change within the day
            long guess = _file.GetOffset(wallSeconds);
            long second = _file.GetOffset(wallSeconds - guess);
            return (_file.GetOffset(wallSeconds - second) == second) ? second : before;
        }

        internal string/*!*/ GetAbbreviation(long unixSeconds) {
            if (_file != null) {
                string result = _file.GetAbbreviation(unixSeconds);
                if (result != null) {
                    return result;
                }
            }
            return _name;
        }

        internal bool IsDaylightSavingTime(long unixSeconds) {
            return _file != null && _file.IsDaylightSavingTime(unixSeconds);
        }

        internal string/*!*/ Name {
            get { return _name; }
        }
    }
}
