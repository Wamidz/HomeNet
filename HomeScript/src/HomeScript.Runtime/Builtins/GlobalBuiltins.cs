using System.Globalization;
using System.Text;

namespace HomeScript.Runtime.Builtins
{
    // Global value properties and functions, plus console.
    internal static class GlobalBuiltins
    {
        public static void Install(Realm realm)
        {
            JsObject global = realm.GlobalObject;
            global.DefineData("globalThis", global);
            global.DefineData("undefined", JsValue.Undefined, PropertyFlags.None);
            global.DefineData("NaN", double.NaN, PropertyFlags.None);
            global.DefineData("Infinity", double.PositiveInfinity, PropertyFlags.None);

            realm.DefineMethod(global, "isNaN", 1, (t, args) => double.IsNaN(TypeConverter.ToNumber(realm, Realm.Arg(args, 0))));
            realm.DefineMethod(global, "isFinite", 1, (t, args) => double.IsFinite(TypeConverter.ToNumber(realm, Realm.Arg(args, 0))));
            // Number.parseFloat === parseFloat, as the spec requires
            JsObject number = realm.GlobalObject.Get("Number").AsObject;
            global.DefineData("parseFloat", number.Get("parseFloat"));
            global.DefineData("parseInt", number.Get("parseInt"));

            realm.DefineMethod(global, "encodeURIComponent", 1, (t, args) => UriCoding.Encode(realm, TypeConverter.ToString(realm, Realm.Arg(args, 0)), UriCoding.UnreservedComponent));
            realm.DefineMethod(global, "encodeURI", 1, (t, args) => UriCoding.Encode(realm, TypeConverter.ToString(realm, Realm.Arg(args, 0)), UriCoding.UnreservedUri));
            realm.DefineMethod(global, "decodeURIComponent", 1, (t, args) => UriCoding.Decode(realm, TypeConverter.ToString(realm, Realm.Arg(args, 0)), string.Empty));
            realm.DefineMethod(global, "decodeURI", 1, (t, args) => UriCoding.Decode(realm, TypeConverter.ToString(realm, Realm.Arg(args, 0)), ";/?:@&=+$,#"));
            realm.DefineMethod(global, "escape", 1, (t, args) => UriCoding.Escape(TypeConverter.ToString(realm, Realm.Arg(args, 0))));
            realm.DefineMethod(global, "unescape", 1, (t, args) => UriCoding.Unescape(TypeConverter.ToString(realm, Realm.Arg(args, 0))));

            JsObject console = realm.CreateObject();
            global.DefineData("console", console);
            void Level(string name, ConsoleLevel level) =>
                realm.DefineMethod(console, name, 0, (t, args) =>
                {
                    realm.ConsoleOutput(level, FormatLogArguments(realm, args));
                    return JsValue.Undefined;
                });
            Level("log", ConsoleLevel.Log);
            Level("info", ConsoleLevel.Info);
            Level("warn", ConsoleLevel.Warn);
            Level("error", ConsoleLevel.Error);
            Level("debug", ConsoleLevel.Debug);
            Level("trace", ConsoleLevel.Debug);
        }

        // console.log formatting: strings print raw, everything else is inspected; supports %s %d %i %f %o %O %%.
        public static string FormatLogArguments(Realm realm, JsValue[] args)
        {
            if (args.Length == 0) return string.Empty;
            var sb = new StringBuilder();
            int next = 0;

            if (args[0].IsString && args[0].AsString.Contains('%'))
            {
                string format = args[0].AsString;
                next = 1;
                for (int i = 0; i < format.Length; i++)
                {
                    char c = format[i];
                    if (c != '%' || i + 1 >= format.Length)
                    {
                        sb.Append(c);
                        continue;
                    }
                    char spec = format[i + 1];
                    if (spec == '%')
                    {
                        sb.Append('%');
                        i++;
                        continue;
                    }
                    if ("sdifoOc".IndexOf(spec) < 0 || next >= args.Length)
                    {
                        sb.Append(c);
                        continue;
                    }
                    JsValue arg = args[next++];
                    i++;
                    switch (spec)
                    {
                        case 's': sb.Append(arg.IsString ? arg.AsString : ValueInspector.Inspect(arg)); break;
                        case 'd':
                        case 'i':
                            double n = TypeConverter.ToNumberNoObjects(arg.IsObject ? JsValue.NaN : arg);
                            sb.Append(NumberFormatter.ToJsString(spec == 'i' ? Math.Truncate(n) : n));
                            break;
                        case 'f': sb.Append(NumberFormatter.ToJsString(TypeConverter.ToNumberNoObjects(arg.IsObject ? JsValue.NaN : arg))); break;
                        case 'c': break; // CSS styling: ignored in text output
                        default: sb.Append(ValueInspector.Inspect(arg)); break;
                    }
                }
            }

            for (int i = next; i < args.Length; i++)
            {
                if (sb.Length > 0 || i > 0) sb.Append(' ');
                sb.Append(args[i].IsString ? args[i].AsString : ValueInspector.Inspect(args[i]));
            }
            return sb.ToString();
        }

        public static double ParseFloat(string input)
        {
            string s = TypeConverter.TrimJsWhitespace(input);
            int i = 0;
            int start = i;
            if (i < s.Length && (s[i] == '+' || s[i] == '-')) i++;
            if (string.CompareOrdinal(s, i, "Infinity", 0, 8) == 0) return s[start] == '-' ? double.NegativeInfinity : double.PositiveInfinity;
            int digitsStart = i;
            while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
            if (i < s.Length && s[i] == '.')
            {
                i++;
                while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
            }
            if (i == digitsStart || (i == digitsStart + 1 && s[digitsStart] == '.')) return double.NaN;
            if (i < s.Length && (s[i] == 'e' || s[i] == 'E'))
            {
                int save = i;
                i++;
                if (i < s.Length && (s[i] == '+' || s[i] == '-')) i++;
                int expStart = i;
                while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
                if (i == expStart) i = save;
            }
            return double.Parse(s.AsSpan(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture);
        }

        public static double ParseInt(string input, int radix)
        {
            string s = TypeConverter.TrimJsWhitespace(input);
            int i = 0;
            bool negative = false;
            if (i < s.Length && (s[i] == '+' || s[i] == '-'))
            {
                negative = s[i] == '-';
                i++;
            }
            bool stripPrefix = true;
            if (radix != 0)
            {
                if (radix < 2 || radix > 36) return double.NaN;
                if (radix != 16) stripPrefix = false;
            }
            else
            {
                radix = 10;
            }
            if (stripPrefix && i + 1 < s.Length && s[i] == '0' && (s[i + 1] | 0x20) == 'x')
            {
                i += 2;
                radix = 16;
            }
            int start = i;
            double value = 0;
            while (i < s.Length)
            {
                int d = TypeConverter.DigitValue(s[i]);
                if (d < 0 || d >= radix) break;
                value = value * radix + d;
                i++;
            }
            if (i == start) return double.NaN;
            if (radix == 10 && i - start > 15)
            {
                // Large decimal strings: let the parser round correctly
                value = double.Parse(s.AsSpan(start, i - start), NumberStyles.None, CultureInfo.InvariantCulture);
            }
            return negative ? -value : value;
        }
    }
}
