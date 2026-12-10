using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using HomeNet.Parsing;
using HomeScript.Runtime;

namespace HomeNet.Scripting.Dom
{
    // The page's styles as scripts see them (milestone 6):
    // - CSSOM: document.styleSheets and each sheet's rules; insertRule/deleteRule change what the page renders
    //   (CSS-in-JS libraries style whole apps this way).
    // - getComputedStyle: the real cascade over the page's <style> and <link> sheets, the style attribute,
    //   inheritance and browser defaults. Values are as written (no unit conversion), except font-size in px.
    // - Element sizes (offsetWidth, getBoundingClientRect, ...): estimates from the cascade. The real layout
    //   lives in WPF on the UI thread, so these are good enough for "is it visible?" and rough sizes, not pixels.
    public sealed partial class PageDom
    {
        private readonly CssParser _cssParser = new CssParser();
        private readonly Dictionary<string, List<CssRule>> _parsedSheets = new Dictionary<string, List<CssRule>>(StringComparer.Ordinal);
        private long _cascadeVersion = -1;
        private double _cascadeWidth;
        private double _cascadeHeight;
        private RuleIndex _ruleIndex;
        private readonly Dictionary<DomNode, Dictionary<string, string>> _computed = new Dictionary<DomNode, Dictionary<string, string>>(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<DomNode, double> _widths = new Dictionary<DomNode, double>(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<DomNode, double> _heights = new Dictionary<DomNode, double>(ReferenceEqualityComparer.Instance);

        // The text of an external stylesheet by absolute URL, if the page downloaded it (set by the host)
        public Func<string, string> ExternalStylesheet { get; set; }

        // The page viewer's size, for @media rules and sizes (kept up to date by the host)
        public double ViewportWidth { get; set; } = 1280;
        public double ViewportHeight { get; set; } = 800;

        // ================================================================== CSSOM

        // <style> and <link rel=stylesheet> elements on the page, in document order (document.styleSheets)
        public List<DomNode> StyleSheetOwners() => Document.Descendants().Where(IsSheetOwner).ToList();

        private static bool IsSheetOwner(DomNode node)
        {
            if (!node.IsElement || node.Namespace != null) return false;
            if (node.TagName == "style") return true;
            if (node.TagName != "link") return false;
            string[] rel = node.GetAttribute("rel").ToLowerInvariant().Split(new[] { ' ', '\t', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            return rel.Contains("stylesheet") && !rel.Contains("alternate");
        }

        private string SheetSource(DomNode owner)
        {
            if (owner.TagName == "style") return owner.EffectiveSheetText;
            if (owner.SheetText != null) return owner.SheetText;
            string href = owner.GetAttribute("href").Trim();
            if (href.Length == 0) return string.Empty;
            string url = ResolveUrl(href);
            if (_loadedSheets.TryGetValue(url, out string loaded)) return loaded;
            return ExternalStylesheet?.Invoke(url) ?? string.Empty;
        }

        // ================================================================== stylesheets scripts add

        // CSS of <link rel=stylesheet> elements scripts inserted, by absolute URL
        private readonly Dictionary<string, string> _loadedSheets = new Dictionary<string, string>(StringComparer.Ordinal);

        // The href each inserted link is loading or has loaded, so one link loads each address once
        private readonly Dictionary<DomNode, string> _linkLoads = new Dictionary<DomNode, string>();

        // A <link rel=stylesheet href> was connected or its href changed: load it and fire load / error, like
        // browsers. Apps wait for that event (webpack's CSS chunks do), so it must always come.
        private void PrepareStylesheetLink(DomNode link)
        {
            if (!IsConnected(link) || !IsSheetOwner(link)) return;
            string href = link.GetAttribute("href").Trim();
            if (href.Length == 0) return;
            string url = ResolveUrl(href);
            if (_linkLoads.TryGetValue(link, out string previous) && previous == url) return;
            _linkLoads[link] = url;

            if (_loadedSheets.ContainsKey(url) || ExternalStylesheet?.Invoke(url) != null)
            {
                // Already here (the page's own sheets, or another link): still a task later, never synchronously
                _host.LoadStylesheet(link, null, css => FinishStylesheetLink(link, url, true));
                return;
            }
            _host.LoadStylesheet(link, url, css =>
            {
                if (css != null) _loadedSheets[url] = css;
                FinishStylesheetLink(link, url, css != null);
            });
        }

        // Images whose load / error event is still to come, with the URL it is for
        private readonly Dictionary<DomNode, string> _imageLoads = new Dictionary<DomNode, string>();

        // Pages preload pictures with new Image() and wait for load before showing them (Jellyfin's lazy posters
        // set the background-image only then). Detached images load too, like in browsers.
        private void PrepareImage(DomNode image)
        {
            string src = image.GetAttribute("src").Trim();
            if (src.Length == 0) return;
            string url = ResolveUrl(src);
            _imageLoads[image] = url;
            _host.LoadImage(image, url, ok =>
            {
                // The page pointed the image somewhere else meanwhile: that load fires its own event
                if (!_imageLoads.TryGetValue(image, out string current) || current != url) return;
                _imageLoads.Remove(image);
                FireEvent(image, ok ? "load" : "error");
            });
        }

        private void FinishStylesheetLink(DomNode link, string url, bool ok)
        {
            // The page pointed the link somewhere else meanwhile: that load fires its own event
            if (!_linkLoads.TryGetValue(link, out string current) || current != url) return;
            if (ok)
            {
                Changed(link);
                _stylesDirty = true;
            }
            FireEvent(link, ok ? "load" : "error");
        }

        // The sheet's top-level rules as text
        public List<string> SheetRules(DomNode owner) => SplitRules(SheetSource(owner));

        public int InsertRule(DomNode owner, string ruleText, int index)
        {
            List<string> rules = SheetRules(owner);
            if (index < 0 || index > rules.Count)
            {
                throw DomException($"Failed to execute 'insertRule' on 'CSSStyleSheet': The index provided ({index}) is larger than the maximum index ({rules.Count}).", "IndexSizeError");
            }
            List<string> parsed = SplitRules(ruleText ?? string.Empty);
            if (parsed.Count != 1 || !LooksLikeRule(parsed[0]))
            {
                throw DomException($"Failed to execute 'insertRule' on 'CSSStyleSheet': Failed to parse the rule '{ruleText}'.", "SyntaxError");
            }
            rules.Insert(index, parsed[0]);
            WriteSheet(owner, rules);
            return index;
        }

        public void DeleteRule(DomNode owner, int index)
        {
            List<string> rules = SheetRules(owner);
            if (index < 0 || index >= rules.Count)
            {
                throw DomException($"Failed to execute 'deleteRule' on 'CSSStyleSheet': The index provided ({index}) is larger than the maximum index ({Math.Max(0, rules.Count - 1)}).", "IndexSizeError");
            }
            rules.RemoveAt(index);
            WriteSheet(owner, rules);
        }

        // A rule's style changed (rule.style.color = ...): replaces that rule's text
        public void ReplaceRule(DomNode owner, int index, string ruleText)
        {
            List<string> rules = SheetRules(owner);
            if (index < 0 || index >= rules.Count) return;
            rules[index] = ruleText;
            WriteSheet(owner, rules);
        }

        // CSSStyleSheet.replaceSync on an element's sheet
        public void ReplaceSheet(DomNode owner, string css) => WriteSheet(owner, SplitRules(css ?? string.Empty));

        private void WriteSheet(DomNode owner, List<string> rules)
        {
            owner.SheetText = string.Join("\n", rules);
            owner.SheetBaseText = owner.TagName == "style" ? owner.GetTextContent() : null;
            Version++;
            if (IsConnected(owner))
            {
                _dirty = true;
                _stylesDirty = true;
            }
        }

        private static bool LooksLikeRule(string rule)
        {
            if (rule.StartsWith("@", StringComparison.Ordinal)) return true;
            int brace = rule.IndexOf('{');
            return brace > 0 && rule.EndsWith("}", StringComparison.Ordinal);
        }

        // Splits a stylesheet into its top-level rules ("a { }", "@media x { ... }", "@import url(x);")
        public static List<string> SplitRules(string css)
        {
            var rules = new List<string>();
            if (string.IsNullOrEmpty(css)) return rules;
            var current = new StringBuilder();
            int depth = 0;
            char quote = '\0';
            for (int i = 0; i < css.Length; i++)
            {
                char c = css[i];
                if (quote != '\0')
                {
                    current.Append(c);
                    if (c == '\\' && i + 1 < css.Length) current.Append(css[++i]);
                    else if (c == quote) quote = '\0';
                    continue;
                }
                if (c == '/' && i + 1 < css.Length && css[i + 1] == '*')
                {
                    int close = css.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    i = close < 0 ? css.Length : close + 1;
                    continue;
                }
                if (c == '"' || c == '\'') quote = c;
                if (c == '{') depth++;
                current.Append(c);
                if (c == '}')
                {
                    depth = Math.Max(0, depth - 1);
                    if (depth == 0) Flush();
                }
                else if (c == ';' && depth == 0)
                {
                    Flush();
                }
            }
            Flush();
            return rules;

            void Flush()
            {
                string rule = current.ToString().Trim();
                current.Clear();
                if (rule.Length == 0 || rule == ";") return;
                if (!rule.Contains('{') && !rule.StartsWith("@", StringComparison.Ordinal)) return; // stray text
                rules.Add(rule.TrimEnd(';').Trim() + (rule.StartsWith("@", StringComparison.Ordinal) && !rule.Contains('{') ? ";" : string.Empty));
            }
        }

        private JavaScriptException DomException(string message, string name)
        {
            JsValue ctor = _engine.GetGlobal("DOMException");
            if (ctor.IsObject && ctor.AsObject is JsFunction) return new JavaScriptException(_realm.Construct(ctor, message, name));
            return _realm.Throw(ErrorType.Error, name + ": " + message);
        }

        // ================================================================== the cascade

        // Rules by the key of their rightmost compound (id, class, tag or *), so each element only tests the
        // rules that could match it
        private sealed class RuleIndex
        {
            public readonly Dictionary<string, List<(CssRule Rule, int Order)>> ById = new(StringComparer.Ordinal);
            public readonly Dictionary<string, List<(CssRule Rule, int Order)>> ByClass = new(StringComparer.Ordinal);
            public readonly Dictionary<string, List<(CssRule Rule, int Order)>> ByTag = new(StringComparer.OrdinalIgnoreCase);
            public readonly List<(CssRule Rule, int Order)> Universal = new();

            public void Add(CssRule rule, int order)
            {
                CompoundSelector subject = rule.ParsedSelector.Subject;
                if (subject.Id != null) Bucket(ById, subject.Id).Add((rule, order));
                else if (subject.Classes.Count > 0) Bucket(ByClass, subject.Classes[0]).Add((rule, order));
                else if (subject.Tag != null) Bucket(ByTag, subject.Tag).Add((rule, order));
                else Universal.Add((rule, order));
            }

            private static List<(CssRule, int)> Bucket(Dictionary<string, List<(CssRule, int)>> map, string key)
            {
                if (!map.TryGetValue(key, out var list)) map[key] = list = new List<(CssRule, int)>();
                return list;
            }

            public IEnumerable<(CssRule Rule, int Order)> Candidates(DomNode element)
            {
                string id = element.GetAttribute("id");
                if (id.Length > 0 && ById.TryGetValue(id, out var byId)) foreach (var r in byId) yield return r;
                foreach (string cls in element.ClassList)
                {
                    if (ByClass.TryGetValue(cls, out var byClass)) foreach (var r in byClass) yield return r;
                }
                if (ByTag.TryGetValue(element.TagName, out var byTag)) foreach (var r in byTag) yield return r;
                foreach (var r in Universal) yield return r;
            }
        }

        private void EnsureCascade()
        {
            // Any change to the tree or the viewport size (@media, vw/vh, %) starts over
            if (_cascadeVersion == Version && _ruleIndex != null && _cascadeWidth == ViewportWidth && _cascadeHeight == ViewportHeight) return;
            _cascadeVersion = Version;
            _cascadeWidth = ViewportWidth;
            _cascadeHeight = ViewportHeight;
            _computed.Clear();
            _widths.Clear();
            _heights.Clear();
            _cssParser.ViewportWidth = ViewportWidth;
            _cssParser.ViewportHeight = ViewportHeight;

            var index = new RuleIndex();
            int order = 0;
            foreach (DomNode owner in StyleSheetOwners())
            {
                if (owner.HasAttribute("disabled")) continue;
                string media = owner.GetAttribute("media");
                if (!string.IsNullOrWhiteSpace(media) && !CssParser.EvaluateMediaQuery(media, ViewportWidth, ViewportHeight)) continue;
                foreach (CssRule rule in ParsedSheet(SheetSource(owner)))
                {
                    if (rule.ParsedSelector == null || !rule.MatchesMedia(ViewportWidth, ViewportHeight)) continue;
                    index.Add(rule, order++);
                }
            }
            _ruleIndex = index;
        }

        private List<CssRule> ParsedSheet(string css)
        {
            if (string.IsNullOrWhiteSpace(css)) return new List<CssRule>();
            if (_parsedSheets.TryGetValue(css, out List<CssRule> rules)) return rules;
            if (_parsedSheets.Count > 300) _parsedSheets.Clear();
            try
            {
                rules = _cssParser.ParseCssString(css);
            }
            catch (Exception)
            {
                rules = new List<CssRule>();
            }
            _parsedSheets[css] = rules;
            return rules;
        }

        private static readonly HashSet<string> InheritedProperties = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "color", "font", "font-family", "font-size", "font-style", "font-variant", "font-weight", "font-stretch",
            "line-height", "letter-spacing", "word-spacing", "text-align", "text-indent", "text-transform", "white-space",
            "word-break", "overflow-wrap", "word-wrap", "visibility", "cursor", "direction", "list-style", "list-style-type",
            "list-style-position", "list-style-image", "quotes", "pointer-events", "color-scheme", "caret-color",
            "text-shadow", "user-select", "-webkit-user-select", "border-collapse", "border-spacing", "tab-size",
            "writing-mode", "hyphens", "fill", "stroke", "text-rendering", "-webkit-font-smoothing"
        };

        private static readonly Dictionary<string, string> InitialValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["display"] = "inline", ["position"] = "static", ["visibility"] = "visible", ["opacity"] = "1",
            ["color"] = "rgb(0, 0, 0)", ["background-color"] = "rgba(0, 0, 0, 0)", ["background-image"] = "none",
            ["font-size"] = "16px", ["font-weight"] = "400", ["font-style"] = "normal", ["font-family"] = "\"Times New Roman\"",
            ["line-height"] = "normal", ["text-align"] = "start", ["text-transform"] = "none", ["text-decoration-line"] = "none",
            ["white-space"] = "normal", ["letter-spacing"] = "normal", ["word-spacing"] = "0px", ["direction"] = "ltr",
            ["width"] = "auto", ["height"] = "auto", ["min-width"] = "auto", ["min-height"] = "auto", ["max-width"] = "none", ["max-height"] = "none",
            ["top"] = "auto", ["right"] = "auto", ["bottom"] = "auto", ["left"] = "auto", ["z-index"] = "auto", ["float"] = "none", ["clear"] = "none",
            ["margin-top"] = "0px", ["margin-right"] = "0px", ["margin-bottom"] = "0px", ["margin-left"] = "0px",
            ["padding-top"] = "0px", ["padding-right"] = "0px", ["padding-bottom"] = "0px", ["padding-left"] = "0px",
            ["border-top-width"] = "0px", ["border-right-width"] = "0px", ["border-bottom-width"] = "0px", ["border-left-width"] = "0px",
            ["border-top-style"] = "none", ["border-right-style"] = "none", ["border-bottom-style"] = "none", ["border-left-style"] = "none",
            ["overflow"] = "visible", ["overflow-x"] = "visible", ["overflow-y"] = "visible", ["box-sizing"] = "content-box",
            ["flex-direction"] = "row", ["flex-wrap"] = "nowrap", ["flex-grow"] = "0", ["flex-shrink"] = "1", ["flex-basis"] = "auto",
            ["justify-content"] = "normal", ["align-items"] = "normal", ["order"] = "0",
            ["transform"] = "none", ["transition-duration"] = "0s", ["transition-property"] = "all", ["transition-delay"] = "0s",
            ["animation-name"] = "none", ["animation-duration"] = "0s", ["animation-delay"] = "0s", ["animation-play-state"] = "running",
            ["pointer-events"] = "auto", ["cursor"] = "auto", ["user-select"] = "auto", ["content"] = "normal",
            ["list-style-type"] = "disc", ["vertical-align"] = "baseline", ["outline-style"] = "none", ["outline-width"] = "0px",
            ["box-shadow"] = "none", ["filter"] = "none", ["text-overflow"] = "clip", ["object-fit"] = "fill", ["resize"] = "none",
            ["border-collapse"] = "separate", ["table-layout"] = "auto", ["color-scheme"] = "normal", ["will-change"] = "auto",
            ["gap"] = "normal", ["row-gap"] = "normal", ["column-gap"] = "normal", ["aspect-ratio"] = "auto"
        };

        private static readonly Regex BlockTags = new Regex("^(address|article|aside|blockquote|body|center|dd|details|dialog|dir|div|dl|dt|fieldset|figcaption|figure|footer|form|h[1-6]|header|hgroup|hr|html|legend|main|menu|nav|ol|p|pre|search|section|summary|ul)$", RegexOptions.Compiled);
        private static readonly HashSet<string> HiddenTags = new HashSet<string>(StringComparer.Ordinal) { "head", "script", "style", "title", "meta", "link", "template", "base", "noscript", "datalist", "param", "source", "track" };

        // The browser's own style sheet, in short: display by tag, bold headings, italic emphasis, link colours
        private static void DefaultsFor(DomNode element, Dictionary<string, string> result)
        {
            string tag = element.TagName;
            string display = HiddenTags.Contains(tag) ? "none"
                : tag switch
                {
                    "li" => "list-item", "table" => "table", "tr" => "table-row", "td" or "th" => "table-cell",
                    "thead" => "table-header-group", "tbody" => "table-row-group", "tfoot" => "table-footer-group",
                    "caption" => "table-caption", "col" => "table-column", "colgroup" => "table-column-group",
                    "button" or "input" or "select" or "textarea" or "meter" or "progress" => "inline-block",
                    "img" or "video" or "canvas" or "iframe" or "svg" => "inline",
                    "option" or "optgroup" => "block",
                    _ => element.Namespace == null && BlockTags.IsMatch(tag) ? "block" : "inline"
                };
            if (element.Namespace == null && element.HasAttribute("hidden")) display = "none";
            if (tag == "dialog" && !element.HasAttribute("open")) display = "none";
            if (tag == "input" && element.GetAttribute("type").Equals("hidden", StringComparison.OrdinalIgnoreCase)) display = "none";
            result["display"] = display;
            if (tag is "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "b" or "strong" or "th") result["font-weight"] = "700";
            if (tag is "em" or "i" or "cite" or "var" or "dfn" or "address") result["font-style"] = "italic";
            if (tag == "a" && element.HasAttribute("href"))
            {
                result["color"] = "rgb(0, 0, 238)";
                result["text-decoration-line"] = "underline";
                result["cursor"] = "pointer";
            }
            if (tag is "pre" or "code" or "kbd" or "samp" or "tt") result["font-family"] = "monospace";
            if (tag == "pre") result["white-space"] = "pre";
            if (tag == "body") { result["margin-top"] = result["margin-right"] = result["margin-bottom"] = result["margin-left"] = "8px"; }
            if (tag == "center") result["text-align"] = "center";
            double? heading = tag switch { "h1" => 2, "h2" => 1.5, "h3" => 1.17, "h5" => 0.83, "h6" => 0.67, _ => null };
            if (heading.HasValue) result["font-size"] = heading.Value.ToString(CultureInfo.InvariantCulture) + "em";
        }

        // getComputedStyle(element): every property this engine knows, keyed by CSS name
        public Dictionary<string, string> ComputedStyle(DomNode element)
        {
            EnsureCascade();
            if (_computed.TryGetValue(element, out var cached)) return cached;

            Dictionary<string, string> parentStyle = element.Parent != null && element.Parent.IsElement ? ComputedStyle(element.Parent) : null;
            var result = new Dictionary<string, string>(InitialValues, StringComparer.OrdinalIgnoreCase);
            if (parentStyle != null)
            {
                foreach (var pair in parentStyle)
                {
                    if (InheritedProperties.Contains(pair.Key) || pair.Key.StartsWith("--", StringComparison.Ordinal)) result[pair.Key] = pair.Value;
                }
            }
            DefaultsFor(element, result);

            // Author rules: !important beats normal, then specificity, then source order; the style attribute last
            var winners = new Dictionary<string, (string Value, bool Important, int Specificity, int Order)>(StringComparer.OrdinalIgnoreCase);
            if (IsConnected(element))
            {
                foreach (var (rule, order) in _ruleIndex.Candidates(element))
                {
                    if (!rule.ParsedSelector.Matches(element)) continue;
                    int specificity = rule.Specificity;
                    foreach (var property in rule.Properties)
                    {
                        bool important = rule.ImportantProperties.Contains(property.Key);
                        if (winners.TryGetValue(property.Key, out var current))
                        {
                            if (current.Important && !important) continue;
                            if (current.Important == important && (current.Specificity > specificity || (current.Specificity == specificity && current.Order > order))) continue;
                        }
                        winners[property.Key] = (property.Value, important, specificity, order);
                    }
                }
            }
            string inline = element.GetAttribute("style");
            if (inline.Length > 0)
            {
                foreach (var property in CssParser.ParseInlineDeclarations(inline))
                {
                    if (winners.TryGetValue(property.Key, out var current) && current.Important) continue;
                    winners[property.Key] = (property.Value, false, int.MaxValue, int.MaxValue);
                }
            }

            foreach (var pair in winners)
            {
                string value = pair.Value.Value.Trim();
                string keyword = value.ToLowerInvariant();
                if (keyword == "inherit")
                {
                    if (parentStyle != null && parentStyle.TryGetValue(pair.Key, out string inherited)) result[pair.Key] = inherited;
                    continue;
                }
                if (keyword == "initial" || keyword == "revert" || (keyword == "unset" && !InheritedProperties.Contains(pair.Key)))
                {
                    if (InitialValues.TryGetValue(pair.Key, out string initial)) result[pair.Key] = initial; else result.Remove(pair.Key);
                    continue;
                }
                if (keyword == "unset") continue; // inherited properties keep the parent's value
                result[pair.Key] = value;
            }

            // var(--x, fallback) with the element's custom properties
            foreach (string key in result.Keys.ToList())
            {
                if (result[key].IndexOf("var(", StringComparison.Ordinal) >= 0) result[key] = ResolveVars(result[key], result, 0);
            }
            result["font-size"] = FontSizePx(result["font-size"], parentStyle);
            if (result.TryGetValue("overflow", out string overflow) && !winners.ContainsKey("overflow-x")) result["overflow-x"] = overflow.Split(' ')[0];
            if (result.TryGetValue("overflow", out overflow) && !winners.ContainsKey("overflow-y")) result["overflow-y"] = overflow.Split(' ').Last();

            _computed[element] = result;
            return result;
        }

        private static readonly Regex VarRegex = new Regex(@"var\(\s*(--[\w-]+)\s*(?:,\s*((?:[^()]|\([^()]*\))*))?\)", RegexOptions.Compiled);

        private static string ResolveVars(string value, Dictionary<string, string> style, int depth)
        {
            if (depth > 8) return value;
            string resolved = VarRegex.Replace(value, m =>
            {
                if (style.TryGetValue(m.Groups[1].Value, out string custom) && custom.Trim().Length > 0) return custom.Trim();
                return m.Groups[2].Success ? m.Groups[2].Value.Trim() : string.Empty;
            });
            return resolved.IndexOf("var(", StringComparison.Ordinal) >= 0 && resolved != value ? ResolveVars(resolved, style, depth + 1) : resolved;
        }

        private static double ParentFontSize(Dictionary<string, string> parentStyle) =>
            parentStyle != null && TryPx(parentStyle["font-size"], 16, out double px) ? px : 16;

        private static string FontSizePx(string value, Dictionary<string, string> parentStyle)
        {
            double parent = ParentFontSize(parentStyle);
            double size = value.Trim().ToLowerInvariant() switch
            {
                "xx-small" => 9, "x-small" => 10, "small" => 13, "medium" => 16, "large" => 18, "x-large" => 24, "xx-large" => 32, "xxx-large" => 48,
                "smaller" => parent / 1.2, "larger" => parent * 1.2,
                _ => TryLength(value, parent, parent, out double px) ? px : parent
            };
            return Px(size);
        }

        private static string Px(double value) => Math.Round(value, 2).ToString(CultureInfo.InvariantCulture) + "px";

        private static bool TryPx(string value, double basis, out double px) => TryLength(value, basis, 16, out px);

        // A CSS length in px: px, em (fontSize), rem (16), %, vw/vh, pt; false for auto and anything else
        private static readonly Regex LengthRegex = new Regex(@"^(-?[\d.]+)(px|em|rem|%|vw|vh|vmin|vmax|pt|pc|in|cm|mm|ch|ex)?$", RegexOptions.Compiled);

        private static bool TryLength(string value, double percentBasis, double fontSize, out double px, double viewportWidth = 1280, double viewportHeight = 800)
        {
            px = 0;
            if (string.IsNullOrWhiteSpace(value)) return false;
            Match m = LengthRegex.Match(value.Trim().ToLowerInvariant());
            if (!m.Success || !double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double n)) return false;
            px = m.Groups[2].Value switch
            {
                "" or "px" => n,
                "em" => n * fontSize,
                "rem" => n * 16,
                "%" => n * percentBasis / 100,
                "vw" => n * viewportWidth / 100,
                "vh" => n * viewportHeight / 100,
                "vmin" => n * Math.Min(viewportWidth, viewportHeight) / 100,
                "vmax" => n * Math.Max(viewportWidth, viewportHeight) / 100,
                "pt" => n * 96 / 72,
                "pc" => n * 16,
                "in" => n * 96,
                "cm" => n * 96 / 2.54,
                "mm" => n * 96 / 25.4,
                "ch" or "ex" => n * fontSize / 2,
                _ => n
            };
            return true;
        }

        // ================================================================== size estimates

        // True when the element or an ancestor has display: none (or it isn't on the page)
        public bool IsRendered(DomNode element)
        {
            if (!IsConnected(element)) return false;
            for (DomNode node = element; node != null && node.IsElement; node = node.Parent)
            {
                if (ComputedStyle(node)["display"] == "none") return false;
            }
            return true;
        }

        private double Length(DomNode element, string property, double basis)
        {
            Dictionary<string, string> style = ComputedStyle(element);
            double fontSize = TryPx(style["font-size"], 16, out double f) ? f : 16;
            return style.TryGetValue(property, out string value) && TryLength(value, basis, fontSize, out double px, ViewportWidth, ViewportHeight) ? px : 0;
        }

        private double HorizontalExtras(DomNode element, double basis) =>
            Length(element, "padding-left", basis) + Length(element, "padding-right", basis) +
            Length(element, "border-left-width", basis) + Length(element, "border-right-width", basis);

        private double VerticalExtras(DomNode element, double basis) =>
            Length(element, "padding-top", basis) + Length(element, "padding-bottom", basis) +
            Length(element, "border-top-width", basis) + Length(element, "border-bottom-width", basis);

        private static bool IsBlockLevel(string display) =>
            display is "block" or "flex" or "grid" or "list-item" or "table" or "flow-root" or "table-row" or "table-row-group"
                or "table-header-group" or "table-footer-group" or "table-caption";

        // The width of the element's content box
        private double ContentWidth(DomNode element)
        {
            if (element == null || !element.IsElement) return ViewportWidth;
            return Math.Max(0, BorderBoxWidth(element) - HorizontalExtras(element, ParentContentWidth(element)));
        }

        // The containing block's content width: the nearest block-level ancestor. Inline and inline-block
        // ancestors are skipped, because their width comes from their children; measuring a child against
        // them would loop forever (a span in a span overflowed the stack on Jellyfin's home page).
        private double ParentContentWidth(DomNode element)
        {
            for (DomNode node = element.Parent; node != null && node.IsElement; node = node.Parent)
            {
                if (node.TagName is "html" or "body" || IsBlockLevel(ComputedStyle(node)["display"])) return ContentWidth(node);
            }
            return ViewportWidth;
        }

        // Elements being measured right now: a size that (through some style we didn't foresee) depends on
        // itself counts as 0 instead of recursing until the stack runs out
        private readonly HashSet<DomNode> _measuringWidth = new HashSet<DomNode>();
        private readonly HashSet<DomNode> _measuringHeight = new HashSet<DomNode>();

        // offsetWidth
        public double BorderBoxWidth(DomNode element)
        {
            EnsureCascade();
            if (_widths.TryGetValue(element, out double cached)) return cached;
            if (!_measuringWidth.Add(element)) return 0;
            double width = 0;
            try
            {
            if (IsRendered(element))
            {
                Dictionary<string, string> style = ComputedStyle(element);
                double available = ParentContentWidth(element);
                double fontSize = TryPx(style["font-size"], 16, out double f) ? f : 16;
                string display = style["display"];
                bool borderBox = style["box-sizing"] == "border-box";
                if (element.TagName == "html" || element.TagName == "body" && element.Parent?.TagName == "html")
                {
                    width = element.TagName == "html" ? ViewportWidth : ViewportWidth - Length(element, "margin-left", ViewportWidth) - Length(element, "margin-right", ViewportWidth);
                }
                else if (TryLength(style["width"], available, fontSize, out double explicitWidth, ViewportWidth, ViewportHeight))
                {
                    width = borderBox ? explicitWidth : explicitWidth + HorizontalExtras(element, available);
                }
                else if (element.TagName is "img" or "video" or "canvas" or "iframe")
                {
                    width = double.TryParse(element.GetAttribute("width"), NumberStyles.Float, CultureInfo.InvariantCulture, out double attr) ? attr
                        : element.TagName == "iframe" ? 300 : element.TagName == "canvas" ? 300 : 0;
                    width += HorizontalExtras(element, available);
                }
                else if (IsBlockLevel(display))
                {
                    width = available - Length(element, "margin-left", available) - Length(element, "margin-right", available);
                }
                else
                {
                    // Inline content: about half the font size per character, plus the element's own padding
                    width = Math.Min(available, InlineTextWidth(element, fontSize) + HorizontalExtras(element, available));
                    if (element.TagName is "input" or "select" or "textarea" && width < 150) width = element.TagName == "textarea" ? 180 : 150;
                    if (element.TagName == "button" && width < 24) width = 24;
                }
                if (TryLength(style["max-width"], available, fontSize, out double max, ViewportWidth, ViewportHeight)) width = Math.Min(width, max + (borderBox ? 0 : HorizontalExtras(element, available)));
                if (TryLength(style["min-width"], available, fontSize, out double min, ViewportWidth, ViewportHeight)) width = Math.Max(width, min + (borderBox ? 0 : HorizontalExtras(element, available)));
                width = Math.Max(0, Math.Round(width));
            }
            }
            finally
            {
                _measuringWidth.Remove(element);
            }
            _widths[element] = width;
            return width;
        }

        private double InlineTextWidth(DomNode element, double fontSize)
        {
            double width = 0;
            foreach (DomNode child in element.Children)
            {
                if (child.IsText) width += CollapsedLength(child.Text) * fontSize * 0.5;
                else if (child.IsElement && IsRendered(child)) width += BorderBoxWidth(child);
            }
            return width;
        }

        private static int CollapsedLength(string text)
        {
            int length = 0;
            bool space = false;
            foreach (char c in text ?? string.Empty)
            {
                if (char.IsWhiteSpace(c)) { if (!space) length++; space = true; }
                else { length++; space = false; }
            }
            return length;
        }

        // offsetHeight
        public double BorderBoxHeight(DomNode element)
        {
            EnsureCascade();
            if (_heights.TryGetValue(element, out double cached)) return cached;
            if (!_measuringHeight.Add(element)) return 0;
            double height = 0;
            try
            {
            if (IsRendered(element))
            {
                Dictionary<string, string> style = ComputedStyle(element);
                double fontSize = TryPx(style["font-size"], 16, out double f) ? f : 16;
                double lineHeight = TryLength(style["line-height"], fontSize, fontSize, out double lh) && lh > 0
                    ? (Regex.IsMatch(style["line-height"].Trim(), @"^[\d.]+$") ? lh * fontSize : lh)
                    : fontSize * 1.2;
                double parentWidth = ParentContentWidth(element);
                bool borderBox = style["box-sizing"] == "border-box";
                if (element.TagName == "html")
                {
                    height = Math.Max(ViewportHeight, ChildrenHeight(element, lineHeight));
                }
                else if (TryLength(style["height"], ViewportHeight, fontSize, out double explicitHeight, ViewportWidth, ViewportHeight) && !style["height"].EndsWith("%", StringComparison.Ordinal))
                {
                    height = borderBox ? explicitHeight : explicitHeight + VerticalExtras(element, parentWidth);
                }
                else if (element.TagName is "img" or "video" or "canvas" or "iframe")
                {
                    height = double.TryParse(element.GetAttribute("height"), NumberStyles.Float, CultureInfo.InvariantCulture, out double attr) ? attr
                        : element.TagName == "iframe" || element.TagName == "canvas" ? 150 : 0;
                    height += VerticalExtras(element, parentWidth);
                }
                else if (element.TagName is "input" or "select" or "button" or "textarea")
                {
                    height = element.TagName == "textarea" ? lineHeight * 2 + 6 : Math.Max(lineHeight, InlineHeight(element, lineHeight)) + 6;
                }
                else
                {
                    height = ChildrenHeight(element, lineHeight) + VerticalExtras(element, parentWidth);
                }
                if (TryLength(style["min-height"], ViewportHeight, fontSize, out double min, ViewportWidth, ViewportHeight) && !style["min-height"].EndsWith("%", StringComparison.Ordinal)) height = Math.Max(height, min);
                if (TryLength(style["max-height"], ViewportHeight, fontSize, out double max, ViewportWidth, ViewportHeight) && !style["max-height"].EndsWith("%", StringComparison.Ordinal)) height = Math.Min(height, max);
                height = Math.Max(0, Math.Round(height));
            }
            }
            finally
            {
                _measuringHeight.Remove(element);
            }
            _heights[element] = height;
            return height;
        }

        private double InlineHeight(DomNode element, double lineHeight)
        {
            double width = InlineTextWidth(element, TryPx(ComputedStyle(element)["font-size"], 16, out double f) ? f : 16);
            if (width <= 0) return 0;
            double available = Math.Max(1, ContentWidth(element));
            return Math.Ceiling(width / available) * lineHeight;
        }

        // Block children stack; runs of text and inline children make lines
        private double ChildrenHeight(DomNode element, double lineHeight)
        {
            double available = Math.Max(1, ContentWidth(element));
            string display = ComputedStyle(element)["display"];
            bool row = display is "flex" or "inline-flex" && !ComputedStyle(element)["flex-direction"].StartsWith("column", StringComparison.Ordinal);
            double total = 0, inlineRun = 0, rowMax = 0;
            foreach (DomNode child in element.Children)
            {
                if (child.IsText)
                {
                    if (!string.IsNullOrWhiteSpace(child.Text)) inlineRun += CollapsedLength(child.Text) * (lineHeight / 1.2) * 0.5;
                    continue;
                }
                if (!child.IsElement || !IsRendered(child)) continue;
                string childDisplay = ComputedStyle(child)["display"];
                string position = ComputedStyle(child)["position"];
                if (position is "absolute" or "fixed") continue;
                if (row)
                {
                    rowMax = Math.Max(rowMax, BorderBoxHeight(child));
                }
                else if (IsBlockLevel(childDisplay))
                {
                    if (inlineRun > 0) { total += Math.Ceiling(inlineRun / available) * lineHeight; inlineRun = 0; }
                    total += BorderBoxHeight(child) + Length(child, "margin-top", available) + Length(child, "margin-bottom", available);
                }
                else
                {
                    inlineRun += BorderBoxWidth(child);
                    if (BorderBoxHeight(child) > lineHeight * 1.5) { total += BorderBoxHeight(child); inlineRun = 0; }
                }
            }
            if (inlineRun > 0) total += Math.Ceiling(inlineRun / available) * lineHeight;
            return total + rowMax;
        }

        // Position relative to the viewport (the page isn't scrolled from a script's point of view)
        public (double X, double Y) BoxPosition(DomNode element)
        {
            if (!IsRendered(element) || element.TagName == "html") return (0, 0);
            DomNode parent = element.Parent;
            if (parent == null || !parent.IsElement) return (0, 0);
            var (px, py) = BoxPosition(parent);
            double basis = ParentContentWidth(element);
            double x = px + Length(parent, "padding-left", basis) + Length(parent, "border-left-width", basis) + Length(element, "margin-left", basis);
            double y = py + Length(parent, "padding-top", basis) + Length(parent, "border-top-width", basis) + Length(element, "margin-top", basis);
            if (element.TagName == "body") return (Length(element, "margin-left", ViewportWidth), Length(element, "margin-top", ViewportWidth));

            string position = ComputedStyle(element)["position"];
            if (position == "fixed") return (Length(element, "left", ViewportWidth), Length(element, "top", ViewportHeight));
            bool row = ComputedStyle(parent)["display"] is "flex" or "inline-flex" && !ComputedStyle(parent)["flex-direction"].StartsWith("column", StringComparison.Ordinal);
            double inlineX = 0;
            foreach (DomNode sibling in parent.Children)
            {
                if (ReferenceEquals(sibling, element)) break;
                if (!sibling.IsElement || !IsRendered(sibling)) continue;
                if (ComputedStyle(sibling)["position"] is "absolute" or "fixed") continue;
                if (row) x += BorderBoxWidth(sibling);
                else if (IsBlockLevel(ComputedStyle(sibling)["display"])) { y += BorderBoxHeight(sibling) + Length(sibling, "margin-top", basis) + Length(sibling, "margin-bottom", basis); inlineX = 0; }
                else inlineX += BorderBoxWidth(sibling);
            }
            if (!row && !IsBlockLevel(ComputedStyle(element)["display"])) x += Math.Min(inlineX, Math.Max(0, basis - BorderBoxWidth(element)));
            if (position == "relative")
            {
                x += Length(element, "left", basis);
                y += Length(element, "top", ViewportHeight);
            }
            return (Math.Round(x), Math.Round(y));
        }

        // ================================================================== JS natives (added to CreateNativeApi)

        private void AddStyleNatives(JsObject api)
        {
            void Fn(string name, int length, NativeCall body) => api.Set(name, _engine.CreateFunction(name, body, length));
            DomNode Node(JsValue[] a, int i) => i < a.Length ? NodeOf(a[i]) : null;
            int Int(JsValue[] a, int i) => i < a.Length && !a[i].IsUndefined ? (int)TypeConverter.ToNumber(_realm, a[i]) : 0;
            string Text(JsValue[] a, int i) => i < a.Length && !a[i].IsUndefined ? ToStr(a[i]) : string.Empty;

            Fn("sheetOwners", 0, (t, a) => WrapAll(StyleSheetOwners()));
            Fn("sheetRules", 1, (t, a) => Node(a, 0) is DomNode owner ? _engine.CreateArray(SheetRules(owner).Select(r => (JsValue)r)) : _engine.CreateArray());
            Fn("insertRule", 3, (t, a) => Node(a, 0) is DomNode owner ? InsertRule(owner, Text(a, 1), Int(a, 2)) : 0);
            Fn("deleteRule", 2, (t, a) => { if (Node(a, 0) is DomNode owner) DeleteRule(owner, Int(a, 1)); return JsValue.Undefined; });
            Fn("replaceRule", 3, (t, a) => { if (Node(a, 0) is DomNode owner) ReplaceRule(owner, Int(a, 1), Text(a, 2)); return JsValue.Undefined; });
            Fn("replaceSheet", 2, (t, a) => { if (Node(a, 0) is DomNode owner) ReplaceSheet(owner, Text(a, 1)); return JsValue.Undefined; });
            Fn("splitRules", 1, (t, a) => _engine.CreateArray(SplitRules(Text(a, 0)).Select(r => (JsValue)r)));
            Fn("computedStyle", 1, (t, a) =>
            {
                DomNode element = Node(a, 0);
                JsObject result = _engine.CreateObject();
                if (element == null || !element.IsElement) return result;
                foreach (var pair in ComputedStyle(element).OrderBy(p => p.Key, StringComparer.Ordinal)) result.Set(pair.Key, pair.Value);
                return result;
            });
            Fn("isRendered", 1, (t, a) => Node(a, 0) is DomNode element && IsRendered(element));
            Fn("box", 1, (t, a) =>
            {
                DomNode element = Node(a, 0);
                if (element == null || !element.IsElement || !IsRendered(element)) return _engine.CreateArray(new JsValue[] { 0, 0, 0, 0 });
                var (x, y) = BoxPosition(element);
                return _engine.CreateArray(new JsValue[] { x, y, BorderBoxWidth(element), BorderBoxHeight(element) });
            });
        }
    }
}
