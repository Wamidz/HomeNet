using System;
using System.Collections.Generic;

namespace HomeNet.Parsing
{
    // Turns the token stream into a DomNode tree, repairing the most common kinds of broken HTML
    // the way browsers do: unclosed <p>, <li>, <td>, <tr>, <option>, stray end tags, missing </head>.
    public static class HtmlTreeBuilder
    {
        private const int MaxDepth = 400;

        private static readonly HashSet<string> VoidElements = new HashSet<string>
        {
            "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr"
        };

        // Opening one of these closes an open <p>
        private static readonly HashSet<string> ClosesParagraph = new HashSet<string>
        {
            "address", "article", "aside", "blockquote", "center", "details", "dialog", "dir", "div", "dl", "fieldset",
            "figcaption", "figure", "footer", "form", "h1", "h2", "h3", "h4", "h5", "h6", "header", "hgroup", "hr",
            "li", "main", "menu", "nav", "ol", "p", "pre", "section", "summary", "table", "ul", "dd", "dt"
        };

        private static readonly HashSet<string> HeadElements = new HashSet<string>
        {
            "title", "meta", "link", "style", "script", "base", "noscript", "template"
        };

        private static readonly HashSet<string> Headings = new HashSet<string> { "h1", "h2", "h3", "h4", "h5", "h6" };
        private static readonly HashSet<string> TableStructure = new HashSet<string> { "tr", "td", "th", "thead", "tbody", "tfoot", "caption", "colgroup" };

        private static readonly HashSet<string> ParagraphScopeStop = new HashSet<string> { "button", "table", "td", "th", "caption", "html", "template" };
        private static readonly HashSet<string> ListItemStop = new HashSet<string> { "ul", "ol", "menu", "table", "td", "th", "html" };
        private static readonly HashSet<string> DefinitionStop = new HashSet<string> { "dl", "table", "td", "th", "html" };
        private static readonly HashSet<string> RowStop = new HashSet<string> { "table", "thead", "tbody", "tfoot", "html" };
        private static readonly HashSet<string> CellStop = new HashSet<string> { "tr", "table", "html" };
        private static readonly HashSet<string> SectionStop = new HashSet<string> { "table", "html" };
        private static readonly HashSet<string> DefaultEndTagStop = new HashSet<string> { "table", "td", "th", "caption", "template", "html" };
        private static readonly HashSet<string> NoStop = new HashSet<string>();

        public static DomNode Parse(string html)
        {
            DomNode document = DomNode.CreateDocument();
            var stack = new List<DomNode> { document };
            var tokens = new HtmlTokenizer().Tokenize(html);

            foreach (HtmlToken token in tokens)
            {
                switch (token.Type)
                {
                    case HtmlTokenType.Text:
                        stack[stack.Count - 1].AppendChild(DomNode.CreateText(token.Text));
                        break;

                    case HtmlTokenType.StartTag:
                        HandleStartTag(token, stack);
                        break;

                    case HtmlTokenType.EndTag:
                        HandleEndTag(token, stack);
                        break;
                }
            }

            return document;
        }

        private static void HandleStartTag(HtmlToken token, List<DomNode> stack)
        {
            string name = token.Name;

            // A second <html>/<body>/<head> only contributes its attributes
            if (name == "html" || name == "body" || name == "head")
            {
                DomNode existing = FindOpen(stack, name);
                if (existing != null)
                {
                    foreach (var attr in token.Attributes)
                    {
                        if (!existing.Attributes.ContainsKey(attr.Key)) existing.Attributes[attr.Key] = attr.Value;
                    }
                    return;
                }
            }

            // Content tags while <head> is still open mean the author forgot </head>
            if (!HeadElements.Contains(name) && name != "head")
            {
                PopToNearest(stack, "head", NoStop);
            }

            ImplicitlyClose(stack, name);

            DomNode element = DomNode.CreateElement(name);
            foreach (var attr in token.Attributes)
            {
                element.Attributes[attr.Key] = attr.Value;
            }

            stack[stack.Count - 1].AppendChild(element);

            bool isVoid = VoidElements.Contains(name) || token.SelfClosing;
            if (!isVoid && stack.Count < MaxDepth)
            {
                stack.Add(element);
            }
        }

        private static void HandleEndTag(HtmlToken token, List<DomNode> stack)
        {
            string name = token.Name;

            // </br> is treated as <br> by every browser
            if (name == "br")
            {
                stack[stack.Count - 1].AppendChild(DomNode.CreateElement("br"));
                return;
            }

            // </body> and </html> are ignored so trailing content still renders inside <body>
            if (name == "body" || name == "html")
            {
                return;
            }

            HashSet<string> stopAt;
            if (name == "table") stopAt = NoStop;
            else if (TableStructure.Contains(name)) stopAt = SectionStop;
            else if (Headings.Contains(name))
            {
                // </h3> closes any open heading, even if the opening tag was a different level
                for (int i = stack.Count - 1; i > 0; i--)
                {
                    if (Headings.Contains(stack[i].TagName))
                    {
                        stack.RemoveRange(i, stack.Count - i);
                        return;
                    }
                    if (DefaultEndTagStop.Contains(stack[i].TagName)) return;
                }
                return;
            }
            else stopAt = DefaultEndTagStop;

            PopToNearest(stack, name, stopAt);
        }

        private static void ImplicitlyClose(List<DomNode> stack, string name)
        {
            if (ClosesParagraph.Contains(name))
            {
                PopToNearest(stack, "p", ParagraphScopeStop);
            }

            switch (name)
            {
                case "li":
                    PopToNearest(stack, "li", ListItemStop);
                    break;

                case "dt":
                case "dd":
                    PopToNearestOf(stack, new[] { "dt", "dd" }, DefinitionStop);
                    break;

                case "option":
                    if (stack[stack.Count - 1].TagName == "option") stack.RemoveAt(stack.Count - 1);
                    break;

                case "optgroup":
                    if (stack[stack.Count - 1].TagName == "option") stack.RemoveAt(stack.Count - 1);
                    if (stack[stack.Count - 1].TagName == "optgroup") stack.RemoveAt(stack.Count - 1);
                    break;

                case "tr":
                    PopToNearest(stack, "tr", RowStop);
                    break;

                case "td":
                case "th":
                    PopToNearestOf(stack, new[] { "td", "th" }, CellStop);
                    break;

                case "thead":
                case "tbody":
                case "tfoot":
                    PopToNearestOf(stack, new[] { "thead", "tbody", "tfoot" }, SectionStop);
                    break;

                case "a":
                    // Links can't nest; a new <a> closes the previous one
                    PopToNearest(stack, "a", DefaultEndTagStop);
                    break;
            }

            if (Headings.Contains(name) && Headings.Contains(stack[stack.Count - 1].TagName))
            {
                stack.RemoveAt(stack.Count - 1);
            }
        }

        private static DomNode FindOpen(List<DomNode> stack, string name)
        {
            for (int i = stack.Count - 1; i > 0; i--)
            {
                if (stack[i].TagName == name) return stack[i];
            }
            return null;
        }

        private static bool PopToNearest(List<DomNode> stack, string target, HashSet<string> stopAt)
        {
            for (int i = stack.Count - 1; i > 0; i--)
            {
                string tag = stack[i].TagName;
                if (tag == target)
                {
                    stack.RemoveRange(i, stack.Count - i);
                    return true;
                }
                if (stopAt.Contains(tag)) return false;
            }
            return false;
        }

        private static bool PopToNearestOf(List<DomNode> stack, string[] targets, HashSet<string> stopAt)
        {
            for (int i = stack.Count - 1; i > 0; i--)
            {
                string tag = stack[i].TagName;
                if (Array.IndexOf(targets, tag) >= 0)
                {
                    stack.RemoveRange(i, stack.Count - i);
                    return true;
                }
                if (stopAt.Contains(tag)) return false;
            }
            return false;
        }
    }
}
