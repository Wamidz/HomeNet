using System.Globalization;
using System.Text;

namespace HomeScript.Runtime.Builtins
{
    // A Date instance: a time value in milliseconds since 1970-01-01T00:00:00Z, or NaN for an invalid date.
    public sealed class JsDate : JsObject
    {
        public double TimeValue { get; set; }

        public JsDate(JsObject? prototype, double timeValue) : base(prototype)
        {
            TimeValue = timeValue;
        }

        public override string ClassName => "Date";
    }

    // The time arithmetic of ECMA-262 section 21.4.1, plus local time zone conversion through TimeZoneInfo.
    public static class DateMath
    {
        public const double MsPerDay = 86400000;
        public const double MsPerHour = 3600000;
        public const double MsPerMinute = 60000;
        public const double MsPerSecond = 1000;

        public static double Day(double t) => Math.Floor(t / MsPerDay);
        public static double TimeWithinDay(double t) => Mod(t, MsPerDay);
        private static double Mod(double a, double b)
        {
            double r = a % b;
            return r < 0 ? r + b : r;
        }

        public static double DaysInYear(double y) => (y % 4 != 0) ? 365 : (y % 100 != 0) ? 366 : (y % 400 != 0) ? 365 : 366;
        public static double DayFromYear(double y) => 365 * (y - 1970) + Math.Floor((y - 1969) / 4) - Math.Floor((y - 1901) / 100) + Math.Floor((y - 1601) / 400);
        public static double TimeFromYear(double y) => MsPerDay * DayFromYear(y);

        public static double YearFromTime(double t)
        {
            double y = Math.Floor(t / (MsPerDay * 365.2425)) + 1970;
            while (TimeFromYear(y) > t) y--;
            while (TimeFromYear(y + 1) <= t) y++;
            return y;
        }

        public static bool InLeapYear(double t) => DaysInYear(YearFromTime(t)) == 366;
        public static double DayWithinYear(double t) => Day(t) - DayFromYear(YearFromTime(t));

        private static readonly int[] CumulativeDays = { 0, 31, 59, 90, 120, 151, 181, 212, 243, 273, 304, 334, 365 };

        private static double MonthStart(int month, bool leap) => CumulativeDays[month] + (leap && month >= 2 ? 1 : 0);

        public static double MonthFromTime(double t)
        {
            double d = DayWithinYear(t);
            bool leap = InLeapYear(t);
            for (int m = 0; m < 11; m++)
            {
                if (d < MonthStart(m + 1, leap)) return m;
            }
            return 11;
        }

        public static double DateFromTime(double t)
        {
            double d = DayWithinYear(t);
            bool leap = InLeapYear(t);
            int m = (int)MonthFromTime(t);
            return d - MonthStart(m, leap) + 1;
        }

        public static double WeekDay(double t) => Mod(Day(t) + 4, 7);
        public static double HourFromTime(double t) => Mod(Math.Floor(t / MsPerHour), 24);
        public static double MinFromTime(double t) => Mod(Math.Floor(t / MsPerMinute), 60);
        public static double SecFromTime(double t) => Mod(Math.Floor(t / MsPerSecond), 60);
        public static double MsFromTime(double t) => Mod(t, MsPerSecond);

        private static double ToInteger(double d) => double.IsNaN(d) ? 0 : Math.Truncate(d);

        public static double MakeTime(double hour, double min, double sec, double ms)
        {
            if (!double.IsFinite(hour) || !double.IsFinite(min) || !double.IsFinite(sec) || !double.IsFinite(ms)) return double.NaN;
            return ToInteger(hour) * MsPerHour + ToInteger(min) * MsPerMinute + ToInteger(sec) * MsPerSecond + ToInteger(ms);
        }

        public static double MakeDay(double year, double month, double date)
        {
            if (!double.IsFinite(year) || !double.IsFinite(month) || !double.IsFinite(date)) return double.NaN;
            double y = ToInteger(year), m = ToInteger(month), dt = ToInteger(date);
            double ym = y + Math.Floor(m / 12);
            if (Math.Abs(ym) > 400000) return double.NaN;
            int mn = (int)Mod(m, 12);
            double day = DayFromYear(ym) + MonthStart(mn, DaysInYear(ym) == 366);
            return day + dt - 1;
        }

        public static double MakeDate(double day, double time)
        {
            if (!double.IsFinite(day) || !double.IsFinite(time)) return double.NaN;
            double tv = day * MsPerDay + time;
            return double.IsFinite(tv) ? tv : double.NaN;
        }

        public static double TimeClip(double time)
        {
            if (!double.IsFinite(time) || Math.Abs(time) > 8.64e15) return double.NaN;
            return ToInteger(time) + 0.0; // +0.0 turns -0 into +0
        }

        // ------------------------------------------------------------------ local time

        // Offset of local time from UTC (ms) at the UTC instant t.
        public static double LocalOffset(double t)
        {
            if (double.IsNaN(t)) return 0;
            double clamped = Math.Clamp(t, -62135596800000, 253402300799000); // DateTime's range
            DateTime utc = DateTime.UnixEpoch.AddMilliseconds(clamped);
            return TimeZoneInfo.Local.GetUtcOffset(utc).TotalMilliseconds;
        }

        public static double LocalTime(double t) => t + LocalOffset(t);

        // UTC(t): converts a local time value back to UTC.
        public static double Utc(double localTime)
        {
            if (!double.IsFinite(localTime)) return double.NaN;
            double guess = localTime - LocalOffset(localTime);
            return localTime - LocalOffset(guess);
        }

        public static string TimeZoneName(double t)
        {
            double clamped = Math.Clamp(t, -62135596800000, 253402300799000);
            DateTime utc = DateTime.UnixEpoch.AddMilliseconds(clamped);
            TimeZoneInfo tz = TimeZoneInfo.Local;
            return tz.IsDaylightSavingTime(utc) ? tz.DaylightName : tz.StandardName;
        }

        public static double Now() => Math.Floor((DateTime.UtcNow - DateTime.UnixEpoch).TotalMilliseconds);

        // ------------------------------------------------------------------ formatting

        public static readonly string[] DayNames = { "Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat" };
        public static readonly string[] MonthNames = { "Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec" };

        private static string Pad(double v, int width) => ((long)v).ToString(CultureInfo.InvariantCulture).PadLeft(width, '0');

        private static string YearString(double y) => y >= 0 ? Pad(y, 4) : "-" + Pad(-y, 6);

        // "Tue Dec 09 2026"
        public static string DateString(double local) =>
            $"{DayNames[(int)WeekDay(local)]} {MonthNames[(int)MonthFromTime(local)]} {Pad(DateFromTime(local), 2)} {YearString(YearFromTime(local))}";

        // "16:19:57 GMT+0100 (Central European Standard Time)"
        public static string TimeString(double tv)
        {
            double local = LocalTime(tv);
            double offset = LocalOffset(tv) / MsPerMinute;
            string sign = offset >= 0 ? "+" : "-";
            double abs = Math.Abs(offset);
            return $"{Pad(HourFromTime(local), 2)}:{Pad(MinFromTime(local), 2)}:{Pad(SecFromTime(local), 2)} GMT{sign}{Pad(Math.Floor(abs / 60), 2)}{Pad(abs % 60, 2)} ({TimeZoneName(tv)})";
        }

        public static string ToDateString(double tv) => double.IsNaN(tv) ? "Invalid Date" : DateString(LocalTime(tv)) + " " + TimeString(tv);

        public static string ToUtcString(double tv)
        {
            if (double.IsNaN(tv)) return "Invalid Date";
            return $"{DayNames[(int)WeekDay(tv)]}, {Pad(DateFromTime(tv), 2)} {MonthNames[(int)MonthFromTime(tv)]} {YearString(YearFromTime(tv))} " +
                   $"{Pad(HourFromTime(tv), 2)}:{Pad(MinFromTime(tv), 2)}:{Pad(SecFromTime(tv), 2)} GMT";
        }

        public static string ToIsoString(double tv)
        {
            double y = YearFromTime(tv);
            string year = y >= 0 && y <= 9999 ? Pad(y, 4) : (y < 0 ? "-" : "+") + Pad(Math.Abs(y), 6);
            return $"{year}-{Pad(MonthFromTime(tv) + 1, 2)}-{Pad(DateFromTime(tv), 2)}T{Pad(HourFromTime(tv), 2)}:{Pad(MinFromTime(tv), 2)}:{Pad(SecFromTime(tv), 2)}.{Pad(MsFromTime(tv), 3)}Z";
        }

        // en-US style locale strings: "12/9/2026", "4:19:57 PM", "12/9/2026, 4:19:57 PM"
        public static string ToLocaleDateString(double tv)
        {
            if (double.IsNaN(tv)) return "Invalid Date";
            double l = LocalTime(tv);
            return $"{MonthFromTime(l) + 1}/{DateFromTime(l)}/{YearFromTime(l)}";
        }

        public static string ToLocaleTimeString(double tv)
        {
            if (double.IsNaN(tv)) return "Invalid Date";
            double l = LocalTime(tv);
            double h = HourFromTime(l);
            double h12 = h % 12 == 0 ? 12 : h % 12;
            return $"{h12}:{Pad(MinFromTime(l), 2)}:{Pad(SecFromTime(l), 2)} {(h < 12 ? "AM" : "PM")}";
        }

        // ------------------------------------------------------------------ parsing

        // Date.parse: the ISO format from the spec, then the formats browsers accept in practice
        // ("Tue Dec 09 2026 16:19:57 GMT+0100", "Tue, 09 Dec 2026 16:19:57 GMT", "Dec 9, 2026", "12/9/2026 4:00 PM").
        public static double Parse(string input)
        {
            string s = input.Trim();
            if (s.Length == 0) return double.NaN;
            double iso = ParseIso(s);
            if (!double.IsNaN(iso) || LooksIso(s)) return iso;
            return ParseLegacy(s);
        }

        private static bool LooksIso(string s) =>
            s.Length >= 7 && (char.IsAsciiDigit(s[0]) || s[0] == '+' || s[0] == '-') && s.Length > 4 && s[4] == '-' && char.IsAsciiDigit(s[1]);

        private static double ParseIso(string s)
        {
            int i = 0;
            bool ReadDigits(int count, out int value)
            {
                value = 0;
                if (i + count > s.Length) return false;
                for (int k = 0; k < count; k++)
                {
                    char c = s[i + k];
                    if (!char.IsAsciiDigit(c)) return false;
                    value = value * 10 + (c - '0');
                }
                i += count;
                return true;
            }

            int year;
            if (s[0] == '+' || s[0] == '-')
            {
                bool negative = s[0] == '-';
                i = 1;
                if (!ReadDigits(6, out year)) return double.NaN;
                if (negative && year == 0) return double.NaN;
                if (negative) year = -year;
            }
            else if (!ReadDigits(4, out year))
            {
                return double.NaN;
            }

            int month = 1, day = 1, hour = 0, minute = 0, second = 0, ms = 0;
            bool hasTime = false, hasOffset = false;
            double offsetMinutes = 0;

            if (i < s.Length && s[i] == '-')
            {
                i++;
                if (!ReadDigits(2, out month)) return double.NaN;
                if (i < s.Length && s[i] == '-')
                {
                    i++;
                    if (!ReadDigits(2, out day)) return double.NaN;
                }
            }
            if (i < s.Length && (s[i] == 'T' || s[i] == 't' || s[i] == ' '))
            {
                i++;
                hasTime = true;
                if (!ReadDigits(2, out hour)) return double.NaN;
                if (i >= s.Length || s[i] != ':') return double.NaN;
                i++;
                if (!ReadDigits(2, out minute)) return double.NaN;
                if (i < s.Length && s[i] == ':')
                {
                    i++;
                    if (!ReadDigits(2, out second)) return double.NaN;
                    if (i < s.Length && (s[i] == '.' || s[i] == ','))
                    {
                        i++;
                        int start = i;
                        double frac = 0, scale = 100;
                        while (i < s.Length && char.IsAsciiDigit(s[i]))
                        {
                            frac += (s[i] - '0') * scale;
                            scale /= 10;
                            i++;
                        }
                        if (i == start) return double.NaN;
                        ms = (int)Math.Floor(frac);
                    }
                }
            }
            if (i < s.Length)
            {
                if (s[i] == 'Z' || s[i] == 'z')
                {
                    hasOffset = true;
                    i++;
                }
                else if ((s[i] == '+' || s[i] == '-') && hasTime)
                {
                    int sign = s[i] == '-' ? -1 : 1;
                    i++;
                    if (!ReadDigits(2, out int oh)) return double.NaN;
                    if (i < s.Length && s[i] == ':') i++;
                    if (!ReadDigits(2, out int om)) return double.NaN;
                    hasOffset = true;
                    offsetMinutes = sign * (oh * 60 + om);
                }
            }
            if (i != s.Length) return double.NaN;
            if (month < 1 || month > 12 || day < 1 || day > 31 || hour > 24 || minute > 59 || second > 59) return double.NaN;
            if (hour == 24 && (minute != 0 || second != 0 || ms != 0)) return double.NaN;
            double daysInMonth = MonthStart(month, DaysInYear(year) == 366) - MonthStart(month - 1, DaysInYear(year) == 366);
            if (day > daysInMonth) return double.NaN;

            double t = MakeDate(MakeDay(year, month - 1, day), MakeTime(hour, minute, second, ms));
            if (hasOffset) t -= offsetMinutes * MsPerMinute;
            else if (hasTime) t = Utc(t); // date-time forms without an offset are local time; date-only forms are UTC
            return TimeClip(t);
        }

        private static double ParseLegacy(string s)
        {
            var numbers = new List<int>();
            int year = int.MinValue, month = -1, day = -1;
            int hour = -1, minute = 0, second = 0, ms = 0;
            bool pm = false, am = false;
            double? offsetMinutes = null;

            int i = 0;
            while (i < s.Length)
            {
                char c = s[i];
                if (char.IsWhiteSpace(c) || c == ',')
                {
                    i++;
                    continue;
                }
                if (c == '(')
                {
                    int close = s.IndexOf(')', i);
                    i = close < 0 ? s.Length : close + 1;
                    continue;
                }
                if (char.IsAsciiDigit(c))
                {
                    int start = i;
                    while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
                    int value = int.Parse(s.AsSpan(start, Math.Min(i - start, 9)), NumberStyles.None, CultureInfo.InvariantCulture);
                    if (i < s.Length && s[i] == ':' && hour < 0)
                    {
                        // Time: h:mm[:ss[.ms]]
                        hour = value;
                        i++;
                        int mStart = i;
                        while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
                        if (i == mStart) return double.NaN;
                        minute = int.Parse(s.AsSpan(mStart, i - mStart), NumberStyles.None, CultureInfo.InvariantCulture);
                        if (i < s.Length && s[i] == ':')
                        {
                            i++;
                            int sStart = i;
                            while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
                            if (i == sStart) return double.NaN;
                            second = int.Parse(s.AsSpan(sStart, i - sStart), NumberStyles.None, CultureInfo.InvariantCulture);
                            if (i < s.Length && s[i] == '.')
                            {
                                i++;
                                int fStart = i;
                                while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
                                string frac = (s.Substring(fStart, i - fStart) + "000").Substring(0, 3);
                                ms = int.Parse(frac, CultureInfo.InvariantCulture);
                            }
                        }
                        continue;
                    }
                    if (i < s.Length && (s[i] == '/' || s[i] == '-') && numbers.Count == 0 && month < 0)
                    {
                        // m/d/y or y/m/d
                        var parts = new List<int> { value };
                        char sep = s[i];
                        while (i < s.Length && s[i] == sep)
                        {
                            i++;
                            int pStart = i;
                            while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
                            if (i == pStart) return double.NaN;
                            parts.Add(int.Parse(s.AsSpan(pStart, Math.Min(i - pStart, 9)), NumberStyles.None, CultureInfo.InvariantCulture));
                        }
                        if (parts.Count < 2) return double.NaN;
                        if (parts[0] > 31)
                        {
                            year = parts[0];
                            month = parts[1] - 1;
                            day = parts.Count > 2 ? parts[2] : 1;
                        }
                        else
                        {
                            month = parts[0] - 1;
                            day = parts[1];
                            if (parts.Count > 2) year = parts[2];
                        }
                        continue;
                    }
                    numbers.Add(value);
                    continue;
                }
                if (c == '+' || c == '-')
                {
                    // Time zone offset (+0100, -05:00) after GMT/UTC or a time
                    int sign = c == '-' ? -1 : 1;
                    i++;
                    int oStart = i;
                    while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
                    int digits = i - oStart;
                    if (digits == 0) continue;
                    int raw = int.Parse(s.AsSpan(oStart, Math.Min(digits, 9)), NumberStyles.None, CultureInfo.InvariantCulture);
                    int oh, om = 0;
                    if (i < s.Length && s[i] == ':')
                    {
                        i++;
                        int mStart = i;
                        while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
                        oh = raw;
                        if (i > mStart) om = int.Parse(s.AsSpan(mStart, i - mStart), NumberStyles.None, CultureInfo.InvariantCulture);
                    }
                    else if (digits <= 2)
                    {
                        oh = raw;
                    }
                    else
                    {
                        oh = raw / 100;
                        om = raw % 100;
                    }
                    offsetMinutes = sign * (oh * 60 + om);
                    continue;
                }
                if (char.IsLetter(c))
                {
                    int start = i;
                    while (i < s.Length && (char.IsLetter(s[i]) || s[i] == '.')) i++;
                    string word = s.Substring(start, i - start).TrimEnd('.').ToLowerInvariant();
                    if (word == "am" || word == "a") am = true;
                    else if (word == "pm" || word == "p") pm = true;
                    else if (word is "z" or "gmt" or "utc" or "ut") offsetMinutes ??= 0;
                    else if (word is "est" or "edt" or "cst" or "cdt" or "mst" or "mdt" or "pst" or "pdt")
                    {
                        offsetMinutes = word switch
                        {
                            "est" => -300, "edt" => -240, "cst" => -360, "cdt" => -300,
                            "mst" => -420, "mdt" => -360, "pst" => -480, _ => -420
                        };
                    }
                    else if (word.Length >= 3)
                    {
                        int m = Array.FindIndex(MonthNames, n => word.StartsWith(n.ToLowerInvariant(), StringComparison.Ordinal));
                        if (m >= 0) month = m;
                        else if (Array.FindIndex(DayNames, n => word.StartsWith(n.ToLowerInvariant(), StringComparison.Ordinal)) < 0 && word != "t") return double.NaN;
                    }
                    else if (word != "t")
                    {
                        return double.NaN;
                    }
                    continue;
                }
                i++; // other punctuation
            }

            // Assign remaining bare numbers: day and year around a month name
            foreach (int n in numbers)
            {
                if (month >= 0 && day < 0 && n <= 31) day = n;
                else if (year == int.MinValue) year = n;
                else if (day < 0 && n <= 31) day = n;
                else return double.NaN;
            }
            if (year == int.MinValue || month < 0) return double.NaN;
            if (day < 0) day = 1;
            if (year >= 0 && year < 50 && numbers.Count > 0) year += 2000;
            else if (year >= 50 && year < 100) year += 1900;

            if (hour < 0) hour = 0;
            if (pm && hour < 12) hour += 12;
            if (am && hour == 12) hour = 0;
            if (hour > 24 || minute > 59 || second > 59 || day > 31 || month > 11) return double.NaN;

            double t = MakeDate(MakeDay(year, month, day), MakeTime(hour, minute, second, ms));
            t = offsetMinutes.HasValue ? t - offsetMinutes.Value * MsPerMinute : Utc(t);
            return TimeClip(t);
        }
    }

    // The Date constructor and Date.prototype.
    internal static class DateBuiltins
    {
        public static void Install(Realm realm)
        {
            var proto = new JsObject(realm.ObjectPrototype);
            realm.DatePrototype = proto;

            NativeFunction ctor = realm.DefineConstructor("Date", 7, proto,
                (thisValue, args) => DateMath.ToDateString(DateMath.Now()),
                (args, newTarget) => new JsDate(realm.PrototypeFromConstructor(newTarget, proto), ConstructTimeValue(realm, args)));

            realm.DefineMethod(ctor, "now", 0, (t, args) => DateMath.Now());
            realm.DefineMethod(ctor, "parse", 1, (t, args) => DateMath.Parse(TypeConverter.ToString(realm, Realm.Arg(args, 0))));
            realm.DefineMethod(ctor, "UTC", 7, (t, args) =>
            {
                double[] f = Fields(realm, args, defaults: new double[] { double.NaN, 0, 1, 0, 0, 0, 0 });
                return DateMath.TimeClip(DateMath.MakeDate(DateMath.MakeDay(FullYear(f[0]), f[1], f[2]), DateMath.MakeTime(f[3], f[4], f[5], f[6])));
            });

            double TV(JsValue t)
            {
                if (t.IsObject && t.AsObject is JsDate d) return d.TimeValue;
                throw realm.TypeError("this is not a Date object.");
            }
            JsDate This(JsValue t) => t.IsObject && t.AsObject is JsDate d ? d : throw realm.TypeError("this is not a Date object.");

            void Getter(string name, Func<double, double> part, bool local)
            {
                realm.DefineMethod(proto, name, 0, (t, args) =>
                {
                    double tv = TV(t);
                    if (double.IsNaN(tv)) return double.NaN;
                    return part(local ? DateMath.LocalTime(tv) : tv);
                });
            }

            Getter("getDate", DateMath.DateFromTime, true);
            Getter("getDay", DateMath.WeekDay, true);
            Getter("getFullYear", DateMath.YearFromTime, true);
            Getter("getHours", DateMath.HourFromTime, true);
            Getter("getMilliseconds", DateMath.MsFromTime, true);
            Getter("getMinutes", DateMath.MinFromTime, true);
            Getter("getMonth", DateMath.MonthFromTime, true);
            Getter("getSeconds", DateMath.SecFromTime, true);
            Getter("getYear", t => DateMath.YearFromTime(t) - 1900, true);
            Getter("getUTCDate", DateMath.DateFromTime, false);
            Getter("getUTCDay", DateMath.WeekDay, false);
            Getter("getUTCFullYear", DateMath.YearFromTime, false);
            Getter("getUTCHours", DateMath.HourFromTime, false);
            Getter("getUTCMilliseconds", DateMath.MsFromTime, false);
            Getter("getUTCMinutes", DateMath.MinFromTime, false);
            Getter("getUTCMonth", DateMath.MonthFromTime, false);
            Getter("getUTCSeconds", DateMath.SecFromTime, false);

            realm.DefineMethod(proto, "getTime", 0, (t, args) => TV(t));
            realm.DefineMethod(proto, "valueOf", 0, (t, args) => TV(t));
            realm.DefineMethod(proto, "getTimezoneOffset", 0, (t, args) =>
            {
                double tv = TV(t);
                return double.IsNaN(tv) ? double.NaN : -DateMath.LocalOffset(tv) / DateMath.MsPerMinute;
            });
            realm.DefineMethod(proto, "setTime", 1, (t, args) =>
            {
                JsDate d = This(t);
                d.TimeValue = DateMath.TimeClip(TypeConverter.ToNumber(realm, Realm.Arg(args, 0)));
                return d.TimeValue;
            });

            // Setters: fields are ms, sec, min, hour (time part) or date, month, year (date part)
            DefineSetter(realm, proto, "setMilliseconds", 1, local: true, Field.Ms);
            DefineSetter(realm, proto, "setSeconds", 2, local: true, Field.Sec);
            DefineSetter(realm, proto, "setMinutes", 3, local: true, Field.Min);
            DefineSetter(realm, proto, "setHours", 4, local: true, Field.Hour);
            DefineSetter(realm, proto, "setDate", 1, local: true, Field.Date);
            DefineSetter(realm, proto, "setMonth", 2, local: true, Field.Month);
            DefineSetter(realm, proto, "setFullYear", 3, local: true, Field.Year);
            DefineSetter(realm, proto, "setUTCMilliseconds", 1, local: false, Field.Ms);
            DefineSetter(realm, proto, "setUTCSeconds", 2, local: false, Field.Sec);
            DefineSetter(realm, proto, "setUTCMinutes", 3, local: false, Field.Min);
            DefineSetter(realm, proto, "setUTCHours", 4, local: false, Field.Hour);
            DefineSetter(realm, proto, "setUTCDate", 1, local: false, Field.Date);
            DefineSetter(realm, proto, "setUTCMonth", 2, local: false, Field.Month);
            DefineSetter(realm, proto, "setUTCFullYear", 3, local: false, Field.Year);
            realm.DefineMethod(proto, "setYear", 1, (t, args) =>
            {
                JsDate d = This(t);
                double y = TypeConverter.ToNumber(realm, Realm.Arg(args, 0));
                if (double.IsNaN(y))
                {
                    d.TimeValue = double.NaN;
                    return double.NaN;
                }
                double local = double.IsNaN(d.TimeValue) ? 0 : DateMath.LocalTime(d.TimeValue);
                double yi = Math.Truncate(y);
                if (yi >= 0 && yi <= 99) yi += 1900;
                double day = DateMath.MakeDay(yi, DateMath.MonthFromTime(local), DateMath.DateFromTime(local));
                d.TimeValue = DateMath.TimeClip(DateMath.Utc(DateMath.MakeDate(day, DateMath.TimeWithinDay(local))));
                return d.TimeValue;
            });

            realm.DefineMethod(proto, "toString", 0, (t, args) => DateMath.ToDateString(TV(t)));
            realm.DefineMethod(proto, "toDateString", 0, (t, args) =>
            {
                double tv = TV(t);
                return double.IsNaN(tv) ? "Invalid Date" : DateMath.DateString(DateMath.LocalTime(tv));
            });
            realm.DefineMethod(proto, "toTimeString", 0, (t, args) =>
            {
                double tv = TV(t);
                return double.IsNaN(tv) ? "Invalid Date" : DateMath.TimeString(tv);
            });
            NativeFunction toUtc = realm.DefineMethod(proto, "toUTCString", 0, (t, args) => DateMath.ToUtcString(TV(t)));
            proto.DefineData("toGMTString", toUtc);
            realm.DefineMethod(proto, "toISOString", 0, (t, args) =>
            {
                double tv = TV(t);
                if (double.IsNaN(tv)) throw realm.RangeError("Invalid time value");
                return DateMath.ToIsoString(tv);
            });
            realm.DefineMethod(proto, "toJSON", 1, (t, args) =>
            {
                JsObject o = TypeConverter.ToObject(realm, t);
                JsValue tv = TypeConverter.ToPrimitive(realm, o, TypeConverter.Hint.Number);
                if (tv.IsNumber && !double.IsFinite(tv.AsNumber)) return JsValue.Null;
                return realm.Invoke(o, "toISOString");
            });
            realm.DefineMethod(proto, "toLocaleString", 0, (t, args) =>
            {
                double tv = TV(t);
                return double.IsNaN(tv) ? "Invalid Date" : DateMath.ToLocaleDateString(tv) + ", " + DateMath.ToLocaleTimeString(tv);
            });
            realm.DefineMethod(proto, "toLocaleDateString", 0, (t, args) => DateMath.ToLocaleDateString(TV(t)));
            realm.DefineMethod(proto, "toLocaleTimeString", 0, (t, args) => DateMath.ToLocaleTimeString(TV(t)));

            NativeFunction toPrimitive = realm.CreateFunction("[Symbol.toPrimitive]", 1, (t, args) =>
            {
                if (!t.IsObject) throw realm.TypeError("Date.prototype[Symbol.toPrimitive] called on non-object");
                JsValue hint = Realm.Arg(args, 0);
                string h = hint.IsString ? hint.AsString : string.Empty;
                return h switch
                {
                    "string" or "default" => TypeConverter.OrdinaryToPrimitive(realm, t.AsObject, TypeConverter.Hint.String),
                    "number" => TypeConverter.OrdinaryToPrimitive(realm, t.AsObject, TypeConverter.Hint.Number),
                    _ => throw realm.TypeError("Invalid hint: " + h)
                };
            });
            proto.DefineData(JsSymbol.ToPrimitive, toPrimitive, PropertyFlags.Configurable);
        }

        private static double FullYear(double y)
        {
            if (double.IsNaN(y)) return y;
            double yi = Math.Truncate(y);
            return yi >= 0 && yi <= 99 ? 1900 + yi : y;
        }

        private static double[] Fields(Realm realm, JsValue[] args, double[] defaults)
        {
            var f = (double[])defaults.Clone();
            for (int i = 0; i < args.Length && i < f.Length; i++) f[i] = TypeConverter.ToNumber(realm, args[i]);
            return f;
        }

        private static double ConstructTimeValue(Realm realm, JsValue[] args)
        {
            if (args.Length == 0) return DateMath.Now();
            if (args.Length == 1)
            {
                JsValue v = args[0];
                if (v.IsObject && v.AsObject is JsDate other) return other.TimeValue;
                JsValue p = TypeConverter.ToPrimitive(realm, v);
                if (p.IsString) return DateMath.Parse(p.AsString);
                return DateMath.TimeClip(TypeConverter.ToNumber(realm, p));
            }
            double[] f = Fields(realm, args, new double[] { double.NaN, 0, 1, 0, 0, 0, 0 });
            double local = DateMath.MakeDate(DateMath.MakeDay(FullYear(f[0]), f[1], f[2]), DateMath.MakeTime(f[3], f[4], f[5], f[6]));
            return DateMath.TimeClip(DateMath.Utc(local));
        }

        private enum Field
        {
            Ms,
            Sec,
            Min,
            Hour,
            Date,
            Month,
            Year
        }

        // setHours(h, m?, s?, ms?) and friends: each setter takes its field plus the smaller ones of the same part.
        private static void DefineSetter(Realm realm, JsObject proto, string name, int length, bool local, Field field)
        {
            realm.DefineMethod(proto, name, length, (thisValue, args) =>
            {
                if (!thisValue.IsObject || thisValue.AsObject is not JsDate d) throw realm.TypeError("this is not a Date object.");
                double tv = d.TimeValue;
                double t = field == Field.Year
                    ? (double.IsNaN(tv) ? 0 : (local ? DateMath.LocalTime(tv) : tv))
                    : (local ? DateMath.LocalTime(tv) : tv);

                double[] values = args.Select(a => TypeConverter.ToNumber(realm, a)).ToArray();
                if (double.IsNaN(t) && field != Field.Year) return double.NaN;
                double Arg(int i, double fallback) => i < values.Length ? values[i] : fallback;

                double year = DateMath.YearFromTime(t), month = DateMath.MonthFromTime(t), date = DateMath.DateFromTime(t);
                double hour = DateMath.HourFromTime(t), min = DateMath.MinFromTime(t), sec = DateMath.SecFromTime(t), ms = DateMath.MsFromTime(t);
                double first = Arg(0, double.NaN);
                switch (field)
                {
                    case Field.Ms: ms = first; break;
                    case Field.Sec: sec = first; ms = Arg(1, ms); break;
                    case Field.Min: min = first; sec = Arg(1, sec); ms = Arg(2, ms); break;
                    case Field.Hour: hour = first; min = Arg(1, min); sec = Arg(2, sec); ms = Arg(3, ms); break;
                    case Field.Date: date = first; break;
                    case Field.Month: month = first; date = Arg(1, date); break;
                    case Field.Year: year = first; month = Arg(1, month); date = Arg(2, date); break;
                }
                double newDate = DateMath.MakeDate(DateMath.MakeDay(year, month, date), DateMath.MakeTime(hour, min, sec, ms));
                d.TimeValue = DateMath.TimeClip(local ? DateMath.Utc(newDate) : newDate);
                return d.TimeValue;
            });
        }
    }
}
