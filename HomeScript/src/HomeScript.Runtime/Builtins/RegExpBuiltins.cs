using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace HomeScript.Runtime.Builtins
{
    // A compiled pattern: the .NET Regex (plus a \G-anchored copy for sticky matching) and the group layout.
    public sealed class RegExpProgram
    {
        private static readonly ConcurrentDictionary<(string, string), RegExpProgram> Cache = new ConcurrentDictionary<(string, string), RegExpProgram>();
        private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(5);

        private Regex? _sticky;

        public string Source { get; }
        public string Flags { get; }
        public TranslatedPattern Translated { get; }
        public Regex Regex { get; }
        public Regex Sticky => _sticky ??= new Regex("\\G(?:" + Translated.Pattern + ")", Regex.Options, MatchTimeout);

        private RegExpProgram(string source, string flags)
        {
            Source = source;
            Flags = flags;
            Translated = RegExpTranslator.Translate(source, flags);
            RegexOptions options = RegexOptions.CultureInvariant;
            if (flags.Contains('i')) options |= RegexOptions.IgnoreCase;
            try
            {
                Regex = new Regex(Translated.Pattern, options, MatchTimeout);
            }
            catch (ArgumentException ex)
            {
                throw new RegExpSyntaxException(ex.Message);
            }
        }

        // Translation and Regex construction are cached: regex literals inside functions are re-created on every call.
        public static RegExpProgram Get(string source, string flags)
        {
            if (Cache.TryGetValue((source, flags), out RegExpProgram? cached)) return cached;
            var program = new RegExpProgram(source, flags);
            if (Cache.Count > 4096) Cache.Clear();
            Cache[(source, flags)] = program;
            return program;
        }
    }

    // A RegExp instance. lastIndex is an ordinary own data property, as in the spec.
    public sealed class JsRegExp : JsObject
    {
        public RegExpProgram Program { get; private set; }

        public JsRegExp(JsObject? prototype, RegExpProgram program) : base(prototype)
        {
            Program = program;
            DefineOwnProperty("lastIndex", new PropertyDescriptor(0, PropertyFlags.Writable));
        }

        public override string ClassName => "RegExp";

        public string Source => Program.Source;
        public string Flags => Program.Flags;

        internal void Reinitialize(RegExpProgram program) => Program = program;

        // True when only lastIndex is an own property (no shadowing exec/flags on the instance).
        internal bool HasOnlyLastIndex => OwnPropertyCount == 1;
    }

    // State behind RegExp.$1..$9, RegExp.lastMatch, RegExp.input and friends.
    public sealed class RegExpLegacyState
    {
        public string Input = string.Empty;
        public Match? LastMatch;
    }

    // One match, independent of whether it came from the built-in exec or a user-defined exec.
    internal readonly struct MatchRecord
    {
        public readonly string Matched;
        public readonly int Position;
        public readonly JsValue[] Captures;
        public readonly JsValue Groups;

        public MatchRecord(string matched, int position, JsValue[] captures, JsValue groups)
        {
            Matched = matched;
            Position = position;
            Captures = captures;
            Groups = groups;
        }
    }

    public static class RegExpBuiltins
    {
        private const string ValidFlags = "dgimsuvy";

        internal static void Install(Realm realm)
        {
            var proto = new JsObject(realm.ObjectPrototype);
            realm.RegExpPrototype = proto;

            NativeFunction ctor = null!;
            ctor = realm.DefineConstructor("RegExp", 2, proto,
                (thisValue, args) => Construct(realm, ctor, args, null),
                (args, newTarget) => Construct(realm, ctor, args, newTarget));
            realm.DefineSpeciesGetter(ctor);
            InstallLegacyStatics(realm, ctor);

            NativeFunction exec = realm.DefineMethod(proto, "exec", 1, (t, args) =>
            {
                if (!t.IsObject || t.AsObject is not JsRegExp rx) throw realm.TypeError($"RegExp.prototype.exec called on incompatible receiver {Realm.Describe(t)}");
                return BuiltinExec(realm, rx, TypeConverter.ToString(realm, Realm.Arg(args, 0)));
            });
            realm.RegExpExecFunction = exec;

            realm.DefineMethod(proto, "test", 1, (t, args) =>
            {
                JsObject rx = realm.RequireObject(t, "RegExp.prototype.test receiver");
                string s = TypeConverter.ToString(realm, Realm.Arg(args, 0));
                if (IsPristine(realm, rx, out JsRegExp? pristine)) return RunPristine(realm, pristine!, s) != null;
                return !RegExpExec(realm, rx, s).IsNull;
            });

            realm.DefineMethod(proto, "toString", 0, (t, args) =>
            {
                JsObject rx = realm.RequireObject(t, "RegExp.prototype.toString receiver");
                return "/" + TypeConverter.ToString(realm, rx.Get("source")) + "/" + TypeConverter.ToString(realm, rx.Get("flags"));
            });

            realm.DefineMethod(proto, "compile", 2, (t, args) =>
            {
                if (!t.IsObject || t.AsObject is not JsRegExp rx) throw realm.TypeError("RegExp.prototype.compile called on incompatible receiver");
                JsValue pattern = Realm.Arg(args, 0), flags = Realm.Arg(args, 1);
                string p, f;
                if (pattern.IsObject && pattern.AsObject is JsRegExp other)
                {
                    if (!flags.IsUndefined) throw realm.TypeError("Cannot supply flags when constructing one RegExp from another");
                    p = other.Source;
                    f = other.Flags;
                }
                else
                {
                    p = pattern.IsUndefined ? string.Empty : TypeConverter.ToString(realm, pattern);
                    f = flags.IsUndefined ? string.Empty : TypeConverter.ToString(realm, flags);
                }
                rx.Reinitialize(Compile(realm, p, f));
                realm.SetOrThrow(rx, "lastIndex", 0);
                return rx;
            });

            // Flag accessors
            void FlagGetter(string name, char flag)
            {
                realm.DefineGetter(proto, name, (t, args) =>
                {
                    if (t.IsObject && t.AsObject is JsRegExp rx) return rx.Flags.Contains(flag);
                    if (t.IsObject && ReferenceEquals(t.AsObject, proto)) return JsValue.Undefined;
                    throw realm.TypeError($"RegExp.prototype.{name} getter called on non-RegExp object");
                });
            }
            FlagGetter("hasIndices", 'd');
            FlagGetter("global", 'g');
            FlagGetter("ignoreCase", 'i');
            FlagGetter("multiline", 'm');
            FlagGetter("dotAll", 's');
            FlagGetter("unicode", 'u');
            FlagGetter("unicodeSets", 'v');
            FlagGetter("sticky", 'y');

            NativeFunction flagsGetter = realm.DefineGetter(proto, "flags", (t, args) =>
            {
                JsObject rx = realm.RequireObject(t, "RegExp.prototype.flags getter receiver");
                var sb = new StringBuilder();
                foreach ((string name, char flag) in new[] { ("hasIndices", 'd'), ("global", 'g'), ("ignoreCase", 'i'), ("multiline", 'm'), ("dotAll", 's'), ("unicode", 'u'), ("unicodeSets", 'v'), ("sticky", 'y') })
                {
                    if (TypeConverter.ToBoolean(rx.Get(name))) sb.Append(flag);
                }
                return sb.ToString();
            });
            realm.Intrinsics["%RegExp.prototype.flags%"] = flagsGetter;

            realm.DefineGetter(proto, "source", (t, args) =>
            {
                if (t.IsObject && t.AsObject is JsRegExp rx) return EscapeSource(rx.Source);
                if (t.IsObject && ReferenceEquals(t.AsObject, proto)) return "(?:)";
                throw realm.TypeError("RegExp.prototype.source getter called on non-RegExp object");
            });

            realm.DefineMethod(proto, JsSymbol.Match, 1, (t, args) => SymbolMatch(realm, realm.RequireObject(t, "RegExp.prototype[Symbol.match] receiver"), TypeConverter.ToString(realm, Realm.Arg(args, 0))));
            realm.DefineMethod(proto, JsSymbol.MatchAll, 1, (t, args) => SymbolMatchAll(realm, ctor, realm.RequireObject(t, "RegExp.prototype[Symbol.matchAll] receiver"), TypeConverter.ToString(realm, Realm.Arg(args, 0))));
            realm.DefineMethod(proto, JsSymbol.Replace, 2, (t, args) => SymbolReplace(realm, realm.RequireObject(t, "RegExp.prototype[Symbol.replace] receiver"), TypeConverter.ToString(realm, Realm.Arg(args, 0)), Realm.Arg(args, 1)));
            realm.DefineMethod(proto, JsSymbol.Search, 1, (t, args) => SymbolSearch(realm, realm.RequireObject(t, "RegExp.prototype[Symbol.search] receiver"), TypeConverter.ToString(realm, Realm.Arg(args, 0))));
            realm.DefineMethod(proto, JsSymbol.Split, 2, (t, args) => SymbolSplit(realm, ctor, realm.RequireObject(t, "RegExp.prototype[Symbol.split] receiver"), TypeConverter.ToString(realm, Realm.Arg(args, 0)), Realm.Arg(args, 1)));
        }

        // ================================================================== creation

        private static JsValue Construct(Realm realm, JsFunction ctor, JsValue[] args, JsObject? newTarget)
        {
            JsValue pattern = Realm.Arg(args, 0), flags = Realm.Arg(args, 1);
            bool patternIsRegExp = IsRegExp(realm, pattern);
            if (newTarget == null)
            {
                newTarget = ctor;
                if (patternIsRegExp && flags.IsUndefined)
                {
                    JsValue patternCtor = pattern.AsObject.Get("constructor");
                    if (patternCtor.IsObject && ReferenceEquals(patternCtor.AsObject, ctor)) return pattern;
                }
            }

            JsValue p, f;
            if (pattern.IsObject && pattern.AsObject is JsRegExp rx)
            {
                p = rx.Source;
                f = flags.IsUndefined ? rx.Flags : flags;
            }
            else if (patternIsRegExp)
            {
                p = pattern.AsObject.Get("source");
                f = flags.IsUndefined ? pattern.AsObject.Get("flags") : flags;
            }
            else
            {
                p = pattern;
                f = flags;
            }

            string ps = p.IsUndefined ? string.Empty : TypeConverter.ToString(realm, p);
            string fs = f.IsUndefined ? string.Empty : TypeConverter.ToString(realm, f);
            var result = new JsRegExp(realm.PrototypeFromConstructor(newTarget, realm.RegExpPrototype), Compile(realm, ps, fs));
            return result;
        }

        private static RegExpProgram Compile(Realm realm, string pattern, string flags)
        {
            foreach (char c in flags)
            {
                if (!ValidFlags.Contains(c) || flags.IndexOf(c) != flags.LastIndexOf(c)) throw realm.SyntaxError($"Invalid flags supplied to RegExp constructor '{flags}'");
            }
            if (flags.Contains('u') && flags.Contains('v')) throw realm.SyntaxError($"Invalid flags supplied to RegExp constructor '{flags}'");
            try
            {
                return RegExpProgram.Get(pattern, flags);
            }
            catch (RegExpSyntaxException ex)
            {
                throw realm.SyntaxError($"Invalid regular expression: /{pattern}/{flags}: {ex.Message}");
            }
        }

        // RegExpCreate (used by String.prototype.match/search/matchAll).
        public static JsObject Create(Realm realm, JsValue pattern, JsValue flags)
        {
            string ps = pattern.IsUndefined ? string.Empty : TypeConverter.ToString(realm, pattern);
            string fs = flags.IsUndefined ? string.Empty : TypeConverter.ToString(realm, flags);
            return new JsRegExp(realm.RegExpPrototype, Compile(realm, ps, fs));
        }

        // Regex literals in code: /ab+c/gi
        public static JsRegExp CreateFromLiteral(Realm realm, string pattern, string flags) =>
            new JsRegExp(realm.RegExpPrototype, Compile(realm, pattern, flags));

        public static bool IsRegExp(Realm realm, JsValue v)
        {
            if (!v.IsObject) return false;
            JsValue matcher = v.AsObject.Get(JsSymbol.Match.Key);
            if (!matcher.IsUndefined) return TypeConverter.ToBoolean(matcher);
            return v.AsObject is JsRegExp;
        }

        private static string EscapeSource(string source)
        {
            if (source.Length == 0) return "(?:)";
            var sb = new StringBuilder();
            bool inClass = false;
            for (int i = 0; i < source.Length; i++)
            {
                char c = source[i];
                if (c == '\\' && i + 1 < source.Length)
                {
                    sb.Append(c).Append(source[++i]);
                    continue;
                }
                if (c == '[') inClass = true;
                else if (c == ']') inClass = false;
                if (c == '/' && !inClass) sb.Append("\\/");
                else if (c == '\n') sb.Append("\\n");
                else if (c == '\r') sb.Append("\\r");
                else if (c == (char)0x2028) sb.Append("\\u2028");
                else if (c == (char)0x2029) sb.Append("\\u2029");
                else sb.Append(c);
            }
            return sb.ToString();
        }

        // ================================================================== exec

        private static Match? Run(Realm realm, JsRegExp rx, string s, int start, bool sticky)
        {
            try
            {
                Match m = sticky ? rx.Program.Sticky.Match(s, start) : rx.Program.Regex.Match(s, start);
                if (!m.Success) return null;
                realm.RegExpLegacy.Input = s;
                realm.RegExpLegacy.LastMatch = m;
                return m;
            }
            catch (RegexMatchTimeoutException)
            {
                throw realm.Throw(ErrorType.Error, $"Regular expression /{rx.Source}/ took too long to match");
            }
        }

        // RegExpBuiltinExec up to the match: handles lastIndex for global/sticky, returns the .NET match or null.
        private static Match? RunPristine(Realm realm, JsRegExp rx, string s)
        {
            string flags = rx.Flags;
            bool global = flags.Contains('g'), sticky = flags.Contains('y');
            double lastIndex = 0;
            if (global || sticky)
            {
                lastIndex = TypeConverter.ToLength(realm, rx.Get("lastIndex"));
            }
            else
            {
                JsValue li = rx.Get("lastIndex");
                if (!li.IsNumber) TypeConverter.ToLength(realm, li); // observable conversion, value unused
            }
            if (lastIndex > s.Length)
            {
                if (global || sticky) realm.SetOrThrow(rx, "lastIndex", 0);
                return null;
            }
            Match? m = Run(realm, rx, s, (int)lastIndex, sticky);
            if (m == null)
            {
                if (global || sticky) realm.SetOrThrow(rx, "lastIndex", 0);
                return null;
            }
            if (global || sticky) realm.SetOrThrow(rx, "lastIndex", m.Index + m.Length);
            return m;
        }

        public static JsValue BuiltinExec(Realm realm, JsRegExp rx, string s)
        {
            Match? m = RunPristine(realm, rx, s);
            return m == null ? JsValue.Null : BuildResult(realm, rx, s, m);
        }

        private static JsArray BuildResult(Realm realm, JsRegExp rx, string s, Match m)
        {
            TranslatedPattern tp = rx.Program.Translated;
            var items = new JsValue[tp.GroupCount + 1];
            items[0] = m.Value;
            for (int i = 1; i <= tp.GroupCount; i++)
            {
                Group g = m.Groups[i];
                items[i] = g.Success ? g.Value : JsValue.Undefined;
            }
            JsArray a = realm.CreateArray(items);
            a.DefineOwnProperty("index", new PropertyDescriptor(m.Index));
            a.DefineOwnProperty("input", new PropertyDescriptor(s));

            JsValue groups = JsValue.Undefined;
            if (tp.HasNamedGroups)
            {
                var g = new JsObject(null);
                for (int i = 1; i <= tp.GroupCount; i++)
                {
                    if (tp.GroupNames[i] is { } name) g.DefineOwnProperty(name, new PropertyDescriptor(items[i]));
                }
                groups = g;
            }
            a.DefineOwnProperty("groups", new PropertyDescriptor(groups));

            if (rx.Flags.Contains('d'))
            {
                var indices = new List<JsValue>();
                JsObject? indexGroups = tp.HasNamedGroups ? new JsObject(null) : null;
                for (int i = 0; i <= tp.GroupCount; i++)
                {
                    Group g = m.Groups[i];
                    JsValue pair = g.Success ? realm.CreateArray(new JsValue[] { g.Index, g.Index + g.Length }) : JsValue.Undefined;
                    indices.Add(pair);
                    if (i > 0 && indexGroups != null && tp.GroupNames[i] is { } name) indexGroups.DefineOwnProperty(name, new PropertyDescriptor(pair));
                }
                JsArray indicesArray = realm.CreateArray(indices);
                indicesArray.DefineOwnProperty("groups", new PropertyDescriptor(indexGroups is null ? JsValue.Undefined : indexGroups));
                a.DefineOwnProperty("indices", new PropertyDescriptor(indicesArray));
            }
            return a;
        }

        // RegExpExec: a user-defined exec wins (core-js and others rely on this), else the built-in one.
        public static JsValue RegExpExec(Realm realm, JsObject rx, string s)
        {
            JsValue exec = rx.Get("exec");
            if (exec.AsFunction is { } fn && !ReferenceEquals(fn, realm.RegExpExecFunction))
            {
                JsValue result = fn.Call(rx, new JsValue[] { s });
                if (!result.IsObject && !result.IsNull) throw realm.TypeError("object null or function expected from exec");
                return result;
            }
            if (rx is not JsRegExp r) throw realm.TypeError($"RegExp exec method called on incompatible receiver {Realm.Describe(rx)}");
            return BuiltinExec(realm, r, s);
        }

        // A plain RegExp whose exec and flags haven't been customised: built-ins can use .NET matching directly.
        private static bool IsPristine(Realm realm, JsObject o, out JsRegExp? rx)
        {
            rx = o as JsRegExp;
            if (rx == null || !rx.HasOnlyLastIndex || !ReferenceEquals(rx.Prototype, realm.RegExpPrototype)) return false;
            PropertyDescriptor? exec = realm.RegExpPrototype.GetOwnProperty("exec");
            if (exec == null || exec.IsAccessor || !ReferenceEquals(exec.Value.AsFunction, realm.RegExpExecFunction)) return false;
            PropertyDescriptor? flags = realm.RegExpPrototype.GetOwnProperty("flags");
            if (flags == null || !ReferenceEquals(flags.Getter, realm.Intrinsics["%RegExp.prototype.flags%"])) return false;
            foreach (string name in new[] { "global", "unicode", "sticky" })
            {
                PropertyDescriptor? d = realm.RegExpPrototype.GetOwnProperty(name);
                if (d == null || !d.IsAccessor || d.Getter is not NativeFunction) return false;
            }
            return true;
        }

        private static string FlagsOf(Realm realm, JsObject rx) =>
            IsPristine(realm, rx, out JsRegExp? r) ? r!.Flags : TypeConverter.ToString(realm, rx.Get("flags"));

        public static double AdvanceStringIndex(string s, double index, bool unicode)
        {
            if (!unicode || index + 1 >= s.Length) return index + 1;
            int i = (int)index;
            return char.IsHighSurrogate(s[i]) && char.IsLowSurrogate(s[i + 1]) ? index + 2 : index + 1;
        }

        private static MatchRecord ToRecord(Realm realm, JsValue result, int lengthS)
        {
            JsObject r = result.AsObject;
            double resultLength = ArrayBuiltins.LengthOfArrayLike(realm, r);
            int nCaptures = (int)Math.Max(resultLength - 1, 0);
            string matched = TypeConverter.ToString(realm, r.Get("0"));
            double position = Math.Clamp(TypeConverter.ToIntegerOrInfinity(realm, r.Get("index")), 0, lengthS);
            var captures = new JsValue[nCaptures];
            for (int n = 1; n <= nCaptures; n++)
            {
                JsValue cap = r.Get(TypeConverter.IndexToString((uint)n));
                captures[n - 1] = cap.IsUndefined ? cap : TypeConverter.ToString(realm, cap);
            }
            return new MatchRecord(matched, (int)position, captures, r.Get("groups"));
        }

        private static MatchRecord ToRecord(JsRegExp rx, Match m)
        {
            TranslatedPattern tp = rx.Program.Translated;
            var captures = new JsValue[tp.GroupCount];
            for (int i = 1; i <= tp.GroupCount; i++) captures[i - 1] = m.Groups[i].Success ? m.Groups[i].Value : JsValue.Undefined;
            JsValue groups = JsValue.Undefined;
            if (tp.HasNamedGroups)
            {
                var g = new JsObject(null);
                for (int i = 1; i <= tp.GroupCount; i++)
                {
                    if (tp.GroupNames[i] is { } name) g.DefineOwnProperty(name, new PropertyDescriptor(captures[i - 1]));
                }
                groups = g;
            }
            return new MatchRecord(m.Value, m.Index, captures, groups);
        }

        // ================================================================== Symbol.match / matchAll / search

        private static JsValue SymbolMatch(Realm realm, JsObject rx, string s)
        {
            string flags = FlagsOf(realm, rx);
            if (!flags.Contains('g')) return RegExpExec(realm, rx, s);
            bool fullUnicode = flags.Contains('u') || flags.Contains('v');
            realm.SetOrThrow(rx, "lastIndex", 0);
            var matches = new List<JsValue>();

            if (IsPristine(realm, rx, out JsRegExp? fast))
            {
                while (RunPristine(realm, fast!, s) is { } m)
                {
                    matches.Add(m.Value);
                    if (m.Length == 0) realm.SetOrThrow(fast!, "lastIndex", AdvanceStringIndex(s, TypeConverter.ToLength(realm, fast!.Get("lastIndex")), fullUnicode));
                }
                return matches.Count == 0 ? JsValue.Null : realm.CreateArray(matches);
            }

            while (true)
            {
                JsValue result = RegExpExec(realm, rx, s);
                if (result.IsNull) return matches.Count == 0 ? JsValue.Null : realm.CreateArray(matches);
                string matchStr = TypeConverter.ToString(realm, result.AsObject.Get("0"));
                matches.Add(matchStr);
                if (matchStr.Length == 0)
                {
                    double thisIndex = TypeConverter.ToLength(realm, rx.Get("lastIndex"));
                    realm.SetOrThrow(rx, "lastIndex", AdvanceStringIndex(s, thisIndex, fullUnicode));
                }
            }
        }

        private static JsValue SymbolMatchAll(Realm realm, JsFunction regExpCtor, JsObject rx, string s)
        {
            JsValue c = realm.SpeciesConstructor(rx, regExpCtor);
            string flags = TypeConverter.ToString(realm, rx.Get("flags"));
            JsObject matcher = realm.RequireObject(realm.Construct(c, rx, flags), "matcher");
            realm.SetOrThrow(matcher, "lastIndex", TypeConverter.ToLength(realm, rx.Get("lastIndex")));
            bool global = flags.Contains('g'), fullUnicode = flags.Contains('u') || flags.Contains('v');

            IEnumerable<JsValue> Matches()
            {
                while (true)
                {
                    JsValue match = RegExpExec(realm, matcher, s);
                    if (match.IsNull) yield break;
                    if (!global)
                    {
                        yield return match;
                        yield break;
                    }
                    string matchStr = TypeConverter.ToString(realm, match.AsObject.Get("0"));
                    if (matchStr.Length == 0)
                    {
                        double thisIndex = TypeConverter.ToLength(realm, matcher.Get("lastIndex"));
                        realm.SetOrThrow(matcher, "lastIndex", AdvanceStringIndex(s, thisIndex, fullUnicode));
                    }
                    yield return match;
                }
            }
            return IteratorBuiltins.CreateNativeIterator(realm, "%RegExpStringIteratorPrototype%", "RegExp String Iterator", Matches());
        }

        private static JsValue SymbolSearch(Realm realm, JsObject rx, string s)
        {
            JsValue previousLastIndex = rx.Get("lastIndex");
            if (!ObjectBuiltins.SameValue(previousLastIndex, 0)) realm.SetOrThrow(rx, "lastIndex", 0);
            JsValue result = RegExpExec(realm, rx, s);
            JsValue currentLastIndex = rx.Get("lastIndex");
            if (!ObjectBuiltins.SameValue(currentLastIndex, previousLastIndex)) realm.SetOrThrow(rx, "lastIndex", previousLastIndex);
            return result.IsNull ? -1 : result.AsObject.Get("index");
        }

        // ================================================================== Symbol.replace

        private static JsValue SymbolReplace(Realm realm, JsObject rx, string s, JsValue replaceValue)
        {
            int lengthS = s.Length;
            JsFunction? replacer = replaceValue.AsFunction;
            string template = replacer == null ? TypeConverter.ToString(realm, replaceValue) : string.Empty;
            string flags = FlagsOf(realm, rx);
            bool global = flags.Contains('g');
            bool fullUnicode = flags.Contains('u') || flags.Contains('v');
            if (global) realm.SetOrThrow(rx, "lastIndex", 0);

            var records = new List<MatchRecord>();
            if (IsPristine(realm, rx, out JsRegExp? fast))
            {
                while (RunPristine(realm, fast!, s) is { } m)
                {
                    records.Add(ToRecord(fast!, m));
                    if (!global) break;
                    if (m.Length == 0) realm.SetOrThrow(fast!, "lastIndex", AdvanceStringIndex(s, TypeConverter.ToLength(realm, fast!.Get("lastIndex")), fullUnicode));
                }
            }
            else
            {
                var results = new List<JsValue>();
                while (true)
                {
                    JsValue result = RegExpExec(realm, rx, s);
                    if (result.IsNull) break;
                    results.Add(result);
                    if (!global) break;
                    string matchStr = TypeConverter.ToString(realm, result.AsObject.Get("0"));
                    if (matchStr.Length == 0)
                    {
                        double thisIndex = TypeConverter.ToLength(realm, rx.Get("lastIndex"));
                        realm.SetOrThrow(rx, "lastIndex", AdvanceStringIndex(s, thisIndex, fullUnicode));
                    }
                }
                foreach (JsValue r in results) records.Add(ToRecord(realm, r, lengthS));
            }

            var sb = new StringBuilder();
            int nextSourcePosition = 0;
            foreach (MatchRecord rec in records)
            {
                string replacement;
                if (replacer != null)
                {
                    var replacerArgs = new List<JsValue>(rec.Captures.Length + 4) { rec.Matched };
                    replacerArgs.AddRange(rec.Captures);
                    replacerArgs.Add(rec.Position);
                    replacerArgs.Add(s);
                    if (!rec.Groups.IsUndefined) replacerArgs.Add(rec.Groups);
                    replacement = TypeConverter.ToString(realm, replacer.Call(JsValue.Undefined, replacerArgs.ToArray()));
                }
                else
                {
                    JsValue named = rec.Groups.IsUndefined ? JsValue.Undefined : TypeConverter.ToObject(realm, rec.Groups);
                    replacement = StringBuiltins.GetSubstitution(realm, rec.Matched, s, rec.Position, rec.Captures, named, template);
                }
                if (rec.Position >= nextSourcePosition)
                {
                    sb.Append(s, nextSourcePosition, rec.Position - nextSourcePosition).Append(replacement);
                    nextSourcePosition = rec.Position + rec.Matched.Length;
                }
            }
            if (nextSourcePosition < lengthS) sb.Append(s, nextSourcePosition, lengthS - nextSourcePosition);
            return sb.ToString();
        }

        // ================================================================== Symbol.split

        private static JsValue SymbolSplit(Realm realm, JsFunction regExpCtor, JsObject rx, string s, JsValue limit)
        {
            JsValue c = realm.SpeciesConstructor(rx, regExpCtor);
            uint lim = limit.IsUndefined ? uint.MaxValue : TypeConverter.ToUint32(TypeConverter.ToNumber(realm, limit));
            int size = s.Length;

            // Fast path: a plain RegExp splitting with .NET searches (same results as the spec's sticky loop)
            if (c.IsObject && ReferenceEquals(c.AsObject, regExpCtor) && IsPristine(realm, rx, out JsRegExp? fast))
            {
                var parts = new List<JsValue>();
                if (lim == 0) return realm.CreateArray(parts);
                bool unicode = fast!.Flags.Contains('u') || fast.Flags.Contains('v');
                if (size == 0)
                {
                    if (Run(realm, fast, s, 0, sticky: true) == null) parts.Add(s);
                    return realm.CreateArray(parts);
                }
                int p = 0, q = 0;
                while (q < size)
                {
                    Match? m = Run(realm, fast, s, q, sticky: false);
                    if (m == null || m.Index >= size) break;
                    int e = Math.Min(m.Index + m.Length, size);
                    if (e == p || (m.Length == 0 && m.Index == p))
                    {
                        q = (int)AdvanceStringIndex(s, m.Index, unicode);
                        continue;
                    }
                    parts.Add(s.Substring(p, m.Index - p));
                    if (parts.Count == lim) return realm.CreateArray(parts);
                    TranslatedPattern tp = fast.Program.Translated;
                    for (int i = 1; i <= tp.GroupCount; i++)
                    {
                        parts.Add(m.Groups[i].Success ? m.Groups[i].Value : JsValue.Undefined);
                        if (parts.Count == lim) return realm.CreateArray(parts);
                    }
                    p = e;
                    q = p;
                }
                parts.Add(s.Substring(p));
                return realm.CreateArray(parts);
            }

            string flags = TypeConverter.ToString(realm, rx.Get("flags"));
            bool unicodeMatching = flags.Contains('u') || flags.Contains('v');
            string newFlags = flags.Contains('y') ? flags : flags + "y";
            JsObject splitter = realm.RequireObject(realm.Construct(c, rx, newFlags), "splitter");
            var a = new List<JsValue>();
            if (lim == 0) return realm.CreateArray(a);
            if (size == 0)
            {
                if (RegExpExec(realm, splitter, s).IsNull) a.Add(s);
                return realm.CreateArray(a);
            }
            int pp = 0;
            double qq = pp;
            while (qq < size)
            {
                realm.SetOrThrow(splitter, "lastIndex", qq);
                JsValue z = RegExpExec(realm, splitter, s);
                if (z.IsNull)
                {
                    qq = AdvanceStringIndex(s, qq, unicodeMatching);
                    continue;
                }
                double e = Math.Min(TypeConverter.ToLength(realm, splitter.Get("lastIndex")), size);
                if (e == pp)
                {
                    qq = AdvanceStringIndex(s, qq, unicodeMatching);
                    continue;
                }
                a.Add(s.Substring(pp, (int)qq - pp));
                if (a.Count == lim) return realm.CreateArray(a);
                pp = (int)e;
                JsObject zo = z.AsObject;
                double numberOfCaptures = Math.Max(ArrayBuiltins.LengthOfArrayLike(realm, zo) - 1, 0);
                for (double i = 1; i <= numberOfCaptures; i++)
                {
                    a.Add(zo.Get(TypeConverter.IndexKey(i)));
                    if (a.Count == lim) return realm.CreateArray(a);
                }
                qq = pp;
            }
            a.Add(s.Substring(pp));
            return realm.CreateArray(a);
        }

        // ================================================================== legacy statics

        private static void InstallLegacyStatics(Realm realm, JsFunction ctor)
        {
            RegExpLegacyState state = realm.RegExpLegacy;

            void Accessor(string name, Func<JsValue> get)
            {
                NativeFunction getter = realm.CreateFunction("get " + name, 0, (t, a) => get());
                ctor.DefineAccessor(name, getter, null, PropertyFlags.Configurable);
            }

            string Group(int i) => state.LastMatch is { } m && i < m.Groups.Count && m.Groups[i].Success ? m.Groups[i].Value : string.Empty;

            for (int i = 1; i <= 9; i++)
            {
                int index = i;
                Accessor("$" + i, () => Group(index));
            }
            NativeFunction inputGetter = realm.CreateFunction("get input", 0, (t, a) => state.Input);
            NativeFunction inputSetter = realm.CreateFunction("set input", 1, (t, a) =>
            {
                state.Input = TypeConverter.ToString(realm, Realm.Arg(a, 0));
                return JsValue.Undefined;
            });
            ctor.DefineAccessor("input", inputGetter, inputSetter, PropertyFlags.Configurable);
            ctor.DefineAccessor("$_", inputGetter, inputSetter, PropertyFlags.Configurable);
            Accessor("lastMatch", () => Group(0));
            Accessor("$&", () => Group(0));
            Accessor("lastParen", () => state.LastMatch is { } m && m.Groups.Count > 1 ? Group(m.Groups.Count - 1) : string.Empty);
            Accessor("$+", () => state.LastMatch is { } m && m.Groups.Count > 1 ? Group(m.Groups.Count - 1) : string.Empty);
            Accessor("leftContext", () => state.LastMatch is { } m ? state.Input.Substring(0, Math.Min(m.Index, state.Input.Length)) : string.Empty);
            Accessor("$`", () => state.LastMatch is { } m ? state.Input.Substring(0, Math.Min(m.Index, state.Input.Length)) : string.Empty);
            Accessor("rightContext", () => state.LastMatch is { } m && m.Index + m.Length <= state.Input.Length ? state.Input.Substring(m.Index + m.Length) : string.Empty);
            Accessor("$'", () => state.LastMatch is { } m && m.Index + m.Length <= state.Input.Length ? state.Input.Substring(m.Index + m.Length) : string.Empty);
        }
    }
}
