using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HomeNet.Parsing;
using HomeScript.Runtime;

namespace HomeNet.Scripting.Dom
{
    // The JavaScript side of the DOM: one prototype object per WebIDL interface (Node, Element, HTMLInputElement,
    // ...), chained like in browsers, with native accessors and methods over DomNode. The DOM prelude adds the
    // parts written in JavaScript (events, classList, style, MutationObserver, customElements).
    public sealed partial class PageDom
    {
        // ================================================================== small helpers

        internal string ToStr(JsValue value) => TypeConverter.ToString(_realm, value);

        // DOMString arguments: a missing argument is "undefined", like in browsers
        private string Arg(JsValue[] args, int index) => index < args.Length ? ToStr(args[index]) : "undefined";

        private string ArgOr(JsValue[] args, int index, string fallback) =>
            index < args.Length && !args[index].IsUndefined ? ToStr(args[index]) : fallback;

        // [LegacyNullToEmptyString] (innerHTML, textContent): null becomes ""
        private string NullToEmpty(JsValue value) => value.IsNullish ? string.Empty : ToStr(value);

        private static bool ArgBool(JsValue[] args, int index) => index < args.Length && TypeConverter.ToBoolean(args[index]);

        private DomNode NodeArg(JsValue[] args, int index, string method, string iface = "Node")
        {
            DomNode node = index < args.Length ? NodeOf(args[index]) : null;
            if (node == null)
            {
                throw _realm.TypeError($"Failed to execute '{method}' on '{iface}': parameter {index + 1} is not of type 'Node'.");
            }
            return node;
        }

        private DomNode OptionalNodeArg(JsValue[] args, int index, string method)
        {
            if (index >= args.Length || args[index].IsNullish) return null;
            return NodeArg(args, index, method);
        }

        private DomNode Self(JsValue thisValue)
        {
            DomNode node = NodeOf(thisValue);
            if (node == null) throw _realm.TypeError("Illegal invocation");
            return node;
        }

        private JsObject DefineInterface(string name, string parent)
        {
            JsObject parentPrototype = parent == null ? _realm.ObjectPrototype : _protos[parent];
            var prototype = new JsObject(parentPrototype);
            string interfaceName = name;
            NativeFunction ctor = _realm.CreateFunction(name, 0,
                (t, a) => throw _realm.TypeError($"Failed to construct '{interfaceName}': Please use the 'new' operator, this DOM object constructor cannot be called as a function."),
                (a, newTarget) => ConstructElement(interfaceName, newTarget));
            ctor.DefineData("prototype", prototype, PropertyFlags.None);
            prototype.DefineData("constructor", ctor);
            if (parent != null) ctor.Prototype = _ctors[parent];
            prototype.DefineData(JsSymbol.ToStringTag.Key, name, PropertyFlags.Configurable);
            _protos[name] = prototype;
            _ctors[name] = ctor;
            return prototype;
        }

        // Replaces an interface's constructor behaviour (new Text("x"), new DocumentFragment(), new Image())
        private void SetConstructor(string name, NativeConstruct construct, int length = 0)
        {
            JsObject prototype = _protos[name];
            NativeFunction old = _ctors[name];
            NativeFunction ctor = _realm.CreateFunction(name, length,
                (t, a) => throw _realm.TypeError($"Failed to construct '{name}': Please use the 'new' operator, this DOM object constructor cannot be called as a function."),
                construct);
            ctor.DefineData("prototype", prototype, PropertyFlags.None);
            ctor.Prototype = old.Prototype;
            prototype.DefineData("constructor", ctor);
            _ctors[name] = ctor;
        }

        private void Getter(string iface, string name, Func<DomNode, JsValue> get)
        {
            _protos[iface].DefineAccessor(name,
                _realm.CreateFunction("get " + name, 0, (t, a) => get(Self(t))),
                null, PropertyFlags.Configurable | PropertyFlags.Enumerable);
        }

        private void Accessor(string iface, string name, Func<DomNode, JsValue> get, Action<DomNode, JsValue> set)
        {
            _protos[iface].DefineAccessor(name,
                _realm.CreateFunction("get " + name, 0, (t, a) => get(Self(t))),
                _realm.CreateFunction("set " + name, 1, (t, a) =>
                {
                    set(Self(t), a.Length > 0 ? a[0] : JsValue.Undefined);
                    return JsValue.Undefined;
                }),
                PropertyFlags.Configurable | PropertyFlags.Enumerable);
        }

        private void Method(string iface, string name, int length, Func<DomNode, JsValue[], JsValue> body)
        {
            _protos[iface].DefineData(name, _realm.CreateFunction(name, length, (t, a) => body(Self(t), a)));
        }

        private void Constant(string iface, string name, int value)
        {
            _protos[iface].DefineData(name, value, PropertyFlags.Enumerable);
            _ctors[iface].DefineData(name, value, PropertyFlags.Enumerable);
        }

        // Reflected attributes: "prop" or "prop=attribute"
        private static (string Prop, string Attr) SplitReflect(string spec)
        {
            int eq = spec.IndexOf('=');
            return eq < 0 ? (spec, spec.ToLowerInvariant()) : (spec.Substring(0, eq), spec.Substring(eq + 1));
        }

        private void ReflectString(string iface, params string[] specs)
        {
            foreach (string spec in specs)
            {
                var (prop, attr) = SplitReflect(spec);
                Accessor(iface, prop, n => n.GetAttribute(attr), (n, v) => SetAttribute(n, attr, ToStr(v)));
            }
        }

        private void ReflectBool(string iface, params string[] specs)
        {
            foreach (string spec in specs)
            {
                var (prop, attr) = SplitReflect(spec);
                Accessor(iface, prop, n => n.HasAttribute(attr), (n, v) =>
                {
                    if (TypeConverter.ToBoolean(v)) SetAttribute(n, attr, string.Empty);
                    else RemoveAttribute(n, attr);
                });
            }
        }

        private void ReflectUrl(string iface, params string[] specs)
        {
            foreach (string spec in specs)
            {
                var (prop, attr) = SplitReflect(spec);
                Accessor(iface, prop, n => n.HasAttribute(attr) ? ResolveUrl(n.GetAttribute(attr)) : string.Empty, (n, v) => SetAttribute(n, attr, ToStr(v)));
            }
        }

        private void ReflectLong(string iface, string spec, int fallback, int minimum = int.MinValue)
        {
            var (prop, attr) = SplitReflect(spec);
            Accessor(iface, prop, n =>
            {
                if (int.TryParse(n.GetAttribute(attr).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) && value >= minimum) return value;
                return fallback;
            }, (n, v) => SetAttribute(n, attr, ((long)TypeConverter.ToNumber(_realm, v)).ToString(CultureInfo.InvariantCulture)));
        }

        // Relative to the page's base URL; what browsers return for el.href, img.src, ...
        public string ResolveUrl(string url)
        {
            url = (url ?? string.Empty).Trim();
            if (Uri.TryCreate(_host.BaseUrl, UriKind.Absolute, out Uri baseUri) || Uri.TryCreate(_host.PageUrl, UriKind.Absolute, out baseUri))
            {
                if (url.StartsWith("//")) url = baseUri.Scheme + ":" + url;
                if (Uri.TryCreate(baseUri, url, out Uri resolved)) return resolved.AbsoluteUri;
            }
            return url;
        }

        private JsValue NewCollection(string className, Func<List<DomNode>> compute) =>
            new DomCollection(_protos[className], this, className, compute);

        private JsValue StaticNodeList(List<DomNode> nodes) => new DomCollection(_protos["NodeList"], this, "NodeList", nodes);

        // (Node or DOMString)... arguments of append, prepend, before, after, replaceWith
        private DomNode NodesIntoNode(JsValue[] args, DomNode context)
        {
            if (args.Length == 1 && NodeOf(args[0]) is DomNode single) return single;
            DomNode fragment = NewNode(DomNode.CreateDocumentFragment(), context);
            foreach (JsValue arg in args)
            {
                DomNode node = NodeOf(arg) ?? NewNode(DomNode.CreateText(ToStr(arg)), context);
                InsertBefore(fragment, node, null);
            }
            return fragment;
        }

        private static IEnumerable<DomNode> ElementChildren(DomNode node) => node.Children.Where(c => c.IsElement);

        private static string NodeName(DomNode node) => node.NodeType switch
        {
            DomNodeType.Element => node.Namespace == null ? node.TagName.ToUpperInvariant() : node.TagName,
            _ => node.TagName
        };

        private static int NodeTypeNumber(DomNode node) => node.NodeType switch
        {
            DomNodeType.Element => 1,
            DomNodeType.Text => 3,
            DomNodeType.Comment => 8,
            DomNodeType.Document => 9,
            _ => 11
        };

        // ================================================================== interface table

        private static readonly Dictionary<string, string> HtmlInterfaces = BuildHtmlInterfaces();

        private static Dictionary<string, string> BuildHtmlInterfaces()
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["a"] = "HTMLAnchorElement", ["area"] = "HTMLAreaElement", ["audio"] = "HTMLAudioElement", ["base"] = "HTMLBaseElement",
                ["body"] = "HTMLBodyElement", ["br"] = "HTMLBRElement", ["button"] = "HTMLButtonElement", ["canvas"] = "HTMLCanvasElement",
                ["data"] = "HTMLDataElement", ["datalist"] = "HTMLDataListElement", ["details"] = "HTMLDetailsElement", ["dialog"] = "HTMLDialogElement",
                ["div"] = "HTMLDivElement", ["dl"] = "HTMLDListElement", ["embed"] = "HTMLEmbedElement", ["fieldset"] = "HTMLFieldSetElement",
                ["form"] = "HTMLFormElement", ["head"] = "HTMLHeadElement", ["hr"] = "HTMLHRElement", ["html"] = "HTMLHtmlElement",
                ["iframe"] = "HTMLIFrameElement", ["img"] = "HTMLImageElement", ["input"] = "HTMLInputElement", ["label"] = "HTMLLabelElement",
                ["legend"] = "HTMLLegendElement", ["li"] = "HTMLLIElement", ["link"] = "HTMLLinkElement", ["map"] = "HTMLMapElement",
                ["meta"] = "HTMLMetaElement", ["meter"] = "HTMLMeterElement", ["object"] = "HTMLObjectElement", ["ol"] = "HTMLOListElement",
                ["optgroup"] = "HTMLOptGroupElement", ["option"] = "HTMLOptionElement", ["output"] = "HTMLOutputElement", ["p"] = "HTMLParagraphElement",
                ["picture"] = "HTMLPictureElement", ["pre"] = "HTMLPreElement", ["listing"] = "HTMLPreElement", ["xmp"] = "HTMLPreElement",
                ["progress"] = "HTMLProgressElement", ["q"] = "HTMLQuoteElement", ["blockquote"] = "HTMLQuoteElement", ["script"] = "HTMLScriptElement",
                ["select"] = "HTMLSelectElement", ["slot"] = "HTMLSlotElement", ["source"] = "HTMLSourceElement", ["span"] = "HTMLSpanElement",
                ["style"] = "HTMLStyleElement", ["table"] = "HTMLTableElement", ["caption"] = "HTMLTableCaptionElement", ["col"] = "HTMLTableColElement",
                ["colgroup"] = "HTMLTableColElement", ["tbody"] = "HTMLTableSectionElement", ["thead"] = "HTMLTableSectionElement",
                ["tfoot"] = "HTMLTableSectionElement", ["td"] = "HTMLTableCellElement", ["th"] = "HTMLTableCellElement", ["tr"] = "HTMLTableRowElement",
                ["template"] = "HTMLTemplateElement", ["textarea"] = "HTMLTextAreaElement", ["time"] = "HTMLTimeElement", ["title"] = "HTMLTitleElement",
                ["track"] = "HTMLTrackElement", ["ul"] = "HTMLUListElement", ["video"] = "HTMLVideoElement",
                ["h1"] = "HTMLHeadingElement", ["h2"] = "HTMLHeadingElement", ["h3"] = "HTMLHeadingElement", ["h4"] = "HTMLHeadingElement",
                ["h5"] = "HTMLHeadingElement", ["h6"] = "HTMLHeadingElement", ["menu"] = "HTMLMenuElement"
            };
            foreach (string tag in new[]
            {
                "abbr", "address", "article", "aside", "b", "bdi", "bdo", "cite", "code", "dd", "dfn", "dt", "em", "figcaption",
                "figure", "footer", "header", "hgroup", "i", "kbd", "main", "mark", "nav", "noscript", "rp", "rt", "ruby", "s",
                "samp", "section", "small", "strong", "sub", "summary", "sup", "u", "var", "wbr", "search", "center", "nobr",
                "big", "tt", "strike", "acronym", "noframes", "noembed", "plaintext"
            })
            {
                map[tag] = "HTMLElement";
            }
            return map;
        }

        private static string HtmlInterfaceName(string tag)
        {
            if (HtmlInterfaces.TryGetValue(tag, out string name)) return name;
            return tag.Contains('-') ? "HTMLElement" : "HTMLUnknownElement";
        }

        // ================================================================== form control state

        private static bool IsChecked(DomNode input) => input.FormChecked ?? input.HasAttribute("checked");

        private static string InputType(DomNode input)
        {
            string type = input.GetAttribute("type").Trim().ToLowerInvariant();
            return type.Length == 0 ? "text" : type;
        }

        private static string InputValue(DomNode input)
        {
            string type = InputType(input);
            if (type == "checkbox" || type == "radio") return input.HasAttribute("value") ? input.GetAttribute("value") : "on";
            return input.FormValue ?? input.GetAttribute("value");
        }

        private static string TextAreaValue(DomNode textarea)
        {
            if (textarea.FormValue != null) return textarea.FormValue;
            string text = textarea.GetTextContent();
            return text.StartsWith("\n") ? text.Substring(1) : text;
        }

        private static List<DomNode> Options(DomNode select) => select.Descendants().Where(n => n.IsElement && n.TagName == "option").ToList();

        private static string OptionValue(DomNode option) =>
            option.HasAttribute("value") ? option.GetAttribute("value") : CollapseSpaces(option.GetTextContent());

        private static string CollapseSpaces(string text) =>
            string.Join(" ", text.Split(new[] { ' ', '\t', '\n', '\r', '\f' }, StringSplitOptions.RemoveEmptyEntries));

        // The selected options of a select; a single select always has one when it has options
        private static List<DomNode> SelectedOptions(DomNode select)
        {
            List<DomNode> options = Options(select);
            var selected = options.Where(o => o.FormSelected ?? o.HasAttribute("selected")).ToList();
            bool multiple = select.HasAttribute("multiple");
            if (!multiple && selected.Count > 1) selected = new List<DomNode> { selected[selected.Count - 1] };
            if (!multiple && selected.Count == 0)
            {
                DomNode first = options.FirstOrDefault(o => !o.HasAttribute("disabled")) ?? options.FirstOrDefault();
                if (first != null) selected.Add(first);
            }
            return selected;
        }

        private void SelectValue(DomNode select, string value, bool fromScript)
        {
            bool found = false;
            foreach (DomNode option in Options(select))
            {
                bool match = !found && OptionValue(option) == value;
                if (match) found = true;
                option.FormSelected = match;
            }
            select.FormValue = found ? value : string.Empty;
            if (fromScript)
            {
                select.FormValueSerial++;
                Changed(select);
            }
        }

        private void SelectIndex(DomNode select, int index)
        {
            List<DomNode> options = Options(select);
            for (int i = 0; i < options.Count; i++) options[i].FormSelected = i == index;
            select.FormValue = index >= 0 && index < options.Count ? OptionValue(options[index]) : string.Empty;
            select.FormValueSerial++;
            Changed(select);
        }

        private void SetChecked(DomNode input, bool value, bool render)
        {
            input.FormChecked = value;
            if (value && InputType(input) == "radio")
            {
                // Only one radio button of a group (same name, same form) is checked
                string name = input.GetAttribute("name");
                DomNode scope = FormOf(input) ?? input.Root;
                if (name.Length > 0)
                {
                    foreach (DomNode other in scope.Descendants())
                    {
                        if (!ReferenceEquals(other, input) && other.IsElement && other.TagName == "input" &&
                            InputType(other) == "radio" && other.GetAttribute("name") == name && ReferenceEquals(FormOf(other) ?? other.Root, scope))
                        {
                            other.FormChecked = false;
                        }
                    }
                }
            }
            Version++;
            if (render) Changed(input);
        }

        private DomNode FormOf(DomNode control)
        {
            string formId = control.GetAttribute("form");
            if (formId.Length > 0)
            {
                DomNode byId = GetElementById(control.Root, formId);
                if (byId != null && byId.TagName == "form") return byId;
            }
            for (DomNode node = control.Parent; node != null; node = node.Parent)
            {
                if (node.IsElement && node.TagName == "form") return node;
            }
            return null;
        }

        private static bool IsListedControl(DomNode node) =>
            node.IsElement && node.Namespace == null &&
            (node.TagName is "input" or "select" or "textarea" or "button" or "fieldset" or "output" or "object");

        private List<DomNode> FormElements(DomNode form) =>
            form.Descendants().Where(n => IsListedControl(n) && !(n.TagName == "input" && InputType(n) == "image")).ToList();

        // The browser's form submission (after the submit event, when no listener cancelled it)
        public void SubmitForm(DomNode form, DomNode submitter)
        {
            var fields = new List<KeyValuePair<string, string>>();
            foreach (DomNode control in form.Descendants())
            {
                if (!IsListedControl(control) || control.HasAttribute("disabled")) continue;
                string name = control.GetAttribute("name");
                if (name.Length == 0) continue;

                switch (control.TagName)
                {
                    case "input":
                        string type = InputType(control);
                        if (type is "checkbox" or "radio")
                        {
                            if (IsChecked(control)) fields.Add(new KeyValuePair<string, string>(name, InputValue(control)));
                        }
                        else if (type is "submit" or "image" or "button" or "reset")
                        {
                            if (ReferenceEquals(control, submitter)) fields.Add(new KeyValuePair<string, string>(name, control.GetAttribute("value")));
                        }
                        else if (type != "file")
                        {
                            fields.Add(new KeyValuePair<string, string>(name, InputValue(control)));
                        }
                        break;
                    case "select":
                        foreach (DomNode option in SelectedOptions(control))
                        {
                            fields.Add(new KeyValuePair<string, string>(name, OptionValue(option)));
                        }
                        break;
                    case "textarea":
                        fields.Add(new KeyValuePair<string, string>(name, TextAreaValue(control)));
                        break;
                    case "button":
                        if (ReferenceEquals(control, submitter)) fields.Add(new KeyValuePair<string, string>(name, control.GetAttribute("value")));
                        break;
                }
            }

            string action = submitter != null && submitter.HasAttribute("formaction") ? submitter.GetAttribute("formaction") : form.GetAttribute("action");
            string url = string.IsNullOrWhiteSpace(action) ? _host.PageUrl : ResolveUrl(action);
            string method = (submitter != null && submitter.HasAttribute("formmethod") ? submitter.GetAttribute("formmethod") : form.GetAttribute("method")).Trim();

            if (method.Equals("post", StringComparison.OrdinalIgnoreCase))
            {
                var data = new Dictionary<string, string>();
                foreach (var field in fields) data[field.Key] = field.Value;
                _host.SubmitForm(url, "POST", data);
                return;
            }

            // A GET form replaces the action URL's query string (HTML spec)
            int cut = url.IndexOfAny(new[] { '?', '#' });
            string baseUrl = cut >= 0 ? url.Substring(0, cut) : url;
            string query = string.Join("&", fields.Select(f => Uri.EscapeDataString(f.Key) + "=" + Uri.EscapeDataString(f.Value)));
            _host.SubmitForm(query.Length > 0 ? baseUrl + "?" + query : baseUrl, "GET", null);
        }

        private void ResetForm(DomNode form)
        {
            foreach (DomNode control in form.Descendants())
            {
                if (!control.IsElement) continue;
                if (control.FormValue != null || control.FormChecked != null || control.FormSelected != null) control.FormValueSerial++;
                control.FormValue = null;
                control.FormChecked = null;
                control.FormSelected = null;
            }
            Changed(form);
        }

        private static bool IsFocusable(DomNode element)
        {
            if (!element.IsElement || element.HasAttribute("disabled")) return false;
            if (element.HasAttribute("tabindex")) return true;
            switch (element.TagName)
            {
                case "input": return InputType(element) != "hidden";
                case "select":
                case "textarea":
                case "button":
                case "iframe":
                case "summary":
                    return true;
                case "a":
                case "area":
                    return element.HasAttribute("href");
                default:
                    return element.GetAttribute("contenteditable").Trim().ToLowerInvariant() is "" or "true" && element.HasAttribute("contenteditable");
            }
        }

        // ================================================================== the interfaces

        private void DefineInterfaces()
        {
            DefineCollections();
            DefineNode();
            DefineCharacterData();
            DefineParentNodeAndChildNode();
            DefineElement();
            DefineHtmlElement();
            DefineDocument();
            DefineSpecificElements();
            DefineSvg();
        }

        private void DefineCollections()
        {
            JsValue arrayValues = _realm.ArrayPrototype.Get("values");
            foreach (string name in new[] { "NodeList", "HTMLCollection" })
            {
                DefineInterface(name, null);
                JsObject prototype = _protos[name];
                prototype.DefineAccessor("length", _realm.CreateFunction("get length", 0, (t, a) => (t.As<DomCollection>() ?? throw _realm.TypeError("Illegal invocation")).Items.Count), null, PropertyFlags.Configurable | PropertyFlags.Enumerable);
                prototype.DefineData("item", _realm.CreateFunction("item", 1, (t, a) =>
                {
                    var list = t.As<DomCollection>() ?? throw _realm.TypeError("Illegal invocation");
                    double index = a.Length > 0 ? TypeConverter.ToNumber(_realm, a[0]) : 0;
                    if (double.IsNaN(index)) index = 0;
                    return index >= 0 && index < list.Items.Count ? Wrap(list.Items[(int)index]) : JsValue.Null;
                }));
                prototype.DefineData(JsSymbol.Iterator.Key, arrayValues);
            }

            JsObject nodeList = _protos["NodeList"];
            foreach (string method in new[] { "forEach", "entries", "keys", "values" })
            {
                nodeList.DefineData(method, _realm.ArrayPrototype.Get(method));
            }
            _protos["HTMLCollection"].DefineData("namedItem", _realm.CreateFunction("namedItem", 1, (t, a) =>
            {
                var list = t.As<DomCollection>() ?? throw _realm.TypeError("Illegal invocation");
                string key = Arg(a, 0);
                return Wrap(list.Items.FirstOrDefault(n => n.GetAttribute("id") == key || n.GetAttribute("name") == key));
            }));

            DefineInterface("DOMStringMap", null);
        }

        private void DefineNode()
        {
            DefineInterface("Node", null);
            string[] constants =
            {
                "ELEMENT_NODE", "ATTRIBUTE_NODE", "TEXT_NODE", "CDATA_SECTION_NODE", "ENTITY_REFERENCE_NODE", "ENTITY_NODE",
                "PROCESSING_INSTRUCTION_NODE", "COMMENT_NODE", "DOCUMENT_NODE", "DOCUMENT_TYPE_NODE", "DOCUMENT_FRAGMENT_NODE", "NOTATION_NODE"
            };
            for (int i = 0; i < constants.Length; i++) Constant("Node", constants[i], i + 1);
            Constant("Node", "DOCUMENT_POSITION_DISCONNECTED", 1);
            Constant("Node", "DOCUMENT_POSITION_PRECEDING", 2);
            Constant("Node", "DOCUMENT_POSITION_FOLLOWING", 4);
            Constant("Node", "DOCUMENT_POSITION_CONTAINS", 8);
            Constant("Node", "DOCUMENT_POSITION_CONTAINED_BY", 16);
            Constant("Node", "DOCUMENT_POSITION_IMPLEMENTATION_SPECIFIC", 32);

            Getter("Node", "nodeType", n => NodeTypeNumber(n));
            Getter("Node", "nodeName", n => NodeName(n));
            Accessor("Node", "nodeValue",
                n => n.IsText || n.IsComment ? n.Text : JsValue.Null,
                (n, v) => { if (n.IsText || n.IsComment) SetData(n, NullToEmpty(v)); });
            Accessor("Node", "textContent",
                n => n.IsDocument ? JsValue.Null : n.IsText || n.IsComment ? n.Text : (n.TemplateContent ?? n).GetTextContent(),
                (n, v) => SetTextContent(n, NullToEmpty(v)));
            Getter("Node", "parentNode", n => Wrap(n.Parent));
            Getter("Node", "parentElement", n => n.Parent != null && n.Parent.IsElement ? Wrap(n.Parent) : JsValue.Null);
            Getter("Node", "childNodes", n =>
            {
                NodeState state = State(n);
                return state.ChildNodes ??= new DomCollection(_protos["NodeList"], this, "NodeList", () => n.Children);
            });
            Getter("Node", "firstChild", n => n.Children.Count > 0 ? Wrap(n.Children[0]) : JsValue.Null);
            Getter("Node", "lastChild", n => n.Children.Count > 0 ? Wrap(n.Children[n.Children.Count - 1]) : JsValue.Null);
            Getter("Node", "previousSibling", n => Wrap(n.PreviousSibling));
            Getter("Node", "nextSibling", n => Wrap(n.NextSibling));
            Getter("Node", "ownerDocument", n => n.IsDocument ? JsValue.Null : Wrap(OwnerDocumentOf(n)));
            Getter("Node", "isConnected", n => IsConnected(n));
            Getter("Node", "baseURI", n => string.IsNullOrEmpty(_host.BaseUrl) ? _host.PageUrl : _host.BaseUrl);

            Method("Node", "hasChildNodes", 0, (n, a) => n.Children.Count > 0);
            Method("Node", "appendChild", 1, (n, a) => Wrap(InsertBefore(n, NodeArg(a, 0, "appendChild"), null)));
            Method("Node", "insertBefore", 2, (n, a) =>
            {
                DomNode node = NodeArg(a, 0, "insertBefore");
                return Wrap(InsertBefore(n, node, OptionalNodeArg(a, 1, "insertBefore")));
            });
            Method("Node", "removeChild", 1, (n, a) =>
            {
                DomNode child = NodeArg(a, 0, "removeChild");
                if (!ReferenceEquals(child.Parent, n)) throw DomError("NotFoundError", "Failed to execute 'removeChild' on 'Node': The node to be removed is not a child of this node.");
                Remove(child);
                return Wrap(child);
            });
            Method("Node", "replaceChild", 2, (n, a) =>
            {
                DomNode node = NodeArg(a, 0, "replaceChild");
                DomNode child = NodeArg(a, 1, "replaceChild");
                if (!ReferenceEquals(child.Parent, n)) throw DomError("NotFoundError", "Failed to execute 'replaceChild' on 'Node': The node to be replaced is not a child of this node.");
                if (ReferenceEquals(node, child)) return Wrap(child);
                DomNode next = child.NextSibling;
                if (ReferenceEquals(next, node)) next = node.NextSibling;
                Remove(child);
                InsertBefore(n, node, next);
                return Wrap(child);
            });
            Method("Node", "cloneNode", 1, (n, a) =>
            {
                DomNode copy = CloneNode(n, ArgBool(a, 0));
                return Wrap(copy);
            });
            Method("Node", "contains", 1, (n, a) =>
            {
                DomNode other = a.Length > 0 ? NodeOf(a[0]) : null;
                return other != null && n.IsInclusiveAncestorOf(other);
            });
            Method("Node", "getRootNode", 0, (n, a) => Wrap(n.Root));
            Method("Node", "isSameNode", 1, (n, a) => a.Length > 0 && ReferenceEquals(NodeOf(a[0]), n));
            Method("Node", "isEqualNode", 1, (n, a) =>
            {
                DomNode other = a.Length > 0 ? NodeOf(a[0]) : null;
                return other != null && DomSerializer.Serialize(other) == DomSerializer.Serialize(n) && other.NodeType == n.NodeType;
            });
            Method("Node", "compareDocumentPosition", 1, (n, a) => ComparePosition(n, NodeArg(a, 0, "compareDocumentPosition")));
            Method("Node", "normalize", 0, (n, a) =>
            {
                foreach (DomNode parent in Inclusive(n).Where(x => x.Children.Count > 0).ToList())
                {
                    for (int i = 0; i < parent.Children.Count; i++)
                    {
                        DomNode child = parent.Children[i];
                        if (!child.IsText) continue;
                        if (child.Text.Length == 0)
                        {
                            Remove(child);
                            i--;
                            continue;
                        }
                        while (i + 1 < parent.Children.Count && parent.Children[i + 1].IsText)
                        {
                            DomNode next = parent.Children[i + 1];
                            SetData(child, child.Text + next.Text);
                            Remove(next);
                        }
                    }
                }
                return JsValue.Undefined;
            });
            Method("Node", "lookupNamespaceURI", 1, (n, a) => JsValue.Null);
            Method("Node", "lookupPrefix", 1, (n, a) => JsValue.Null);
            Method("Node", "isDefaultNamespace", 1, (n, a) => a.Length == 0 || a[0].IsNullish || ToStr(a[0]) == DomNode.HtmlNamespace);
        }

        private static int ComparePosition(DomNode reference, DomNode other)
        {
            if (ReferenceEquals(reference, other)) return 0;
            if (!ReferenceEquals(reference.Root, other.Root)) return 1 | 32 | (reference.GetHashCode() < other.GetHashCode() ? 4 : 2);
            if (other.IsInclusiveAncestorOf(reference)) return 8 | 2;   // other contains reference, and precedes it
            if (reference.IsInclusiveAncestorOf(other)) return 16 | 4;  // other is inside reference, and follows it
            foreach (DomNode node in reference.Root.Descendants())
            {
                if (ReferenceEquals(node, reference)) return 4;   // reference first: other follows
                if (ReferenceEquals(node, other)) return 2;
            }
            return 1;
        }

        private void DefineCharacterData()
        {
            DefineInterface("CharacterData", "Node");
            DefineInterface("Text", "CharacterData");
            DefineInterface("Comment", "CharacterData");
            DefineInterface("CDATASection", "Text");

            Accessor("CharacterData", "data", n => n.Text, (n, v) => SetData(n, NullToEmpty(v)));
            Getter("CharacterData", "length", n => n.Text.Length);
            Method("CharacterData", "appendData", 1, (n, a) => { SetData(n, n.Text + Arg(a, 0)); return JsValue.Undefined; });
            Method("CharacterData", "insertData", 2, (n, a) =>
            {
                int offset = CheckOffset(n, a, 0);
                SetData(n, n.Text.Insert(offset, Arg(a, 1)));
                return JsValue.Undefined;
            });
            Method("CharacterData", "deleteData", 2, (n, a) =>
            {
                int offset = CheckOffset(n, a, 0);
                int count = (int)Math.Min(n.Text.Length - offset, Math.Max(0, TypeConverter.ToNumber(_realm, Realm.Arg(a, 1))));
                SetData(n, n.Text.Remove(offset, count));
                return JsValue.Undefined;
            });
            Method("CharacterData", "replaceData", 3, (n, a) =>
            {
                int offset = CheckOffset(n, a, 0);
                int count = (int)Math.Min(n.Text.Length - offset, Math.Max(0, TypeConverter.ToNumber(_realm, Realm.Arg(a, 1))));
                SetData(n, n.Text.Remove(offset, count).Insert(offset, Arg(a, 2)));
                return JsValue.Undefined;
            });
            Method("CharacterData", "substringData", 2, (n, a) =>
            {
                int offset = CheckOffset(n, a, 0);
                int count = (int)Math.Min(n.Text.Length - offset, Math.Max(0, TypeConverter.ToNumber(_realm, Realm.Arg(a, 1))));
                return n.Text.Substring(offset, count);
            });

            Method("Text", "splitText", 1, (n, a) =>
            {
                int offset = CheckOffset(n, a, 0);
                DomNode rest = NewNode(DomNode.CreateText(n.Text.Substring(offset)), n);
                SetData(n, n.Text.Substring(0, offset));
                if (n.Parent != null) InsertBefore(n.Parent, rest, n.NextSibling);
                return Wrap(rest);
            });
            Getter("Text", "wholeText", n =>
            {
                if (n.Parent == null) return n.Text;
                List<DomNode> siblings = n.Parent.Children;
                int index = siblings.IndexOf(n);
                int start = index, end = index;
                while (start > 0 && siblings[start - 1].IsText) start--;
                while (end + 1 < siblings.Count && siblings[end + 1].IsText) end++;
                return string.Concat(siblings.Skip(start).Take(end - start + 1).Select(s => s.Text));
            });

            SetConstructor("Text", (a, nt) => WrapWithPrototype(NewNode(DomNode.CreateText(ArgOr(a, 0, string.Empty)), Document), nt, "Text"));
            SetConstructor("Comment", (a, nt) => WrapWithPrototype(NewNode(DomNode.CreateComment(ArgOr(a, 0, string.Empty)), Document), nt, "Comment"));
        }

        private JsValue WrapWithPrototype(DomNode node, JsObject newTarget, string iface)
        {
            var wrapper = (JsObject)Wrap(node).AsObject;
            wrapper.Prototype = _realm.PrototypeFromConstructor(newTarget, _protos[iface]);
            return wrapper;
        }

        private int CheckOffset(DomNode node, JsValue[] args, int index)
        {
            double offset = index < args.Length ? TypeConverter.ToNumber(_realm, args[index]) : 0;
            if (double.IsNaN(offset)) offset = 0;
            if (offset < 0 || offset > node.Text.Length)
            {
                throw DomError("IndexSizeError", $"The offset {offset} is larger than the node's length ({node.Text.Length}).");
            }
            return (int)offset;
        }

        private void DefineParentNodeAndChildNode()
        {
            DefineInterface("Element", "Node");
            DefineInterface("Document", "Node");
            DefineInterface("HTMLDocument", "Document");
            DefineInterface("DocumentFragment", "Node");

            foreach (string iface in new[] { "Element", "Document", "DocumentFragment" })
            {
                Getter(iface, "children", n =>
                {
                    NodeState state = State(n);
                    return state.Children ??= new DomCollection(_protos["HTMLCollection"], this, "HTMLCollection", () => ElementChildren(n).ToList());
                });
                Getter(iface, "firstElementChild", n => Wrap(n.Children.FirstOrDefault(c => c.IsElement)));
                Getter(iface, "lastElementChild", n => Wrap(n.Children.LastOrDefault(c => c.IsElement)));
                Getter(iface, "childElementCount", n => n.Children.Count(c => c.IsElement));
                Method(iface, "append", 0, (n, a) => { InsertBefore(n, NodesIntoNode(a, n), null); return JsValue.Undefined; });
                Method(iface, "prepend", 0, (n, a) =>
                {
                    DomNode node = NodesIntoNode(a, n);
                    InsertBefore(n, node, n.Children.Count > 0 ? n.Children[0] : null);
                    return JsValue.Undefined;
                });
                Method(iface, "replaceChildren", 0, (n, a) => { ReplaceChildren(n, NodesIntoNode(a, n)); return JsValue.Undefined; });
                Method(iface, "querySelector", 1, (n, a) => Wrap(QuerySelector(n, Arg(a, 0))));
                Method(iface, "querySelectorAll", 1, (n, a) => StaticNodeList(QuerySelectorAll(n, Arg(a, 0))));
            }

            foreach (string iface in new[] { "Element", "Document" })
            {
                Method(iface, "getElementsByTagName", 1, (n, a) =>
                {
                    string name = Arg(a, 0);
                    return NewCollection("HTMLCollection", () => ElementsByTagName(n, name));
                });
                Method(iface, "getElementsByTagNameNS", 2, (n, a) =>
                {
                    string name = Arg(a, 1);
                    return NewCollection("HTMLCollection", () => ElementsByTagName(n, name));
                });
                Method(iface, "getElementsByClassName", 1, (n, a) =>
                {
                    string names = Arg(a, 0);
                    return NewCollection("HTMLCollection", () => ElementsByClassName(n, names));
                });
            }

            Method("DocumentFragment", "getElementById", 1, (n, a) => Wrap(GetElementById(n, Arg(a, 0))));
            SetConstructor("DocumentFragment", (a, nt) => WrapWithPrototype(NewNode(DomNode.CreateDocumentFragment(), Document), nt, "DocumentFragment"));

            // ChildNode: Element and CharacterData
            foreach (string iface in new[] { "Element", "CharacterData" })
            {
                Method(iface, "remove", 0, (n, a) => { Remove(n); return JsValue.Undefined; });
                Method(iface, "before", 0, (n, a) =>
                {
                    DomNode parent = n.Parent;
                    if (parent == null) return JsValue.Undefined;
                    DomNode node = NodesIntoNode(a, n);
                    InsertBefore(parent, node, n);
                    return JsValue.Undefined;
                });
                Method(iface, "after", 0, (n, a) =>
                {
                    DomNode parent = n.Parent;
                    if (parent == null) return JsValue.Undefined;
                    DomNode next = n.NextSibling;
                    DomNode node = NodesIntoNode(a, n);
                    InsertBefore(parent, node, next != null && ReferenceEquals(next.Parent, parent) ? next : null);
                    return JsValue.Undefined;
                });
                Method(iface, "replaceWith", 0, (n, a) =>
                {
                    DomNode parent = n.Parent;
                    if (parent == null) return JsValue.Undefined;
                    DomNode next = n.NextSibling;
                    DomNode node = NodesIntoNode(a, n);
                    Remove(n);
                    InsertBefore(parent, node, next != null && ReferenceEquals(next.Parent, parent) ? next : null);
                    return JsValue.Undefined;
                });
                Getter(iface, "previousElementSibling", n => Wrap(n.PreviousElementSibling));
                Getter(iface, "nextElementSibling", n => Wrap(n.NextElementSibling));
            }
        }

        private void DefineElement()
        {
            Getter("Element", "tagName", n => NodeName(n));
            Getter("Element", "localName", n => n.TagName);
            Getter("Element", "namespaceURI", n => n.Namespace ?? DomNode.HtmlNamespace);
            Getter("Element", "prefix", n => JsValue.Null);
            Accessor("Element", "id", n => n.GetAttribute("id"), (n, v) => SetAttribute(n, "id", ToStr(v)));
            Accessor("Element", "className", n => n.GetAttribute("class"), (n, v) => SetAttribute(n, "class", ToStr(v)));
            Accessor("Element", "slot", n => n.GetAttribute("slot"), (n, v) => SetAttribute(n, "slot", ToStr(v)));

            Method("Element", "getAttribute", 1, (n, a) =>
            {
                string name = Arg(a, 0);
                if (n.Namespace == null) name = name.ToLowerInvariant();
                return n.Attributes.TryGetValue(name, out string value) ? value : JsValue.Null;
            });
            Method("Element", "getAttributeNS", 2, (n, a) => n.Attributes.TryGetValue(LocalName(Arg(a, 1)), out string value) ? value : JsValue.Null);
            Method("Element", "setAttribute", 2, (n, a) => { SetAttribute(n, Arg(a, 0), Arg(a, 1)); return JsValue.Undefined; });
            Method("Element", "setAttributeNS", 3, (n, a) => { SetAttribute(n, Arg(a, 1), Arg(a, 2)); return JsValue.Undefined; });
            Method("Element", "removeAttribute", 1, (n, a) => { RemoveAttribute(n, Arg(a, 0)); return JsValue.Undefined; });
            Method("Element", "removeAttributeNS", 2, (n, a) => { RemoveAttribute(n, LocalName(Arg(a, 1))); return JsValue.Undefined; });
            Method("Element", "hasAttribute", 1, (n, a) => n.HasAttribute(Arg(a, 0)));
            Method("Element", "hasAttributeNS", 2, (n, a) => n.HasAttribute(LocalName(Arg(a, 1))));
            Method("Element", "hasAttributes", 0, (n, a) => n.Attributes.Count > 0);
            Method("Element", "getAttributeNames", 0, (n, a) => _engine.CreateArray(n.Attributes.Keys.Select(k => (JsValue)k)));
            Method("Element", "toggleAttribute", 1, (n, a) =>
            {
                string name = Arg(a, 0);
                bool has = n.HasAttribute(name);
                bool want = a.Length > 1 && !a[1].IsUndefined ? TypeConverter.ToBoolean(a[1]) : !has;
                if (want && !has) SetAttribute(n, name, string.Empty);
                else if (!want && has) RemoveAttribute(n, name);
                return want;
            });

            Accessor("Element", "innerHTML", n => DomSerializer.SerializeChildren(n), (n, v) => SetInnerHtml(n, NullToEmpty(v)));
            Accessor("Element", "outerHTML", n => DomSerializer.Serialize(n), (n, v) => SetOuterHtml(n, NullToEmpty(v)));
            Method("Element", "insertAdjacentHTML", 2, (n, a) => { InsertAdjacentHtml(n, Arg(a, 0), Arg(a, 1)); return JsValue.Undefined; });
            Method("Element", "insertAdjacentElement", 2, (n, a) => Wrap(InsertAdjacent(n, Arg(a, 0), NodeArg(a, 1, "insertAdjacentElement", "Element"))));
            Method("Element", "insertAdjacentText", 2, (n, a) =>
            {
                InsertAdjacent(n, Arg(a, 0), NewNode(DomNode.CreateText(Arg(a, 1)), n));
                return JsValue.Undefined;
            });

            Method("Element", "matches", 1, (n, a) => MatchesSelector(n, Arg(a, 0)));
            Method("Element", "webkitMatchesSelector", 1, (n, a) => MatchesSelector(n, Arg(a, 0)));
            Method("Element", "msMatchesSelector", 1, (n, a) => MatchesSelector(n, Arg(a, 0)));
            Method("Element", "closest", 1, (n, a) => Wrap(Closest(n, Arg(a, 0))));

            // Layout geometry: estimates from the cascade (PageDom.Styles), zero for elements that aren't rendered
            Method("Element", "getBoundingClientRect", 0, (n, a) => BoxRect(n));
            Method("Element", "getClientRects", 0, (n, a) => IsRendered(n) ? _engine.CreateArray(new JsValue[] { BoxRect(n) }) : _engine.CreateArray());
            foreach (string name in new[] { "scrollIntoView", "scrollTo", "scrollBy", "scroll", "setPointerCapture", "releasePointerCapture" })
            {
                Method("Element", name, 0, (n, a) => JsValue.Undefined);
            }
            Method("Element", "hasPointerCapture", 1, (n, a) => false);
            foreach (string name in new[] { "scrollTop", "scrollLeft" })
            {
                Accessor("Element", name, n => 0, (n, v) => { });
            }
            Getter("Element", "clientWidth", n => n.TagName == "html" && IsConnected(n) ? Math.Round(ViewportWidth) : InnerSize(n, horizontal: true));
            Getter("Element", "clientHeight", n => n.TagName == "html" && IsConnected(n) ? Math.Round(ViewportHeight) : InnerSize(n, horizontal: false));
            Getter("Element", "scrollWidth", n => n.TagName == "html" && IsConnected(n) ? Math.Round(ViewportWidth) : InnerSize(n, horizontal: true));
            Getter("Element", "scrollHeight", n => n.TagName == "html" && IsConnected(n) ? Math.Max(Math.Round(ViewportHeight), BorderBoxHeight(n)) : InnerSize(n, horizontal: false));
            Getter("Element", "clientTop", n => IsRendered(n) ? Math.Round(Length(n, "border-top-width", 0)) : 0);
            Getter("Element", "clientLeft", n => IsRendered(n) ? Math.Round(Length(n, "border-left-width", 0)) : 0);
        }

        private JsObject BoxRect(DomNode element)
        {
            if (!element.IsElement || !IsRendered(element)) return CreateRect(0, 0, 0, 0);
            var (x, y) = BoxPosition(element);
            return CreateRect(x, y, BorderBoxWidth(element), BorderBoxHeight(element));
        }

        // clientWidth / clientHeight: the padding box (inline elements have none)
        private double InnerSize(DomNode element, bool horizontal)
        {
            if (!element.IsElement || !IsRendered(element)) return 0;
            string display = ComputedStyle(element)["display"];
            if (display == "inline") return 0;
            return horizontal
                ? Math.Max(0, BorderBoxWidth(element) - Length(element, "border-left-width", 0) - Length(element, "border-right-width", 0))
                : Math.Max(0, BorderBoxHeight(element) - Length(element, "border-top-width", 0) - Length(element, "border-bottom-width", 0));
        }

        // offsetParent: the nearest positioned ancestor (or body); null for elements that aren't rendered or are fixed
        private DomNode OffsetParent(DomNode element)
        {
            if (!IsRendered(element) || element.Is("body", "html") || ComputedStyle(element)["position"] == "fixed") return null;
            for (DomNode node = element.Parent; node != null && node.IsElement; node = node.Parent)
            {
                if (node.TagName == "body" || ComputedStyle(node)["position"] != "static") return node;
                if (node.TagName is "td" or "th" or "table") return node;
            }
            return Body(Document);
        }

        private static string LocalName(string qualifiedName)
        {
            int colon = qualifiedName.IndexOf(':');
            return colon >= 0 && !qualifiedName.StartsWith("xlink:", StringComparison.Ordinal) ? qualifiedName.Substring(colon + 1) : qualifiedName;
        }

        internal JsObject CreateRect(double x, double y, double width, double height)
        {
            JsObject rect = _engine.CreateObject();
            rect.Set("x", x);
            rect.Set("y", y);
            rect.Set("width", width);
            rect.Set("height", height);
            rect.Set("top", y);
            rect.Set("left", x);
            rect.Set("right", x + width);
            rect.Set("bottom", y + height);
            return rect;
        }

        private void DefineHtmlElement()
        {
            DefineInterface("HTMLElement", "Element");
            DefineInterface("HTMLUnknownElement", "HTMLElement");
            ReflectString("HTMLElement", "title", "lang", "dir", "accessKey=accesskey", "autocapitalize", "enterKeyHint=enterkeyhint", "inputMode=inputmode", "nonce");
            ReflectBool("HTMLElement", "hidden", "inert", "autofocus");
            Accessor("HTMLElement", "tabIndex", n =>
            {
                if (int.TryParse(n.GetAttribute("tabindex").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)) return value;
                return IsFocusable(n) ? 0 : -1;
            }, (n, v) => SetAttribute(n, "tabindex", ((long)TypeConverter.ToNumber(_realm, v)).ToString(CultureInfo.InvariantCulture)));
            Accessor("HTMLElement", "draggable", n => n.GetAttribute("draggable") == "true", (n, v) => SetAttribute(n, "draggable", TypeConverter.ToBoolean(v) ? "true" : "false"));
            Accessor("HTMLElement", "spellcheck", n => n.GetAttribute("spellcheck") != "false", (n, v) => SetAttribute(n, "spellcheck", TypeConverter.ToBoolean(v) ? "true" : "false"));
            Accessor("HTMLElement", "contentEditable",
                n => n.HasAttribute("contenteditable") ? (n.GetAttribute("contenteditable").ToLowerInvariant() is "" or "true" ? "true" : n.GetAttribute("contenteditable").ToLowerInvariant() == "plaintext-only" ? "plaintext-only" : "false") : "inherit",
                (n, v) =>
                {
                    string value = ToStr(v).ToLowerInvariant();
                    if (value == "inherit") RemoveAttribute(n, "contenteditable");
                    else SetAttribute(n, "contenteditable", value);
                });
            Getter("HTMLElement", "isContentEditable", n => n.HasAttribute("contenteditable") && n.GetAttribute("contenteditable").ToLowerInvariant() != "false");
            Accessor("HTMLElement", "innerText", n => InnerText(n), (n, v) => SetTextContent(n, NullToEmpty(v)));
            Accessor("HTMLElement", "outerText", n => InnerText(n), (n, v) =>
            {
                if (n.Parent == null) return;
                DomNode text = NewNode(DomNode.CreateText(NullToEmpty(v)), n);
                InsertBefore(n.Parent, text, n);
                Remove(n);
            });

            // Layout estimates (PageDom.Styles): zero and no offsetParent for elements that aren't rendered
            Getter("HTMLElement", "offsetWidth", n => BorderBoxWidth(n));
            Getter("HTMLElement", "offsetHeight", n => BorderBoxHeight(n));
            Getter("HTMLElement", "offsetTop", n =>
            {
                DomNode parent = OffsetParent(n);
                return parent == null ? 0 : BoxPosition(n).Y - BoxPosition(parent).Y;
            });
            Getter("HTMLElement", "offsetLeft", n =>
            {
                DomNode parent = OffsetParent(n);
                return parent == null ? 0 : BoxPosition(n).X - BoxPosition(parent).X;
            });
            Getter("HTMLElement", "offsetParent", n => Wrap(OffsetParent(n)));

            foreach (string iface in new[] { "HTMLElement" })
            {
                Getter(iface, "dataset", n =>
                {
                    NodeState state = State(n);
                    return state.Dataset ??= new DomStringMap(_protos["DOMStringMap"], this, n);
                });
            }
        }

        // innerText: the text content with <br> as line breaks and block elements on their own lines
        private static string InnerText(DomNode node)
        {
            var sb = new System.Text.StringBuilder();
            var stack = new Stack<(DomNode Node, bool Close)>();
            stack.Push((node, false));
            while (stack.Count > 0)
            {
                var (current, close) = stack.Pop();
                if (close)
                {
                    if (sb.Length > 0 && sb[sb.Length - 1] != '\n') sb.Append('\n');
                    continue;
                }
                if (current.IsText)
                {
                    sb.Append(current.Text);
                    continue;
                }
                if (current.IsElement)
                {
                    if (current.TagName is "script" or "style" or "template" or "head" or "title") continue;
                    if (current.TagName == "br") { sb.Append('\n'); continue; }
                    if (!ReferenceEquals(current, node) && current.TagName is "div" or "p" or "li" or "tr" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "section" or "article" or "header" or "footer" or "ul" or "ol" or "table" or "form")
                    {
                        if (sb.Length > 0 && sb[sb.Length - 1] != '\n') sb.Append('\n');
                        stack.Push((current, true));
                    }
                }
                for (int i = current.Children.Count - 1; i >= 0; i--) stack.Push((current.Children[i], false));
            }
            return sb.ToString().Trim('\n');
        }

        private void DefineDocument()
        {
            Getter("Document", "documentElement", n => Wrap(DocumentElement(n)));
            Getter("Document", "head", n => Wrap(Head(n)));
            Getter("Document", "body", n => Wrap(Body(n)));
            Getter("Document", "scrollingElement", n => Wrap(DocumentElement(n)));
            Getter("Document", "doctype", n => JsValue.Null);
            Accessor("Document", "title", n => GetTitle(n), (n, v) => SetTitle(n, ToStr(v)));
            Getter("Document", "activeElement", n => ReferenceEquals(n, Document) ? Wrap(ActiveElement != null && IsConnected(ActiveElement) ? ActiveElement : Body(n)) : JsValue.Null);
            Getter("Document", "currentScript", n => Wrap(CurrentScript));
            Accessor("Document", "dir", n => DocumentElement(n)?.GetAttribute("dir") ?? string.Empty, (n, v) => { DomNode html = DocumentElement(n); if (html != null) SetAttribute(html, "dir", ToStr(v)); });

            Getter("Document", "forms", n => NewCollection("HTMLCollection", () => ElementsByTagName(n, "form")));
            Getter("Document", "images", n => NewCollection("HTMLCollection", () => ElementsByTagName(n, "img")));
            Getter("Document", "scripts", n => NewCollection("HTMLCollection", () => ElementsByTagName(n, "script")));
            Getter("Document", "embeds", n => NewCollection("HTMLCollection", () => ElementsByTagName(n, "embed")));
            Getter("Document", "plugins", n => NewCollection("HTMLCollection", () => ElementsByTagName(n, "embed")));
            Getter("Document", "links", n => NewCollection("HTMLCollection", () =>
                n.Descendants().Where(e => e.IsElement && (e.TagName == "a" || e.TagName == "area") && e.HasAttribute("href")).ToList()));

            Method("Document", "createElement", 1, (n, a) =>
            {
                string tag = Arg(a, 0);
                if (!IsValidAttributeName(tag)) throw DomError("InvalidCharacterError", $"Failed to execute 'createElement' on 'Document': The tag name provided ('{tag}') is not a valid name.");
                DomNode element = NewNode(DomNode.CreateElement(tag), n);
                if (a.Length > 1 && a[1].IsObject)
                {
                    JsValue isValue = a[1].AsObject.Get("is");
                    if (!isValue.IsNullish) element.SetAttribute("is", ToStr(isValue));
                }
                if (_definitions.Count > 0) TryUpgrade(element);
                return Wrap(element);
            });
            Method("Document", "createElementNS", 2, (n, a) =>
            {
                string ns = a.Length > 0 && !a[0].IsNullish ? ToStr(a[0]) : null;
                string qualified = Arg(a, 1);
                DomNode element = NewNode(DomNode.CreateElementNS(ns == DomNode.SvgNamespace ? ns : null, LocalName(qualified)), n);
                if (ns == null || ns == DomNode.HtmlNamespace)
                {
                    if (_definitions.Count > 0) TryUpgrade(element);
                }
                return Wrap(element);
            });
            Method("Document", "createTextNode", 1, (n, a) => Wrap(NewNode(DomNode.CreateText(Arg(a, 0)), n)));
            Method("Document", "createComment", 1, (n, a) => Wrap(NewNode(DomNode.CreateComment(Arg(a, 0)), n)));
            Method("Document", "createCDATASection", 1, (n, a) => Wrap(NewNode(DomNode.CreateText(Arg(a, 0)), n)));
            Method("Document", "createDocumentFragment", 0, (n, a) => Wrap(NewNode(DomNode.CreateDocumentFragment(), n)));
            Method("Document", "importNode", 2, (n, a) =>
            {
                DomNode source = NodeArg(a, 0, "importNode", "Document");
                if (source.IsDocument) throw DomError("NotSupportedError", "Failed to execute 'importNode' on 'Document': The node provided is a document, which may not be imported.");
                DomNode copy = CloneNode(source, ArgBool(a, 1));
                copy.OwnerDocument = n;
                return Wrap(copy);
            });
            Method("Document", "adoptNode", 1, (n, a) =>
            {
                DomNode node = NodeArg(a, 0, "adoptNode", "Document");
                if (node.IsDocument) throw DomError("NotSupportedError", "Failed to execute 'adoptNode' on 'Document': The node provided is a document, which may not be adopted.");
                Remove(node);
                node.OwnerDocument = n;
                return Wrap(node);
            });
            Method("Document", "getElementById", 1, (n, a) => Wrap(GetElementById(n, Arg(a, 0))));
            Method("Document", "getElementsByName", 1, (n, a) =>
            {
                string name = Arg(a, 0);
                return NewCollection("NodeList", () => n.Descendants().Where(e => e.IsElement && e.GetAttribute("name") == name).ToList());
            });
            Method("Document", "write", 0, (n, a) => { if (ReferenceEquals(n, Document)) Write(string.Concat(a.Select(ToStr))); return JsValue.Undefined; });
            Method("Document", "writeln", 0, (n, a) => { if (ReferenceEquals(n, Document)) Write(string.Concat(a.Select(ToStr)) + "\n"); return JsValue.Undefined; });
            Method("Document", "open", 0, (n, a) => Wrap(n));
            Method("Document", "close", 0, (n, a) => JsValue.Undefined);
            Method("Document", "elementFromPoint", 2, (n, a) => JsValue.Null);
            Method("Document", "elementsFromPoint", 2, (n, a) => _engine.CreateArray());
            Method("Document", "execCommand", 1, (n, a) => false);
            Method("Document", "queryCommandSupported", 1, (n, a) => false);
            Method("Document", "queryCommandEnabled", 1, (n, a) => false);

            SetConstructor("Document", (a, nt) => WrapWithPrototype(DomNode.CreateDocument(), nt, "Document"));
        }

        private void DefineSpecificElements()
        {
            void Html(string name) => DefineInterface(name, "HTMLElement");

            foreach (string name in HtmlInterfaces.Values.Distinct())
            {
                if (name == "HTMLElement" || name == "HTMLAudioElement" || name == "HTMLVideoElement") continue;
                Html(name);
            }
            Html("HTMLMediaElement");
            DefineInterface("HTMLAudioElement", "HTMLMediaElement");
            DefineInterface("HTMLVideoElement", "HTMLMediaElement");

            // <a> and <area>: href and its parts
            foreach (string iface in new[] { "HTMLAnchorElement", "HTMLAreaElement" })
            {
                ReflectUrl(iface, "href");
                ReflectString(iface, "target", "rel", "download", "hreflang", "type", "referrerPolicy=referrerpolicy", "ping");
                foreach (string part in new[] { "protocol", "host", "hostname", "port", "pathname", "search", "hash", "origin", "username", "password" })
                {
                    string urlPart = part;
                    Getter(iface, urlPart, n => UrlPart(ResolveUrl(n.GetAttribute("href")), urlPart, n.HasAttribute("href")));
                }
                Method(iface, "toString", 0, (n, a) => n.HasAttribute("href") ? ResolveUrl(n.GetAttribute("href")) : string.Empty);
            }
            Accessor("HTMLAnchorElement", "text", n => n.GetTextContent(), (n, v) => SetTextContent(n, ToStr(v)));
            ReflectString("HTMLAreaElement", "alt", "coords", "shape");

            // <input>
            Accessor("HTMLInputElement", "type", n => InputType(n), (n, v) => SetAttribute(n, "type", ToStr(v)));
            Accessor("HTMLInputElement", "value", n => InputValue(n), (n, v) =>
            {
                string type = InputType(n);
                string value = NullToEmpty(v);
                if (type is "checkbox" or "radio") { SetAttribute(n, "value", value); return; }
                n.FormValue = value;
                n.FormValueSerial++;
                Changed(n);
            });
            Accessor("HTMLInputElement", "defaultValue", n => n.GetAttribute("value"), (n, v) => SetAttribute(n, "value", ToStr(v)));
            Accessor("HTMLInputElement", "checked", n => IsChecked(n), (n, v) => SetChecked(n, TypeConverter.ToBoolean(v), render: true));
            Accessor("HTMLInputElement", "defaultChecked", n => n.HasAttribute("checked"), (n, v) =>
            {
                if (TypeConverter.ToBoolean(v)) SetAttribute(n, "checked", string.Empty); else RemoveAttribute(n, "checked");
            });
            Accessor("HTMLInputElement", "indeterminate", n => false, (n, v) => { });
            Accessor("HTMLInputElement", "valueAsNumber", n =>
                double.TryParse(InputValue(n), NumberStyles.Float, CultureInfo.InvariantCulture, out double number) ? number : double.NaN,
                (n, v) =>
                {
                    n.FormValue = NumberFormatter.ToJsString(TypeConverter.ToNumber(_realm, v));
                    n.FormValueSerial++;
                    Changed(n);
                });
            ReflectString("HTMLInputElement", "name", "placeholder", "min", "max", "step", "pattern", "accept", "alt", "autocomplete",
                "dirName=dirname", "formAction=formaction", "formEnctype=formenctype", "formMethod=formmethod", "formTarget=formtarget", "list");
            ReflectUrl("HTMLInputElement", "src");
            ReflectBool("HTMLInputElement", "disabled", "readOnly=readonly", "required", "multiple", "formNoValidate=formnovalidate");
            ReflectLong("HTMLInputElement", "maxLength=maxlength", -1, 0);
            ReflectLong("HTMLInputElement", "minLength=minlength", -1, 0);
            ReflectLong("HTMLInputElement", "size", 20, 1);
            Getter("HTMLInputElement", "files", n => InputType(n) == "file" ? _engine.CreateArray() : JsValue.Null);
            Accessor("HTMLInputElement", "selectionStart", n => InputValue(n).Length, (n, v) => { });
            Accessor("HTMLInputElement", "selectionEnd", n => InputValue(n).Length, (n, v) => { });
            Accessor("HTMLInputElement", "selectionDirection", n => "none", (n, v) => { });
            Method("HTMLInputElement", "select", 0, (n, a) => JsValue.Undefined);
            Method("HTMLInputElement", "setSelectionRange", 2, (n, a) => JsValue.Undefined);
            Method("HTMLInputElement", "setRangeText", 1, (n, a) => JsValue.Undefined);
            Method("HTMLInputElement", "stepUp", 0, (n, a) => JsValue.Undefined);
            Method("HTMLInputElement", "stepDown", 0, (n, a) => JsValue.Undefined);
            Method("HTMLInputElement", "showPicker", 0, (n, a) => JsValue.Undefined);

            // <textarea>
            Accessor("HTMLTextAreaElement", "value", n => TextAreaValue(n), (n, v) =>
            {
                n.FormValue = NullToEmpty(v);
                n.FormValueSerial++;
                Changed(n);
            });
            Accessor("HTMLTextAreaElement", "defaultValue", n => n.GetTextContent(), (n, v) => SetTextContent(n, ToStr(v)));
            Getter("HTMLTextAreaElement", "type", n => "textarea");
            Getter("HTMLTextAreaElement", "textLength", n => TextAreaValue(n).Length);
            ReflectString("HTMLTextAreaElement", "name", "placeholder", "wrap", "autocomplete", "dirName=dirname");
            ReflectBool("HTMLTextAreaElement", "disabled", "readOnly=readonly", "required");
            ReflectLong("HTMLTextAreaElement", "rows", 2, 1);
            ReflectLong("HTMLTextAreaElement", "cols", 20, 1);
            ReflectLong("HTMLTextAreaElement", "maxLength=maxlength", -1, 0);
            ReflectLong("HTMLTextAreaElement", "minLength=minlength", -1, 0);
            Accessor("HTMLTextAreaElement", "selectionStart", n => TextAreaValue(n).Length, (n, v) => { });
            Accessor("HTMLTextAreaElement", "selectionEnd", n => TextAreaValue(n).Length, (n, v) => { });
            Method("HTMLTextAreaElement", "select", 0, (n, a) => JsValue.Undefined);
            Method("HTMLTextAreaElement", "setSelectionRange", 2, (n, a) => JsValue.Undefined);

            // <select> and <option>
            Accessor("HTMLSelectElement", "value", n => SelectedOptions(n).Select(OptionValue).FirstOrDefault() ?? string.Empty, (n, v) => SelectValue(n, ToStr(v), fromScript: true));
            Accessor("HTMLSelectElement", "selectedIndex", n =>
            {
                List<DomNode> selected = SelectedOptions(n);
                return selected.Count == 0 ? -1 : Options(n).IndexOf(selected[0]);
            }, (n, v) => SelectIndex(n, (int)TypeConverter.ToNumber(_realm, v)));
            Getter("HTMLSelectElement", "options", n => NewCollection("HTMLCollection", () => Options(n)));
            Getter("HTMLSelectElement", "selectedOptions", n => NewCollection("HTMLCollection", () => SelectedOptions(n)));
            Accessor("HTMLSelectElement", "length", n => Options(n).Count, (n, v) => { });
            Getter("HTMLSelectElement", "type", n => n.HasAttribute("multiple") ? "select-multiple" : "select-one");
            ReflectString("HTMLSelectElement", "name", "autocomplete");
            ReflectBool("HTMLSelectElement", "disabled", "multiple", "required");
            ReflectLong("HTMLSelectElement", "size", 0, 0);
            Method("HTMLSelectElement", "item", 1, (n, a) =>
            {
                List<DomNode> options = Options(n);
                int index = (int)TypeConverter.ToNumber(_realm, Realm.Arg(a, 0));
                return index >= 0 && index < options.Count ? Wrap(options[index]) : JsValue.Null;
            });
            Method("HTMLSelectElement", "namedItem", 1, (n, a) =>
            {
                string key = Arg(a, 0);
                return Wrap(Options(n).FirstOrDefault(o => o.GetAttribute("id") == key || o.GetAttribute("name") == key));
            });
            Method("HTMLSelectElement", "add", 2, (n, a) =>
            {
                DomNode option = NodeArg(a, 0, "add", "HTMLSelectElement");
                DomNode before = null;
                if (a.Length > 1 && !a[1].IsNullish)
                {
                    before = NodeOf(a[1]);
                    if (before == null)
                    {
                        List<DomNode> options = Options(n);
                        int index = (int)TypeConverter.ToNumber(_realm, a[1]);
                        before = index >= 0 && index < options.Count ? options[index] : null;
                    }
                }
                InsertBefore(before?.Parent ?? n, option, before);
                return JsValue.Undefined;
            });
            Method("HTMLSelectElement", "remove", 1, (n, a) =>
            {
                if (a.Length == 0) { Remove(n); return JsValue.Undefined; }
                List<DomNode> options = Options(n);
                int index = (int)TypeConverter.ToNumber(_realm, a[0]);
                if (index >= 0 && index < options.Count) Remove(options[index]);
                return JsValue.Undefined;
            });

            Accessor("HTMLOptionElement", "value", n => OptionValue(n), (n, v) => SetAttribute(n, "value", ToStr(v)));
            Accessor("HTMLOptionElement", "text", n => CollapseSpaces(n.GetTextContent()), (n, v) => SetTextContent(n, ToStr(v)));
            Accessor("HTMLOptionElement", "label", n => n.HasAttribute("label") ? n.GetAttribute("label") : CollapseSpaces(n.GetTextContent()), (n, v) => SetAttribute(n, "label", ToStr(v)));
            Accessor("HTMLOptionElement", "selected", n =>
            {
                DomNode select = n.Parent == null ? null : (n.Parent.TagName == "select" ? n.Parent : n.Parent.Parent?.TagName == "select" ? n.Parent.Parent : null);
                return select != null ? SelectedOptions(select).Contains(n) : n.FormSelected ?? n.HasAttribute("selected");
            }, (n, v) =>
            {
                bool selected = TypeConverter.ToBoolean(v);
                DomNode select = n.Parent == null ? null : (n.Parent.TagName == "select" ? n.Parent : n.Parent.Parent?.TagName == "select" ? n.Parent.Parent : null);
                if (select != null && selected && !select.HasAttribute("multiple"))
                {
                    foreach (DomNode option in Options(select)) option.FormSelected = false;
                }
                n.FormSelected = selected;
                if (select != null) { select.FormValueSerial++; Changed(select); }
            });
            ReflectBool("HTMLOptionElement", "defaultSelected=selected", "disabled");
            Getter("HTMLOptionElement", "index", n =>
            {
                DomNode select = n.Parent == null ? null : (n.Parent.TagName == "select" ? n.Parent : n.Parent.Parent);
                return select == null ? 0 : Math.Max(0, Options(select).IndexOf(n));
            });
            SetConstructor("HTMLOptionElement", (a, nt) =>
            {
                DomNode option = NewNode(DomNode.CreateElement("option"), Document);
                string text = ArgOr(a, 0, string.Empty);
                if (text.Length > 0) option.InsertChild(0, DomNode.CreateText(text));
                if (a.Length > 1 && !a[1].IsUndefined) option.SetAttribute("value", ToStr(a[1]));
                if (ArgBool(a, 2)) option.SetAttribute("selected", string.Empty);
                if (ArgBool(a, 3)) option.FormSelected = true;
                return Wrap(option);
            });
            _engine.Global.DefineData("Option", _ctors["HTMLOptionElement"]);
            ReflectString("HTMLOptGroupElement", "label");
            ReflectBool("HTMLOptGroupElement", "disabled");

            // <button>
            Accessor("HTMLButtonElement", "type", n =>
            {
                string type = n.GetAttribute("type").Trim().ToLowerInvariant();
                return type is "button" or "reset" ? type : "submit";
            }, (n, v) => SetAttribute(n, "type", ToStr(v)));
            ReflectString("HTMLButtonElement", "name", "value", "formAction=formaction", "formMethod=formmethod", "formTarget=formtarget", "formEnctype=formenctype");
            ReflectBool("HTMLButtonElement", "disabled", "formNoValidate=formnovalidate");

            // .form, .labels, validity on every form-associated element
            foreach (string iface in new[] { "HTMLInputElement", "HTMLTextAreaElement", "HTMLSelectElement", "HTMLButtonElement", "HTMLFieldSetElement", "HTMLOutputElement", "HTMLObjectElement", "HTMLLabelElement", "HTMLLegendElement", "HTMLOptionElement" })
            {
                Getter(iface, "form", n => Wrap(FormOf(n)));
            }
            foreach (string iface in new[] { "HTMLInputElement", "HTMLTextAreaElement", "HTMLSelectElement", "HTMLButtonElement", "HTMLFieldSetElement", "HTMLOutputElement" })
            {
                Getter(iface, "willValidate", n => !n.HasAttribute("disabled"));
                Getter(iface, "validationMessage", n => string.Empty);
                Getter(iface, "validity", n => Validity());
                Method(iface, "checkValidity", 0, (n, a) => true);
                Method(iface, "reportValidity", 0, (n, a) => true);
                Method(iface, "setCustomValidity", 1, (n, a) => JsValue.Undefined);
                Getter(iface, "labels", n => NewCollection("NodeList", () => Labels(n)));
            }

            // <form>
            Getter("HTMLFormElement", "elements", n => NewCollection("HTMLCollection", () => FormElements(n)));
            Getter("HTMLFormElement", "length", n => FormElements(n).Count);
            Accessor("HTMLFormElement", "action", n => n.HasAttribute("action") && n.GetAttribute("action").Trim().Length > 0 ? ResolveUrl(n.GetAttribute("action")) : _host.PageUrl,
                (n, v) => SetAttribute(n, "action", ToStr(v)));
            Accessor("HTMLFormElement", "method", n => n.GetAttribute("method").Trim().ToLowerInvariant() is "post" or "dialog" ? n.GetAttribute("method").Trim().ToLowerInvariant() : "get",
                (n, v) => SetAttribute(n, "method", ToStr(v)));
            Accessor("HTMLFormElement", "enctype", n => n.HasAttribute("enctype") ? n.GetAttribute("enctype") : "application/x-www-form-urlencoded", (n, v) => SetAttribute(n, "enctype", ToStr(v)));
            ReflectString("HTMLFormElement", "name", "target", "acceptCharset=accept-charset", "autocomplete", "rel");
            ReflectBool("HTMLFormElement", "noValidate=novalidate");
            Method("HTMLFormElement", "checkValidity", 0, (n, a) => true);
            Method("HTMLFormElement", "reportValidity", 0, (n, a) => true);
            Method("HTMLFormElement", "_homenetSubmit", 1, (n, a) => { SubmitForm(n, a.Length > 0 ? NodeOf(a[0]) : null); return JsValue.Undefined; });
            Method("HTMLFormElement", "_homenetReset", 0, (n, a) => { ResetForm(n); return JsValue.Undefined; });

            // <label>
            ReflectString("HTMLLabelElement", "htmlFor=for");
            Getter("HTMLLabelElement", "control", n => Wrap(LabelControl(n)));

            // <img> and new Image()
            ReflectUrl("HTMLImageElement", "src", "lowsrc");
            ReflectString("HTMLImageElement", "alt", "srcset", "sizes", "crossOrigin=crossorigin", "useMap=usemap", "loading", "decoding", "referrerPolicy=referrerpolicy", "fetchPriority=fetchpriority");
            ReflectBool("HTMLImageElement", "isMap=ismap");
            ReflectLong("HTMLImageElement", "width", 0, 0);
            ReflectLong("HTMLImageElement", "height", 0, 0);
            Getter("HTMLImageElement", "naturalWidth", n => 0);
            Getter("HTMLImageElement", "naturalHeight", n => 0);
            Getter("HTMLImageElement", "complete", n => true);
            Getter("HTMLImageElement", "currentSrc", n => n.HasAttribute("src") ? ResolveUrl(n.GetAttribute("src")) : string.Empty);
            SetConstructor("HTMLImageElement", (a, nt) =>
            {
                DomNode image = NewNode(DomNode.CreateElement("img"), Document);
                if (a.Length > 0 && !a[0].IsUndefined) image.SetAttribute("width", ToStr(a[0]));
                if (a.Length > 1 && !a[1].IsUndefined) image.SetAttribute("height", ToStr(a[1]));
                return Wrap(image);
            });
            _engine.Global.DefineData("Image", _ctors["HTMLImageElement"]);

            // <script>, <link>, <style>, <meta>, <base>, <title>
            ReflectUrl("HTMLScriptElement", "src");
            ReflectString("HTMLScriptElement", "type", "charset", "crossOrigin=crossorigin", "integrity", "referrerPolicy=referrerpolicy", "event", "htmlFor=for", "fetchPriority=fetchpriority");
            ReflectBool("HTMLScriptElement", "async", "defer", "noModule=nomodule");
            Accessor("HTMLScriptElement", "text", n => n.GetTextContent(), (n, v) => SetTextContent(n, ToStr(v)));
            ReflectUrl("HTMLLinkElement", "href");
            ReflectString("HTMLLinkElement", "rel", "media", "type", "as", "crossOrigin=crossorigin", "hreflang", "sizes", "integrity", "referrerPolicy=referrerpolicy", "imageSrcset=imagesrcset", "fetchPriority=fetchpriority");
            ReflectBool("HTMLLinkElement", "disabled");
            Getter("HTMLLinkElement", "sheet", n => JsValue.Null);
            ReflectString("HTMLStyleElement", "media", "type");
            ReflectBool("HTMLStyleElement", "disabled");
            ReflectString("HTMLMetaElement", "name", "content", "httpEquiv=http-equiv", "charset", "media");
            ReflectUrl("HTMLBaseElement", "href");
            ReflectString("HTMLBaseElement", "target");
            Accessor("HTMLTitleElement", "text", n => n.GetTextContent(), (n, v) => SetTextContent(n, ToStr(v)));

            // <template>
            Getter("HTMLTemplateElement", "content", n => Wrap(GetTemplateContent(n)));

            // <iframe>, <embed>, <object>
            ReflectUrl("HTMLIFrameElement", "src");
            ReflectString("HTMLIFrameElement", "name", "width", "height", "allow", "loading", "srcdoc", "referrerPolicy=referrerpolicy", "sandbox");
            ReflectBool("HTMLIFrameElement", "allowFullscreen=allowfullscreen");
            Getter("HTMLIFrameElement", "contentWindow", n => JsValue.Null);
            Getter("HTMLIFrameElement", "contentDocument", n => JsValue.Null);
            ReflectUrl("HTMLEmbedElement", "src");
            ReflectString("HTMLEmbedElement", "type", "width", "height");
            ReflectUrl("HTMLObjectElement", "data");
            ReflectString("HTMLObjectElement", "type", "name", "width", "height");

            // <audio>, <video>: no playback in HomeNet, but the API is there so pages don't break
            ReflectUrl("HTMLMediaElement", "src");
            ReflectString("HTMLMediaElement", "preload", "crossOrigin=crossorigin");
            ReflectBool("HTMLMediaElement", "autoplay", "loop", "controls", "defaultMuted=muted");
            Getter("HTMLMediaElement", "currentSrc", n => n.HasAttribute("src") ? ResolveUrl(n.GetAttribute("src")) : string.Empty);
            Getter("HTMLMediaElement", "paused", n => true);
            Getter("HTMLMediaElement", "ended", n => false);
            Getter("HTMLMediaElement", "seeking", n => false);
            Getter("HTMLMediaElement", "readyState", n => 0);
            Getter("HTMLMediaElement", "networkState", n => 0);
            Getter("HTMLMediaElement", "duration", n => double.NaN);
            Getter("HTMLMediaElement", "error", n => JsValue.Null);
            foreach (string name in new[] { "currentTime" }) Accessor("HTMLMediaElement", name, n => 0, (n, v) => { });
            Accessor("HTMLMediaElement", "volume", n => 1, (n, v) => { });
            Accessor("HTMLMediaElement", "playbackRate", n => 1, (n, v) => { });
            Accessor("HTMLMediaElement", "muted", n => n.HasAttribute("muted"), (n, v) => { });
            Method("HTMLMediaElement", "pause", 0, (n, a) => JsValue.Undefined);
            Method("HTMLMediaElement", "load", 0, (n, a) => JsValue.Undefined);
            Method("HTMLMediaElement", "canPlayType", 1, (n, a) => string.Empty);
            ReflectUrl("HTMLVideoElement", "poster");
            ReflectLong("HTMLVideoElement", "width", 0, 0);
            ReflectLong("HTMLVideoElement", "height", 0, 0);
            Getter("HTMLVideoElement", "videoWidth", n => 0);
            Getter("HTMLVideoElement", "videoHeight", n => 0);
            SetConstructor("HTMLAudioElement", (a, nt) =>
            {
                DomNode audio = NewNode(DomNode.CreateElement("audio"), Document);
                if (a.Length > 0 && !a[0].IsUndefined) audio.SetAttribute("src", ToStr(a[0]));
                return Wrap(audio);
            });
            _engine.Global.DefineData("Audio", _ctors["HTMLAudioElement"]);

            // <canvas>: no drawing yet
            ReflectLong("HTMLCanvasElement", "width", 300, 0);
            ReflectLong("HTMLCanvasElement", "height", 150, 0);
            Method("HTMLCanvasElement", "getContext", 1, (n, a) => JsValue.Null);
            Method("HTMLCanvasElement", "toDataURL", 0, (n, a) => "data:,");

            // <dialog>, <details>
            ReflectBool("HTMLDialogElement", "open");
            ReflectString("HTMLDialogElement", "returnValue=data-homenet-return-value");
            Method("HTMLDialogElement", "show", 0, (n, a) => { SetAttribute(n, "open", string.Empty); return JsValue.Undefined; });
            Method("HTMLDialogElement", "showModal", 0, (n, a) => { SetAttribute(n, "open", string.Empty); return JsValue.Undefined; });
            Method("HTMLDialogElement", "close", 1, (n, a) =>
            {
                if (!n.HasAttribute("open")) return JsValue.Undefined;
                if (a.Length > 0 && !a[0].IsUndefined) SetAttribute(n, "data-homenet-return-value", ToStr(a[0]));
                RemoveAttribute(n, "open");
                FireEvent(n, "close");
                return JsValue.Undefined;
            });
            ReflectBool("HTMLDetailsElement", "open");
            ReflectString("HTMLDetailsElement", "name");

            // Lists, tables, the rest
            ReflectLong("HTMLLIElement", "value", 0);
            ReflectLong("HTMLOListElement", "start", 1);
            ReflectBool("HTMLOListElement", "reversed");
            ReflectString("HTMLOListElement", "type");
            ReflectLong("HTMLTableCellElement", "colSpan=colspan", 1, 1);
            ReflectLong("HTMLTableCellElement", "rowSpan=rowspan", 1, 0);
            ReflectString("HTMLTableCellElement", "headers", "scope", "abbr");
            Getter("HTMLTableCellElement", "cellIndex", n => n.Parent == null ? -1 : ElementChildren(n.Parent).Where(c => c.TagName is "td" or "th").ToList().IndexOf(n));
            Getter("HTMLTableRowElement", "cells", n => NewCollection("HTMLCollection", () => ElementChildren(n).Where(c => c.TagName is "td" or "th").ToList()));
            Getter("HTMLTableRowElement", "rowIndex", n =>
            {
                DomNode table = n.Parent;
                while (table != null && table.TagName != "table") table = table.Parent;
                return table == null ? -1 : TableRows(table).IndexOf(n);
            });
            Getter("HTMLTableSectionElement", "rows", n => NewCollection("HTMLCollection", () => ElementChildren(n).Where(c => c.TagName == "tr").ToList()));
            Getter("HTMLTableElement", "rows", n => NewCollection("HTMLCollection", () => TableRows(n)));
            Getter("HTMLTableElement", "tBodies", n => NewCollection("HTMLCollection", () => ElementChildren(n).Where(c => c.TagName == "tbody").ToList()));
            Getter("HTMLTableElement", "tHead", n => Wrap(ElementChildren(n).FirstOrDefault(c => c.TagName == "thead")));
            Getter("HTMLTableElement", "tFoot", n => Wrap(ElementChildren(n).FirstOrDefault(c => c.TagName == "tfoot")));
            Getter("HTMLTableElement", "caption", n => Wrap(ElementChildren(n).FirstOrDefault(c => c.TagName == "caption")));
            ReflectString("HTMLQuoteElement", "cite");
            ReflectString("HTMLTimeElement", "dateTime=datetime");
            ReflectString("HTMLDataElement", "value");
            ReflectString("HTMLSlotElement", "name");
            ReflectUrl("HTMLSourceElement", "src");
            ReflectString("HTMLSourceElement", "srcset", "sizes", "type", "media");
            ReflectUrl("HTMLTrackElement", "src");
            ReflectString("HTMLTrackElement", "kind", "srclang", "label");
            ReflectBool("HTMLTrackElement", "default");
            ReflectBool("HTMLFieldSetElement", "disabled");
            ReflectString("HTMLFieldSetElement", "name");
            Getter("HTMLFieldSetElement", "elements", n => NewCollection("HTMLCollection", () => n.Descendants().Where(IsListedControl).ToList()));
            Getter("HTMLFieldSetElement", "type", n => "fieldset");
            ReflectString("HTMLOutputElement", "name");
            Accessor("HTMLOutputElement", "value", n => n.GetTextContent(), (n, v) => SetTextContent(n, ToStr(v)));
            Accessor("HTMLProgressElement", "value", n => ParseDouble(n.GetAttribute("value"), 0), (n, v) => SetAttribute(n, "value", NumberFormatter.ToJsString(TypeConverter.ToNumber(_realm, v))));
            Accessor("HTMLProgressElement", "max", n => ParseDouble(n.GetAttribute("max"), 1), (n, v) => SetAttribute(n, "max", NumberFormatter.ToJsString(TypeConverter.ToNumber(_realm, v))));
            Getter("HTMLProgressElement", "position", n => n.HasAttribute("value") ? ParseDouble(n.GetAttribute("value"), 0) / ParseDouble(n.GetAttribute("max"), 1) : -1);
            ReflectString("HTMLHtmlElement", "version");
            ReflectString("HTMLBodyElement", "bgColor=bgcolor", "text", "link", "vLink=vlink", "aLink=alink", "background");
            ReflectString("HTMLDivElement", "align");
            ReflectString("HTMLParagraphElement", "align");
            ReflectString("HTMLHeadingElement", "align");
            ReflectString("HTMLHRElement", "align", "color", "size", "width");
            ReflectBool("HTMLHRElement", "noShade=noshade");
            ReflectLong("HTMLPreElement", "width", 0);
        }

        private static double ParseDouble(string text, double fallback) =>
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ? value : fallback;

        private static List<DomNode> TableRows(DomNode table)
        {
            var rows = new List<DomNode>();
            foreach (DomNode child in ElementChildren(table))
            {
                if (child.TagName == "tr") rows.Add(child);
                else if (child.TagName is "thead" or "tbody" or "tfoot") rows.AddRange(ElementChildren(child).Where(c => c.TagName == "tr"));
            }
            return rows;
        }

        private JsObject Validity()
        {
            JsObject validity = _engine.CreateObject();
            foreach (string flag in new[] { "valueMissing", "typeMismatch", "patternMismatch", "tooLong", "tooShort", "rangeUnderflow", "rangeOverflow", "stepMismatch", "badInput", "customError" })
            {
                validity.Set(flag, false);
            }
            validity.Set("valid", true);
            return validity;
        }

        private DomNode LabelControl(DomNode label)
        {
            string forId = label.GetAttribute("for");
            if (forId.Length > 0) return GetElementById(label.Root, forId);
            return label.Descendants().FirstOrDefault(n => n.IsElement && (n.TagName is "button" or "meter" or "output" or "progress" or "select" or "textarea" || (n.TagName == "input" && InputType(n) != "hidden")));
        }

        private List<DomNode> Labels(DomNode control) =>
            control.Root.Descendants().Where(n => n.IsElement && n.TagName == "label" && ReferenceEquals(LabelControl(n), control)).ToList();

        private static string UrlPart(string href, string part, bool hasHref)
        {
            if (!hasHref || !Uri.TryCreate(href, UriKind.Absolute, out Uri uri)) return string.Empty;
            bool defaultPort = uri.IsDefaultPort || uri.Port < 0;
            string host = uri.IsFile ? string.Empty : (defaultPort ? uri.IdnHost : uri.IdnHost + ":" + uri.Port.ToString(CultureInfo.InvariantCulture));
            string[] userInfo = uri.UserInfo.Split(':', 2);
            return part switch
            {
                "protocol" => uri.Scheme + ":",
                "host" => host,
                "hostname" => uri.IsFile ? string.Empty : uri.IdnHost,
                "port" => defaultPort || uri.IsFile ? string.Empty : uri.Port.ToString(CultureInfo.InvariantCulture),
                "pathname" => uri.AbsolutePath,
                "search" => uri.Query.Length > 1 ? uri.Query : string.Empty,
                "hash" => uri.Fragment.Length > 1 ? uri.Fragment : string.Empty,
                "origin" => uri.IsFile ? "null" : uri.Scheme + "://" + host,
                "username" => userInfo[0],
                "password" => userInfo.Length > 1 ? userInfo[1] : string.Empty,
                _ => string.Empty
            };
        }

        private void DefineSvg()
        {
            DefineInterface("SVGElement", "Element");
            DefineInterface("SVGGraphicsElement", "SVGElement");
            DefineInterface("SVGSVGElement", "SVGGraphicsElement");
            Getter("SVGElement", "dataset", n =>
            {
                NodeState state = State(n);
                return state.Dataset ??= new DomStringMap(_protos["DOMStringMap"], this, n);
            });
            Getter("SVGElement", "ownerSVGElement", n =>
            {
                for (DomNode node = n.Parent; node != null; node = node.Parent)
                {
                    if (node.IsElement && node.TagName == "svg" && node.Namespace == DomNode.SvgNamespace) return Wrap(node);
                }
                return JsValue.Null;
            });
            Getter("SVGElement", "viewportElement", n => JsValue.Null);
            Method("SVGGraphicsElement", "getBBox", 0, (n, a) => CreateRect(0, 0, 0, 0));
            Method("SVGGraphicsElement", "getCTM", 0, (n, a) => JsValue.Null);
            Method("SVGGraphicsElement", "getScreenCTM", 0, (n, a) => JsValue.Null);
            Method("SVGSVGElement", "createSVGPoint", 0, (n, a) =>
            {
                JsObject point = _engine.CreateObject();
                point.Set("x", 0);
                point.Set("y", 0);
                return point;
            });
        }

        // ================================================================== natives for the DOM prelude

        // The object the browser prelude gets as native.dom
        public JsObject CreateNativeApi()
        {
            JsObject api = _engine.CreateObject();
            JsObject ctors = _engine.CreateObject();
            foreach (var pair in _ctors) ctors.Set(pair.Key, pair.Value);
            api.Set("ctors", ctors);
            api.Set("document", Wrap(Document));

            void Fn(string name, int length, NativeCall body) => api.Set(name, _engine.CreateFunction(name, body, length));

            Fn("setHooks", 3, (t, a) =>
            {
                _mutationHook = Realm.Arg(a, 0).AsFunction;
                _fireHook = Realm.Arg(a, 1).AsFunction;
                _uiHook = Realm.Arg(a, 2).AsFunction;
                return JsValue.Undefined;
            });
            Fn("setObserving", 1, (t, a) => { _observing = ArgBool(a, 0); return JsValue.Undefined; });
            Fn("isNode", 1, (t, a) => a.Length > 0 && NodeOf(a[0]) != null);
            Fn("defineElement", 6, (t, a) =>
            {
                DefineCustomElement(Arg(a, 0), Realm.Arg(a, 1), Realm.Arg(a, 2).IsObject ? Realm.Arg(a, 2).AsObject : _protos["HTMLElement"],
                    a.Length > 3 && !a[3].IsNullish ? ToStr(a[3]) : null, Realm.Arg(a, 4), ArgBool(a, 5));
                return JsValue.Undefined;
            });
            Fn("isDefined", 1, (t, a) => _definitions.ContainsKey(Arg(a, 0).ToLowerInvariant()));
            Fn("upgrade", 1, (t, a) =>
            {
                DomNode root = NodeArg(a, 0, "upgrade", "CustomElementRegistry");
                foreach (DomNode node in Inclusive(root).Where(n => n.IsElement).ToList()) TryUpgrade(node);
                return JsValue.Undefined;
            });
            Fn("setCheckedQuiet", 2, (t, a) =>
            {
                DomNode input = NodeArg(a, 0, "setCheckedQuiet");
                SetChecked(input, ArgBool(a, 1), render: false);
                return JsValue.Undefined;
            });
            Fn("isChecked", 1, (t, a) => IsChecked(NodeArg(a, 0, "isChecked")));
            Fn("focus", 1, (t, a) =>
            {
                DomNode element = NodeArg(a, 0, "focus");
                if (!IsFocusable(element) || !IsConnected(element)) return false;
                if (ReferenceEquals(ActiveElement, element)) return false;
                ActiveElement = element;
                RequestFocus(element);
                return true;
            });
            Fn("blur", 1, (t, a) =>
            {
                DomNode element = NodeArg(a, 0, "blur");
                if (!ReferenceEquals(ActiveElement, element)) return false;
                ActiveElement = null;
                return true;
            });
            Fn("activeElement", 0, (t, a) => Wrap(ActiveElement));
            Fn("createHTMLDocument", 1, (t, a) => Wrap(CreateHtmlDocument(a.Length > 0 && !a[0].IsUndefined ? ToStr(a[0]) : null)));
            Fn("parseHTML", 1, (t, a) => Wrap(ParseDocument(Arg(a, 0))));
            Fn("parseFragment", 2, (t, a) =>
            {
                DomNode context = a.Length > 1 ? NodeOf(a[1]) : null;
                return Wrap(ParseFragmentFor(context ?? Body(Document) ?? Document, Arg(a, 0)));
            });
            Fn("resolveUrl", 1, (t, a) => ResolveUrl(Arg(a, 0)));
            Fn("log", 2, (t, a) => { _host.Log(Arg(a, 0), Arg(a, 1)); return JsValue.Undefined; });
            AddStyleNatives(api);
            return api;
        }
    }
}
