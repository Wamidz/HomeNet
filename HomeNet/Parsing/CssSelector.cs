using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace HomeNet.Parsing
{
    // A parsed complex selector such as "nav ul > li.active a[href^='http']".
    // Supported: type, universal, #id, .class, [attr], [attr=v|~=|^=|$=|*=||=], descendant ( ), child (>),
    // adjacent (+) and general sibling (~) combinators, and the pseudo-classes listed in CompoundSelector.
    // Selectors that depend on interaction or pseudo-elements (:hover, ::before) never match, so Parse returns null for them.
    public sealed class CssSelector
    {
        internal readonly List<CompoundSelector> Compounds = new List<CompoundSelector>(); // left to right
        internal readonly List<char> Combinators = new List<char>();                       // Combinators[i] joins Compounds[i-1] and Compounds[i]

        // ids * 10000 + (classes, attributes, pseudo-classes) * 100 + types
        public int Specificity { get; private set; }

        internal CompoundSelector Subject => Compounds[Compounds.Count - 1];

        public static CssSelector Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;

            var reader = new SelectorReader(text.Trim());
            var selector = new CssSelector();
            char pendingCombinator = '\0';

            while (true)
            {
                bool sawSpace = reader.SkipWhitespace();
                if (reader.AtEnd) break;

                char c = reader.Peek();
                if (c == '>' || c == '+' || c == '~')
                {
                    if (selector.Compounds.Count == 0) return null; // relative selectors aren't supported
                    pendingCombinator = c;
                    reader.Advance();
                    reader.SkipWhitespace();
                    if (reader.AtEnd) return null;
                }
                else if (sawSpace && selector.Compounds.Count > 0)
                {
                    pendingCombinator = ' ';
                }

                CompoundSelector compound = CompoundSelector.Read(reader);
                if (compound == null || compound.NeverMatches) return null;

                selector.Combinators.Add(selector.Compounds.Count == 0 ? '\0' : pendingCombinator);
                selector.Compounds.Add(compound);
                pendingCombinator = '\0';
            }

            if (selector.Compounds.Count == 0) return null;

            foreach (CompoundSelector compound in selector.Compounds)
            {
                selector.Specificity += compound.Specificity;
            }
            return selector;
        }

        public bool Matches(DomNode element)
        {
            return element != null && element.IsElement && MatchAt(element, Compounds.Count - 1);
        }

        private bool MatchAt(DomNode element, int index)
        {
            if (!Compounds[index].Matches(element)) return false;
            if (index == 0) return true;

            switch (Combinators[index])
            {
                case ' ':
                    for (DomNode ancestor = element.Parent; ancestor != null && ancestor.IsElement; ancestor = ancestor.Parent)
                    {
                        if (MatchAt(ancestor, index - 1)) return true;
                    }
                    return false;

                case '>':
                    DomNode parent = element.Parent;
                    return parent != null && parent.IsElement && MatchAt(parent, index - 1);

                case '+':
                    DomNode previous = element.PreviousElementSibling;
                    return previous != null && MatchAt(previous, index - 1);

                case '~':
                    for (DomNode sibling = element.PreviousElementSibling; sibling != null; sibling = sibling.PreviousElementSibling)
                    {
                        if (MatchAt(sibling, index - 1)) return true;
                    }
                    return false;

                default:
                    return false;
            }
        }
    }

    internal sealed class CompoundSelector
    {
        private static readonly HashSet<string> PseudoElements = new HashSet<string>
        {
            "before", "after", "first-line", "first-letter", "selection", "placeholder", "marker", "backdrop",
            "file-selector-button", "cue", "part", "slotted"
        };

        private static readonly HashSet<string> FormElements = new HashSet<string>
        {
            "input", "button", "select", "textarea", "option", "optgroup", "fieldset"
        };

        private static readonly Regex NthRegex = new Regex(@"^([+-]?\d*)n\s*(?:([+-])\s*(\d+))?$", RegexOptions.Compiled);
        private static readonly Regex AttributeRegex = new Regex(
            @"^\s*([^\s~|^$*=\]]+)\s*(?:([~|^$*]?=)\s*(?:""([^""]*)""|'([^']*)'|([^\s\]]+))\s*([iIsS])?)?\s*$",
            RegexOptions.Compiled);

        public string Tag;   // null = any element
        public string Id;
        public readonly List<string> Classes = new List<string>();
        public readonly List<Func<DomNode, bool>> Conditions = new List<Func<DomNode, bool>>(); // attributes and pseudo-classes
        public bool NeverMatches;
        public int Specificity;

        public bool Matches(DomNode element)
        {
            if (Tag != null && element.TagName != Tag) return false;
            if (Id != null && element.Id != Id) return false;

            if (Classes.Count > 0)
            {
                HashSet<string> classList = element.ClassList;
                foreach (string cls in Classes)
                {
                    if (!classList.Contains(cls)) return false;
                }
            }

            foreach (Func<DomNode, bool> condition in Conditions)
            {
                if (!condition(element)) return false;
            }

            return true;
        }

        // Reads one compound selector; returns null on syntax it doesn't understand
        public static CompoundSelector Read(SelectorReader reader)
        {
            var compound = new CompoundSelector();
            bool any = false;

            while (!reader.AtEnd)
            {
                char c = reader.Peek();

                if (c == '*')
                {
                    reader.Advance();
                    any = true;
                    continue;
                }

                if (SelectorReader.IsIdentStart(c) && !any)
                {
                    compound.Tag = reader.ReadIdent().ToLowerInvariant();
                    compound.Specificity += 1;
                    any = true;
                    continue;
                }

                if (c == '#')
                {
                    reader.Advance();
                    string id = reader.ReadIdent();
                    if (id.Length == 0) return null;
                    compound.Id = id.ToLowerInvariant();
                    compound.Specificity += 10000;
                    any = true;
                    continue;
                }

                if (c == '.')
                {
                    reader.Advance();
                    string cls = reader.ReadIdent();
                    if (cls.Length == 0) return null;
                    compound.Classes.Add(cls.ToLowerInvariant());
                    compound.Specificity += 100;
                    any = true;
                    continue;
                }

                if (c == '[')
                {
                    string inner = reader.ReadBracketed('[', ']');
                    if (inner == null) return null;
                    Func<DomNode, bool> condition = ParseAttributeCondition(inner);
                    if (condition == null) return null;
                    compound.Conditions.Add(condition);
                    compound.Specificity += 100;
                    any = true;
                    continue;
                }

                if (c == ':')
                {
                    reader.Advance();
                    bool isPseudoElement = false;
                    if (!reader.AtEnd && reader.Peek() == ':')
                    {
                        reader.Advance();
                        isPseudoElement = true;
                    }

                    string name = reader.ReadIdent().ToLowerInvariant();
                    if (name.Length == 0) return null;

                    string argument = null;
                    if (!reader.AtEnd && reader.Peek() == '(')
                    {
                        argument = reader.ReadBracketed('(', ')');
                        if (argument == null) return null;
                    }

                    if (isPseudoElement || PseudoElements.Contains(name) || name.StartsWith("-webkit-") || name.StartsWith("-moz-") || name.StartsWith("-ms-"))
                    {
                        compound.NeverMatches = true;
                    }
                    else if (!AddPseudoClass(compound, name, argument))
                    {
                        compound.NeverMatches = true;
                    }

                    any = true;
                    continue;
                }

                break;
            }

            if (!any) return null;

            // Anything other than whitespace or a combinator here (namespaces "|", nesting "&", ...) is unsupported
            if (!reader.AtEnd)
            {
                char next = reader.Peek();
                if (!char.IsWhiteSpace(next) && next != '>' && next != '+' && next != '~') return null;
            }

            return compound;
        }

        private static Func<DomNode, bool> ParseAttributeCondition(string inner)
        {
            Match match = AttributeRegex.Match(inner);
            if (!match.Success) return null;

            string name = match.Groups[1].Value.ToLowerInvariant();
            string op = match.Groups[2].Success ? match.Groups[2].Value : null;
            string expected = match.Groups[3].Success ? match.Groups[3].Value
                            : match.Groups[4].Success ? match.Groups[4].Value
                            : match.Groups[5].Value;
            bool ignoreCase = match.Groups[6].Success && (match.Groups[6].Value == "i" || match.Groups[6].Value == "I");
            StringComparison comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

            if (op == null)
            {
                return element => element.Attributes.ContainsKey(name);
            }

            return element =>
            {
                if (!element.Attributes.TryGetValue(name, out string actual)) return false;

                switch (op)
                {
                    case "=":
                        return string.Equals(actual, expected, comparison);
                    case "~=":
                        foreach (string word in actual.Split(new[] { ' ', '\t', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            if (string.Equals(word, expected, comparison)) return true;
                        }
                        return false;
                    case "|=":
                        return string.Equals(actual, expected, comparison) || actual.StartsWith(expected + "-", comparison);
                    case "^=":
                        return expected.Length > 0 && actual.StartsWith(expected, comparison);
                    case "$=":
                        return expected.Length > 0 && actual.EndsWith(expected, comparison);
                    case "*=":
                        return expected.Length > 0 && actual.IndexOf(expected, comparison) >= 0;
                    default:
                        return false;
                }
            };
        }

        // Returns false for pseudo-classes HomeNet can't evaluate (the rule is then dropped)
        private static bool AddPseudoClass(CompoundSelector compound, string name, string argument)
        {
            Func<DomNode, bool> condition;
            int specificity = 100;

            switch (name)
            {
                case "first-child": condition = e => e.ElementPosition(false, false) == 1; break;
                case "last-child": condition = e => e.ElementPosition(false, true) == 1; break;
                case "only-child": condition = e => e.ElementPosition(false, false) == 1 && e.ElementPosition(false, true) == 1; break;
                case "first-of-type": condition = e => e.ElementPosition(true, false) == 1; break;
                case "last-of-type": condition = e => e.ElementPosition(true, true) == 1; break;
                case "only-of-type": condition = e => e.ElementPosition(true, false) == 1 && e.ElementPosition(true, true) == 1; break;

                case "nth-child":
                case "nth-last-child":
                case "nth-of-type":
                case "nth-last-of-type":
                    {
                        if (!TryParseNth(argument, out int a, out int b)) return false;
                        bool sameType = name.EndsWith("of-type");
                        bool fromEnd = name.Contains("last");
                        condition = e => MatchesNth(e.ElementPosition(sameType, fromEnd), a, b);
                        break;
                    }

                case "root": condition = e => e.TagName == "html"; break;
                case "link":
                case "any-link": condition = e => (e.TagName == "a" || e.TagName == "area") && e.HasAttribute("href"); break;
                case "empty": condition = IsEmpty; break;
                case "checked": condition = e => e.HasAttribute("checked") || (e.TagName == "option" && e.HasAttribute("selected")); break;
                case "disabled": condition = e => FormElements.Contains(e.TagName) && e.HasAttribute("disabled"); break;
                case "enabled": condition = e => FormElements.Contains(e.TagName) && !e.HasAttribute("disabled"); break;
                case "required": condition = e => e.HasAttribute("required"); break;
                case "optional": condition = e => FormElements.Contains(e.TagName) && !e.HasAttribute("required"); break;
                case "defined": condition = e => true; specificity = 100; break;

                case "not":
                case "is":
                case "matches":
                case "where":
                    {
                        if (string.IsNullOrWhiteSpace(argument)) return false;
                        var inner = new List<CssSelector>();
                        int maxSpecificity = 0;
                        foreach (string part in CssParser.SplitTopLevel(argument, ','))
                        {
                            CssSelector parsed = CssSelector.Parse(part);
                            if (parsed == null) return false;
                            inner.Add(parsed);
                            maxSpecificity = Math.Max(maxSpecificity, parsed.Specificity);
                        }

                        bool negate = name == "not";
                        condition = e =>
                        {
                            foreach (CssSelector selector in inner)
                            {
                                if (selector.Matches(e)) return !negate;
                            }
                            return negate;
                        };
                        specificity = name == "where" ? 0 : maxSpecificity;
                        break;
                    }

                default:
                    // :hover, :focus, :active, :visited, :target, :has(), :lang() ... can't match in a static render
                    return false;
            }

            compound.Conditions.Add(condition);
            compound.Specificity += specificity;
            return true;
        }

        private static bool IsEmpty(DomNode element)
        {
            foreach (DomNode child in element.Children)
            {
                if (child.IsElement) return false;
                if (child.IsText && child.Text.Length > 0) return false;
            }
            return true;
        }

        private static bool TryParseNth(string argument, out int a, out int b)
        {
            a = 0;
            b = 0;
            if (string.IsNullOrWhiteSpace(argument)) return false;

            string text = argument.Trim().ToLowerInvariant();
            if (text.Contains(" of ")) return false;

            if (text == "odd") { a = 2; b = 1; return true; }
            if (text == "even") { a = 2; b = 0; return true; }
            if (int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out b)) return true;

            Match match = NthRegex.Match(text);
            if (!match.Success) return false;

            string aText = match.Groups[1].Value;
            a = aText == "" || aText == "+" ? 1 : aText == "-" ? -1 : int.Parse(aText, CultureInfo.InvariantCulture);
            if (match.Groups[3].Success)
            {
                b = int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
                if (match.Groups[2].Value == "-") b = -b;
            }
            return true;
        }

        private static bool MatchesNth(int position, int a, int b)
        {
            if (a == 0) return position == b;
            int diff = position - b;
            return diff / a >= 0 && diff % a == 0;
        }
    }

    internal sealed class SelectorReader
    {
        private readonly string _text;
        private int _pos;

        public SelectorReader(string text)
        {
            _text = text;
        }

        public bool AtEnd => _pos >= _text.Length;
        public char Peek() => _text[_pos];
        public void Advance() => _pos++;

        public bool SkipWhitespace()
        {
            int start = _pos;
            while (_pos < _text.Length && char.IsWhiteSpace(_text[_pos])) _pos++;
            return _pos > start;
        }

        public static bool IsIdentStart(char c) => char.IsLetter(c) || c == '_' || c == '-' || c == '\\' || c >= 0x80;
        private static bool IsIdentChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '-' || c >= 0x80;

        // Reads an identifier, resolving CSS escapes (Tailwind-style ".md\:flex" or ".\31 0")
        public string ReadIdent()
        {
            var sb = new StringBuilder();
            while (_pos < _text.Length)
            {
                char c = _text[_pos];
                if (c == '\\' && _pos + 1 < _text.Length)
                {
                    _pos++;
                    int hexStart = _pos;
                    while (_pos < _text.Length && _pos - hexStart < 6 && Uri.IsHexDigit(_text[_pos])) _pos++;

                    if (_pos > hexStart)
                    {
                        int codePoint = int.Parse(_text.Substring(hexStart, _pos - hexStart), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                        if (codePoint > 0 && codePoint <= 0x10FFFF && (codePoint < 0xD800 || codePoint > 0xDFFF))
                        {
                            sb.Append(char.ConvertFromUtf32(codePoint));
                        }
                        if (_pos < _text.Length && char.IsWhiteSpace(_text[_pos])) _pos++;
                    }
                    else
                    {
                        sb.Append(_text[_pos]);
                        _pos++;
                    }
                    continue;
                }

                if (!IsIdentChar(c)) break;
                sb.Append(c);
                _pos++;
            }
            return sb.ToString();
        }

        // Reads "(...)" or "[...]" including nesting and quoted strings; returns the inner text or null if unterminated
        public string ReadBracketed(char open, char close)
        {
            if (AtEnd || _text[_pos] != open) return null;

            int depth = 0;
            int start = _pos + 1;
            for (int i = _pos; i < _text.Length; i++)
            {
                char c = _text[i];
                if (c == '"' || c == '\'')
                {
                    int end = _text.IndexOf(c, i + 1);
                    if (end < 0) return null;
                    i = end;
                    continue;
                }
                if (c == open) depth++;
                else if (c == close)
                {
                    depth--;
                    if (depth == 0)
                    {
                        _pos = i + 1;
                        return _text.Substring(start, i - start);
                    }
                }
            }
            return null;
        }
    }

    // Buckets rules by the id, first class or tag of their rightmost compound, so each element only tests
    // rules that could possibly match it. Resolve() runs the cascade: normal declarations by specificity and
    // source order, then the style="" attribute, then !important declarations.
    public sealed class CssRuleIndex
    {
        private readonly Dictionary<string, List<CssRule>> _byId = new Dictionary<string, List<CssRule>>(StringComparer.Ordinal);
        private readonly Dictionary<string, List<CssRule>> _byClass = new Dictionary<string, List<CssRule>>(StringComparer.Ordinal);
        private readonly Dictionary<string, List<CssRule>> _byTag = new Dictionary<string, List<CssRule>>(StringComparer.Ordinal);
        private readonly List<CssRule> _universal = new List<CssRule>();
        private readonly int _ruleCount;

        public CssRuleIndex(List<CssRule> rules)
        {
            for (int i = 0; i < rules.Count; i++)
            {
                CssRule rule = rules[i];
                rule.Order = i;

                if (rule.ParsedSelector == null)
                {
                    rule.ParsedSelector = CssSelector.Parse(rule.Selector);
                    if (rule.ParsedSelector == null) continue;
                }

                CompoundSelector subject = rule.ParsedSelector.Subject;
                if (subject.Id != null) Add(_byId, subject.Id, rule);
                else if (subject.Classes.Count > 0) Add(_byClass, subject.Classes[0], rule);
                else if (subject.Tag != null) Add(_byTag, subject.Tag, rule);
                else _universal.Add(rule);

                _ruleCount++;
            }
        }

        // Returns null when nothing applies, so callers can share one empty dictionary
        public Dictionary<string, string> Resolve(DomNode element, Dictionary<string, string> inlineStyles)
        {
            bool hasInline = inlineStyles != null && inlineStyles.Count > 0;
            if (_ruleCount == 0 && !hasInline) return null;

            var candidates = new List<CssRule>();
            string id = element.Id;
            if (id.Length > 0) Collect(_byId, id, candidates);
            foreach (string cls in element.ClassList) Collect(_byClass, cls, candidates);
            Collect(_byTag, element.TagName, candidates);
            candidates.AddRange(_universal);

            var matched = new List<CssRule>();
            foreach (CssRule rule in candidates)
            {
                if (rule.ParsedSelector.Matches(element)) matched.Add(rule);
            }

            if (matched.Count == 0 && !hasInline) return null;

            matched.Sort((x, y) => x.Specificity != y.Specificity ? x.Specificity.CompareTo(y.Specificity) : x.Order.CompareTo(y.Order));

            var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (CssRule rule in matched)
            {
                foreach (var property in rule.Properties)
                {
                    if (!rule.ImportantProperties.Contains(property.Key)) resolved[property.Key] = property.Value;
                }
            }

            if (hasInline)
            {
                foreach (var property in inlineStyles) resolved[property.Key] = property.Value;
            }

            foreach (CssRule rule in matched)
            {
                foreach (string important in rule.ImportantProperties)
                {
                    resolved[important] = rule.Properties[important];
                }
            }

            return resolved;
        }

        private static void Add(Dictionary<string, List<CssRule>> bucket, string key, CssRule rule)
        {
            if (!bucket.TryGetValue(key, out List<CssRule> list))
            {
                list = new List<CssRule>();
                bucket[key] = list;
            }
            list.Add(rule);
        }

        private static void Collect(Dictionary<string, List<CssRule>> bucket, string key, List<CssRule> output)
        {
            if (bucket.TryGetValue(key, out List<CssRule> list)) output.AddRange(list);
        }
    }
}
