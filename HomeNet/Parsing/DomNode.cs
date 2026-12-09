using System;
using System.Collections.Generic;
using System.Text;

namespace HomeNet.Parsing
{
    public enum DomNodeType
    {
        Document,
        Element,
        Text
    }

    // A single node of the parsed HTML tree. Elements have a lower-case TagName, text nodes carry decoded Text.
    public class DomNode
    {
        public DomNodeType NodeType { get; }
        public string TagName { get; }
        public string Text { get; set; }
        public Dictionary<string, string> Attributes { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public List<DomNode> Children { get; } = new List<DomNode>();
        public DomNode Parent { get; private set; }

        private DomNode(DomNodeType type, string tagName, string text)
        {
            NodeType = type;
            TagName = tagName ?? string.Empty;
            Text = text ?? string.Empty;
        }

        public static DomNode CreateDocument() => new DomNode(DomNodeType.Document, "#document", null);
        public static DomNode CreateElement(string tagName) => new DomNode(DomNodeType.Element, tagName.ToLowerInvariant(), null);
        public static DomNode CreateText(string text) => new DomNode(DomNodeType.Text, "#text", text);

        public bool IsElement => NodeType == DomNodeType.Element;
        public bool IsText => NodeType == DomNodeType.Text;

        public void AppendChild(DomNode child)
        {
            // Merge adjacent text nodes so whitespace handling sees one continuous string
            if (child.IsText && Children.Count > 0 && Children[Children.Count - 1].IsText)
            {
                Children[Children.Count - 1].Text += child.Text;
                return;
            }

            child.Parent = this;
            Children.Add(child);
        }

        public string GetAttribute(string name)
        {
            return Attributes.TryGetValue(name, out string value) ? value : string.Empty;
        }

        public bool HasAttribute(string name) => Attributes.ContainsKey(name);

        private HashSet<string> _classList;

        // Lower-cased class names, computed once (selector matching asks for them a lot)
        public HashSet<string> ClassList
        {
            get
            {
                if (_classList == null)
                {
                    _classList = new HashSet<string>(StringComparer.Ordinal);
                    foreach (string cls in GetAttribute("class").Split(new[] { ' ', '\t', '\n', '\f' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        _classList.Add(cls.ToLowerInvariant());
                    }
                }
                return _classList;
            }
        }

        public string Id => GetAttribute("id").Trim().ToLowerInvariant();

        public DomNode PreviousElementSibling
        {
            get
            {
                if (Parent == null) return null;
                int index = Parent.Children.IndexOf(this);
                for (int i = index - 1; i >= 0; i--)
                {
                    if (Parent.Children[i].IsElement) return Parent.Children[i];
                }
                return null;
            }
        }

        // 1-based position among element siblings; with sameType only siblings with the same tag count
        public int ElementPosition(bool sameType, bool fromEnd)
        {
            if (Parent == null) return 1;
            int position = 0;
            int count = Parent.Children.Count;
            for (int k = 0; k < count; k++)
            {
                DomNode sibling = Parent.Children[fromEnd ? count - 1 - k : k];
                if (!sibling.IsElement || (sameType && sibling.TagName != TagName)) continue;
                position++;
                if (ReferenceEquals(sibling, this)) return position;
            }
            return position;
        }

        public bool Is(params string[] tagNames)
        {
            if (!IsElement) return false;
            foreach (string name in tagNames)
            {
                if (TagName == name) return true;
            }
            return false;
        }

        // Depth-first search for the first element with the given tag name (iterative, so deep pages can't overflow the stack)
        public DomNode FindFirst(string tagName)
        {
            var stack = new Stack<DomNode>();
            stack.Push(this);
            while (stack.Count > 0)
            {
                DomNode node = stack.Pop();
                if (node.IsElement && node.TagName == tagName) return node;
                for (int i = node.Children.Count - 1; i >= 0; i--)
                {
                    stack.Push(node.Children[i]);
                }
            }
            return null;
        }

        // All descendants in document order (pre-order), iterative.
        public IEnumerable<DomNode> Descendants()
        {
            var stack = new Stack<DomNode>();
            for (int i = Children.Count - 1; i >= 0; i--) stack.Push(Children[i]);
            while (stack.Count > 0)
            {
                DomNode node = stack.Pop();
                yield return node;
                for (int i = node.Children.Count - 1; i >= 0; i--)
                {
                    stack.Push(node.Children[i]);
                }
            }
        }

        public string GetTextContent()
        {
            var sb = new StringBuilder();
            var stack = new Stack<DomNode>();
            stack.Push(this);
            while (stack.Count > 0)
            {
                DomNode node = stack.Pop();
                if (node.IsText)
                {
                    sb.Append(node.Text);
                    continue;
                }
                for (int i = node.Children.Count - 1; i >= 0; i--)
                {
                    stack.Push(node.Children[i]);
                }
            }
            return sb.ToString();
        }

        public override string ToString() => IsText ? $"#text \"{Text}\"" : $"<{TagName}>";
    }
}
