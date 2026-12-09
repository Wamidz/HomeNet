using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace HomeNet.Parsing
{
    // Brace-aware CSS parser. Handles comments, strings, nested @media/@supports/@layer blocks, !important,
    // and expands the shorthands the renderer cares about (margin, padding, border, font, list-style) into longhands,
    // so a later "margin: 0" correctly overrides an earlier "margin-top: 10px" in the cascade.
    public class CssParser
    {
        // Used only when the caller doesn't know the window size
        public const double DefaultViewportWidth = 1280;
        public const double DefaultViewportHeight = 800;

        // Size of the page viewer in device-independent pixels; @media rules are evaluated against it
        public double ViewportWidth { get; set; } = DefaultViewportWidth;
        public double ViewportHeight { get; set; } = DefaultViewportHeight;

        private const int MaxNesting = 8;

        private static readonly string[] Sides = { "top", "right", "bottom", "left" };

        private static readonly HashSet<string> BorderStyleKeywords = new HashSet<string>
        {
            "none", "hidden", "solid", "dashed", "dotted", "double", "groove", "ridge", "inset", "outset"
        };

        private static readonly HashSet<string> ListStyleTypes = new HashSet<string>
        {
            "none", "disc", "circle", "square", "decimal", "decimal-leading-zero", "lower-alpha", "upper-alpha",
            "lower-latin", "upper-latin", "lower-roman", "upper-roman"
        };

        private static readonly Regex ImportantRegex = new Regex(@"!\s*important\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex MediaFeatureRegex = new Regex(@"\(([^()]*)\)", RegexOptions.Compiled);
        private static readonly Regex RangeFeatureRegex = new Regex(@"^(width|height)\s*(<=|>=|<|>|=)\s*([\d.]+)\s*(px|em|rem)?$", RegexOptions.Compiled);
        private static readonly Regex ReversedRangeFeatureRegex = new Regex(@"^([\d.]+)\s*(px|em|rem)?\s*(<=|>=|<|>|=)\s*(width|height)$", RegexOptions.Compiled);
        private static readonly Regex FontShorthandRegex = new Regex(
            @"^(?<pre>.*?)(?<size>-?[\d.]+(?:px|pt|em|rem|%)|xx-small|x-small|small|medium|large|x-large|xx-large|smaller|larger)(?:\s*/\s*(?<lh>\S+))?\s+(?<family>.+)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public List<CssRule> ParseCssString(string cssText)
        {
            var rules = new List<CssRule>();
            if (string.IsNullOrWhiteSpace(cssText)) return rules;

            string css = StripComments(cssText);
            ParseRuleList(css, 0, css.Length, rules, 0, null);
            return rules;
        }

        // Parses the contents of a style="" attribute (with shorthand expansion). !important is ignored here.
        public static Dictionary<string, string> ParseInlineDeclarations(string styleText)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(styleText)) return result;

            foreach (var (name, value, _) in ParseDeclarations(StripComments(styleText)))
            {
                result[name] = value;
            }
            return result;
        }

        #region Stylesheet structure

        // media: the @media conditions this block is nested in (null at the top level)
        private void ParseRuleList(string css, int start, int end, List<CssRule> rules, int depth, List<string> media)
        {
            int pos = start;

            while (pos < end)
            {
                char c = css[pos];

                if (char.IsWhiteSpace(c) || c == ';' || c == '}')
                {
                    pos++;
                    continue;
                }

                // Legacy "<!--" / "-->" wrappers inside <style>
                if (string.CompareOrdinal(css, pos, "<!--", 0, 4) == 0) { pos += 4; continue; }
                if (string.CompareOrdinal(css, pos, "-->", 0, 3) == 0) { pos += 3; continue; }

                if (c == '@')
                {
                    int nameEnd = pos + 1;
                    while (nameEnd < end && (char.IsLetterOrDigit(css[nameEnd]) || css[nameEnd] == '-')) nameEnd++;
                    string atName = css.Substring(pos + 1, nameEnd - pos - 1).ToLowerInvariant();

                    int stop = FindTopLevel(css, nameEnd, end, '{', ';');
                    if (stop >= end) break;

                    if (css[stop] == ';')
                    {
                        // @import, @charset, @namespace, @layer a, b;
                        pos = stop + 1;
                        continue;
                    }

                    int close = FindMatchingBrace(css, stop, end);
                    string prelude = css.Substring(nameEnd, stop - nameEnd).Trim();

                    // @media blocks that could match on some screen are kept and tagged; the renderer checks them
                    // against the viewer size every time it lays the page out. Print-only blocks are dropped here.
                    bool include = atName switch
                    {
                        "media" => CouldMatchScreen(prelude),
                        "supports" => true,   // assume supported; unknown properties are ignored by the renderer anyway
                        "layer" => true,
                        "document" or "-moz-document" => true,
                        _ => false          // @font-face, @keyframes, @page, @container, @counter-style, ...
                    };

                    if (include && depth < MaxNesting)
                    {
                        List<string> innerMedia = media;
                        if (atName == "media" && !string.IsNullOrWhiteSpace(prelude))
                        {
                            innerMedia = new List<string>(media ?? new List<string>()) { prelude };
                        }
                        ParseRuleList(css, stop + 1, close, rules, depth + 1, innerMedia);
                    }

                    pos = close + 1;
                    continue;
                }

                int brace = FindTopLevel(css, pos, end, '{', '}');
                if (brace >= end) break;

                if (css[brace] == '}')
                {
                    // Garbage before a stray closing brace
                    pos = brace + 1;
                    continue;
                }

                int ruleClose = FindMatchingBrace(css, brace, end);
                string selectorText = css.Substring(pos, brace - pos).Trim();
                string body = css.Substring(brace + 1, Math.Max(0, ruleClose - brace - 1));
                int firstNew = rules.Count;
                AddStyleRules(selectorText, body, rules);
                if (media != null)
                {
                    for (int i = firstNew; i < rules.Count; i++) rules[i].MediaQueries = media;
                }

                pos = ruleClose + 1;
            }
        }

        private static void AddStyleRules(string selectorText, string body, List<CssRule> rules)
        {
            if (selectorText.Length == 0) return;

            List<(string Name, string Value, bool Important)> declarations = ParseDeclarations(body);
            if (declarations.Count == 0) return;

            foreach (string selector in SplitTopLevel(selectorText, ','))
            {
                string trimmed = selector.Trim();
                CssSelector parsed = CssSelector.Parse(trimmed);
                if (parsed == null) continue; // unsupported or never-matching (e.g. :hover, ::before)

                var rule = new CssRule { Selector = trimmed, ParsedSelector = parsed };
                foreach (var declaration in declarations)
                {
                    rule.SetProperty(declaration.Name, declaration.Value, declaration.Important);
                }
                rules.Add(rule);
            }
        }

        private static List<(string Name, string Value, bool Important)> ParseDeclarations(string body)
        {
            var result = new List<(string, string, bool)>();

            foreach (string part in SplitTopLevel(body, ';'))
            {
                // Skip CSS-nesting leftovers ("&:hover { ... }")
                if (part.IndexOf('{') >= 0 || part.IndexOf('}') >= 0) continue;

                int colon = part.IndexOf(':');
                if (colon <= 0) continue;

                string name = part.Substring(0, colon).Trim().ToLowerInvariant();
                string value = part.Substring(colon + 1).Trim();
                if (name.Length == 0 || value.Length == 0) continue;

                bool important = false;
                Match importantMatch = ImportantRegex.Match(value);
                if (importantMatch.Success)
                {
                    important = true;
                    value = value.Substring(0, importantMatch.Index).Trim();
                    if (value.Length == 0) continue;
                }

                ExpandShorthand(name, value, important, result);
            }

            return result;
        }

        #endregion

        #region Shorthand expansion

        private static void ExpandShorthand(string name, string value, bool important, List<(string, string, bool)> output)
        {
            switch (name)
            {
                case "margin":
                case "padding":
                    {
                        string[] values = ExpandFourSides(SplitWhitespaceTopLevel(value));
                        if (values == null) break;
                        for (int i = 0; i < 4; i++) output.Add(($"{name}-{Sides[i]}", values[i], important));
                        return;
                    }

                case "border":
                case "border-top":
                case "border-right":
                case "border-bottom":
                case "border-left":
                    {
                        ParseBorderShorthand(value, out string width, out string style, out string color);
                        string[] sides = name == "border" ? Sides : new[] { name.Substring("border-".Length) };
                        foreach (string side in sides)
                        {
                            output.Add(($"border-{side}-width", width, important));
                            output.Add(($"border-{side}-style", style, important));
                            output.Add(($"border-{side}-color", color, important));
                        }
                        return;
                    }

                case "border-width":
                case "border-style":
                case "border-color":
                    {
                        string[] values = ExpandFourSides(SplitWhitespaceTopLevel(value));
                        if (values == null) break;
                        string suffix = name.Substring("border-".Length);
                        for (int i = 0; i < 4; i++) output.Add(($"border-{Sides[i]}-{suffix}", values[i], important));
                        return;
                    }

                case "font":
                    {
                        Match match = FontShorthandRegex.Match(value.Trim());
                        if (!match.Success) break; // system fonts like "menu" or "caption"

                        output.Add(("font-style", "normal", important));
                        output.Add(("font-weight", "normal", important));
                        foreach (string token in match.Groups["pre"].Value.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            string t = token.ToLowerInvariant();
                            if (t == "italic" || t == "oblique") output.Add(("font-style", t, important));
                            else if (t == "bold" || t == "bolder" || t == "lighter" || int.TryParse(t, out _)) output.Add(("font-weight", t, important));
                        }
                        output.Add(("font-size", match.Groups["size"].Value, important));
                        if (match.Groups["lh"].Success) output.Add(("line-height", match.Groups["lh"].Value, important));
                        output.Add(("font-family", match.Groups["family"].Value.Trim(), important));
                        return;
                    }

                case "list-style":
                    foreach (string token in SplitWhitespaceTopLevel(value))
                    {
                        string t = token.ToLowerInvariant();
                        if (ListStyleTypes.Contains(t))
                        {
                            output.Add(("list-style-type", t, important));
                            break;
                        }
                    }
                    break; // keep the shorthand too
            }

            output.Add((name, value, important));
        }

        // CSS 1-4 value side notation -> top, right, bottom, left
        private static string[] ExpandFourSides(List<string> values)
        {
            switch (values.Count)
            {
                case 1: return new[] { values[0], values[0], values[0], values[0] };
                case 2: return new[] { values[0], values[1], values[0], values[1] };
                case 3: return new[] { values[0], values[1], values[2], values[1] };
                case 4: return new[] { values[0], values[1], values[2], values[3] };
                default: return null;
            }
        }

        private static void ParseBorderShorthand(string value, out string width, out string style, out string color)
        {
            // Shorthand resets omitted parts to their initial values
            width = "medium";
            style = "none";
            color = "currentcolor";

            string trimmed = value.Trim().ToLowerInvariant();
            if (trimmed == "none" || trimmed == "0" || trimmed == "hidden")
            {
                width = "0";
                return;
            }

            foreach (string token in SplitWhitespaceTopLevel(value))
            {
                string t = token.ToLowerInvariant();
                if (BorderStyleKeywords.Contains(t)) style = t;
                else if (t == "thin" || t == "medium" || t == "thick" || (t.Length > 0 && (char.IsDigit(t[0]) || t[0] == '.'))) width = t;
                else color = token;
            }
        }

        #endregion

        #region Media queries

        // Evaluates a media query list for a screen of the given size in light mode
        // True if the query matches at least one common screen size (phone up to 4K), i.e. it isn't print-only or impossible
        public static bool CouldMatchScreen(string query)
        {
            if (string.IsNullOrWhiteSpace(query)) return true;
            (double W, double H)[] sizes = { (320, 640), (480, 800), (768, 1024), (1024, 768), (1280, 800), (1920, 1080), (2560, 1440), (3840, 2160) };
            foreach (var size in sizes)
            {
                if (EvaluateMediaQuery(query, size.W, size.H)) return true;
            }
            return false;
        }

        public static bool EvaluateMediaQuery(string query, double viewportWidth = DefaultViewportWidth, double viewportHeight = DefaultViewportHeight)
        {
            if (string.IsNullOrWhiteSpace(query)) return true;

            foreach (string part in SplitTopLevel(query, ','))
            {
                if (EvaluateSingleMediaQuery(part.Trim().ToLowerInvariant(), viewportWidth, viewportHeight)) return true;
            }
            return false;
        }

        private static bool EvaluateSingleMediaQuery(string query, double viewportWidth, double viewportHeight)
        {
            if (query.Length == 0) return true;

            bool negate = false;
            if (query.StartsWith("not "))
            {
                negate = true;
                query = query.Substring(4).Trim();
            }
            if (query.StartsWith("only "))
            {
                query = query.Substring(5).Trim();
            }

            bool result = true;

            if (query.Length > 0 && char.IsLetter(query[0]))
            {
                int typeEnd = 0;
                while (typeEnd < query.Length && (char.IsLetter(query[typeEnd]) || query[typeEnd] == '-')) typeEnd++;
                string mediaType = query.Substring(0, typeEnd);
                if (mediaType != "screen" && mediaType != "all") result = false;
            }

            foreach (Match feature in MediaFeatureRegex.Matches(query))
            {
                if (!EvaluateMediaFeature(feature.Groups[1].Value.Trim(), viewportWidth, viewportHeight))
                {
                    result = false;
                }
            }

            return negate ? !result : result;
        }

        private static bool EvaluateMediaFeature(string feature, double viewportWidth, double viewportHeight)
        {
            Match range = RangeFeatureRegex.Match(feature);
            if (range.Success)
            {
                double actual = range.Groups[1].Value == "width" ? viewportWidth : viewportHeight;
                return Compare(actual, range.Groups[2].Value, ToPixels(range.Groups[3].Value, range.Groups[4].Value));
            }

            Match reversed = ReversedRangeFeatureRegex.Match(feature);
            if (reversed.Success)
            {
                double actual = reversed.Groups[4].Value == "width" ? viewportWidth : viewportHeight;
                // "600px < width" is "width > 600px"
                string op = reversed.Groups[3].Value;
                string flipped = op == "<" ? ">" : op == ">" ? "<" : op == "<=" ? ">=" : op == ">=" ? "<=" : "=";
                return Compare(actual, flipped, ToPixels(reversed.Groups[1].Value, reversed.Groups[2].Value));
            }

            int colon = feature.IndexOf(':');
            string name = (colon < 0 ? feature : feature.Substring(0, colon)).Trim();
            string value = colon < 0 ? string.Empty : feature.Substring(colon + 1).Trim();

            switch (name)
            {
                case "min-width": return viewportWidth >= ParseMediaLength(value);
                case "max-width": return viewportWidth <= ParseMediaLength(value);
                case "min-height": return viewportHeight >= ParseMediaLength(value);
                case "max-height": return viewportHeight <= ParseMediaLength(value);
                case "min-device-width": return viewportWidth >= ParseMediaLength(value);
                case "max-device-width": return viewportWidth <= ParseMediaLength(value);
                case "orientation": return value == "landscape";
                case "prefers-color-scheme": return value == "light";
                case "prefers-reduced-motion": return value == "no-preference" || value.Length == 0;
                case "prefers-contrast": return value == "no-preference";
                case "forced-colors": return value == "none";
                case "hover":
                case "any-hover": return value.Length == 0 || value == "hover";
                case "pointer":
                case "any-pointer": return value.Length == 0 || value == "fine";
                case "color":
                case "min-color": return true;
                case "display-mode": return value == "browser";
                case "scripting": return value == "none";
                case "min-resolution":
                case "-webkit-min-device-pixel-ratio":
                case "min-device-pixel-ratio":
                case "min--moz-device-pixel-ratio":
                    return ParseResolution(value) <= 1;
                case "max-resolution":
                case "-webkit-max-device-pixel-ratio":
                case "max-device-pixel-ratio":
                    return ParseResolution(value) >= 1;
                default: return false;
            }
        }

        private static bool Compare(double actual, string op, double limit)
        {
            if (double.IsNaN(limit)) return false;
            switch (op)
            {
                case "<": return actual < limit;
                case "<=": return actual <= limit;
                case ">": return actual > limit;
                case ">=": return actual >= limit;
                default: return Math.Abs(actual - limit) < 0.5;
            }
        }

        private static double ParseMediaLength(string value)
        {
            Match match = Regex.Match(value, @"^([\d.]+)\s*(px|em|rem)?$");
            return match.Success ? ToPixels(match.Groups[1].Value, match.Groups[2].Value) : double.NaN;
        }

        private static double ToPixels(string number, string unit)
        {
            if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out double n)) return double.NaN;
            return unit == "em" || unit == "rem" ? n * 16 : n;
        }

        // Device pixel ratio; HomeNet reports 1
        private static double ParseResolution(string value)
        {
            Match match = Regex.Match(value, @"^([\d.]+)\s*(dppx|x|dpi|dpcm)?$");
            if (!match.Success || !double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double n)) return double.NaN;
            switch (match.Groups[2].Value)
            {
                case "dpi": return n / 96.0;
                case "dpcm": return n * 2.54 / 96.0;
                default: return n;
            }
        }

        #endregion

        #region Low-level text helpers

        private static string StripComments(string css)
        {
            if (css.IndexOf("/*", StringComparison.Ordinal) < 0) return css;

            var sb = new StringBuilder(css.Length);
            int i = 0;
            while (i < css.Length)
            {
                char c = css[i];
                if (c == '"' || c == '\'')
                {
                    int end = SkipString(css, i, css.Length);
                    sb.Append(css, i, end - i + 1);
                    i = end + 1;
                    continue;
                }

                if (c == '/' && i + 1 < css.Length && css[i + 1] == '*')
                {
                    int close = css.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    i = close < 0 ? css.Length : close + 2;
                    sb.Append(' ');
                    continue;
                }

                sb.Append(c);
                i++;
            }
            return sb.ToString();
        }

        // Returns the index of the closing quote (or end - 1 if unterminated)
        private static int SkipString(string text, int start, int end)
        {
            char quote = text[start];
            for (int i = start + 1; i < end; i++)
            {
                if (text[i] == '\\') { i++; continue; }
                if (text[i] == quote || text[i] == '\n') return i;
            }
            return end - 1;
        }

        // First occurrence of a or b outside strings and parentheses, or end
        private static int FindTopLevel(string css, int from, int end, char a, char b)
        {
            int parens = 0;
            for (int i = from; i < end; i++)
            {
                char c = css[i];
                if (c == '"' || c == '\'') { i = SkipString(css, i, end); continue; }
                if (c == '(') { parens++; continue; }
                if (c == ')') { if (parens > 0) parens--; continue; }
                if (parens == 0 && (c == a || c == b)) return i;
            }
            return end;
        }

        // Index of the '}' matching the '{' at openIndex, or end
        private static int FindMatchingBrace(string css, int openIndex, int end)
        {
            int depth = 0;
            for (int i = openIndex; i < end; i++)
            {
                char c = css[i];
                if (c == '"' || c == '\'') { i = SkipString(css, i, end); continue; }
                if (c == '{') depth++;
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0) return i;
                }
            }
            return end;
        }

        // Splits on a separator that is not inside parentheses, brackets or strings
        internal static List<string> SplitTopLevel(string text, char separator)
        {
            var parts = new List<string>();
            int depth = 0;
            int start = 0;

            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '"' || c == '\'') { i = SkipString(text, i, text.Length); continue; }
                if (c == '(' || c == '[') depth++;
                else if ((c == ')' || c == ']') && depth > 0) depth--;
                else if (c == separator && depth == 0)
                {
                    parts.Add(text.Substring(start, i - start));
                    start = i + 1;
                }
            }

            parts.Add(text.Substring(start));
            return parts;
        }

        internal static List<string> SplitWhitespaceTopLevel(string text)
        {
            var parts = new List<string>();
            int depth = 0;
            var current = new StringBuilder();

            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '(') depth++;
                else if (c == ')' && depth > 0) depth--;

                if (char.IsWhiteSpace(c) && depth == 0)
                {
                    if (current.Length > 0)
                    {
                        parts.Add(current.ToString());
                        current.Clear();
                    }
                    continue;
                }
                current.Append(c);
            }

            if (current.Length > 0) parts.Add(current.ToString());
            return parts;
        }

        #endregion
    }
}
