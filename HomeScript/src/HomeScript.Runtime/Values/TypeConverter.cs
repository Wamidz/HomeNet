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
            JsValueType.Symbol => throw new JsErrorSignal(ErrorType.TypeError, "Cannot convert a Symbol value to a number"),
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

            // Reject things .NET accepts but JS doesn't (hex floats, "1,000", "NaN", "\u221E", trailing letters...)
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
            JsValueType.Symbol => throw new JsErrorSignal(ErrorType.TypeError, "Cannot convert a Symbol value to a string"),
            _ => "[object Object]"
        };

        // Property keys: strings as-is, integer numbers without going through the general formatter,
        // symbols as their private key string (see JsSymbol).
        public static string ToPropertyKey(Realm realm, JsValue v)
        {
            if (v.IsString) return v.AsString;
            if (v.IsNumber)
            {
                double d = v.AsNumber;
                if (d >= 0 && d < uint.MaxValue && d == Math.Floor(d)) return IndexToString((uint)d);
                return NumberFormatter.ToJsString(d);
            }
            if (v.IsSymbol) return v.AsSymbol.Key;
            if (v.IsObject)
            {
                JsValue p = ToPrimitive(realm, v, Hint.String);
                return p.IsSymbol ? p.AsSymbol.Key : ToStringNoObjects(p);
            }
            return ToStringNoObjects(v);
        }

        // Turns a property key back into a JS value: the symbol for symbol keys, the string otherwise.
        public static JsValue KeyToValue(string key) =>
            JsSymbol.IsSymbolKey(key) && JsSymbol.FromKey(key) is { } sym ? sym : (JsValue)key;

        // ToPrimitive: @@toPrimitive when present, else OrdinaryToPrimitive.
        public static JsValue ToPrimitive(Realm realm, JsValue v, Hint hint = Hint.Default)
        {
            if (!v.IsObject) return v;
            JsObject o = v.AsObject;
            JsValue exotic = o.Get(JsSymbol.ToPrimitive.Key, v);
            if (!exotic.IsNullish)
            {
                if (exotic.AsFunction is not { } exoticFn) throw realm.TypeError("Symbol.toPrimitive is not a function");
                string hintName = hint switch { Hint.Number => "number", Hint.String => "string", _ => "default" };
                JsValue result = exoticFn.Call(v, new JsValue[] { hintName });
                if (result.IsObject) throw realm.TypeError("Cannot convert object to primitive value");
                return result;
            }
            return OrdinaryToPrimitive(realm, o, hint == Hint.String ? Hint.String : Hint.Number);
        }

        // OrdinaryToPrimitive: valueOf then toString (or the reverse for string hint).
        public static JsValue OrdinaryToPrimitive(Realm realm, JsObject o, Hint hint)
        {
            JsValue v = o;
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
                case JsValueType.Symbol: return new JsPrimitiveObject(realm.SymbolPrototype, v);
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

        // ToLength: an integer in 0 .. 2^53-1 (array-like lengths).
        public static double ToLength(Realm realm, JsValue v)
        {
            double len = ToIntegerOrInfinity(realm, v);
            if (len <= 0) return 0;
            return Math.Min(len, 9007199254740991);
        }

        // ToIndex (typed arrays, DataView): a non-negative integer, RangeError otherwise.
        public static double ToIndex(Realm realm, JsValue v)
        {
            if (v.IsUndefined) return 0;
            double i = ToIntegerOrInfinity(realm, v);
            if (i < 0 || i > 9007199254740991) throw realm.RangeError("Invalid index");
            return i;
        }

        // Resolves a relative index (negative counts from the end) and clamps it to 0..length.
        public static double RelativeIndex(Realm realm, JsValue v, double length, double defaultValue)
        {
            if (v.IsUndefined) return defaultValue;
            double rel = ToIntegerOrInfinity(realm, v);
            if (rel < 0) return Math.Max(length + rel, 0);
            return Math.Min(rel, length);
        }

        public static bool IsConstructor(JsValue v) => v.IsObject && v.AsObject is JsFunction { IsConstructor: true };

        // Converts an index back to a property key (index strings for small values, number strings beyond).
        public static string IndexKey(double index) =>
            index >= 0 && index < uint.MaxValue ? IndexToString((uint)index) : NumberFormatter.ToJsString(index);

        public static short ToInt16(double d) => (short)ToInt32(d);
        public static ushort ToUint16(double d) => (ushort)ToInt32(d);
        public static sbyte ToInt8(double d) => (sbyte)ToInt32(d);
        public static byte ToUint8(double d) => (byte)ToInt32(d);

        public static byte ToUint8Clamp(double d)
        {
            if (double.IsNaN(d) || d <= 0) return 0;
            if (d >= 255) return 255;
            double f = Math.Floor(d);
            if (f + 0.5 < d) return (byte)(f + 1);
            if (d < f + 0.5) return (byte)f;
            return (byte)(((int)f % 2 == 1) ? f + 1 : f); // ties to even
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
            JsValueType.Symbol => "symbol",
            _ => v.AsObject is JsFunction ? "function" : "object"
        };

        public static bool IsCallable(JsValue v) => v.IsObject && v.AsObject is JsFunction;
    }
}
