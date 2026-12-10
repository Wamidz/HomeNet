using System.Globalization;
using System.Text;

namespace HomeScript.Runtime.Builtins
{
    // String.fromCharCode/fromCodePoint/raw and the String.prototype methods. Strings are UTF-16 like in JS,
    // so indices and lengths are code units. The regexp-aware methods (match, replace, search, split) dispatch
    // through Symbol.match/replace/search/split as the spec requires, so they also work with custom matchers.
    public static class StringBuiltins
    {
        internal static void Install(Realm realm)
        {
            JsObject proto = realm.StringPrototype;
            var ctor = (JsFunction)realm.GlobalObject.Get("String").AsObject;

            realm.DefineMethod(ctor, "fromCharCode", 1, (t, args) =>
            {
                var chars = new char[args.Length];
                for (int i = 0; i < args.Length; i++) chars[i] = (char)TypeConverter.ToUint16(TypeConverter.ToNumber(realm, args[i]));
                return new string(chars);
            });
            realm.DefineMethod(ctor, "fromCodePoint", 1, (t, args) =>
            {
                var sb = new StringBuilder();
                foreach (JsValue a in args)
                {
                    double cp = TypeConverter.ToNumber(realm, a);
                    if (cp != Math.Floor(cp) || cp < 0 || cp > 0x10FFFF) throw realm.RangeError($"Invalid code point {TypeConverter.ToString(realm, a)}");
                    AppendCodePoint(sb, (int)cp);
                }
                return sb.ToString();
            });
            realm.DefineMethod(ctor, "raw", 1, (t, args) =>
            {
                JsObject cooked = TypeConverter.ToObject(realm, Realm.Arg(args, 0));
                JsObject raw = TypeConverter.ToObject(realm, cooked.Get("raw"));
                double len = ArrayBuiltins.LengthOfArrayLike(realm, raw);
                var sb = new StringBuilder();
                for (double i = 0; i < len; i++)
                {
                    sb.Append(TypeConverter.ToString(realm, ArrayBuiltins.Get(raw, i)));
                    if (i + 1 < len && i + 1 < args.Length) sb.Append(TypeConverter.ToString(realm, args[(int)i + 1]));
                }
                return sb.ToString();
            });

            string S(JsValue t, string method) => TypeConverter.ToString(realm, realm.RequireCoercible(t, "String.prototype." + method));

            realm.DefineMethod(proto, "at", 1, (t, args) =>
            {
                string s = S(t, "at");
                double rel = TypeConverter.ToIntegerOrInfinity(realm, Realm.Arg(args, 0));
                double k = rel >= 0 ? rel : s.Length + rel;
                return k < 0 || k >= s.Length ? JsValue.Undefined : s[(int)k].ToString();
            });
            realm.DefineMethod(proto, "charAt", 1, (t, args) =>
            {
                string s = S(t, "charAt");
                double pos = TypeConverter.ToIntegerOrInfinity(realm, Realm.Arg(args, 0));
                return pos < 0 || pos >= s.Length ? string.Empty : s[(int)pos].ToString();
            });
            realm.DefineMethod(proto, "charCodeAt", 1, (t, args) =>
            {
                string s = S(t, "charCodeAt");
                double pos = TypeConverter.ToIntegerOrInfinity(realm, Realm.Arg(args, 0));
                return pos < 0 || pos >= s.Length ? double.NaN : s[(int)pos];
            });
            realm.DefineMethod(proto, "codePointAt", 1, (t, args) =>
            {
                string s = S(t, "codePointAt");
                double pos = TypeConverter.ToIntegerOrInfinity(realm, Realm.Arg(args, 0));
                if (pos < 0 || pos >= s.Length) return JsValue.Undefined;
                int i = (int)pos;
                if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) return char.ConvertToUtf32(s[i], s[i + 1]);
                return s[i];
            });
            realm.DefineMethod(proto, "concat", 1, (t, args) =>
            {
                var sb = new StringBuilder(S(t, "concat"));
                foreach (JsValue a in args) sb.Append(TypeConverter.ToString(realm, a));
                return sb.ToString();
            });
            realm.DefineMethod(proto, "endsWith", 1, (t, args) =>
            {
                string s = S(t, "endsWith");
                string search = NonRegExpArgument(realm, Realm.Arg(args, 0), "endsWith");
                double end = Realm.Arg(args, 1).IsUndefined ? s.Length : Math.Clamp(TypeConverter.ToIntegerOrInfinity(realm, args[1]), 0, s.Length);
                int start = (int)end - search.Length;
                return start >= 0 && string.CompareOrdinal(s, start, search, 0, search.Length) == 0;
            });
            realm.DefineMethod(proto, "startsWith", 1, (t, args) =>
            {
                string s = S(t, "startsWith");
                string search = NonRegExpArgument(realm, Realm.Arg(args, 0), "startsWith");
                int start = (int)Math.Clamp(TypeConverter.ToIntegerOrInfinity(realm, Realm.Arg(args, 1)), 0, s.Length);
                return start + search.Length <= s.Length && string.CompareOrdinal(s, start, search, 0, search.Length) == 0;
            });
            realm.DefineMethod(proto, "includes", 1, (t, args) =>
            {
                string s = S(t, "includes");
                string search = NonRegExpArgument(realm, Realm.Arg(args, 0), "includes");
                int start = (int)Math.Clamp(TypeConverter.ToIntegerOrInfinity(realm, Realm.Arg(args, 1)), 0, s.Length);
                return s.IndexOf(search, start, StringComparison.Ordinal) >= 0;
            });
            realm.DefineMethod(proto, "indexOf", 1, (t, args) =>
            {
                string s = S(t, "indexOf");
                string search = TypeConverter.ToString(realm, Realm.Arg(args, 0));
                int start = (int)Math.Clamp(TypeConverter.ToIntegerOrInfinity(realm, Realm.Arg(args, 1)), 0, s.Length);
                return s.IndexOf(search, start, StringComparison.Ordinal);
            });
            realm.DefineMethod(proto, "lastIndexOf", 1, (t, args) =>
            {
                string s = S(t, "lastIndexOf");
                string search = TypeConverter.ToString(realm, Realm.Arg(args, 0));
                double numPos = TypeConverter.ToNumber(realm, Realm.Arg(args, 1));
                double pos = double.IsNaN(numPos) ? double.PositiveInfinity : TypeConverter.ToIntegerOrInfinity(realm, numPos);
                int start = (int)Math.Clamp(pos, 0, s.Length);
                for (int i = Math.Min(start, s.Length - search.Length); i >= 0; i--)
                {
                    if (string.CompareOrdinal(s, i, search, 0, search.Length) == 0) return i;
                }
                return -1;
            });
            realm.DefineMethod(proto, "localeCompare", 1, (t, args) =>
            {
                string s = S(t, "localeCompare");
                string that = TypeConverter.ToString(realm, Realm.Arg(args, 0));
                return Math.Sign(string.Compare(s, that, CultureInfo.InvariantCulture, CompareOptions.None));
            });
            realm.DefineMethod(proto, "normalize", 0, (t, args) =>
            {
                string s = S(t, "normalize");
                string form = Realm.Arg(args, 0).IsUndefined ? "NFC" : TypeConverter.ToString(realm, args[0]);
                NormalizationForm nf = form switch
                {
                    "NFC" => NormalizationForm.FormC,
                    "NFD" => NormalizationForm.FormD,
                    "NFKC" => NormalizationForm.FormKC,
                    "NFKD" => NormalizationForm.FormKD,
                    _ => throw realm.RangeError("The normalization form should be one of NFC, NFD, NFKC, NFKD.")
                };
                try
                {
                    return s.Normalize(nf);
                }
                catch (ArgumentException)
                {
                    return s; // lone surrogates: leave the string as it is
                }
            });
            realm.DefineMethod(proto, "isWellFormed", 0, (t, args) => IsWellFormed(S(t, "isWellFormed")));
            realm.DefineMethod(proto, "toWellFormed", 0, (t, args) => ToWellFormed(S(t, "toWellFormed")));
            realm.DefineMethod(proto, "padEnd", 1, (t, args) => Pad(realm, S(t, "padEnd"), args, atStart: false));
            realm.DefineMethod(proto, "padStart", 1, (t, args) => Pad(realm, S(t, "padStart"), args, atStart: true));
            realm.DefineMethod(proto, "repeat", 1, (t, args) =>
            {
                string s = S(t, "repeat");
                double n = TypeConverter.ToIntegerOrInfinity(realm, Realm.Arg(args, 0));
                if (n < 0 || double.IsPositiveInfinity(n)) throw realm.RangeError($"Invalid count value: {NumberFormatter.ToJsString(n)}");
                if (s.Length == 0 || n == 0) return string.Empty;
                if (s.Length * n > (1 << 29)) throw realm.RangeError("Invalid string length");
                return new StringBuilder(s.Length * (int)n).Insert(0, s, (int)n).ToString();
            });
            realm.DefineMethod(proto, "slice", 2, (t, args) =>
            {
                string s = S(t, "slice");
                int from = (int)TypeConverter.RelativeIndex(realm, Realm.Arg(args, 0), s.Length, 0);
                int to = (int)TypeConverter.RelativeIndex(realm, Realm.Arg(args, 1), s.Length, s.Length);
                return from >= to ? string.Empty : s.Substring(from, to - from);
            });
            realm.DefineMethod(proto, "substring", 2, (t, args) =>
            {
                string s = S(t, "substring");
                int start = (int)Math.Clamp(TypeConverter.ToIntegerOrInfinity(realm, Realm.Arg(args, 0)), 0, s.Length);
                int end = Realm.Arg(args, 1).IsUndefined ? s.Length : (int)Math.Clamp(TypeConverter.ToIntegerOrInfinity(realm, args[1]), 0, s.Length);
                int from = Math.Min(start, end), to = Math.Max(start, end);
                return s.Substring(from, to - from);
            });
            realm.DefineMethod(proto, "substr", 2, (t, args) =>
            {
                string s = S(t, "substr");
                int start = (int)TypeConverter.RelativeIndex(realm, Realm.Arg(args, 0), s.Length, 0);
                double length = Realm.Arg(args, 1).IsUndefined ? s.Length : TypeConverter.ToIntegerOrInfinity(realm, args[1]);
                int end = (int)Math.Min(start + Math.Max(length, 0), s.Length);
                return start >= end ? string.Empty : s.Substring(start, end - start);
            });
            realm.DefineMethod(proto, "toLowerCase", 0, (t, args) => ToLower(S(t, "toLowerCase")));
            realm.DefineMethod(proto, "toUpperCase", 0, (t, args) => ToUpper(S(t, "toUpperCase")));
            realm.DefineMethod(proto, "toLocaleLowerCase", 0, (t, args) => ToLower(S(t, "toLocaleLowerCase")));
            realm.DefineMethod(proto, "toLocaleUpperCase", 0, (t, args) => ToUpper(S(t, "toLocaleUpperCase")));
            realm.DefineMethod(proto, "trim", 0, (t, args) => TypeConverter.TrimJsWhitespace(S(t, "trim")));
            NativeFunction trimStart = realm.DefineMethod(proto, "trimStart", 0, (t, args) => TrimStart(S(t, "trimStart")));
            NativeFunction trimEnd = realm.DefineMethod(proto, "trimEnd", 0, (t, args) => TrimEnd(S(t, "trimEnd")));
            proto.DefineData("trimLeft", trimStart);
            proto.DefineData("trimRight", trimEnd);

            realm.DefineMethod(proto, "split", 2, (t, args) =>
            {
                realm.RequireCoercible(t, "String.prototype.split");
                JsValue separator = Realm.Arg(args, 0), limit = Realm.Arg(args, 1);
                if (!separator.IsNullish && realm.GetMethod(separator, JsSymbol.Split.Key) is { } splitter)
                {
                    return splitter.Call(separator, new[] { t, limit });
                }
                string s = TypeConverter.ToString(realm, t);
                uint lim = limit.IsUndefined ? uint.MaxValue : TypeConverter.ToUint32(TypeConverter.ToNumber(realm, limit));
                string r = TypeConverter.ToString(realm, separator);
                return realm.CreateArray(SplitString(s, separator.IsUndefined ? null : r, lim).Select(p => (JsValue)p));
            });

            realm.DefineMethod(proto, "replace", 2, (t, args) => Replace(realm, t, args, all: false));
            realm.DefineMethod(proto, "replaceAll", 2, (t, args) => Replace(realm, t, args, all: true));

            realm.DefineMethod(proto, "match", 1, (t, args) => DispatchToRegExp(realm, t, Realm.Arg(args, 0), JsSymbol.Match, "match", null));
            realm.DefineMethod(proto, "matchAll", 1, (t, args) =>
            {
                JsValue regexp = Realm.Arg(args, 0);
                if (!regexp.IsNullish && RegExpBuiltins.IsRegExp(realm, regexp))
                {
                    JsValue flags = realm.GetV(regexp, "flags");
                    realm.RequireCoercible(flags, "String.prototype.matchAll");
                    if (!TypeConverter.ToString(realm, flags).Contains('g')) throw realm.TypeError("String.prototype.matchAll called with a non-global RegExp argument");
                }
                return DispatchToRegExp(realm, t, regexp, JsSymbol.MatchAll, "matchAll", "g");
            });
            realm.DefineMethod(proto, "search", 1, (t, args) => DispatchToRegExp(realm, t, Realm.Arg(args, 0), JsSymbol.Search, "search", null));

            NativeFunction iterator = realm.DefineMethod(proto, JsSymbol.Iterator, 0, (t, args) =>
                IteratorBuiltins.CreateNativeIterator(realm, "%StringIteratorPrototype%", "String Iterator", IteratorBuiltins.StringCodePoints(S(t, "[Symbol.iterator]"))));
            realm.StringIteratorFunction = iterator;

            // Annex B HTML methods: "x".bold() == "<b>x</b>"
            void Html(string name, string tag, string? attribute)
            {
                realm.DefineMethod(proto, name, attribute == null ? 0 : 1, (t, args) =>
                {
                    string s = S(t, name);
                    string open = "<" + tag;
                    if (attribute != null) open += " " + attribute + "=\"" + TypeConverter.ToString(realm, Realm.Arg(args, 0)).Replace("\"", "&quot;") + "\"";
                    return open + ">" + s + "</" + tag + ">";
                });
            }
            Html("anchor", "a", "name");
            Html("big", "big", null);
            Html("blink", "blink", null);
            Html("bold", "b", null);
            Html("fixed", "tt", null);
            Html("fontcolor", "font", "color");
            Html("fontsize", "font", "size");
            Html("italics", "i", null);
            Html("link", "a", "href");
            Html("small", "small", null);
            Html("strike", "strike", null);
            Html("sub", "sub", null);
            Html("sup", "sup", null);
        }

        // ================================================================== helpers

        private static string NonRegExpArgument(Realm realm, JsValue v, string method)
        {
            if (RegExpBuiltins.IsRegExp(realm, v)) throw realm.TypeError($"First argument to String.prototype.{method} must not be a regular expression");
            return TypeConverter.ToString(realm, v);
        }

        private static JsValue DispatchToRegExp(Realm realm, JsValue thisValue, JsValue regexp, JsSymbol symbol, string method, string? flags)
        {
            realm.RequireCoercible(thisValue, "String.prototype." + method);
            if (!regexp.IsNullish && realm.GetMethod(regexp, symbol.Key) is { } fn) return fn.Call(regexp, new[] { thisValue });
            string s = TypeConverter.ToString(realm, thisValue);
            JsObject rx = RegExpBuiltins.Create(realm, regexp.IsUndefined ? JsValue.Undefined : regexp, flags == null ? JsValue.Undefined : flags);
            return realm.Invoke(rx, symbol.Key, s);
        }

        private static JsValue Replace(Realm realm, JsValue thisValue, JsValue[] args, bool all)
        {
            realm.RequireCoercible(thisValue, all ? "String.prototype.replaceAll" : "String.prototype.replace");
            JsValue searchValue = Realm.Arg(args, 0), replaceValue = Realm.Arg(args, 1);
            if (!searchValue.IsNullish)
            {
                if (all && RegExpBuiltins.IsRegExp(realm, searchValue))
                {
                    JsValue flags = realm.GetV(searchValue, "flags");
                    realm.RequireCoercible(flags, "String.prototype.replaceAll");
                    if (!TypeConverter.ToString(realm, flags).Contains('g')) throw realm.TypeError("replaceAll must be called with a global RegExp");
                }
                if (realm.GetMethod(searchValue, JsSymbol.Replace.Key) is { } replacer) return replacer.Call(searchValue, new[] { thisValue, replaceValue });
            }

            string s = TypeConverter.ToString(realm, thisValue);
            string search = TypeConverter.ToString(realm, searchValue);
            JsFunction? fn = replaceValue.AsFunction;
            string replaceTemplate = fn == null ? TypeConverter.ToString(realm, replaceValue) : string.Empty;

            var positions = new List<int>();
            int advance = Math.Max(1, search.Length);
            int pos = s.IndexOf(search, 0, StringComparison.Ordinal);
            while (pos >= 0)
            {
                positions.Add(pos);
                if (!all) break;
                pos = pos + advance > s.Length ? -1 : s.IndexOf(search, pos + advance, StringComparison.Ordinal);
            }
            if (positions.Count == 0) return s;

            var sb = new StringBuilder();
            int end = 0;
            foreach (int p in positions)
            {
                sb.Append(s, end, p - end);
                string replacement = fn != null
                    ? TypeConverter.ToString(realm, fn.Call(JsValue.Undefined, new JsValue[] { search, p, s }))
                    : GetSubstitution(realm, search, s, p, Array.Empty<JsValue>(), JsValue.Undefined, replaceTemplate);
                sb.Append(replacement);
                end = p + search.Length;
            }
            sb.Append(s, end, s.Length - end);
            return sb.ToString();
        }

        // GetSubstitution: expands $$, $&, $`, $', $1..$99 and $<name> in a replacement template.
        public static string GetSubstitution(Realm realm, string matched, string str, int position, JsValue[] captures, JsValue namedCaptures, string replacement)
        {
            if (replacement.IndexOf('$') < 0) return replacement;
            var sb = new StringBuilder();
            int tailPos = Math.Min(position + matched.Length, str.Length);
            int m = captures.Length;
            for (int i = 0; i < replacement.Length; i++)
            {
                char c = replacement[i];
                if (c != '$' || i + 1 >= replacement.Length)
                {
                    sb.Append(c);
                    continue;
                }
                char n = replacement[i + 1];
                if (n == '$')
                {
                    sb.Append('$');
                    i++;
                }
                else if (n == '&')
                {
                    sb.Append(matched);
                    i++;
                }
                else if (n == '`')
                {
                    sb.Append(str, 0, Math.Min(position, str.Length));
                    i++;
                }
                else if (n == '\'')
                {
                    if (tailPos < str.Length) sb.Append(str, tailPos, str.Length - tailPos);
                    i++;
                }
                else if (n >= '0' && n <= '9')
                {
                    int digit = n - '0';
                    bool twoDigits = i + 2 < replacement.Length && replacement[i + 2] >= '0' && replacement[i + 2] <= '9';
                    int twoDigit = twoDigits ? digit * 10 + (replacement[i + 2] - '0') : -1;
                    if (twoDigits && twoDigit >= 1 && twoDigit <= m)
                    {
                        JsValue cap = captures[twoDigit - 1];
                        if (!cap.IsUndefined) sb.Append(TypeConverter.ToString(realm, cap));
                        i += 2;
                    }
                    else if (digit >= 1 && digit <= m)
                    {
                        JsValue cap = captures[digit - 1];
                        if (!cap.IsUndefined) sb.Append(TypeConverter.ToString(realm, cap));
                        i++;
                    }
                    else
                    {
                        sb.Append('$');
                    }
                }
                else if (n == '<' && !namedCaptures.IsUndefined)
                {
                    int close = replacement.IndexOf('>', i + 2);
                    if (close < 0)
                    {
                        sb.Append('$');
                        continue;
                    }
                    string groupName = replacement.Substring(i + 2, close - i - 2);
                    JsValue capture = TypeConverter.ToObject(realm, namedCaptures).Get(groupName);
                    if (!capture.IsUndefined) sb.Append(TypeConverter.ToString(realm, capture));
                    i = close;
                }
                else
                {
                    sb.Append('$');
                }
            }
            return sb.ToString();
        }

        // String split with a string separator (null separator = no splitting).
        internal static List<string> SplitString(string s, string? separator, uint limit)
        {
            var parts = new List<string>();
            if (limit == 0) return parts;
            if (separator == null)
            {
                parts.Add(s);
                return parts;
            }
            if (separator.Length == 0)
            {
                for (int i = 0; i < s.Length && parts.Count < limit; i++) parts.Add(s[i].ToString());
                return parts;
            }
            if (s.Length == 0)
            {
                parts.Add(s);
                return parts;
            }
            int p = 0;
            int q = s.IndexOf(separator, 0, StringComparison.Ordinal);
            while (q >= 0)
            {
                parts.Add(s.Substring(p, q - p));
                if (parts.Count >= limit) return parts;
                p = q + separator.Length;
                q = s.IndexOf(separator, p, StringComparison.Ordinal);
            }
            parts.Add(s.Substring(p));
            return parts;
        }

        private static JsValue Pad(Realm realm, string s, JsValue[] args, bool atStart)
        {
            double maxLength = TypeConverter.ToLength(realm, Realm.Arg(args, 0));
            if (maxLength <= s.Length) return s;
            string filler = Realm.Arg(args, 1).IsUndefined ? " " : TypeConverter.ToString(realm, args[1]);
            if (filler.Length == 0) return s;
            if (maxLength > (1 << 29)) throw realm.RangeError("Invalid string length");
            int fillLen = (int)maxLength - s.Length;
            var sb = new StringBuilder(fillLen);
            while (sb.Length < fillLen) sb.Append(filler);
            sb.Length = fillLen;
            return atStart ? sb.Append(s).ToString() : s + sb;
        }

        // Unicode default lower-casing: like ToLowerInvariant except U+0130 (dotted capital I) becomes "i" + U+0307.
        private static string ToLower(string s)
        {
            string lower = s.ToLowerInvariant();
            return s.IndexOf('\u0130') < 0 ? lower : s.Replace("\u0130", "i\u0307").ToLowerInvariant();
        }

        private static string ToUpper(string s)
        {
            string upper = s.ToUpperInvariant();
            return upper.Contains('\u00DF') ? upper.Replace("\u00DF", "SS") : upper;
        }

        private static string TrimStart(string s)
        {
            int i = 0;
            while (i < s.Length && TypeConverter.IsJsWhitespace(s[i])) i++;
            return s.Substring(i);
        }

        private static string TrimEnd(string s)
        {
            int i = s.Length;
            while (i > 0 && TypeConverter.IsJsWhitespace(s[i - 1])) i--;
            return s.Substring(0, i);
        }

        internal static void AppendCodePoint(StringBuilder sb, int cp)
        {
            if (cp < 0x10000) sb.Append((char)cp);
            else sb.Append(char.ConvertFromUtf32(cp));
        }

        private static bool IsWellFormed(string s)
        {
            for (int i = 0; i < s.Length; i++)
            {
                if (char.IsHighSurrogate(s[i]))
                {
                    if (i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) i++;
                    else return false;
                }
                else if (char.IsLowSurrogate(s[i]))
                {
                    return false;
                }
            }
            return true;
        }

        private static string ToWellFormed(string s)
        {
            if (IsWellFormed(s)) return s;
            var chars = s.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                if (char.IsHighSurrogate(chars[i]) && i + 1 < chars.Length && char.IsLowSurrogate(chars[i + 1])) i++;
                else if (char.IsSurrogate(chars[i])) chars[i] = '\uFFFD';
            }
            return new string(chars);
        }
    }
}
