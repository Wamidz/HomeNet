using System;
using System.Collections.Generic;
using System.Text;

namespace HomeNet.Parsing
{
    public enum DomNodeType
    {
        Document,
        Element,
        Text,
        Comment,            // only created by scripts (the tokenizer drops comments)
        DocumentFragment    // only created by scripts; never part of a tree
    }

    // A single node of the parsed HTML tree. Elements have a lower-case TagName, text nodes carry decoded Text.
    //
    // Since milestone 5 the same class is the live DOM that page scripts change. The page's script thread owns its
    // own copy of the tree; the UI renders snapshots of it (see Snapshot) whose nodes point back at the live node
    // they were copied from (ScriptNode), so a click on rendered content can be dispatched to the right element.
    public class DomNode
    {
        public const string SvgNamespace = "http://www.w3.org/2000/svg";
        public const string HtmlNamespace = "http://www.w3.org/1999/xhtml";

        public DomNodeType NodeType { get; }
        public string TagName { get; }
        public string Text { get; set; }
        public Dictionary<string, string> Attributes { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public List<DomNode> Children { get; } = new List<DomNode>();
        public DomNode Parent { get; private set; }

        // null for HTML elements; SvgNamespace for <svg> and everything inside it
        public string Namespace { get; set; }

        // ---- live DOM state (milestone 5) ----------------------------------------------------------------------

        // The current value of a form control when it differs from its markup: typed by the user or set by a script.
        // null means "what the attributes / content say" (value="", checked, selected, textarea text).
        public string FormValue { get; set; }
        public bool? FormChecked { get; set; }
        public bool? FormSelected { get; set; }

        // Goes up each time a script assigns FormValue, so the UI can tell a script's value from the user's typing
        public int FormValueSerial { get; set; }

        // On a rendered snapshot node: the live node it was copied from (null on the script thread's own tree)
        public DomNode ScriptNode { get; set; }

        // The script thread's JavaScript wrapper object for this node, and other per-node script state
        public object ScriptWrapper { get; set; }
        public object ScriptData { get; set; }

        // A <style> sheet a script changed through the CSSOM (insertRule, deleteRule): its rules as text, and the
        // element's text when that happened. If the text changes afterwards, the text wins again, as in browsers.
        public string SheetText { get; set; }
        public string SheetBaseText { get; set; }

        // The CSS this <style> element contributes to the page
        public string EffectiveSheetText
        {
            get
            {
                string text = GetTextContent();
                return SheetText != null && text == SheetBaseText ? SheetText : text;
            }
        }

        // <script> elements that have already run (or must never run, like those inserted with innerHTML)
        public bool ScriptStarted { get; set; }

        // <template>: the fragment holding its contents (scripts move the parsed children here on first access)
        public DomNode TemplateContent { get; set; }

        // The document a script created this node for, when it isn't (yet) in a tree
        public DomNode OwnerDocument { get; set; }

        private DomNode(DomNodeType type, string tagName, string text)
        {
            NodeType = type;
            TagName = tagName ?? string.Empty;
            Text = text ?? string.Empty;
        }

        public static DomNode CreateDocument() => new DomNode(DomNodeType.Document, "#document", null);
        public static DomNode CreateElement(string tagName) => new DomNode(DomNodeType.Element, tagName.ToLowerInvariant(), null);
        public static DomNode CreateText(string text) => new DomNode(DomNodeType.Text, "#text", text);
        public static DomNode CreateComment(string text) => new DomNode(DomNodeType.Comment, "#comment", text);
        public static DomNode CreateDocumentFragment() => new DomNode(DomNodeType.DocumentFragment, "#document-fragment", null);

        // SVG tag names are case-sensitive (linearGradient, foreignObject), so they keep the case they were given
        public static DomNode CreateElementNS(string namespaceUri, string tagName)
        {
            bool svg = namespaceUri == SvgNamespace;
            var node = new DomNode(DomNodeType.Element, svg ? tagName : tagName.ToLowerInvariant(), null);
            if (svg) node.Namespace = SvgNamespace;
            return node;
        }

        public bool IsElement => NodeType == DomNodeType.Element;
        public bool IsText => NodeType == DomNodeType.Text;
        public bool IsComment => NodeType == DomNodeType.Comment;
        public bool IsDocument => NodeType == DomNodeType.Document;
        public bool IsFragment => NodeType == DomNodeType.DocumentFragment;

        // Parser use only: merges adjacent text nodes so whitespace handling sees one continuous string.
        // Scripts insert with InsertChild, which never merges (a script keeps its own text nodes).
        public void AppendChild(DomNode child)
        {
            if (child.IsText && Children.Count > 0 && Children[Children.Count - 1].IsText)
            {
                Children[Children.Count - 1].Text += child.Text;
                return;
            }

            // Everything inside <svg> is SVG (except what sits in a <foreignObject>)
            if (child.IsElement && child.Namespace == null &&
                (child.TagName == "svg" || (Namespace == SvgNamespace && !TagName.Equals("foreignObject", StringComparison.OrdinalIgnoreCase))))
            {
                child.Namespace = SvgNamespace;
            }

            child.Parent = this;
            Children.Add(child);
        }

        // Inserts child at index. The caller has already removed child from any previous parent.
        public void InsertChild(int index, DomNode child)
        {
            if (index < 0 || index > Children.Count) index = Children.Count;
            child.Parent = this;
            Children.Insert(index, child);
        }

        public bool RemoveChild(DomNode child)
        {
            int index = Children.IndexOf(child);
            if (index < 0) return false;
            Children.RemoveAt(index);
            child.Parent = null;
            return true;
        }

        public int IndexInParent => Parent == null ? -1 : Parent.Children.IndexOf(this);

        public DomNode NextSibling
        {
            get
            {
                if (Parent == null) return null;
                int index = Parent.Children.IndexOf(this);
                return index >= 0 && index + 1 < Parent.Children.Count ? Parent.Children[index + 1] : null;
            }
        }

        public DomNode PreviousSibling
        {
            get
            {
                if (Parent == null) return null;
                int index = Parent.Children.IndexOf(this);
                return index > 0 ? Parent.Children[index - 1] : null;
            }
        }

        // The top of the tree this node is in (the document for nodes on the page)
        public DomNode Root
        {
            get
            {
                DomNode node = this;
                while (node.Parent != null) node = node.Parent;
                return node;
            }
        }

        public bool IsInclusiveAncestorOf(DomNode other)
        {
            for (DomNode node = other; node != null; node = node.Parent)
            {
                if (ReferenceEquals(node, this)) return true;
            }
            return false;
        }

        public string GetAttribute(string name)
        {
            return Attributes.TryGetValue(name, out string value) ? value : string.Empty;
        }

        public bool HasAttribute(string name) => Attributes.ContainsKey(name);

        public void SetAttribute(string name, string value)
        {
            Attributes[name] = value ?? string.Empty;
            if (name.Equals("class", StringComparison.OrdinalIgnoreCase)) _classList = null;
        }

        public bool RemoveAttribute(string name)
        {
            if (!Attributes.Remove(name)) return false;
            if (name.Equals("class", StringComparison.OrdinalIgnoreCase)) _classList = null;
            return true;
        }

        private HashSet<string> _classList;

        // Lower-cased class names, computed once (selector matching asks for them a lot)
        public HashSet<string> ClassList
        {
            get
            {
                if (_classList == null)
                {
                    _classList = new HashSet<string>(StringComparer.Ordinal);
                    foreach (string cls in GetAttribute("class").Split(new[] { ' ', '\t', '\n', '\f', '\r' }, StringSplitOptions.RemoveEmptyEntries))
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

        public DomNode NextElementSibling
        {
            get
            {
                if (Parent == null) return null;
                int index = Parent.Children.IndexOf(this);
                for (int i = index + 1; i < Parent.Children.Count; i++)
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

        // ---- copies ----------------------------------------------------------------------------------------------

        // The node alone: type, name, text, attributes and form state, no children and no script state.
        public DomNode CloneShallow()
        {
            var copy = new DomNode(NodeType, TagName, Text) { Namespace = Namespace };
            foreach (var attribute in Attributes) copy.Attributes[attribute.Key] = attribute.Value;
            copy.FormValue = FormValue;
            copy.FormChecked = FormChecked;
            copy.FormSelected = FormSelected;
            copy.FormValueSerial = FormValueSerial;
            return copy;
        }

        // A deep copy (cloneNode(true)). Iterative, so a very deep tree can't overflow the stack.
        public DomNode CloneDeep() => CopyTree(this, includeComments: true, link: null);

        // The rendered copy of a live tree: comments left out, every copy pointing back at its live node.
        public DomNode Snapshot() => CopyTree(this, includeComments: false, link: (live, copy) =>
        {
            copy.ScriptNode = live;
            copy.SheetText = live.SheetText;
            copy.SheetBaseText = live.SheetBaseText;
        });

        // Gives a page that is already on screen its live script copy: returns the copy for the script thread, and
        // points each node of this (rendered) tree at its live counterpart.
        public DomNode CreateLiveCopy() => CopyTree(this, includeComments: true, link: (original, copy) => original.ScriptNode = copy);

        private static DomNode CopyTree(DomNode source, bool includeComments, Action<DomNode, DomNode> link)
        {
            DomNode rootCopy = source.CloneShallow();
            link?.Invoke(source, rootCopy);
            var stack = new Stack<(DomNode Source, DomNode Copy)>();
            stack.Push((source, rootCopy));
            while (stack.Count > 0)
            {
                var (from, to) = stack.Pop();
                foreach (DomNode child in from.Children)
                {
                    if (!includeComments && child.IsComment) continue;
                    DomNode childCopy = child.CloneShallow();
                    link?.Invoke(child, childCopy);
                    childCopy.Parent = to;
                    to.Children.Add(childCopy);
                    if (child.Children.Count > 0) stack.Push((child, childCopy));
                }
            }
            return rootCopy;
        }

        public override string ToString() => IsText ? $"#text \"{Text}\"" : IsElement ? $"<{TagName}>" : TagName;
    }
}
