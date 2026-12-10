using System.Globalization;
using System.Text;

namespace HomeScript.Runtime.Builtins
{
    // Thrown for an invalid pattern; RegExp turns it into a JS SyntaxError.
    public sealed class RegExpSyntaxException : Exception
    {
        public RegExpSyntaxException(string message) : base(message)
        {
        }
    }

    // The result of translating a JS pattern: a .NET pattern plus what the JS side needs to build match results.
    public sealed class TranslatedPattern
    {
        public string Pattern { get; init; } = string.Empty;
        public int GroupCount { get; init; }
        public string?[] GroupNames { get; init; } = Array.Empty<string?>(); // index 1..GroupCount
        public bool HasNamedGroups { get; init; }
    }

    // Translates JavaScript regular expression syntax into equivalent .NET System.Text.RegularExpressions syntax.
    //
    // The two dialects mostly agree; the differences handled here are:
    //   \d \w \s \b      JS uses ASCII digits/word characters and its own whitespace set; .NET is Unicode-aware
    //   . ^ $            JS line terminators are \n \r U+2028 U+2029; $ never matches before a final newline
    //   (?<name>...)     .NET numbers named groups after unnamed ones; we emit plain groups to keep JS numbering
    //   \1 to an unset   JS matches the empty string; .NET fails, so backreferences become conditionals
    //   group
    //   [^] and []       match anything / nothing in JS, invalid in .NET
    //   \cX \0 octal     legacy escapes (Annex B), identity escapes like \a that mean something else in .NET
    //   a{ and ]         literal braces/brackets that aren't quantifiers or classes (Annex B)
    //   \u{...} \p{...}  code point escapes and Unicode properties in u mode
    //
    // Known gaps: in u mode, code points above U+FFFF inside character classes are matched as two code units, and
    // captures inside repeated groups keep their last value instead of resetting each iteration.
    public sealed class RegExpTranslator
    {
        private readonly string _p;
        private readonly bool _unicode;
        private readonly bool _dotAll;
        private readonly bool _multiline;
        private readonly StringBuilder _out = new StringBuilder();
        private readonly Dictionary<string, int> _names = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly List<string?> _groupNames = new List<string?> { null };
        private int _pos;
        private int _totalGroups;
        private bool _hasNamedGroups;

        private const string WordClass = "a-zA-Z0-9_";

        private RegExpTranslator(string pattern, string flags)
        {
            _p = pattern;
            _unicode = flags.Contains('u') || flags.Contains('v');
            _dotAll = flags.Contains('s');
            _multiline = flags.Contains('m');
        }

        public static TranslatedPattern Translate(string pattern, string flags)
        {
            var t = new RegExpTranslator(pattern, flags);
            t.Prescan();
            t.TranslateDisjunction();
            if (t._pos < t._p.Length) throw new RegExpSyntaxException(t._p[t._pos] == ')' ? "Unmatched ')'" : "Unexpected character");
            return new TranslatedPattern
            {
                Pattern = t._out.ToString(),
                GroupCount = t._groupNames.Count - 1,
                GroupNames = t._groupNames.ToArray(),
                HasNamedGroups = t._hasNamedGroups
            };
        }

        // ------------------------------------------------------------------ helpers

        public static string U(int code) => "\\u" + code.ToString("X4", CultureInfo.InvariantCulture);

        private static string Escape(char c)
        {
            if (char.IsAsciiLetterOrDigit(c) || c == '_') return c.ToString();
            if (c < 0x20 || c > 0x7E) return U(c);
            return "\\" + c;
        }

        // JS WhiteSpace and LineTerminator code points as .NET class content
        private static readonly (int Lo, int Hi)[] SpaceRanges =
        {
            (0x09, 0x0D), (0x20, 0x20), (0xA0, 0xA0), (0x1680, 0x1680), (0x2000, 0x200A), (0x2028, 0x2029),
            (0x202F, 0x202F), (0x205F, 0x205F), (0x3000, 0x3000), (0xFEFF, 0xFEFF)
        };
        private static readonly (int Lo, int Hi)[] DigitRanges = { ('0', '9') };
        private static readonly (int Lo, int Hi)[] WordRanges = { ('0', '9'), ('A', 'Z'), ('_', '_'), ('a', 'z') };

        private static string RangesToClassContent(IEnumerable<(int Lo, int Hi)> ranges)
        {
            var sb = new StringBuilder();
            foreach ((int lo, int hi) in ranges)
            {
                sb.Append(U(lo));
                if (hi != lo) sb.Append('-').Append(U(hi));
            }
            return sb.ToString();
        }

        private static IEnumerable<(int, int)> Complement((int Lo, int Hi)[] ranges)
        {
            int next = 0;
            foreach ((int lo, int hi) in ranges)
            {
                if (lo > next) yield return (next, lo - 1);
                next = hi + 1;
            }
            if (next <= 0xFFFF) yield return (next, 0xFFFF);
        }

        private static string ClassEscapeContent(char kind) => kind switch
        {
            'd' => "0-9",
            'w' => WordClass,
            's' => RangesToClassContent(SpaceRanges),
            'D' => RangesToClassContent(Complement(DigitRanges)),
            'W' => RangesToClassContent(Complement(WordRanges)),
            _ => RangesToClassContent(Complement(SpaceRanges))
        };

        private string LineTerminatorClass => U(0x0A) + U(0x0D) + U(0x2028) + U(0x2029);

        private bool AtEnd => _pos >= _p.Length;
        private char Peek(int offset = 0) => _pos + offset < _p.Length ? _p[_pos + offset] : '\0';

        // Counts capture groups up front so \10 can be told apart from \1 followed by 0.
        private void Prescan()
        {
            bool inClass = false;
            for (int i = 0; i < _p.Length; i++)
            {
                char c = _p[i];
                if (c == '\\')
                {
                    i++;
                    continue;
                }
                if (inClass)
                {
                    if (c == ']') inClass = false;
                    continue;
                }
                if (c == '[') inClass = true;
                else if (c == '(')
                {
                    if (i + 1 < _p.Length && _p[i + 1] == '?')
                    {
                        if (i + 2 < _p.Length && _p[i + 2] == '<' && i + 3 < _p.Length && _p[i + 3] != '=' && _p[i + 3] != '!')
                        {
                            _totalGroups++;
                            _hasNamedGroups = true;
                        }
                    }
                    else
                    {
                        _totalGroups++;
                    }
                }
            }
        }

        // ------------------------------------------------------------------ structure

        private void TranslateDisjunction()
        {
            while (!AtEnd)
            {
                char c = Peek();
                if (c == ')') return;
                if (c == '|')
                {
                    _out.Append('|');
                    _pos++;
                    continue;
                }
                TranslateTerm();
            }
        }

        private void TranslateTerm()
        {
            char c = _p[_pos];
            bool quantifiable = true;
            switch (c)
            {
                case '^':
                    _pos++;
                    _out.Append(_multiline ? "(?:^|(?<=[" + LineTerminatorClass + "]))" : "^");
                    quantifiable = false;
                    break;
                case '$':
                    _pos++;
                    _out.Append(_multiline ? "(?=[" + LineTerminatorClass + "]|\\z)" : "\\z");
                    quantifiable = false;
                    break;
                case '.':
                    _pos++;
                    if (_dotAll) _out.Append("[\\s\\S]");
                    else if (_unicode) _out.Append("(?:[" + U(0xD800) + "-" + U(0xDBFF) + "][" + U(0xDC00) + "-" + U(0xDFFF) + "]|[^" + LineTerminatorClass + "])");
                    else _out.Append("[^" + LineTerminatorClass + "]");
                    break;
                case '(':
                    quantifiable = TranslateGroup();
                    break;
                case '[':
                    TranslateClass();
                    break;
                case '\\':
                    quantifiable = TranslateAtomEscape();
                    break;
                case '*':
                case '+':
                case '?':
                    throw new RegExpSyntaxException("Nothing to repeat");
                case '{':
                    if (!_unicode && !IsQuantifierAt(_pos))
                    {
                        _out.Append("\\{");
                        _pos++;
                        break;
                    }
                    throw new RegExpSyntaxException("Nothing to repeat");
                case '}':
                case ']':
                    if (_unicode) throw new RegExpSyntaxException("Lone quantifier brackets");
                    _out.Append('\\').Append(c);
                    _pos++;
                    break;
                default:
                    if (_unicode && char.IsHighSurrogate(c) && char.IsLowSurrogate(Peek(1)))
                    {
                        _out.Append("(?:").Append(c).Append(_p[_pos + 1]).Append(')');
                        _pos += 2;
                    }
                    else
                    {
                        _out.Append(Escape(c));
                        _pos++;
                    }
                    break;
            }
            TranslateQuantifier(quantifiable);
        }

        private bool IsQuantifierAt(int i)
        {
            if (i >= _p.Length || _p[i] != '{') return false;
            int j = i + 1;
            int digits = 0;
            while (j < _p.Length && char.IsAsciiDigit(_p[j]))
            {
                j++;
                digits++;
            }
            if (digits == 0) return false;
            if (j < _p.Length && _p[j] == ',')
            {
                j++;
                while (j < _p.Length && char.IsAsciiDigit(_p[j])) j++;
            }
            return j < _p.Length && _p[j] == '}';
        }

        private void TranslateQuantifier(bool quantifiable)
        {
            if (AtEnd) return;
            char c = Peek();
            bool isQuantifier = c == '*' || c == '+' || c == '?' || (c == '{' && IsQuantifierAt(_pos));
            if (!isQuantifier) return;
            if (!quantifiable) throw new RegExpSyntaxException("Nothing to repeat");

            if (c == '{')
            {
                int close = _p.IndexOf('}', _pos);
                string body = _p.Substring(_pos + 1, close - _pos - 1);
                string[] parts = body.Split(',');
                if (parts.Length == 2 && parts[1].Length > 0 &&
                    double.Parse(parts[0], CultureInfo.InvariantCulture) > double.Parse(parts[1], CultureInfo.InvariantCulture))
                {
                    throw new RegExpSyntaxException("numbers out of order in {} quantifier");
                }
                // .NET limits quantifier counts to int range
                string Clamp(string n) => n.Length == 0 ? n : (double.Parse(n, CultureInfo.InvariantCulture) > int.MaxValue ? int.MaxValue.ToString(CultureInfo.InvariantCulture) : n);
                _out.Append('{').Append(Clamp(parts[0]));
                if (parts.Length == 2) _out.Append(',').Append(Clamp(parts[1]));
                _out.Append('}');
                _pos = close + 1;
            }
            else
            {
                _out.Append(c);
                _pos++;
            }
            if (Peek() == '?')
            {
                _out.Append('?');
                _pos++;
            }
        }

        // Returns whether the group may be quantified (lookbehinds may not; lookaheads only in Annex B mode).
        private bool TranslateGroup()
        {
            _pos++; // (
            bool quantifiable = true;
            if (Peek() == '?')
            {
                char k = Peek(1);
                if (k == ':')
                {
                    _out.Append("(?:");
                    _pos += 2;
                }
                else if (k == '=' || k == '!')
                {
                    _out.Append("(?").Append(k);
                    _pos += 2;
                    quantifiable = !_unicode;
                }
                else if (k == '<' && (Peek(2) == '=' || Peek(2) == '!'))
                {
                    _out.Append("(?<").Append(Peek(2));
                    _pos += 3;
                    quantifiable = false;
                }
                else if (k == '<')
                {
                    _pos += 2;
                    string name = ReadGroupName();
                    if (_names.ContainsKey(name)) throw new RegExpSyntaxException("Duplicate capture group name");
                    _groupNames.Add(name);
                    _names[name] = _groupNames.Count - 1;
                    _out.Append('(');
                }
                else if (k == 'i' || k == 'm' || k == 's' || k == '-')
                {
                    // ES2025 modifiers (?i:...) / (?-i:...): only "i" maps cleanly onto .NET
                    int start = _pos + 1;
                    int colon = _p.IndexOf(':', start);
                    if (colon < 0) throw new RegExpSyntaxException("Invalid group");
                    string mods = _p.Substring(start, colon - start);
                    if (mods.Trim('i', '-').Length != 0) throw new RegExpSyntaxException("Unsupported regular expression modifier");
                    _out.Append("(?").Append(mods).Append(':');
                    _pos = colon + 1;
                }
                else
                {
                    throw new RegExpSyntaxException("Invalid group");
                }
            }
            else
            {
                _groupNames.Add(null);
                _out.Append('(');
            }

            TranslateDisjunction();
            if (Peek() != ')') throw new RegExpSyntaxException("Unterminated group");
            _pos++;
            _out.Append(')');
            return quantifiable;
        }

        private string ReadGroupName()
        {
            var sb = new StringBuilder();
            while (!AtEnd && Peek() != '>')
            {
                char c = Peek();
                if (c == '\\' && Peek(1) == 'u')
                {
                    _pos += 2;
                    int cp = ReadUnicodeEscapeBody(allowBraces: true);
                    if (cp < 0) throw new RegExpSyntaxException("Invalid capture group name");
                    StringBuiltins.AppendCodePoint(sb, cp);
                    continue;
                }
                if (!(char.IsLetterOrDigit(c) || c == '_' || c == '$' || char.IsSurrogate(c))) throw new RegExpSyntaxException("Invalid capture group name");
                sb.Append(c);
                _pos++;
            }
            if (AtEnd || sb.Length == 0 || char.IsAsciiDigit(sb[0])) throw new RegExpSyntaxException("Invalid capture group name");
            _pos++; // >
            return sb.ToString();
        }

        // ------------------------------------------------------------------ escapes outside classes

        private bool TranslateAtomEscape()
        {
            _pos++; // backslash
            if (AtEnd) throw new RegExpSyntaxException("\\ at end of pattern");
            char c = _p[_pos++];
            switch (c)
            {
                case 'd':
                case 'D':
                case 'w':
                case 'W':
                case 's':
                case 'S':
                    _out.Append('[').Append(ClassEscapeContent(c)).Append(']');
                    return true;
                case 'b':
                    _out.Append("(?:(?<=[" + WordClass + "])(?![" + WordClass + "])|(?<![" + WordClass + "])(?=[" + WordClass + "]))");
                    return false;
                case 'B':
                    _out.Append("(?:(?<=[" + WordClass + "])(?=[" + WordClass + "])|(?<![" + WordClass + "])(?![" + WordClass + "]))");
                    return false;
                case 'k':
                    if (_hasNamedGroups || _unicode)
                    {
                        if (Peek() != '<') throw new RegExpSyntaxException("Invalid named reference");
                        _pos++;
                        int close = _p.IndexOf('>', _pos);
                        if (close < 0) throw new RegExpSyntaxException("Invalid named reference");
                        string name = _p.Substring(_pos, close - _pos);
                        _pos = close + 1;
                        int index = FindGroupIndex(name);
                        if (index < 0) throw new RegExpSyntaxException("Invalid named capture referenced");
                        AppendBackreference(index);
                        return true;
                    }
                    _out.Append('k');
                    return true;
                case '0':
                    if (!char.IsAsciiDigit(Peek()))
                    {
                        _out.Append(U(0));
                        return true;
                    }
                    if (_unicode) throw new RegExpSyntaxException("Invalid decimal escape");
                    _pos--;
                    _out.Append(U(ReadLegacyOctal()));
                    return true;
                case >= '1' and <= '9':
                {
                    int start = _pos - 1;
                    while (char.IsAsciiDigit(Peek())) _pos++;
                    string digits = _p.Substring(start, _pos - start);
                    if (int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n <= _totalGroups)
                    {
                        AppendBackreference(n);
                        return true;
                    }
                    if (_unicode) throw new RegExpSyntaxException("Invalid escape");
                    _pos = start;
                    if (c >= '8')
                    {
                        _out.Append(c);
                        _pos++;
                        return true;
                    }
                    _out.Append(U(ReadLegacyOctal()));
                    return true;
                }
                default:
                {
                    _pos--;
                    int cp = ReadCharacterEscape(inClass: false, out string? classContent, out bool negated);
                    if (classContent != null)
                    {
                        _out.Append(negated ? "[^" : "[").Append(classContent).Append(']');
                        return true;
                    }
                    AppendCodePointLiteral(cp);
                    return true;
                }
            }
        }

        private int FindGroupIndex(string name)
        {
            if (_names.TryGetValue(name, out int index)) return index;
            // Forward reference: find the group by scanning ahead
            int count = 0;
            bool inClass = false;
            for (int i = 0; i < _p.Length; i++)
            {
                char c = _p[i];
                if (c == '\\')
                {
                    i++;
                    continue;
                }
                if (inClass)
                {
                    if (c == ']') inClass = false;
                    continue;
                }
                if (c == '[') inClass = true;
                else if (c == '(')
                {
                    if (i + 1 < _p.Length && _p[i + 1] == '?')
                    {
                        if (i + 2 < _p.Length && _p[i + 2] == '<' && i + 3 < _p.Length && _p[i + 3] != '=' && _p[i + 3] != '!')
                        {
                            count++;
                            int close = _p.IndexOf('>', i + 3);
                            if (close > 0 && _p.Substring(i + 3, close - i - 3) == name) return count;
                        }
                    }
                    else
                    {
                        count++;
                    }
                }
            }
            return -1;
        }

        // JS: a backreference to a group that hasn't participated matches the empty string.
        private void AppendBackreference(int n) => _out.Append("(?:(?(").Append(n).Append(")\\").Append(n).Append("|))");

        private void AppendCodePointLiteral(int cp)
        {
            if (cp > 0xFFFF)
            {
                string pair = char.ConvertFromUtf32(cp);
                _out.Append("(?:").Append(U(pair[0])).Append(U(pair[1])).Append(')');
            }
            else
            {
                _out.Append(Escape((char)cp));
            }
        }

        private int ReadLegacyOctal()
        {
            int value = 0, count = 0;
            while (count < 3 && Peek() >= '0' && Peek() <= '7')
            {
                int next = value * 8 + (Peek() - '0');
                if (next > 0xFF) break;
                value = next;
                _pos++;
                count++;
            }
            return value;
        }

        // Character escapes shared by atoms and classes. Returns a code point, or sets classContent for \p{...}.
        private int ReadCharacterEscape(bool inClass, out string? classContent, out bool negated)
        {
            classContent = null;
            negated = false;
            char c = _p[_pos++];
            switch (c)
            {
                case 'f': return '\f';
                case 'n': return '\n';
                case 'r': return '\r';
                case 't': return '\t';
                case 'v': return '\v';
                case 'c':
                {
                    char letter = Peek();
                    if (char.IsAsciiLetter(letter) || (inClass && !_unicode && (char.IsAsciiDigit(letter) || letter == '_')))
                    {
                        _pos++;
                        return letter % 32;
                    }
                    if (_unicode) throw new RegExpSyntaxException("Invalid unicode escape");
                    _pos--; // "\c" matches a backslash followed by "c"
                    return '\\';
                }
                case 'x':
                {
                    int h1 = TypeConverter.DigitValue(Peek()), h2 = TypeConverter.DigitValue(Peek(1));
                    if (h1 >= 0 && h1 < 16 && h2 >= 0 && h2 < 16)
                    {
                        _pos += 2;
                        return h1 * 16 + h2;
                    }
                    if (_unicode) throw new RegExpSyntaxException("Invalid escape");
                    return 'x';
                }
                case 'u':
                {
                    int save = _pos;
                    int cp = ReadUnicodeEscapeBody(allowBraces: _unicode);
                    if (cp < 0)
                    {
                        if (_unicode) throw new RegExpSyntaxException("Invalid Unicode escape");
                        _pos = save;
                        return 'u';
                    }
                    // In u mode a surrogate pair written as two escapes is one code point
                    if (_unicode && cp >= 0xD800 && cp <= 0xDBFF && Peek() == '\\' && Peek(1) == 'u')
                    {
                        int save2 = _pos;
                        _pos += 2;
                        int low = ReadUnicodeEscapeBody(allowBraces: false);
                        if (low >= 0xDC00 && low <= 0xDFFF) return char.ConvertToUtf32((char)cp, (char)low);
                        _pos = save2;
                    }
                    return cp;
                }
                case 'p':
                case 'P':
                    if (_unicode)
                    {
                        negated = c == 'P';
                        classContent = ReadUnicodeProperty();
                        return -1;
                    }
                    return c;
                case '-':
                    return '-';
                default:
                    if (_unicode && !"^$\\.*+?()[]{}|/".Contains(c)) throw new RegExpSyntaxException("Invalid escape");
                    if (char.IsHighSurrogate(c) && char.IsLowSurrogate(Peek()))
                    {
                        _pos++;
                        return char.ConvertToUtf32(c, _p[_pos - 1]);
                    }
                    return c; // identity escape: \/ \. \a (means "a" in JS, unlike .NET)
            }
        }

        // After "\u": HHHH, or {H...} when braces are allowed. Returns -1 if malformed.
        private int ReadUnicodeEscapeBody(bool allowBraces)
        {
            if (allowBraces && Peek() == '{')
            {
                int close = _p.IndexOf('}', _pos);
                if (close < 0) return -1;
                string hex = _p.Substring(_pos + 1, close - _pos - 1);
                if (hex.Length == 0 || !int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int cp) || cp > 0x10FFFF) return -1;
                _pos = close + 1;
                return cp;
            }
            if (_pos + 4 > _p.Length) return -1;
            int value = 0;
            for (int i = 0; i < 4; i++)
            {
                int d = TypeConverter.DigitValue(_p[_pos + i]);
                if (d < 0 || d > 15) return -1;
                value = value * 16 + d;
            }
            _pos += 4;
            return value;
        }

        // ------------------------------------------------------------------ character classes

        private void TranslateClass()
        {
            _pos++; // [
            bool negated = false;
            if (Peek() == '^')
            {
                negated = true;
                _pos++;
            }
            if (Peek() == ']')
            {
                _pos++;
                _out.Append(negated ? "[\\s\\S]" : "(?!)");
                return;
            }

            var content = new StringBuilder();
            while (true)
            {
                if (AtEnd) throw new RegExpSyntaxException("Unterminated character class");
                if (Peek() == ']')
                {
                    _pos++;
                    break;
                }
                ClassAtom first = ReadClassAtom();
                if (Peek() == '-' && Peek(1) != ']' && Peek(1) != '\0')
                {
                    _pos++; // -
                    ClassAtom second = ReadClassAtom();
                    if (first.IsSet || second.IsSet)
                    {
                        if (_unicode) throw new RegExpSyntaxException("Invalid character class");
                        content.Append(first.Content).Append("\\-").Append(second.Content); // Annex B: [\w-z] is \w, "-", "z"
                        continue;
                    }
                    if (first.CodePoint > second.CodePoint) throw new RegExpSyntaxException("Range out of order in character class");
                    content.Append(ClassChar(first.CodePoint)).Append('-').Append(ClassChar(second.CodePoint));
                    continue;
                }
                content.Append(first.IsSet ? first.Content : ClassChar(first.CodePoint));
            }
            _out.Append(negated ? "[^" : "[").Append(content).Append(']');
        }

        private readonly struct ClassAtom
        {
            public readonly int CodePoint;
            public readonly string? Content; // set for class escapes (\d, \w, \p{..})

            public ClassAtom(int codePoint, string? content)
            {
                CodePoint = codePoint;
                Content = content;
            }

            public bool IsSet => Content != null;
        }

        private ClassAtom ReadClassAtom()
        {
            char c = _p[_pos];
            if (c != '\\')
            {
                _pos++;
                if (_unicode && char.IsHighSurrogate(c) && char.IsLowSurrogate(Peek()))
                {
                    _pos++;
                    return new ClassAtom(char.ConvertToUtf32(c, _p[_pos - 1]), null);
                }
                return new ClassAtom(c, null);
            }

            _pos++; // backslash
            if (AtEnd) throw new RegExpSyntaxException("\\ at end of pattern");
            char e = Peek();
            switch (e)
            {
                case 'd':
                case 'D':
                case 'w':
                case 'W':
                case 's':
                case 'S':
                    _pos++;
                    return new ClassAtom(-1, ClassEscapeContent(e));
                case 'b':
                    _pos++;
                    return new ClassAtom('\b', null);
                case '0':
                    if (!char.IsAsciiDigit(Peek(1)))
                    {
                        _pos++;
                        return new ClassAtom(0, null);
                    }
                    if (_unicode) throw new RegExpSyntaxException("Invalid class escape");
                    return new ClassAtom(ReadLegacyOctal(), null);
                case >= '1' and <= '9':
                    if (_unicode) throw new RegExpSyntaxException("Invalid class escape");
                    if (e >= '8')
                    {
                        _pos++;
                        return new ClassAtom(e, null);
                    }
                    return new ClassAtom(ReadLegacyOctal(), null);
                default:
                {
                    int cp = ReadCharacterEscape(inClass: true, out string? classContent, out bool negated);
                    if (classContent != null)
                    {
                        if (negated)
                        {
                            if (!classContent.StartsWith("\\p{", StringComparison.Ordinal) || classContent.IndexOf("\\p{", 1, StringComparison.Ordinal) >= 0)
                            {
                                throw new RegExpSyntaxException("Unsupported negated property escape in character class");
                            }
                            return new ClassAtom(-1, "\\P" + classContent.Substring(2));
                        }
                        return new ClassAtom(-1, classContent);
                    }
                    return new ClassAtom(cp, null);
                }
            }
        }

        private static string ClassChar(int cp)
        {
            if (cp > 0xFFFF) cp = 0xFFFD; // astral code points can't be expressed in a .NET class (see Known gaps)
            if (char.IsAsciiLetterOrDigit((char)cp)) return ((char)cp).ToString();
            return U(cp);
        }

        // ------------------------------------------------------------------ Unicode properties (u mode)

        private static readonly Dictionary<string, string> GeneralCategories = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["L"] = "L", ["Letter"] = "L", ["Lu"] = "Lu", ["Uppercase_Letter"] = "Lu", ["Ll"] = "Ll", ["Lowercase_Letter"] = "Ll",
            ["Lt"] = "Lt", ["Titlecase_Letter"] = "Lt", ["Lm"] = "Lm", ["Modifier_Letter"] = "Lm", ["Lo"] = "Lo", ["Other_Letter"] = "Lo",
            ["M"] = "M", ["Mark"] = "M", ["Combining_Mark"] = "M", ["Mn"] = "Mn", ["Nonspacing_Mark"] = "Mn", ["Mc"] = "Mc", ["Spacing_Mark"] = "Mc",
            ["Me"] = "Me", ["Enclosing_Mark"] = "Me", ["N"] = "N", ["Number"] = "N", ["Nd"] = "Nd", ["Decimal_Number"] = "Nd", ["digit"] = "Nd",
            ["Nl"] = "Nl", ["Letter_Number"] = "Nl", ["No"] = "No", ["Other_Number"] = "No", ["P"] = "P", ["Punctuation"] = "P", ["punct"] = "P",
            ["Pc"] = "Pc", ["Connector_Punctuation"] = "Pc", ["Pd"] = "Pd", ["Dash_Punctuation"] = "Pd", ["Ps"] = "Ps", ["Open_Punctuation"] = "Ps",
            ["Pe"] = "Pe", ["Close_Punctuation"] = "Pe", ["Pi"] = "Pi", ["Initial_Punctuation"] = "Pi", ["Pf"] = "Pf", ["Final_Punctuation"] = "Pf",
            ["Po"] = "Po", ["Other_Punctuation"] = "Po", ["S"] = "S", ["Symbol"] = "S", ["Sm"] = "Sm", ["Math_Symbol"] = "Sm", ["Sc"] = "Sc",
            ["Currency_Symbol"] = "Sc", ["Sk"] = "Sk", ["Modifier_Symbol"] = "Sk", ["So"] = "So", ["Other_Symbol"] = "So", ["Z"] = "Z",
            ["Separator"] = "Z", ["Zs"] = "Zs", ["Space_Separator"] = "Zs", ["Zl"] = "Zl", ["Line_Separator"] = "Zl", ["Zp"] = "Zp",
            ["Paragraph_Separator"] = "Zp", ["C"] = "C", ["Other"] = "C", ["Cc"] = "Cc", ["Control"] = "Cc", ["cntrl"] = "Cc", ["Cf"] = "Cf",
            ["Format"] = "Cf", ["Cs"] = "Cs", ["Surrogate"] = "Cs", ["Co"] = "Co", ["Private_Use"] = "Co", ["Cn"] = "Cn", ["Unassigned"] = "Cn"
        };

        // Scripts approximated by .NET's named Unicode blocks (BMP only).
        private static readonly Dictionary<string, string[]> Scripts = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["Latin"] = new[] { "IsBasicLatin", "IsLatin-1Supplement", "IsLatinExtended-A", "IsLatinExtended-B", "IsLatinExtendedAdditional", "IsIPAExtensions" },
            ["Greek"] = new[] { "IsGreek", "IsGreekExtended" },
            ["Cyrillic"] = new[] { "IsCyrillic", "IsCyrillicSupplement" },
            ["Armenian"] = new[] { "IsArmenian" },
            ["Hebrew"] = new[] { "IsHebrew" },
            ["Arabic"] = new[] { "IsArabic", "IsArabicPresentationForms-A", "IsArabicPresentationForms-B" },
            ["Devanagari"] = new[] { "IsDevanagari" },
            ["Thai"] = new[] { "IsThai" },
            ["Georgian"] = new[] { "IsGeorgian" },
            ["Hangul"] = new[] { "IsHangulJamo", "IsHangulCompatibilityJamo", "IsHangulSyllables" },
            ["Hiragana"] = new[] { "IsHiragana" },
            ["Katakana"] = new[] { "IsKatakana", "IsKatakanaPhoneticExtensions" },
            ["Han"] = new[] { "IsCJKUnifiedIdeographs", "IsCJKUnifiedIdeographsExtensionA", "IsCJKCompatibilityIdeographs" }
        };

        private string ReadUnicodeProperty()
        {
            if (Peek() != '{') throw new RegExpSyntaxException("Invalid property name");
            int close = _p.IndexOf('}', _pos);
            if (close < 0) throw new RegExpSyntaxException("Invalid property name");
            string body = _p.Substring(_pos + 1, close - _pos - 1);
            _pos = close + 1;

            string name = body, value = string.Empty;
            int eq = body.IndexOf('=');
            if (eq >= 0)
            {
                name = body.Substring(0, eq);
                value = body.Substring(eq + 1);
            }

            if (eq >= 0)
            {
                if (name is "General_Category" or "gc" && GeneralCategories.TryGetValue(value, out string? gc)) return "\\p{" + gc + "}";
                if (name is "Script" or "sc" or "Script_Extensions" or "scx")
                {
                    string scriptName = value switch { "Latn" => "Latin", "Grek" => "Greek", "Cyrl" => "Cyrillic", "Hani" => "Han", "Hira" => "Hiragana", "Kana" => "Katakana", "Arab" => "Arabic", "Hebr" => "Hebrew", "Hang" => "Hangul", _ => value };
                    if (Scripts.TryGetValue(scriptName, out string[]? blocks)) return string.Concat(blocks.Select(b => "\\p{" + b + "}"));
                }
                throw new RegExpSyntaxException("Invalid property name");
            }

            if (GeneralCategories.TryGetValue(name, out string? cat)) return "\\p{" + cat + "}";
            return name switch
            {
                "LC" or "Cased_Letter" => "\\p{Lu}\\p{Ll}\\p{Lt}",
                "Any" => U(0) + "-" + U(0xFFFF),
                "ASCII" => U(0) + "-" + U(0x7F),
                "ASCII_Hex_Digit" => "0-9A-Fa-f",
                "Alphabetic" or "Alpha" => "\\p{L}\\p{Nl}",
                "Uppercase" or "Upper" => "\\p{Lu}",
                "Lowercase" or "Lower" => "\\p{Ll}",
                "White_Space" or "space" => RangesToClassContent(SpaceRanges) + U(0x85),
                "Emoji" or "Emoji_Presentation" or "Extended_Pictographic" => U(0x00A9) + U(0x00AE) + U(0x203C) + U(0x2049) + U(0x2122) + U(0x2139) + U(0x2194) + "-" + U(0x21AA) + U(0x231A) + "-" + U(0x23FF) + U(0x24C2) + U(0x25AA) + "-" + U(0x27BF) + U(0x2934) + U(0x2935) + U(0x2B05) + "-" + U(0x2B55) + U(0x3030) + U(0x303D) + U(0x3297) + U(0x3299) + U(0xD83C) + "-" + U(0xD83E) + U(0xDC00) + "-" + U(0xDFFF),
                _ => throw new RegExpSyntaxException("Invalid property name")
            };
        }
    }
}
