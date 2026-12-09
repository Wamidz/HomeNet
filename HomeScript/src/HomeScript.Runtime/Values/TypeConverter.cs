using System.Globalization;

namespace HomeScript.Runtime
{
    // The abstract operations of ECMAScript section 7.1 (ToBoolean, ToNumber, ToString, ToPrimitive, ...).
    public static class TypeConverter
    {
        public enum Hint
        {
            Default,
            Number,
            String
        }

        public static bool ToBoolean(JsValue v) => v.Type switch
        {
            JsValueType.Undefined or JsValueType.Null => false,
            JsValueType.Boolean => v.AsBoolean,
            JsValueType.Number => !(v.AsNumber == 0 || double.IsNaN(v.AsNumber)),
            JsValueType.String => v.AsString.Length != 0,
            _ => true
        };

        public static double ToNumber(Realm realm, JsValue v)
        {
            if (v.IsNumber) return v.AsNumber;
            if (v.IsObject) return ToNumberNoObjects(ToPrimitive(realm, v, Hint.Number));
            return ToNumberNoObjects(v);
        }

        // ToNumber for primitives (objects give NaN; callers that may see objects use ToNumber).
        public static double ToNumberNoObjects(JsValue v) => v.Type switch
        {
            JsValueType.Undefined => double.NaN,
            JsValueType.Null => 0,
            JsValueType.Boolean => v.AsBoolean ? 1 : 0,
            JsValueType.Number => v.AsNumber,
            JsValueType.String => StringToNumber(v.AsString),
            _ => double.NaN
        };

        // StringToNumber: trims JS whitespace, accepts decimal, Infinity and 0x/0o/0b prefixes; "" is 0.
        public static double StringToNumber(string s)
        {
            string t = TrimJsWhitespace(s);
            if (t.Length == 0) return 0;

            if (t.Length > 2 && t[0] == '0')
            {
                int radix = (t[1] | 0x20) switch { 'x' => 16, 'o' => 8, 'b' => 2, _ => 0 };
                if (radix != 0) return ParseRadixDigits(t, 2, radix);
            }

            if (t == "Infinity" || t == "+Infinity") return double.PositiveInfinity;
            if (t == "-Infinity") return double.NegativeInfinity;

            // Reject things .NET accepts but JS doesn't (hex floats, "1,000", "NaN", "∞", trailing letters...)
            foreach (char c in t)
            {
                if (!(c >= '0' && c <= '9') && c != '.' && c != 'e' && c != 'E' && c != '+' && c != '-') return double.NaN;
            }
            return double.TryParse(t, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
                CultureInfo.InvariantCulture, out double result) ? result : double.NaN;
        }

        private static double ParseRadixDigits(string s, int start, int radix)
        {
            double value = 0;
            for (int i = start; i < s.Length; i++)
            {
                int d = DigitValue(s[i]);
                if (d < 0 || d >= radix) return double.NaN;
                value = value * radix + d;
            }
            return value;
        }

        public static int DigitValue(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'z') return c - 'a' + 10;
            if (c >= 'A' && c <= 'Z') return c - 'A' + 10;
            return -1;
        }

        public static bool IsJsWhitespace(char c) =>
            c == ' ' || c == '\t' || c == '\n' || c == '\r' || c == '\v' || c == '\f' || c == '\u00A0' || c == '\uFEFF' ||
            c == '\u2028' || c == '\u2029' || (c > 127 && CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.SpaceSeparator);

        public static string TrimJsWhitespace(string s)
        {
            int start = 0, end = s.Length;
            while (start < end && IsJsWhitespace(s[start])) start++;
            while (end > start && IsJsWhitespace(s[end - 1])) end--;
            return start == 0 && end == s.Length ? s : s.Substring(start, end - start);
        }

        public static string ToString(Realm realm, JsValue v)
        {
            if (v.IsString) return v.AsString;
            if (v.IsObject) return ToStringNoObjects(ToPrimitive(realm, v, Hint.String));
            return ToStringNoObjects(v);
        }

        public static string ToStringNoObjects(JsValue v) => v.Type switch
        {
            JsValueType.Undefined => "undefined",
            JsValueType.Null => "null",
            JsValueType.Boolean => v.AsBoolean ? "true" : "false",
            JsValueType.Number => NumberFormatter.ToJsString(v.AsNumber),
            JsValueType.String => v.AsString,
            _ => "[object Object]"
        };

        // Property keys: strings as-is, integer numbers without going through the general formatter.
        public static string ToPropertyKey(Realm realm, JsValue v)
        {
            if (v.IsString) return v.AsString;
            if (v.IsNumber)
            {
                double d = v.AsNumber;
                if (d >= 0 && d < uint.MaxValue && d == Math.Floor(d)) return IndexToString((uint)d);
            }
            return ToString(realm, v);
        }

        // OrdinaryToPrimitive: valueOf then toString (or the reverse for string hint).
        public static JsValue ToPrimitive(Realm realm, JsValue v, Hint hint = Hint.Default)
        {
            if (!v.IsObject) return v;
            JsObject o = v.AsObject;
            string first = hint == Hint.String ? "toString" : "valueOf";
            string second = hint == Hint.String ? "valueOf" : "toString";

            foreach (string name in new[] { first, second })
            {
                if (o.Get(name) is { IsObject: true } method && method.AsObject is JsFunction fn)
                {
                    JsValue result = fn.Call(v, Array.Empty<JsValue>());
                    if (!result.IsObject) return result;
                }
            }
            throw realm.TypeError("Cannot convert object to primitive value");
        }

        public static JsObject ToObject(Realm realm, JsValue v)
        {
            switch (v.Type)
            {
                case JsValueType.Object: return v.AsObject;
                case JsValueType.String: return new JsPrimitiveObject(realm.StringPrototype, v);
                case JsValueType.Number: return new JsPrimitiveObject(realm.NumberPrototype, v);
                case JsValueType.Boolean: return new JsPrimitiveObject(realm.BooleanPrototype, v);
                default: throw realm.TypeError($"Cannot convert {ToStringNoObjects(v)} to object");
            }
        }

        public static double ToIntegerOrInfinity(Realm realm, JsValue v)
        {
            double d = ToNumber(realm, v);
            if (double.IsNaN(d) || d == 0) return 0;
            if (double.IsInfinity(d)) return d;
            return Math.Truncate(d);
        }

        public static int ToInt32(double d)
        {
            if (double.IsNaN(d) || double.IsInfinity(d)) return 0;
            if (d >= int.MinValue && d <= int.MaxValue) return (int)d;
            double m = Math.Truncate(d) % 4294967296.0;
            if (m < 0) m += 4294967296.0;
            return (int)(uint)m;
        }

        public static uint ToUint32(double d) => (uint)ToInt32(d);

        // Canonical array index: "0", "1", ... "4294967294" with no leading zeros.
        public static bool TryGetArrayIndex(string key, out uint index)
        {
            index = 0;
            int len = key.Length;
            if (len == 0 || len > 10) return false;
            char first = key[0];
            if (first < '0' || first > '9') return false;
            if (first == '0') return len == 1;
            ulong value = 0;
            for (int i = 0; i < len; i++)
            {
                char c = key[i];
                if (c < '0' || c > '9') return false;
                value = value * 10 + (ulong)(c - '0');
            }
            if (value >= uint.MaxValue) return false;
            index = (uint)value;
            return true;
        }

        private static readonly string[] SmallIndexStrings = Enumerable.Range(0, 1024).Select(i => i.ToString(CultureInfo.InvariantCulture)).ToArray();

        public static string IndexToString(uint index) =>
            index < SmallIndexStrings.Length ? SmallIndexStrings[index] : index.ToString(CultureInfo.InvariantCulture);

        public static string TypeOf(JsValue v) => v.Type switch
        {
            JsValueType.Undefined => "undefined",
            JsValueType.Null => "object",
            JsValueType.Boolean => "boolean",
            JsValueType.Number => "number",
            JsValueType.String => "string",
            _ => v.AsObject is JsFunction ? "function" : "object"
        };

        public static bool IsCallable(JsValue v) => v.IsObject && v.AsObject is JsFunction;
    }
}
