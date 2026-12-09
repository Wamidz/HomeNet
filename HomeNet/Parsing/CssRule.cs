using System;
using System.Collections.Generic;

namespace HomeNet.Parsing
{
    // One selector with its declarations. A rule like "h1, h2 { ... }" is split into one CssRule per selector.
    public class CssRule
    {
        public string Selector { get; set; }
        public CssSelector ParsedSelector { get; set; }

        // Position in the page's combined stylesheet; later rules win ties. Set by CssRuleIndex.
        public int Order { get; set; }

        public Dictionary<string, string> Properties { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> ImportantProperties { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public int Specificity => ParsedSelector?.Specificity ?? 0;

        // @media conditions around this rule (and the media="" of its <style>/<link>); all must match. Null = always.
        // Kept instead of evaluated at parse time, so the page can be laid out again when the window is resized.
        public List<string> MediaQueries { get; set; }

        public bool MatchesMedia(double viewportWidth, double viewportHeight)
        {
            if (MediaQueries == null) return true;
            foreach (string query in MediaQueries)
            {
                if (!CssParser.EvaluateMediaQuery(query, viewportWidth, viewportHeight)) return false;
            }
            return true;
        }

        public void SetProperty(string name, string value, bool important)
        {
            // Inside one rule, a normal declaration can't override an earlier !important one
            if (!important && ImportantProperties.Contains(name)) return;

            Properties[name] = value;
            if (important) ImportantProperties.Add(name);
        }
    }
}
