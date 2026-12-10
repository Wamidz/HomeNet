namespace HomeScript.Runtime
{
    // A Symbol value. Property tables are keyed by strings, so every symbol also owns a private key string that
    // starts with two Unicode noncharacters (U+FDD0 U+FDEF). Ordinary scripts never produce such strings, which
    // keeps symbol keys apart from string keys without a second key type in every property table. Code that lists
    // keys (Object.keys, for-in, JSON) filters them with IsSymbolKey and maps them back with FromKey.
    public sealed class JsSymbol
    {
        public const string KeyPrefix = "\uFDD0\uFDEF";

        private static readonly object Gate = new object();
        private static readonly Dictionary<string, JsSymbol> ByKey = new Dictionary<string, JsSymbol>(StringComparer.Ordinal);
        private static readonly Dictionary<string, JsSymbol> Registry = new Dictionary<string, JsSymbol>(StringComparer.Ordinal);
        private static long _nextId;

        public string? Description { get; }
        public string Key { get; }
        public bool IsRegistered { get; private set; }

        public JsSymbol(string? description)
        {
            Description = description;
            long id = Interlocked.Increment(ref _nextId);
            Key = KeyPrefix + id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            lock (Gate) ByKey[Key] = this;
        }

        public static bool IsSymbolKey(string key) => key.Length > 2 && key[0] == '\uFDD0' && key[1] == '\uFDEF';

        public static JsSymbol? FromKey(string key)
        {
            lock (Gate) return ByKey.TryGetValue(key, out JsSymbol? s) ? s : null;
        }

        // Symbol.for: one shared symbol per key string, across all engines in the process.
        public static JsSymbol For(string key)
        {
            lock (Gate)
            {
                if (Registry.TryGetValue(key, out JsSymbol? existing)) return existing;
            }
            var created = new JsSymbol(key) { IsRegistered = true };
            lock (Gate)
            {
                if (Registry.TryGetValue(key, out JsSymbol? raced)) return raced;
                Registry[key] = created;
            }
            return created;
        }

        // "Symbol(desc)" as String(sym) and sym.toString() produce.
        public override string ToString() => $"Symbol({Description})";

        // The name a function gets when defined under this key: "[Symbol.iterator]" style.
        public string FunctionName => Description == null ? string.Empty : $"[{Description}]";

        // Display text for a property key in error messages and inspection.
        public static string DisplayKey(string key) => IsSymbolKey(key) && FromKey(key) is { } s ? s.ToString() : key;

        // ------------------------------------------------------------------ well-known symbols (shared by all realms)

        public static readonly JsSymbol AsyncIterator = new JsSymbol("Symbol.asyncIterator");
        public static readonly JsSymbol HasInstance = new JsSymbol("Symbol.hasInstance");
        public static readonly JsSymbol IsConcatSpreadable = new JsSymbol("Symbol.isConcatSpreadable");
        public static readonly JsSymbol Iterator = new JsSymbol("Symbol.iterator");
        public static readonly JsSymbol Match = new JsSymbol("Symbol.match");
        public static readonly JsSymbol MatchAll = new JsSymbol("Symbol.matchAll");
        public static readonly JsSymbol Replace = new JsSymbol("Symbol.replace");
        public static readonly JsSymbol Search = new JsSymbol("Symbol.search");
        public static readonly JsSymbol Species = new JsSymbol("Symbol.species");
        public static readonly JsSymbol Split = new JsSymbol("Symbol.split");
        public static readonly JsSymbol ToPrimitive = new JsSymbol("Symbol.toPrimitive");
        public static readonly JsSymbol ToStringTag = new JsSymbol("Symbol.toStringTag");
        public static readonly JsSymbol Unscopables = new JsSymbol("Symbol.unscopables");

        public static IEnumerable<(string Name, JsSymbol Symbol)> WellKnown => new[]
        {
            ("asyncIterator", AsyncIterator), ("hasInstance", HasInstance), ("isConcatSpreadable", IsConcatSpreadable),
            ("iterator", Iterator), ("match", Match), ("matchAll", MatchAll), ("replace", Replace), ("search", Search),
            ("species", Species), ("split", Split), ("toPrimitive", ToPrimitive), ("toStringTag", ToStringTag),
            ("unscopables", Unscopables)
        };
    }
}
