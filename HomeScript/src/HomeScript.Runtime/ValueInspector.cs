using System.Text;
using HomeScript.Runtime.Builtins;

namespace HomeScript.Runtime
{
    // Turns values into readable text the way browser consoles and Node's util.inspect do:
    //   'text' (quoted inside structures), [ 1, 2, 3 ], { a: 1, b: [Object] }, [Function: name], [Circular]
    // Never runs script code (no getters, no toString), so inspecting can't have side effects or hang.
    public static class ValueInspector
    {
        private const int MaxItems = 100;
        private const int MaxLineWidth = 72;

        public static string Inspect(JsValue value, int depth = 2) => Inspect(value, depth, new HashSet<JsObject>(ReferenceEqualityComparer.Instance), topLevel: true);

        private static string Inspect(JsValue value, int depth, HashSet<JsObject> seen, bool topLevel)
        {
            switch (value.Type)
            {
                case JsValueType.String:
                    return Quote(value.AsString);
                case JsValueType.Number:
                    return value.AsNumber == 0 && double.IsNegative(value.AsNumber) ? "-0" : NumberFormatter.ToJsString(value.AsNumber);
                case JsValueType.Object:
                    break;
                default:
                    return value.ToString();
            }

            JsObject obj = value.AsObject;
            if (seen.Contains(obj)) return "[Circular]";

            // Host objects can describe themselves (HomeNet shows DOM nodes as their markup)
            string? custom = obj.InspectOverride;
            if (custom != null) return custom;

            switch (obj)
            {
                case JsFunction fn:
                {
                    string name = fn.DisplayName;
                    string head = fn is BoundFunction ? $"[Function: {name}]" : name == "anonymous" ? "[Function (anonymous)]" : $"[Function: {name}]";
                    return AppendProps(head, obj, depth, seen, skip: k => k is "length" or "name" or "prototype");
                }
                case JsError:
                {
                    PropertyDescriptor? stack = obj.GetOwnProperty("stack");
                    if (stack != null && !stack.IsAccessor && stack.Value.IsString) return stack.Value.AsString;
                    return $"{DataString(obj, "name", "Error")}: {DataString(obj, "message", string.Empty)}";
                }
                case JsPrimitiveObject p:
                    return $"[{p.ClassName}: {Inspect(p.PrimitiveValue, depth, seen, false)}]";
                case JsDate d:
                    return double.IsNaN(d.TimeValue) ? "Invalid Date" : DateMath.ToIsoString(d.TimeValue);
                case JsRegExp rx:
                    return "/" + rx.Source + "/" + rx.Flags;
                case JsWeakMap:
                    return "WeakMap { <items unknown> }";
                case JsWeakSet:
                    return "WeakSet { <items unknown> }";
                case JsNativeIterator it:
                    return $"Object [{it.Kind}] {{}}";
                case JsArrayBuffer buffer:
                    return $"ArrayBuffer {{ byteLength: {buffer.ByteLength} }}";
            }

            if (depth < 0 && obj is JsMap or JsSet or JsPromise or JsTypedArray) return $"[{obj.ClassName}]";
            if (obj is JsMap or JsSet or JsPromise or JsTypedArray)
            {
                seen.Add(obj);
                try
                {
                    return InspectSpecial(obj, depth, seen);
                }
                finally
                {
                    seen.Remove(obj);
                }
            }

            if (depth < 0) return obj is JsArray ? "[Array]" : "[Object]";

            seen.Add(obj);
            try
            {
                var parts = new List<string>();
                bool isArray = obj is JsArray;

                if (obj is JsArray array)
                {
                    int holes = 0;
                    for (uint i = 0; i < array.Length && parts.Count < MaxItems; i++)
                    {
                        if (!array.HasIndex(i))
                        {
                            holes++;
                            continue;
                        }
                        if (holes > 0)
                        {
                            parts.Add($"<{holes} empty item{(holes == 1 ? "" : "s")}>");
                            holes = 0;
                        }
                        parts.Add(InspectProperty(obj.GetOwnProperty(TypeConverter.IndexToString(i))!, depth, seen));
                    }
                    if (holes > 0) parts.Add($"<{holes} empty item{(holes == 1 ? "" : "s")}>");
                    if (array.Length > MaxItems) parts.Add($"... {array.Length - MaxItems} more items");
                }

                foreach (string key in obj.OwnKeys())
                {
                    if (isArray && (key == "length" || TypeConverter.TryGetArrayIndex(key, out _))) continue;
                    PropertyDescriptor? desc = obj.GetOwnProperty(key);
                    if (desc == null || !desc.Enumerable) continue;
                    if (parts.Count >= MaxItems)
                    {
                        parts.Add("...");
                        break;
                    }
                    parts.Add($"{FormatKey(key)}: {InspectProperty(desc, depth, seen)}");
                }

                string prefix = obj.ClassName switch
                {
                    "Arguments" => "[Arguments] ",
                    _ => obj.Prototype == null && !isArray ? "[Object: null prototype] " : string.Empty
                };
                return prefix + Wrap(parts, isArray ? "[" : "{", isArray ? "]" : "}");
            }
            finally
            {
                seen.Remove(obj);
            }
        }

        private static string InspectSpecial(JsObject obj, int depth, HashSet<JsObject> seen)
        {
            var parts = new List<string>();
            switch (obj)
            {
                case JsMap map:
                    foreach ((JsValue k, JsValue v) in map.Table.Entries())
                    {
                        if (parts.Count >= MaxItems)
                        {
                            parts.Add("...");
                            break;
                        }
                        parts.Add($"{Inspect(k, depth - 1, seen, false)} => {Inspect(v, depth - 1, seen, false)}");
                    }
                    return $"Map({map.Table.Count}) " + Wrap(parts, "{", "}");
                case JsSet set:
                    foreach ((JsValue k, JsValue _) in set.Table.Entries())
                    {
                        if (parts.Count >= MaxItems)
                        {
                            parts.Add("...");
                            break;
                        }
                        parts.Add(Inspect(k, depth - 1, seen, false));
                    }
                    return $"Set({set.Table.Count}) " + Wrap(parts, "{", "}");
                case JsPromise promise:
                    string state = promise.State switch
                    {
                        PromiseState.Pending => "<pending>",
                        PromiseState.Fulfilled => Inspect(promise.Result, depth - 1, seen, false),
                        _ => "<rejected> " + Inspect(promise.Result, depth - 1, seen, false)
                    };
                    return "Promise { " + state + " }";
                default:
                    var ta = (JsTypedArray)obj;
                    for (int i = 0; i < ta.Length && i < MaxItems; i++) parts.Add(NumberFormatter.ToJsString(ta.GetElement(i)));
                    if (ta.Length > MaxItems) parts.Add($"... {ta.Length - MaxItems} more items");
                    return $"{ta.ClassName}({ta.Length}) " + Wrap(parts, "[", "]");
            }
        }

        private static string InspectProperty(PropertyDescriptor desc, int depth, HashSet<JsObject> seen)
        {
            if (desc.IsAccessor)
            {
                return desc.Getter != null && desc.Setter != null ? "[Getter/Setter]" : desc.Getter != null ? "[Getter]" : "[Setter]";
            }
            return Inspect(desc.Value, depth - 1, seen, false);
        }

        private static string AppendProps(string head, JsObject obj, int depth, HashSet<JsObject> seen, Func<string, bool> skip)
        {
            var parts = new List<string>();
            foreach (string key in obj.OwnKeys())
            {
                if (skip(key)) continue;
                PropertyDescriptor? desc = obj.GetOwnProperty(key);
                if (desc == null || !desc.Enumerable) continue;
                parts.Add($"{FormatKey(key)}: {InspectProperty(desc, depth, seen)}");
            }
            return parts.Count == 0 ? head : head + " " + Wrap(parts, "{", "}");
        }

        private static string Wrap(List<string> parts, string open, string close)
        {
            if (parts.Count == 0) return open + close;
            string single = $"{open} {string.Join(", ", parts)} {close}";
            if (single.Length <= MaxLineWidth && !single.Contains('\n')) return single;
            var sb = new StringBuilder(open).Append('\n');
            for (int i = 0; i < parts.Count; i++)
            {
                sb.Append("  ").Append(parts[i].Replace("\n", "\n  "));
                if (i < parts.Count - 1) sb.Append(',');
                sb.Append('\n');
            }
            return sb.Append(close).ToString();
        }

        private static string DataString(JsObject o, string key, string fallback)
        {
            JsValue v = o.Get(key);
            return v.IsString ? v.AsString : fallback;
        }

        private static string FormatKey(string key)
        {
            if (JsSymbol.IsSymbolKey(key)) return "[" + JsSymbol.DisplayKey(key) + "]";
            if (key.Length > 0 && (char.IsLetter(key[0]) || key[0] == '_' || key[0] == '$') && key.All(c => char.IsLetterOrDigit(c) || c == '_' || c == '$')) return key;
            return Quote(key);
        }

        private static string Quote(string s)
        {
            char quote = s.Contains('\'') && !s.Contains('"') ? '"' : '\'';
            var sb = new StringBuilder().Append(quote);
            foreach (char c in s)
            {
                switch (c)
                {
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\\': sb.Append("\\\\"); break;
                    default:
                        if (c == quote) sb.Append('\\').Append(c);
                        else if (c < 0x20) sb.Append("\\x").Append(((int)c).ToString("x2"));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.Append(quote).ToString();
        }
    }
}
