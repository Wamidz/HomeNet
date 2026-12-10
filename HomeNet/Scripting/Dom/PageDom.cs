using System;
using System.Collections.Generic;
using System.Linq;
using HomeNet.Parsing;
using HomeScript.Runtime;

namespace HomeNet.Scripting.Dom
{
    // What PageDom needs from the page it belongs to (PageScriptHost in the browser, a fake in the tests).
    public interface IPageDomHost
    {
        // The page address and the base for relative URLs (after <base href>)
        string PageUrl { get; }
        string BaseUrl { get; }

        // Downloads and runs the src of a <script> a page inserted, then calls completed(true) on the script thread,
        // or completed(false) if it couldn't be loaded, so the element's load / error event can fire.
        void LoadScript(DomNode element, string src, Action<bool> completed);

        // Downloads the CSS of a <link rel=stylesheet> a page inserted, then calls completed(css) on the script
        // thread, or completed(null) if it couldn't be loaded, so the element's load / error event can fire.
        void LoadStylesheet(DomNode element, string href, Action<string> completed);

        // An <img> (or new Image()) got a src: calls completed(true) or completed(false) later, as its own task on the
        // script thread, so the element's load / error event can fire
        void LoadImage(DomNode element, string url, Action<bool> completed);

        // An error thrown by page code that nobody caught (a listener, a callback, an inserted script)
        void ReportError(Exception error);

        // A message for the page's console: level is "info", "warn" or "error"
        void Log(string level, string message);

        // A form was submitted and no script stopped it: method is "GET" (fields already in the URL) or "POST"
        void SubmitForm(string url, string method, Dictionary<string, string> fields);
    }

    // What the UI needs to show the latest state of the live DOM.
    public sealed class DomRenderUpdate
    {
        // A snapshot of the whole document to render, or null when only the focus moved
        public DomNode Document { get; init; }

        // <style> / <link rel=stylesheet> elements were added, removed or changed: collect the page's CSS again
        public bool StylesChanged { get; init; }

        // A live node a script focused (el.focus()); the UI focuses its control after rendering
        public DomNode Focus { get; init; }

        public string Title { get; init; } = string.Empty;
    }

    // Per-node script state, kept in DomNode.ScriptData
    internal sealed class NodeState
    {
        public CustomElementDefinition Definition;
        public bool Upgraded;
        public bool Constructed;
        public DomCollection ChildNodes;
        public DomCollection Children;
        public DomStringMap Dataset;
    }

    internal sealed class CustomElementDefinition
    {
        public string Name = string.Empty;
        public string Extends;                 // customized built-in: <button is="name">
        public JsObject Prototype;
        public JsFunction Constructor;         // null for document.registerElement (v0) definitions
        public bool Legacy;                    // v0: createdCallback / attachedCallback / detachedCallback
        public HashSet<string> ObservedAttributes = new HashSet<string>(StringComparer.Ordinal);
    }

    // The JavaScript object for one DomNode. Created on first use and cached in DomNode.ScriptWrapper, so the same
    // node always gives the same object (el === el.parentNode.firstChild).
    internal sealed class DomWrapper : JsObject
    {
        private readonly string _className;

        public DomWrapper(JsObject prototype, DomNode node, string className) : base(prototype)
        {
            Node = node;
            _className = className;
        }

        public DomNode Node { get; }

        public override string ClassName => _className;

        public override string InspectOverride
        {
            get
            {
                switch (Node.NodeType)
                {
                    case DomNodeType.Element:
                        string start = DomSerializer.Serialize(Node.CloneShallow());
                        int close = start.LastIndexOf("</", StringComparison.Ordinal);
                        string open = close > 0 ? start.Substring(0, close) : start;
                        return Node.Children.Count > 0 ? open + "…</" + Node.TagName + ">" : start;
                    case DomNodeType.Text:
                        return "#text \"" + (Node.Text.Length > 80 ? Node.Text.Substring(0, 80) + "…" : Node.Text) + "\"";
                    case DomNodeType.Comment:
                        return "<!--" + Node.Text + "-->";
                    case DomNodeType.Document:
                        return "#document";
                    default:
                        return "#document-fragment";
                }
            }
        }
    }

    // The live DOM of one page for its script engine: JavaScript wrappers with the browser's interface hierarchy
    // over the page's DomNode tree, every mutation and query API, custom elements, and the bookkeeping that tells
    // the UI when to render again.
    //
    // Runs on the page's script thread only, like the engine. The UI never reads this tree: it gets snapshots
    // (TakeUpdate) and sends user actions back through the Ui* methods.
    public sealed partial class PageDom
    {
        private readonly JsEngine _engine;
        private readonly Realm _realm;
        private readonly IPageDomHost _host;

        private readonly Dictionary<string, JsObject> _protos = new Dictionary<string, JsObject>(StringComparer.Ordinal);
        private readonly Dictionary<string, NativeFunction> _ctors = new Dictionary<string, NativeFunction>(StringComparer.Ordinal);
        private readonly Dictionary<string, SelectorList> _selectorCache = new Dictionary<string, SelectorList>(StringComparer.Ordinal);
        private readonly Dictionary<string, CustomElementDefinition> _definitions = new Dictionary<string, CustomElementDefinition>(StringComparer.Ordinal);
        private readonly Dictionary<JsObject, CustomElementDefinition> _definitionsByConstructor = new Dictionary<JsObject, CustomElementDefinition>(ReferenceEqualityComparer.Instance);
        private readonly Stack<DomNode> _constructionStack = new Stack<DomNode>();

        private bool _dirty;
        private bool _stylesDirty;
        private bool _focusDirty;
        private DomNode _focusRequest;

        // Set by the DOM prelude: queues MutationObserver records, fires simple events, handles user actions
        private JsFunction _mutationHook;
        private bool _observing;
        private JsFunction _fireHook;
        private JsFunction _uiHook;

        public PageDom(JsEngine engine, DomNode document, IPageDomHost host)
        {
            _engine = engine ?? throw new ArgumentNullException(nameof(engine));
            _realm = engine.Realm;
            _host = host ?? throw new ArgumentNullException(nameof(host));
            Document = document ?? throw new ArgumentNullException(nameof(document));
            HtmlTreeBuilder.EnsureDocumentStructure(Document);
            foreach (DomNode node in Document.Descendants())
            {
                // Scripts that came with the page are run by the page's script pipeline, never again by insertion
                if (node.IsElement && node.TagName == "script") node.ScriptStarted = true;
            }
            DefineInterfaces();
        }

        public DomNode Document { get; }

        // Goes up with every change to any tree; live collections recompute when it moved
        public long Version { get; private set; }

        // The <script> element whose code is running (document.currentScript)
        public DomNode CurrentScript { get; set; }

        // True until DOMContentLoaded: document.write() still adds to the page then
        public bool Loading { get; set; } = true;

        // The focused element (document.activeElement), as the UI reported it or a script set it
        public DomNode ActiveElement { get; private set; }

        public JsValue DocumentObject => Wrap(Document);

        // True when the UI has something new to show
        public bool HasPendingUpdate => _dirty || _focusDirty;

        // Takes everything that changed since the last call. The snapshot is a copy, safe to hand to the UI thread.
        public DomRenderUpdate TakeUpdate()
        {
            var update = new DomRenderUpdate
            {
                Document = _dirty ? Document.Snapshot() : null,
                StylesChanged = _dirty && _stylesDirty,
                Focus = _focusDirty ? _focusRequest : null,
                Title = GetTitle()
            };
            _dirty = false;
            _stylesDirty = false;
            _focusDirty = false;
            _focusRequest = null;
            return update;
        }

        // ================================================================== wrappers

        public JsValue Wrap(DomNode node)
        {
            if (node == null) return JsValue.Null;
            if (node.ScriptWrapper is DomWrapper existing) return existing;
            string name = InterfaceName(node);
            JsObject prototype = _protos.TryGetValue(name, out JsObject p) ? p : _protos["HTMLElement"];
            var wrapper = new DomWrapper(prototype, node, name);
            node.ScriptWrapper = wrapper;
            return wrapper;
        }

        private JsValue WrapAll(IEnumerable<DomNode> nodes) => _engine.CreateArray(nodes.Select(Wrap));

        private DomNode NodeOf(JsValue value) => value.As<DomWrapper>()?.Node;

        private static NodeState State(DomNode node)
        {
            if (node.ScriptData is NodeState state) return state;
            state = new NodeState();
            node.ScriptData = state;
            return state;
        }

        private string InterfaceName(DomNode node)
        {
            switch (node.NodeType)
            {
                case DomNodeType.Document: return "HTMLDocument";
                case DomNodeType.Text: return "Text";
                case DomNodeType.Comment: return "Comment";
                case DomNodeType.DocumentFragment: return "DocumentFragment";
            }

            if (node.Namespace == DomNode.SvgNamespace)
            {
                return node.TagName switch
                {
                    "svg" => "SVGSVGElement",
                    "g" or "path" or "circle" or "rect" or "line" or "polyline" or "polygon" or "ellipse" or "text" or "use" or "image" => "SVGGraphicsElement",
                    _ => "SVGElement"
                };
            }

            return HtmlInterfaceName(node.TagName);
        }

        // ================================================================== errors

        // Throws a DOMException (defined by the DOM prelude) with the given name, e.g. "HierarchyRequestError"
        private JavaScriptException DomError(string name, string message)
        {
            JsValue ctor = _engine.Global.Get("DOMException");
            if (TypeConverter.IsConstructor(ctor))
            {
                return new JavaScriptException(_realm.Construct(ctor, message, name));
            }
            return _realm.TypeError(name + ": " + message);
        }

        private void CallSafely(JsValue fn, JsValue thisValue, params JsValue[] args)
        {
            if (!fn.IsFunction) return;
            try
            {
                _engine.Call(fn, thisValue, args);
            }
            catch (JavaScriptException ex)
            {
                _host.ReportError(ex);
            }
        }

        // ================================================================== tree changes

        public bool IsConnected(DomNode node) => ReferenceEquals(node.Root, Document);

        private void Changed(DomNode target)
        {
            Version++;
            if (!_dirty && IsConnected(target)) _dirty = true;
        }

        // Node.insertBefore with all of its checks; child == null appends. Returns node.
        public DomNode InsertBefore(DomNode parent, DomNode node, DomNode child)
        {
            if (!(parent.IsElement || parent.IsDocument || parent.IsFragment))
            {
                throw DomError("HierarchyRequestError", "This node type does not support this method.");
            }
            if (node.IsDocument) throw DomError("HierarchyRequestError", "Nodes of type '#document' may not be inserted.");
            if (node.IsInclusiveAncestorOf(parent)) throw DomError("HierarchyRequestError", "The new child element contains the parent.");
            if (child != null && !ReferenceEquals(child.Parent, parent))
            {
                throw DomError("NotFoundError", "The node before which the new node is to be inserted is not a child of this node.");
            }
            if (ReferenceEquals(child, node)) child = node.NextSibling;

            List<DomNode> nodes;
            if (node.IsFragment)
            {
                nodes = new List<DomNode>(node.Children);
                foreach (DomNode moved in nodes) node.RemoveChild(moved);
                if (nodes.Count > 0) Version++;
            }
            else
            {
                if (node.Parent != null) Remove(node);
                nodes = new List<DomNode> { node };
            }
            if (nodes.Count == 0) return node;

            int index = child == null ? parent.Children.Count : parent.Children.IndexOf(child);
            DomNode previous = index > 0 ? parent.Children[index - 1] : null;
            DomNode ownerDocument = parent.IsDocument ? parent : OwnerDocumentOf(parent);
            for (int i = 0; i < nodes.Count; i++)
            {
                parent.InsertChild(index + i, nodes[i]);
                nodes[i].OwnerDocument = ownerDocument;
            }

            Changed(parent);
            if (_observing) QueueMutation("childList", parent, nodes, null, previous, child);
            AfterInsert(parent, nodes);
            return node;
        }

        public DomNode AppendChild(DomNode parent, DomNode node) => InsertBefore(parent, node, null);

        public void Remove(DomNode node)
        {
            DomNode parent = node.Parent;
            if (parent == null) return;
            bool connected = IsConnected(parent);
            int index = parent.Children.IndexOf(node);
            DomNode previous = index > 0 ? parent.Children[index - 1] : null;
            DomNode next = index + 1 < parent.Children.Count ? parent.Children[index + 1] : null;

            parent.RemoveChild(node);
            node.OwnerDocument = OwnerDocumentOf(parent);
            Version++;
            if (connected) _dirty = true;
            if (_observing) QueueMutation("childList", parent, null, new List<DomNode> { node }, previous, next);
            if (!connected) return;

            var disconnected = new List<DomNode>();
            foreach (DomNode removed in Inclusive(node))
            {
                if (!removed.IsElement) continue;
                if (removed.TagName == "style" || removed.TagName == "link") _stylesDirty = true;
                if (ReferenceEquals(removed, ActiveElement)) ActiveElement = null;
                if (removed.ScriptData is NodeState { Upgraded: true }) disconnected.Add(removed);
            }
            foreach (DomNode element in disconnected) CustomCallback(element, "disconnectedCallback", "detachedCallback");
        }

        public void RemoveAllChildren(DomNode parent)
        {
            while (parent.Children.Count > 0) Remove(parent.Children[parent.Children.Count - 1]);
        }

        public void ReplaceChildren(DomNode parent, DomNode fragmentOrNode)
        {
            RemoveAllChildren(parent);
            if (fragmentOrNode != null) InsertBefore(parent, fragmentOrNode, null);
        }

        private static IEnumerable<DomNode> Inclusive(DomNode node)
        {
            yield return node;
            foreach (DomNode descendant in node.Descendants()) yield return descendant;
        }

        // Runs what insertion into the document triggers: stylesheet changes, custom element upgrades and
        // connected callbacks, and scripts (which run right away, like in browsers).
        private void AfterInsert(DomNode parent, List<DomNode> nodes)
        {
            if (!IsConnected(parent)) return;

            List<DomNode> scripts = null;
            List<DomNode> customs = null;
            List<DomNode> links = null;
            foreach (DomNode root in nodes)
            {
                foreach (DomNode node in Inclusive(root))
                {
                    if (!node.IsElement) continue;
                    if (node.Namespace == null)
                    {
                        if (node.TagName == "style") _stylesDirty = true;
                        else if (node.TagName == "link") { _stylesDirty = true; (links ??= new List<DomNode>()).Add(node); }
                        else if (node.TagName == "script" && !node.ScriptStarted) (scripts ??= new List<DomNode>()).Add(node);
                    }
                    if (_definitions.Count > 0 && (node.ScriptData is NodeState { Upgraded: true } || DefinitionFor(node) != null))
                    {
                        (customs ??= new List<DomNode>()).Add(node);
                    }
                }
            }

            if (customs != null)
            {
                foreach (DomNode element in customs)
                {
                    TryUpgrade(element);
                    if (element.ScriptData is NodeState { Upgraded: true } && IsConnected(element))
                    {
                        CustomCallback(element, "connectedCallback", "attachedCallback");
                    }
                }
            }

            if (links != null)
            {
                foreach (DomNode link in links) PrepareStylesheetLink(link);
            }

            if (scripts != null)
            {
                foreach (DomNode script in scripts)
                {
                    if (IsConnected(script)) PrepareScript(script);
                }
            }
        }

        private DomNode OwnerDocumentOf(DomNode node)
        {
            DomNode root = node.Root;
            if (root.IsDocument) return root;
            return root.OwnerDocument ?? node.OwnerDocument ?? Document;
        }

        // ================================================================== attributes and text

        public void SetAttribute(DomNode element, string name, string value)
        {
            if (element.Namespace == null) name = name.ToLowerInvariant();
            if (!IsValidAttributeName(name))
            {
                throw DomError("InvalidCharacterError", $"'{name}' is not a valid attribute name.");
            }
            string old = element.Attributes.TryGetValue(name, out string existing) ? existing : null;
            element.SetAttribute(name, value);
            AttributeChanged(element, name, old, value);
        }

        public void RemoveAttribute(DomNode element, string name)
        {
            if (element.Namespace == null) name = name.ToLowerInvariant();
            if (!element.Attributes.TryGetValue(name, out string old)) return;
            element.RemoveAttribute(name);
            AttributeChanged(element, name, old, null);
        }

        private static bool IsValidAttributeName(string name)
        {
            if (name.Length == 0) return false;
            foreach (char c in name)
            {
                if (char.IsWhiteSpace(c) || c == '/' || c == '>' || c == '=' || c == '"' || c == '\'' || c == '<' || c == '\0') return false;
            }
            return true;
        }

        private void AttributeChanged(DomNode element, string name, string old, string value)
        {
            // Writing the value an attribute already has changes nothing on screen (apps do this a lot, often
            // from animation loops); observers still hear about it, like in browsers
            if (!string.Equals(old, value, StringComparison.Ordinal)) Changed(element);
            if ((element.TagName == "link" || element.TagName == "style") && element.Namespace == null && IsConnected(element))
            {
                if (name is "href" or "rel" or "media" or "type" or "disabled") _stylesDirty = true;
                if (element.TagName == "link" && name is "href" or "rel") PrepareStylesheetLink(element);
            }
            if (element.TagName == "img" && element.Namespace == null && name == "src" && value != null) PrepareImage(element);
            if (_observing) QueueMutation("attributes", element, null, null, null, null, name, old);

            if (element.ScriptData is NodeState { Upgraded: true, Definition: { } definition })
            {
                if (definition.Legacy || definition.ObservedAttributes.Contains(name))
                {
                    CallSafely(Wrap(element).AsObject.Get("attributeChangedCallback"), Wrap(element),
                        name, old == null ? JsValue.Null : (JsValue)old, value == null ? JsValue.Null : (JsValue)value);
                }
            }
        }

        // Text and comment data (data, nodeValue, textContent of a text node)
        public void SetData(DomNode node, string value)
        {
            string old = node.Text;
            node.Text = value ?? string.Empty;
            if (!string.Equals(old, node.Text, StringComparison.Ordinal)) Changed(node);
            if (node.Parent != null && node.Parent.TagName == "style" && IsConnected(node)) _stylesDirty = true;
            if (_observing) QueueMutation("characterData", node, null, null, null, null, null, old);
        }

        public void SetTextContent(DomNode node, string value)
        {
            if (node.IsText || node.IsComment)
            {
                SetData(node, value);
                return;
            }
            if (node.IsDocument) return;
            DomNode target = node.TemplateContent ?? node;
            RemoveAllChildren(target);
            if (!string.IsNullOrEmpty(value)) AppendChild(target, NewNode(DomNode.CreateText(value), target));
        }

        // A node made by a script belongs to the document of the node it was made for
        private DomNode NewNode(DomNode node, DomNode context)
        {
            node.OwnerDocument = context == null ? Document : (context.IsDocument ? context : OwnerDocumentOf(context));
            return node;
        }

        // ================================================================== markup

        public void SetInnerHtml(DomNode element, string html)
        {
            DomNode target = element.TagName == "template" && element.IsElement ? GetTemplateContent(element) : element;
            DomNode fragment = ParseFragmentFor(element, html);
            RemoveAllChildren(target);
            InsertBefore(target, fragment, null);
        }

        public void SetOuterHtml(DomNode element, string html)
        {
            DomNode parent = element.Parent;
            if (parent == null) return;
            if (parent.IsDocument) throw DomError("NoModificationAllowedError", "Failed to set the 'outerHTML' property on 'Element': This element's parent is of type '#document'.");
            DomNode fragment = ParseFragmentFor(parent, html);
            InsertBefore(parent, fragment, element);
            Remove(element);
        }

        public void InsertAdjacentHtml(DomNode element, string position, string html)
        {
            DomNode context = position.ToLowerInvariant() is "beforebegin" or "afterend" ? element.Parent : element;
            if (context == null || context.IsDocument)
            {
                throw DomError("NoModificationAllowedError", "The element has no parent.");
            }
            InsertAdjacent(element, position, ParseFragmentFor(context, html));
        }

        // beforebegin / afterbegin / beforeend / afterend
        public DomNode InsertAdjacent(DomNode element, string position, DomNode node)
        {
            switch (position.ToLowerInvariant())
            {
                case "beforebegin":
                    if (element.Parent == null) return null;
                    InsertBefore(element.Parent, node, element);
                    return node;
                case "afterbegin":
                    InsertBefore(element, node, element.Children.Count > 0 ? element.Children[0] : null);
                    return node;
                case "beforeend":
                    InsertBefore(element, node, null);
                    return node;
                case "afterend":
                    if (element.Parent == null) return null;
                    InsertBefore(element.Parent, node, element.NextSibling);
                    return node;
                default:
                    throw DomError("SyntaxError", $"The value provided ('{position}') is not one of 'beforeBegin', 'afterBegin', 'beforeEnd', or 'afterEnd'.");
            }
        }

        // Parsed nodes belong to context's document; scripts in them never run (the HTML spec's rule for innerHTML)
        public DomNode ParseFragmentFor(DomNode context, string html)
        {
            DomNode fragment = HtmlTreeBuilder.ParseFragment(html, context != null && context.Namespace == DomNode.SvgNamespace && context.TagName != "foreignObject");
            DomNode owner = context == null ? Document : (context.IsDocument ? context : OwnerDocumentOf(context));
            fragment.OwnerDocument = owner;
            foreach (DomNode node in fragment.Descendants())
            {
                if (node.IsElement && node.TagName == "script") node.ScriptStarted = true;
            }
            return fragment;
        }

        public DomNode GetTemplateContent(DomNode template)
        {
            if (template.TemplateContent != null) return template.TemplateContent;
            DomNode content = DomNode.CreateDocumentFragment();
            content.OwnerDocument = OwnerDocumentOf(template);
            foreach (DomNode child in template.Children.ToList())
            {
                template.RemoveChild(child);
                content.InsertChild(content.Children.Count, child);
            }
            template.TemplateContent = content;
            Version++;
            return content;
        }

        // cloneNode: copies "already started" for scripts and template contents too
        public DomNode CloneNode(DomNode node, bool deep)
        {
            DomNode copy = node.CloneShallow();
            copy.ScriptStarted = node.ScriptStarted;
            copy.OwnerDocument = node.IsDocument ? null : OwnerDocumentOf(node);
            if (node.TemplateContent != null) copy.TemplateContent = CloneNode(node.TemplateContent, true);
            if (!deep) return copy;

            var stack = new Stack<(DomNode From, DomNode To)>();
            stack.Push((node, copy));
            while (stack.Count > 0)
            {
                var (from, to) = stack.Pop();
                foreach (DomNode child in from.Children)
                {
                    DomNode childCopy = child.CloneShallow();
                    childCopy.ScriptStarted = child.ScriptStarted;
                    if (child.TemplateContent != null) childCopy.TemplateContent = CloneNode(child.TemplateContent, true);
                    to.InsertChild(to.Children.Count, childCopy);
                    if (child.Children.Count > 0) stack.Push((child, childCopy));
                }
            }
            return copy;
        }

        // ================================================================== documents

        public DomNode DocumentElement(DomNode document) => document.Children.FirstOrDefault(c => c.IsElement);

        public DomNode Head(DomNode document) => DocumentElement(document)?.Children.FirstOrDefault(c => c.IsElement && c.TagName == "head");

        public DomNode Body(DomNode document) =>
            DocumentElement(document)?.Children.FirstOrDefault(c => c.IsElement && (c.TagName == "body" || c.TagName == "frameset"));

        public string GetTitle() => GetTitle(Document);

        public string GetTitle(DomNode document)
        {
            DomNode title = document.Descendants().FirstOrDefault(n => n.IsElement && n.TagName == "title" && n.Namespace == null);
            if (title == null) return string.Empty;
            return string.Join(" ", title.GetTextContent().Split(new[] { ' ', '\t', '\n', '\r', '\f' }, StringSplitOptions.RemoveEmptyEntries));
        }

        public void SetTitle(string value) => SetTitle(Document, value);

        public void SetTitle(DomNode document, string value)
        {
            DomNode title = document.Descendants().FirstOrDefault(n => n.IsElement && n.TagName == "title" && n.Namespace == null);
            if (title == null)
            {
                DomNode head = Head(document);
                if (head == null) return;
                title = NewNode(DomNode.CreateElement("title"), document);
                AppendChild(head, title);
            }
            SetTextContent(title, value);
        }

        // A new empty HTML document (document.implementation.createHTMLDocument, DOMParser)
        public DomNode CreateHtmlDocument(string title)
        {
            DomNode document = DomNode.CreateDocument();
            DomNode html = DomNode.CreateElement("html");
            DomNode head = DomNode.CreateElement("head");
            DomNode body = DomNode.CreateElement("body");
            document.InsertChild(0, html);
            html.InsertChild(0, head);
            html.InsertChild(1, body);
            if (title != null)
            {
                DomNode titleElement = DomNode.CreateElement("title");
                titleElement.InsertChild(0, DomNode.CreateText(title));
                head.InsertChild(0, titleElement);
            }
            foreach (DomNode node in document.Descendants()) node.OwnerDocument = document;
            return document;
        }

        // A whole document parsed from markup (DOMParser.parseFromString). Its scripts never run.
        public DomNode ParseDocument(string html)
        {
            DomNode document = HtmlTreeBuilder.Parse(html ?? string.Empty);
            HtmlTreeBuilder.EnsureDocumentStructure(document);
            foreach (DomNode node in document.Descendants())
            {
                if (node.IsElement && node.TagName == "script") node.ScriptStarted = true;
            }
            return document;
        }

        // document.write while the page is loading: the markup goes right after the running script
        public void Write(string html)
        {
            if (!Loading)
            {
                _host.Log("warn", "document.write() after the page has loaded is ignored by HomeNet.");
                return;
            }
            DomNode script = CurrentScript;
            DomNode parent = script?.Parent ?? Body(Document) ?? DocumentElement(Document);
            if (parent == null) return;
            DomNode fragment = HtmlTreeBuilder.ParseFragment(html ?? string.Empty);
            fragment.OwnerDocument = Document;
            InsertBefore(parent, fragment, script != null && ReferenceEquals(script.Parent, parent) ? script.NextSibling : null);
        }

        // ================================================================== selectors

        internal sealed class SelectorList
        {
            public readonly List<(CssSelector Selector, char Scope)> Parts = new List<(CssSelector, char)>();
        }

        private SelectorList ParseSelectors(string text)
        {
            if (_selectorCache.TryGetValue(text, out SelectorList cached)) return cached;
            if (string.IsNullOrWhiteSpace(text))
            {
                throw DomError("SyntaxError", $"'{text}' is not a valid selector.");
            }

            var list = new SelectorList();
            foreach (string raw in SplitSelectorList(text))
            {
                string part = raw.Trim();
                if (part.Length == 0) throw DomError("SyntaxError", $"'{text}' is not a valid selector.");

                // :scope > li, :scope li (relative to the element querySelector was called on)
                char scope = '\0';
                if (part.StartsWith(":scope", StringComparison.OrdinalIgnoreCase))
                {
                    string rest = part.Substring(6).TrimStart();
                    if (rest.Length == 0) { scope = '='; rest = "*"; }
                    else if (rest[0] == '>') { scope = '>'; rest = rest.Substring(1).Trim(); }
                    else if (rest[0] == '+' || rest[0] == '~') continue;
                    else scope = ' ';
                    part = rest;
                }

                // Selectors HomeNet can't evaluate (:hover, ::before, :has()) simply match nothing
                CssSelector selector = CssSelector.Parse(part);
                if (selector != null) list.Parts.Add((selector, scope));
            }

            if (_selectorCache.Count > 500) _selectorCache.Clear();
            _selectorCache[text] = list;
            return list;
        }

        private static IEnumerable<string> SplitSelectorList(string text)
        {
            int depth = 0;
            char quote = '\0';
            int start = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (quote != '\0')
                {
                    if (c == '\\') i++;
                    else if (c == quote) quote = '\0';
                    continue;
                }
                switch (c)
                {
                    case '"':
                    case '\'':
                        quote = c;
                        break;
                    case '\\':
                        i++;
                        break;
                    case '(':
                    case '[':
                        depth++;
                        break;
                    case ')':
                    case ']':
                        depth--;
                        break;
                    case ',':
                        if (depth == 0)
                        {
                            yield return text.Substring(start, i - start);
                            start = i + 1;
                        }
                        break;
                }
            }
            yield return text.Substring(start);
        }

        private static bool Matches(DomNode element, SelectorList list, DomNode scope)
        {
            foreach (var (selector, scopeKind) in list.Parts)
            {
                if (!selector.Matches(element)) continue;
                switch (scopeKind)
                {
                    case '\0': return true;
                    case '=': if (ReferenceEquals(element, scope)) return true; break;
                    case '>': if (scope != null && ReferenceEquals(element.Parent, scope)) return true; break;
                    case ' ': if (scope != null && !ReferenceEquals(element, scope) && scope.IsInclusiveAncestorOf(element)) return true; break;
                }
            }
            return false;
        }

        public bool MatchesSelector(DomNode element, string selectors) => element.IsElement && Matches(element, ParseSelectors(selectors), element);

        public DomNode QuerySelector(DomNode root, string selectors)
        {
            SelectorList list = ParseSelectors(selectors);
            foreach (DomNode node in root.Descendants())
            {
                if (node.IsElement && Matches(node, list, root)) return node;
            }
            return null;
        }

        public List<DomNode> QuerySelectorAll(DomNode root, string selectors)
        {
            SelectorList list = ParseSelectors(selectors);
            var result = new List<DomNode>();
            foreach (DomNode node in root.Descendants())
            {
                if (node.IsElement && Matches(node, list, root)) result.Add(node);
            }
            return result;
        }

        public DomNode Closest(DomNode element, string selectors)
        {
            SelectorList list = ParseSelectors(selectors);
            for (DomNode node = element; node != null && node.IsElement; node = node.Parent)
            {
                if (Matches(node, list, element)) return node;
            }
            return null;
        }

        public DomNode GetElementById(DomNode root, string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            foreach (DomNode node in root.Descendants())
            {
                if (node.IsElement && node.Attributes.TryGetValue("id", out string value) && value == id) return node;
            }
            return null;
        }

        private static List<DomNode> ElementsByTagName(DomNode root, string name)
        {
            var result = new List<DomNode>();
            bool all = name == "*";
            string lower = name.ToLowerInvariant();
            foreach (DomNode node in root.Descendants())
            {
                if (node.IsElement && (all || node.TagName == lower || node.TagName == name)) result.Add(node);
            }
            return result;
        }

        private static List<DomNode> ElementsByClassName(DomNode root, string names)
        {
            string[] wanted = names.Split(new[] { ' ', '\t', '\n', '\r', '\f' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(n => n.ToLowerInvariant()).ToArray();
            var result = new List<DomNode>();
            if (wanted.Length == 0) return result;
            foreach (DomNode node in root.Descendants())
            {
                if (!node.IsElement) continue;
                HashSet<string> classes = node.ClassList;
                if (wanted.All(classes.Contains)) result.Add(node);
            }
            return result;
        }

        // ================================================================== custom elements

        private CustomElementDefinition DefinitionFor(DomNode element)
        {
            if (!element.IsElement || element.Namespace != null || _definitions.Count == 0) return null;
            if (_definitions.TryGetValue(element.TagName, out CustomElementDefinition own) && own.Extends == null) return own;
            if (element.Attributes.TryGetValue("is", out string isName) &&
                _definitions.TryGetValue(isName.ToLowerInvariant(), out CustomElementDefinition customized) &&
                customized.Extends == element.TagName)
            {
                return customized;
            }
            return null;
        }

        // Turns a plain element into its custom element: gives it the class's prototype and runs the constructor
        // (createdCallback for document.registerElement definitions). Errors are reported, not thrown.
        private void TryUpgrade(DomNode element)
        {
            NodeState state = State(element);
            if (state.Upgraded) return;
            CustomElementDefinition definition = state.Definition ?? DefinitionFor(element);
            if (definition == null) return;
            state.Definition = definition;
            state.Upgraded = true;
            var wrapper = (JsObject)Wrap(element).AsObject;

            try
            {
                if (definition.Legacy)
                {
                    wrapper.Prototype = definition.Prototype;
                    CallSafely(wrapper.Get("createdCallback"), wrapper);
                    return;
                }

                _constructionStack.Push(element);
                try
                {
                    definition.Constructor.Construct(Array.Empty<JsValue>(), definition.Constructor);
                }
                finally
                {
                    _constructionStack.Pop();
                }
                wrapper.Prototype ??= definition.Prototype;

                foreach (var attribute in element.Attributes.ToList())
                {
                    if (definition.ObservedAttributes.Contains(attribute.Key))
                    {
                        CallSafely(wrapper.Get("attributeChangedCallback"), wrapper, attribute.Key, JsValue.Null, attribute.Value);
                    }
                }
            }
            catch (JavaScriptException ex)
            {
                _host.ReportError(ex);
            }
        }

        private void CustomCallback(DomNode element, string name, string legacyName)
        {
            if (element.ScriptData is not NodeState { Upgraded: true, Definition: { } definition }) return;
            JsObject wrapper = Wrap(element).AsObject;
            CallSafely(wrapper.Get(definition.Legacy ? legacyName : name), wrapper);
        }

        // new HTMLElement() / Reflect.construct(HTMLButtonElement, [], MyButton): only valid for a defined custom
        // element. During an upgrade it returns the element being upgraded; otherwise it makes a new one.
        private JsValue ConstructElement(string interfaceName, JsObject newTarget)
        {
            if (newTarget == null || !_definitionsByConstructor.TryGetValue(newTarget, out CustomElementDefinition definition))
            {
                throw _realm.TypeError("Illegal constructor");
            }
            JsObject prototype = _realm.PrototypeFromConstructor(newTarget, definition.Prototype);

            if (_constructionStack.Count > 0)
            {
                DomNode upgrading = _constructionStack.Peek();
                NodeState upgradingState = State(upgrading);
                if (ReferenceEquals(upgradingState.Definition, definition) && !upgradingState.Constructed)
                {
                    upgradingState.Constructed = true;
                    var existing = (JsObject)Wrap(upgrading).AsObject;
                    existing.Prototype = prototype;
                    return existing;
                }
            }

            DomNode element = NewNode(DomNode.CreateElement(definition.Extends ?? definition.Name), Document);
            NodeState state = State(element);
            state.Definition = definition;
            state.Upgraded = true;
            state.Constructed = true;
            var wrapper = (JsObject)Wrap(element).AsObject;
            wrapper.Prototype = prototype;
            return wrapper;
        }

        // customElements.define / document.registerElement (from the DOM prelude)
        private void DefineCustomElement(string name, JsValue constructor, JsObject prototype, string extends, JsValue observed, bool legacy)
        {
            name = name.ToLowerInvariant();
            if (_definitions.ContainsKey(name))
            {
                throw DomError("NotSupportedError", $"Failed to execute 'define' on 'CustomElementRegistry': the name \"{name}\" has already been used with this registry");
            }
            var definition = new CustomElementDefinition
            {
                Name = name,
                Extends = string.IsNullOrEmpty(extends) ? null : extends.ToLowerInvariant(),
                Prototype = prototype,
                Constructor = constructor.AsFunction,
                Legacy = legacy
            };
            if (observed.IsObject)
            {
                JsObject list = observed.AsObject;
                double length = TypeConverter.ToNumber(_realm, list.Get("length"));
                for (uint i = 0; i < length && i < 1000; i++)
                {
                    definition.ObservedAttributes.Add(TypeConverter.ToString(_realm, list.GetIndex(i)));
                }
            }
            _definitions[name] = definition;
            if (definition.Constructor != null) _definitionsByConstructor[definition.Constructor] = definition;

            // Elements already in the document are upgraded in document order
            foreach (DomNode element in Document.Descendants().Where(n => n.IsElement && ReferenceEquals(DefinitionFor(n), definition)).ToList())
            {
                if (element.ScriptData is NodeState { Upgraded: true }) continue;
                TryUpgrade(element);
                if (IsConnected(element)) CustomCallback(element, "connectedCallback", "attachedCallback");
            }
        }

        // ================================================================== scripts

        private static readonly HashSet<string> JavaScriptTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "", "text/javascript", "application/javascript", "application/x-javascript", "text/ecmascript",
            "application/ecmascript", "text/x-javascript", "text/jscript", "text/livescript", "text/x-ecmascript"
        };

        public static bool IsClassicScriptType(string type)
        {
            type = type.Trim();
            int semicolon = type.IndexOf(';');
            if (semicolon >= 0) type = type.Substring(0, semicolon).Trim();
            return JavaScriptTypes.Contains(type) || type.StartsWith("text/javascript", StringComparison.OrdinalIgnoreCase);
        }

        private int _insertedScriptCount;

        // A <script> element was connected to the document: inline code runs now, src code once it has loaded
        private void PrepareScript(DomNode script)
        {
            if (script.ScriptStarted) return;
            string type = script.GetAttribute("type");
            if (type.Trim().Equals("module", StringComparison.OrdinalIgnoreCase))
            {
                script.ScriptStarted = true;
                _host.Log("info", "Skipped an inserted <script type=\"module\">: HomeScript doesn't support modules yet.");
                return;
            }
            if (!IsClassicScriptType(type)) return;

            if (script.HasAttribute("src"))
            {
                script.ScriptStarted = true;
                string src = script.GetAttribute("src").Trim();
                if (src.Length == 0)
                {
                    FireEvent(script, "error");
                    return;
                }
                _host.LoadScript(script, src, ok => FireEvent(script, ok ? "load" : "error"));
                return;
            }

            string code = script.GetTextContent();
            if (string.IsNullOrWhiteSpace(code)) return; // a script whose text is added later
            script.ScriptStarted = true;
            RunScriptElement(script, code, "inserted script " + (++_insertedScriptCount));
        }

        // Runs code as the given script element (document.currentScript), reporting its errors
        public void RunScriptElement(DomNode script, string code, string name)
        {
            DomNode previous = CurrentScript;
            CurrentScript = script;
            try
            {
                _engine.Evaluate(code, name);
            }
            catch (Exception ex) when (ex is JavaScriptException || ex is ScriptSyntaxException)
            {
                _host.ReportError(ex);
            }
            finally
            {
                CurrentScript = previous;
            }
        }

        // Fires a plain, non-bubbling Event (load, error) at a node
        public void FireEvent(DomNode node, string type)
        {
            if (_fireHook == null) return;
            CallSafely(_fireHook, JsValue.Undefined, Wrap(node), type);
        }

        // ================================================================== MutationObserver

        private void QueueMutation(string type, DomNode target, List<DomNode> added, List<DomNode> removed,
            DomNode previous, DomNode next, string attributeName = null, string oldValue = null)
        {
            if (_mutationHook == null) return;
            CallSafely(_mutationHook, JsValue.Undefined,
                type, Wrap(target),
                added == null ? _engine.CreateArray() : WrapAll(added),
                removed == null ? _engine.CreateArray() : WrapAll(removed),
                Wrap(previous), Wrap(next),
                attributeName == null ? JsValue.Null : (JsValue)attributeName,
                oldValue == null ? JsValue.Null : (JsValue)oldValue);
        }

        // ================================================================== focus

        public void RequestFocus(DomNode element)
        {
            if (!IsConnected(element)) return;
            _focusRequest = element;
            _focusDirty = true;
        }

        internal void SetActiveElement(DomNode element) => ActiveElement = element;

        // ================================================================== user actions (from the UI, on the script thread)

        // Each of these runs as its own task. node is the live node (DomNode.ScriptNode of what was rendered).

        public void UiClick(DomNode node)
        {
            DomNode target = node.IsElement ? node : node.Parent;
            if (target == null || !target.IsElement || !IsConnected(target)) return;
            CallUiHook("click", target, JsValue.Undefined);
        }

        public void UiToggle(DomNode node, bool isChecked)
        {
            if (!IsConnected(node)) return;
            CallUiHook("toggle", node, isChecked);
        }

        public void UiInput(DomNode node, string value)
        {
            if (!IsConnected(node)) return;
            node.FormValue = value ?? string.Empty;
            Version++;
            CallUiHook("input", node, value ?? string.Empty);
        }

        public void UiChange(DomNode node, string value)
        {
            if (!IsConnected(node)) return;
            if (node.TagName == "select") SelectValue(node, value, fromScript: false);
            else node.FormValue = value ?? string.Empty;
            Version++;
            CallUiHook("change", node, value ?? string.Empty);
        }

        public void UiKey(DomNode node, string type, string key, string code, int keyCode, DomKeyModifiers modifiers)
        {
            if (!IsConnected(node)) return;
            JsObject init = _engine.CreateObject();
            init.Set("type", type);
            init.Set("key", key ?? string.Empty);
            init.Set("code", code ?? string.Empty);
            init.Set("keyCode", keyCode);
            init.Set("shiftKey", (modifiers & DomKeyModifiers.Shift) != 0);
            init.Set("ctrlKey", (modifiers & DomKeyModifiers.Control) != 0);
            init.Set("altKey", (modifiers & DomKeyModifiers.Alt) != 0);
            init.Set("metaKey", (modifiers & DomKeyModifiers.Meta) != 0);
            CallUiHook("key", node, init);
        }

        public void UiFocus(DomNode node, bool focused)
        {
            if (focused)
            {
                if (ReferenceEquals(ActiveElement, node) || !IsConnected(node)) return;
                DomNode previous = ActiveElement;
                ActiveElement = node;
                CallUiHook("focus", node, Wrap(previous));
            }
            else
            {
                if (!ReferenceEquals(ActiveElement, node)) return;
                ActiveElement = null;
                CallUiHook("blur", node, JsValue.Null);
            }
        }

        private void CallUiHook(string kind, DomNode target, JsValue argument)
        {
            if (_uiHook == null) return;
            _engine.Call(_uiHook, JsValue.Undefined, kind, Wrap(target), argument);
        }
    }
}
