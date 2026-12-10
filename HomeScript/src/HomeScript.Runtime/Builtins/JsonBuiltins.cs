using System.Globalization;
using System.Text;

namespace HomeScript.Runtime.Builtins
{
    // JSON.parse (strict JSON grammar, optional reviver) and JSON.stringify (replacer function or allow-list,
    // indentation, toJSON, cycle detection) as specified in ECMA-262 section 25.5.
    public static class JsonBuiltins
    {
        internal static void Install(Realm realm)
        {
            JsObject json = realm.CreateObject();
            realm.GlobalObject.DefineData("JSON", json);
            json.DefineData(JsSymbol.ToStringTag, "JSON", PropertyFlags.Configurable);

            realm.DefineMethod(json, "parse", 2, (t, args) =>
            {
                string text = TypeConverter.ToString(realm, Realm.Arg(args, 0));
                JsValue result = new JsonParser(realm, text).ParseDocument();
                JsValue reviver = Realm.Arg(args, 1);
                if (reviver.AsFunction is { } fn)
                {
                    JsObject root = realm.CreateObject();
                    root.DefineOwnProperty(string.Empty, new PropertyDescriptor(result));
                    return Internalize(realm, root, string.Empty, fn);
                }
                return result;
            });

            realm.DefineMethod(json, "stringify", 3, (t, args) =>
            {
                string? s = Stringify(realm, Realm.Arg(args, 0), Realm.Arg(args, 1), Realm.Arg(args, 2));
                return s == null ? JsValue.Undefined : s;
            });
        }

        // ================================================================== parse

        private static JsValue Internalize(Realm realm, JsObject holder, string name, JsFunction reviver)
        {
            JsValue val = holder.Get(name);
            if (val.IsObject)
            {
                JsObject o = val.AsObject;
                if (ArrayBuiltins.IsArray(val))
                {
                    double len = ArrayBuiltins.LengthOfArrayLike(realm, o);
                    for (double i = 0; i < len; i++) Revive(realm, o, TypeConverter.IndexKey(i), reviver);
                }
                else
                {
                    foreach (string key in ObjectBuiltins.EnumerableOwnKeys(o).ToList()) Revive(realm, o, key, reviver);
                }
            }
            return reviver.Call(holder, new[] { (JsValue)name, val });
        }

        private static void Revive(Realm realm, JsObject o, string key, JsFunction reviver)
        {
            JsValue newElement = Internalize(realm, o, key, reviver);
            if (newElement.IsUndefined) o.Delete(key);
            else o.DefineOwnProperty(key, new PropertyDescriptor(newElement));
        }

        private sealed class JsonParser
        {
            private readonly Realm _realm;
            private readonly string _text;
            private int _pos;
            private int _depth;

            public JsonParser(Realm realm, string text)
            {
                _realm = realm;
                _text = text;
            }

            public JsValue ParseDocument()
            {
                SkipWhitespace();
                JsValue v = ParseValue();
                SkipWhitespace();
                if (_pos < _text.Length) throw Unexpected();
                return v;
            }

            private JavaScriptException Unexpected()
            {
                if (_pos >= _text.Length) return _realm.SyntaxError("Unexpected end of JSON input");
                string token = _text[_pos] == '"' ? "string" : $"token '{_text[_pos]}'";
                return _realm.SyntaxError($"Unexpected {token} in JSON at position {_pos}");
            }

            private void SkipWhitespace()
            {
                while (_pos < _text.Length)
                {
                    char c = _text[_pos];
                    if (c == ' ' || c == '\t' || c == '\n' || c == '\r') _pos++;
                    else break;
                }
            }

            private JsValue ParseValue()
            {
                if (_pos >= _text.Length) throw Unexpected();
                char c = _text[_pos];
                switch (c)
                {
                    case '{': return ParseObject();
                    case '[': return ParseArray();
                    case '"': return ParseString();
                    case 't': return Literal("true", JsValue.True);
                    case 'f': return Literal("false", JsValue.False);
                    case 'n': return Literal("null", JsValue.Null);
                    default:
                        if (c == '-' || (c >= '0' && c <= '9')) return ParseNumber();
                        throw Unexpected();
                }
            }

            private JsValue Literal(string word, JsValue value)
            {
                if (string.CompareOrdinal(_text, _pos, word, 0, word.Length) != 0)
                {
                    for (int i = 0; i < word.Length; i++)
                    {
                        if (_pos + i >= _text.Length || _text[_pos + i] != word[i])
                        {
                            _pos += i;
                            throw Unexpected();
                        }
                    }
                }
                _pos += word.Length;
                return value;
            }

            private JsValue ParseNumber()
            {
                int start = _pos;
                if (_text[_pos] == '-') _pos++;
                if (_pos >= _text.Length) throw Unexpected();
                if (_text[_pos] == '0') _pos++;
                else if (_text[_pos] >= '1' && _text[_pos] <= '9') while (_pos < _text.Length && char.IsAsciiDigit(_text[_pos])) _pos++;
                else throw Unexpected();
                if (_pos < _text.Length && _text[_pos] == '.')
                {
                    _pos++;
                    if (_pos >= _text.Length || !char.IsAsciiDigit(_text[_pos])) throw Unexpected();
                    while (_pos < _text.Length && char.IsAsciiDigit(_text[_pos])) _pos++;
                }
                if (_pos < _text.Length && (_text[_pos] == 'e' || _text[_pos] == 'E'))
                {
                    _pos++;
                    if (_pos < _text.Length && (_text[_pos] == '+' || _text[_pos] == '-')) _pos++;
                    if (_pos >= _text.Length || !char.IsAsciiDigit(_text[_pos])) throw Unexpected();
                    while (_pos < _text.Length && char.IsAsciiDigit(_text[_pos])) _pos++;
                }
                return double.Parse(_text.AsSpan(start, _pos - start), NumberStyles.Float, CultureInfo.InvariantCulture);
            }

            private string ParseString()
            {
                _pos++; // opening quote
                int start = _pos;
                // Fast path: no escapes
                while (_pos < _text.Length)
                {
                    char c = _text[_pos];
                    if (c == '"')
                    {
                        string simple = _text.Substring(start, _pos - start);
                        _pos++;
                        return simple;
                    }
                    if (c == '\\') break;
                    if (c < 0x20) throw Unexpected();
                    _pos++;
                }

                var sb = new StringBuilder(_text, start, _pos - start, _pos - start + 16);
                while (true)
                {
                    if (_pos >= _text.Length) throw _realm.SyntaxError("Unterminated string in JSON at position " + _pos);
                    char c = _text[_pos];
                    if (c == '"')
                    {
                        _pos++;
                        return sb.ToString();
                    }
                    if (c < 0x20) throw Unexpected();
                    if (c != '\\')
                    {
                        sb.Append(c);
                        _pos++;
                        continue;
                    }
                    _pos++;
                    if (_pos >= _text.Length) throw Unexpected();
                    char e = _text[_pos++];
                    switch (e)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                        {
                            int code = 0;
                            for (int i = 0; i < 4; i++)
                            {
                                if (_pos >= _text.Length) throw Unexpected();
                                int d = TypeConverter.DigitValue(_text[_pos]);
                                if (d < 0 || d > 15) throw Unexpected();
                                code = code * 16 + d;
                                _pos++;
                            }
                            sb.Append((char)code);
                            break;
                        }
                        default:
                            _pos--;
                            throw Unexpected();
                    }
                }
            }

            private JsValue ParseArray()
            {
                if (++_depth > 5000) throw _realm.RangeError("Maximum JSON nesting depth exceeded");
                _pos++;
                var items = new List<JsValue>();
                SkipWhitespace();
                if (_pos < _text.Length && _text[_pos] == ']')
                {
                    _pos++;
                    _depth--;
                    return _realm.CreateArray(items);
                }
                while (true)
                {
                    SkipWhitespace();
                    items.Add(ParseValue());
                    SkipWhitespace();
                    if (_pos >= _text.Length) throw Unexpected();
                    if (_text[_pos] == ',')
                    {
                        _pos++;
                        continue;
                    }
                    if (_text[_pos] == ']')
                    {
                        _pos++;
                        _depth--;
                        return _realm.CreateArray(items);
                    }
                    throw Unexpected();
                }
            }

            private JsValue ParseObject()
            {
                if (++_depth > 5000) throw _realm.RangeError("Maximum JSON nesting depth exceeded");
                _pos++;
                JsObject o = _realm.CreateObject();
                SkipWhitespace();
                if (_pos < _text.Length && _text[_pos] == '}')
                {
                    _pos++;
                    _depth--;
                    return o;
                }
                while (true)
                {
                    SkipWhitespace();
                    if (_pos >= _text.Length || _text[_pos] != '"') throw Unexpected();
                    string key = ParseString();
                    SkipWhitespace();
                    if (_pos >= _text.Length || _text[_pos] != ':') throw Unexpected();
                    _pos++;
                    SkipWhitespace();
                    JsValue value = ParseValue();
                    o.DefineOwnProperty(key, new PropertyDescriptor(value)); // "__proto__" is an ordinary key here
                    SkipWhitespace();
                    if (_pos >= _text.Length) throw Unexpected();
                    if (_text[_pos] == ',')
                    {
                        _pos++;
                        continue;
                    }
                    if (_text[_pos] == '}')
                    {
                        _pos++;
                        _depth--;
                        return o;
                    }
                    throw Unexpected();
                }
            }
        }

        // ================================================================== stringify

        public static string? Stringify(Realm realm, JsValue value, JsValue replacer, JsValue space)
        {
            JsFunction? replacerFn = null;
            List<string>? propertyList = null;
            if (replacer.IsObject)
            {
                if (replacer.AsObject is JsFunction f)
                {
                    replacerFn = f;
                }
                else if (ArrayBuiltins.IsArray(replacer))
                {
                    propertyList = new List<string>();
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    JsObject r = replacer.AsObject;
                    double len = ArrayBuiltins.LengthOfArrayLike(realm, r);
                    for (double i = 0; i < len; i++)
                    {
                        JsValue v = ArrayBuiltins.Get(r, i);
                        string? item = null;
                        if (v.IsString) item = v.AsString;
                        else if (v.IsNumber) item = NumberFormatter.ToJsString(v.AsNumber);
                        else if (v.IsObject && v.AsObject is JsPrimitiveObject { PrimitiveValue.IsString: true } or JsPrimitiveObject { PrimitiveValue.IsNumber: true }) item = TypeConverter.ToString(realm, v);
                        if (item != null && seen.Add(item)) propertyList.Add(item);
                    }
                }
            }

            if (space.IsObject && space.AsObject is JsPrimitiveObject sp)
            {
                if (sp.PrimitiveValue.IsNumber) space = TypeConverter.ToNumber(realm, space);
                else if (sp.PrimitiveValue.IsString) space = TypeConverter.ToString(realm, space);
            }
            string gap = string.Empty;
            if (space.IsNumber)
            {
                int n = (int)Math.Min(10, TypeConverter.ToIntegerOrInfinity(realm, space));
                if (n > 0) gap = new string(' ', n);
            }
            else if (space.IsString)
            {
                gap = space.AsString.Length <= 10 ? space.AsString : space.AsString.Substring(0, 10);
            }

            var serializer = new JsonSerializer(realm, replacerFn, propertyList, gap);
            JsObject wrapper = realm.CreateObject();
            wrapper.DefineOwnProperty(string.Empty, new PropertyDescriptor(value));
            var sb = new StringBuilder();
            return serializer.SerializeProperty(string.Empty, wrapper, sb, string.Empty) ? sb.ToString() : null;
        }

        private sealed class JsonSerializer
        {
            private readonly Realm _realm;
            private readonly JsFunction? _replacer;
            private readonly List<string>? _propertyList;
            private readonly string _gap;
            private readonly List<JsObject> _stack = new List<JsObject>();

            public JsonSerializer(Realm realm, JsFunction? replacer, List<string>? propertyList, string gap)
            {
                _realm = realm;
                _replacer = replacer;
                _propertyList = propertyList;
                _gap = gap;
            }

            // SerializeJSONProperty: appends the value's JSON text; returns false for "undefined" (skip this property).
            public bool SerializeProperty(string key, JsObject holder, StringBuilder sb, string indent)
            {
                JsValue value = holder.Get(key);
                if (value.IsObject)
                {
                    JsValue toJson = value.AsObject.Get("toJSON", value);
                    if (toJson.AsFunction is { } tj) value = tj.Call(value, new JsValue[] { key });
                }
                if (_replacer != null) value = _replacer.Call(holder, new[] { (JsValue)key, value });

                if (value.IsObject && value.AsObject is JsPrimitiveObject p)
                {
                    if (p.PrimitiveValue.IsNumber) value = TypeConverter.ToNumber(_realm, value);
                    else if (p.PrimitiveValue.IsString) value = TypeConverter.ToString(_realm, value);
                    else if (p.PrimitiveValue.IsBoolean) value = p.PrimitiveValue;
                }

                switch (value.Type)
                {
                    case JsValueType.Null:
                        sb.Append("null");
                        return true;
                    case JsValueType.Boolean:
                        sb.Append(value.AsBoolean ? "true" : "false");
                        return true;
                    case JsValueType.String:
                        Quote(sb, value.AsString);
                        return true;
                    case JsValueType.Number:
                        sb.Append(double.IsFinite(value.AsNumber) ? NumberFormatter.ToJsString(value.AsNumber) : "null");
                        return true;
                    case JsValueType.Object when value.AsObject is not JsFunction:
                        if (ArrayBuiltins.IsArray(value)) SerializeArray(value.AsObject, sb, indent);
                        else SerializeObject(value.AsObject, sb, indent);
                        return true;
                    default:
                        return false; // undefined, symbols and functions are skipped
                }
            }

            private void Enter(JsObject o)
            {
                foreach (JsObject s in _stack)
                {
                    if (ReferenceEquals(s, o)) throw _realm.TypeError("Converting circular structure to JSON");
                }
                if (_stack.Count > 5000) throw _realm.RangeError("Maximum call stack size exceeded");
                _stack.Add(o);
            }

            private void SerializeObject(JsObject o, StringBuilder sb, string indent)
            {
                Enter(o);
                string stepback = indent;
                string inner = indent + _gap;
                IEnumerable<string> keys = _propertyList ?? ObjectBuiltins.EnumerableOwnKeys(o).Where(k => !JsSymbol.IsSymbolKey(k)).ToList();
                sb.Append('{');
                bool any = false;
                foreach (string key in keys)
                {
                    int mark = sb.Length;
                    if (any) sb.Append(',');
                    if (_gap.Length > 0) sb.Append('\n').Append(inner);
                    Quote(sb, key);
                    sb.Append(':');
                    if (_gap.Length > 0) sb.Append(' ');
                    if (SerializeProperty(key, o, sb, inner)) any = true;
                    else sb.Length = mark;
                }
                if (any && _gap.Length > 0) sb.Append('\n').Append(stepback);
                sb.Append('}');
                _stack.RemoveAt(_stack.Count - 1);
            }

            private void SerializeArray(JsObject o, StringBuilder sb, string indent)
            {
                Enter(o);
                string inner = indent + _gap;
                double len = ArrayBuiltins.LengthOfArrayLike(_realm, o);
                sb.Append('[');
                for (double i = 0; i < len; i++)
                {
                    if (i > 0) sb.Append(',');
                    if (_gap.Length > 0) sb.Append('\n').Append(inner);
                    if (!SerializeProperty(TypeConverter.IndexKey(i), o, sb, inner)) sb.Append("null");
                }
                if (len > 0 && _gap.Length > 0) sb.Append('\n').Append(indent);
                sb.Append(']');
                _stack.RemoveAt(_stack.Count - 1);
            }
        }

        // QuoteJSONString, including escapes for lone surrogates.
        public static void Quote(StringBuilder sb, string s)
        {
            sb.Append('"');
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20)
                        {
                            sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
                        {
                            sb.Append(c).Append(s[i + 1]);
                            i++;
                        }
                        else if (char.IsSurrogate(c))
                        {
                            sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            sb.Append(c);
                        }
                        break;
                }
            }
            sb.Append('"');
        }

        public static string Quote(string s)
        {
            var sb = new StringBuilder(s.Length + 2);
            Quote(sb, s);
            return sb.ToString();
        }
    }
}
