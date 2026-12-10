using System;
using System.Collections.Generic;
using System.Text;

namespace HomeNet.Parsing
{
    // Turns DomNodes back into HTML (innerHTML / outerHTML getters), following the HTML fragment serialization rules:
    // text is escaped, attribute values are double-quoted, void elements get no end tag, and the contents of
    // script / style stay raw.
    public static class DomSerializer
    {
        private static readonly HashSet<string> VoidElements = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr"
        };

        private static readonly HashSet<string> RawTextElements = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "script", "style", "xmp", "iframe", "noembed", "noframes", "plaintext"
        };

        public static string SerializeChildren(DomNode node)
        {
            var sb = new StringBuilder();
            DomNode source = node.TemplateContent ?? node;
            foreach (DomNode child in source.Children) Write(child, sb, node);
            return sb.ToString();
        }

        public static string Serialize(DomNode node)
        {
            var sb = new StringBuilder();
            Write(node, sb, node.Parent);
            return sb.ToString();
        }

        // Iterative, so a very deep tree can't overflow the stack: each frame is a node to open or a tag to close.
        private static void Write(DomNode root, StringBuilder sb, DomNode rootParent)
        {
            var stack = new Stack<(DomNode Node, bool Close, DomNode Parent)>();
            stack.Push((root, false, rootParent));
            while (stack.Count > 0)
            {
                var (node, close, parent) = stack.Pop();
                if (close)
                {
                    sb.Append("</").Append(node.TagName).Append('>');
                    continue;
                }

                switch (node.NodeType)
                {
                    case DomNodeType.Text:
                        if (parent != null && parent.IsElement && RawTextElements.Contains(parent.TagName)) sb.Append(node.Text);
                        else EscapeText(node.Text, sb);
                        break;

                    case DomNodeType.Comment:
                        sb.Append("<!--").Append(node.Text).Append("-->");
                        break;

                    case DomNodeType.Document:
                    case DomNodeType.DocumentFragment:
                        for (int i = node.Children.Count - 1; i >= 0; i--) stack.Push((node.Children[i], false, node));
                        break;

                    case DomNodeType.Element:
                        sb.Append('<').Append(node.TagName);
                        foreach (var attribute in node.Attributes)
                        {
                            sb.Append(' ').Append(attribute.Key).Append("=\"");
                            EscapeAttribute(attribute.Value, sb);
                            sb.Append('"');
                        }
                        sb.Append('>');
                        if (node.Namespace == null && VoidElements.Contains(node.TagName)) break;

                        stack.Push((node, true, parent));
                        IList<DomNode> children = (node.TemplateContent ?? node).Children;
                        for (int i = children.Count - 1; i >= 0; i--) stack.Push((children[i], false, node));
                        break;
                }
            }
        }

        private static void EscapeText(string text, StringBuilder sb)
        {
            foreach (char c in text)
            {
                switch (c)
                {
                    case '&': sb.Append("&amp;"); break;
                    case '<': sb.Append("&lt;"); break;
                    case '>': sb.Append("&gt;"); break;
                    case ' ': sb.Append("&nbsp;"); break;
                    default: sb.Append(c); break;
                }
            }
        }

        private static void EscapeAttribute(string text, StringBuilder sb)
        {
            foreach (char c in text ?? string.Empty)
            {
                switch (c)
                {
                    case '&': sb.Append("&amp;"); break;
                    case '"': sb.Append("&quot;"); break;
                    case ' ': sb.Append("&nbsp;"); break;
                    default: sb.Append(c); break;
                }
            }
        }
    }
}
