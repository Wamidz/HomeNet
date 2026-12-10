// stub-dom.js: a small fake browser environment for running real web bundles in the HomeScript CLI.
//
//   homescript run samples/stub-dom.js runtime.js vendors.js main.js samples/report-dom.js --time --virtual-time
//
// It builds an in-memory DOM tree (no layout, no CSS) with just enough of the browser API surface for React,
// Emotion/MUI, react-router and typical app code to run: elements, text and comment nodes, attributes, style
// objects, events, a document with head/body/#root, style sheets, window.location/history/navigator/storage,
// matchMedia, requestAnimationFrame and a fetch that answers every request with an empty 200 JSON response.
// Timers (setTimeout and friends) come from the CLI host. Written in ES5 so it only needs what HomeScript parses.
(function (global) {
    'use strict';

    var stats = { created: 0, listeners: 0, fetches: [], cssRules: 0 };

    function defineHidden(obj, name, value) {
        Object.defineProperty(obj, name, { value: value, writable: true, configurable: true, enumerable: false });
    }

    function inherit(Child, Parent) {
        Child.prototype = Object.create(Parent.prototype);
        defineHidden(Child.prototype, 'constructor', Child);
        Object.setPrototypeOf(Child, Parent);
    }

    // ---- Events -------------------------------------------------------------------------------------------
    function EventTarget() {
        defineHidden(this, '_listeners', {});
    }
    EventTarget.prototype.addEventListener = function (type, fn, options) {
        if (!fn) return;
        var list = this._listeners[type] || (this._listeners[type] = []);
        var capture = typeof options === 'boolean' ? options : !!(options && options.capture);
        for (var i = 0; i < list.length; i++) if (list[i].fn === fn && list[i].capture === capture) return;
        list.push({ fn: fn, capture: capture, once: !!(options && options.once) });
        stats.listeners++;
    };
    EventTarget.prototype.removeEventListener = function (type, fn, options) {
        var list = this._listeners[type];
        if (!list) return;
        var capture = typeof options === 'boolean' ? options : !!(options && options.capture);
        for (var i = 0; i < list.length; i++) {
            if (list[i].fn === fn && list[i].capture === capture) { list.splice(i, 1); return; }
        }
    };
    EventTarget.prototype._invoke = function (event, capturePhase) {
        var list = this._listeners[event.type];
        if (!list) return;
        list = list.slice();
        event.currentTarget = this;
        for (var i = 0; i < list.length && !event._stopImmediate; i++) {
            var l = list[i];
            if (l.capture !== capturePhase && event.eventPhase !== 2) continue;
            if (l.once) this.removeEventListener(event.type, l.fn, l.capture);
            if (typeof l.fn === 'function') l.fn.call(this, event);
            else if (l.fn && typeof l.fn.handleEvent === 'function') l.fn.handleEvent(event);
        }
    };
    EventTarget.prototype.dispatchEvent = function (event) {
        var path = [];
        for (var n = this.parentNode; n; n = n.parentNode) path.push(n);
        if (this.nodeType === 9 || path.length && path[path.length - 1].nodeType === 9) path.push(global);
        event.target = this;
        event.eventPhase = 1;
        for (var i = path.length - 1; i >= 0 && !event._stop; i--) path[i]._invoke(event, true);
        event.eventPhase = 2;
        if (!event._stop) this._invoke(event, true);
        if (event.bubbles) {
            event.eventPhase = 3;
            for (var j = 0; j < path.length && !event._stop; j++) path[j]._invoke(event, false);
        }
        event.eventPhase = 0;
        event.currentTarget = null;
        return !event.defaultPrevented;
    };

    function Event(type, init) {
        this.type = String(type);
        this.bubbles = !!(init && init.bubbles);
        this.cancelable = !!(init && init.cancelable);
        this.composed = !!(init && init.composed);
        this.defaultPrevented = false;
        this.timeStamp = Date.now();
        this.isTrusted = false;
        this.target = null;
        this.currentTarget = null;
        this.eventPhase = 0;
    }
    Event.prototype.preventDefault = function () { if (this.cancelable) this.defaultPrevented = true; };
    Event.prototype.stopPropagation = function () { this._stop = true; };
    Event.prototype.stopImmediatePropagation = function () { this._stop = true; this._stopImmediate = true; };
    Event.prototype.composedPath = function () { return []; };

    function CustomEvent(type, init) { Event.call(this, type, init); this.detail = init && init.detail !== undefined ? init.detail : null; }
    inherit(CustomEvent, Event);
    function UIEvent(type, init) { Event.call(this, type, init); }
    inherit(UIEvent, Event);
    function MouseEvent(type, init) { UIEvent.call(this, type, init); init = init || {}; this.button = init.button || 0; this.clientX = init.clientX || 0; this.clientY = init.clientY || 0; }
    inherit(MouseEvent, UIEvent);
    function KeyboardEvent(type, init) { UIEvent.call(this, type, init); init = init || {}; this.key = init.key || ''; this.code = init.code || ''; }
    inherit(KeyboardEvent, UIEvent);
    function FocusEvent(type, init) { UIEvent.call(this, type, init); }
    inherit(FocusEvent, UIEvent);

    // ---- Nodes --------------------------------------------------------------------------------------------
    function Node() {
        EventTarget.call(this);
        defineHidden(this, 'childNodes', []);
        this.parentNode = null;
        stats.created++;
    }
    inherit(Node, EventTarget);
    Node.ELEMENT_NODE = 1; Node.TEXT_NODE = 3; Node.COMMENT_NODE = 8; Node.DOCUMENT_NODE = 9; Node.DOCUMENT_FRAGMENT_NODE = 11;
    Node.DOCUMENT_POSITION_DISCONNECTED = 1; Node.DOCUMENT_POSITION_PRECEDING = 2; Node.DOCUMENT_POSITION_FOLLOWING = 4;
    Node.DOCUMENT_POSITION_CONTAINS = 8; Node.DOCUMENT_POSITION_CONTAINED_BY = 16;

    Object.defineProperties(Node.prototype, {
        firstChild: { get: function () { return this.childNodes[0] || null; } },
        lastChild: { get: function () { return this.childNodes[this.childNodes.length - 1] || null; } },
        parentElement: { get: function () { return this.parentNode && this.parentNode.nodeType === 1 ? this.parentNode : null; } },
        nextSibling: { get: function () { return sibling(this, 1); } },
        previousSibling: { get: function () { return sibling(this, -1); } },
        isConnected: { get: function () { var n = this; while (n.parentNode) n = n.parentNode; return n.nodeType === 9; } },
        textContent: {
            get: function () {
                if (this.nodeType === 3 || this.nodeType === 8) return this.data;
                var s = '';
                for (var i = 0; i < this.childNodes.length; i++) if (this.childNodes[i].nodeType !== 8) s += this.childNodes[i].textContent;
                return s;
            },
            set: function (v) {
                if (this.nodeType === 3 || this.nodeType === 8) { this.data = String(v); return; }
                while (this.childNodes.length) this.removeChild(this.childNodes[0]);
                if (v !== null && v !== undefined && v !== '') this.appendChild(document.createTextNode(String(v)));
            }
        },
        nodeValue: {
            get: function () { return this.nodeType === 3 || this.nodeType === 8 ? this.data : null; },
            set: function (v) { if (this.nodeType === 3 || this.nodeType === 8) this.data = String(v); }
        }
    });

    function sibling(node, delta) {
        var p = node.parentNode;
        if (!p) return null;
        var i = p.childNodes.indexOf(node);
        return p.childNodes[i + delta] || null;
    }

    function detach(node) {
        if (node.parentNode) {
            var list = node.parentNode.childNodes;
            list.splice(list.indexOf(node), 1);
            node.parentNode = null;
        }
    }

    Node.prototype.appendChild = function (child) { return this.insertBefore(child, null); };
    Node.prototype.insertBefore = function (child, ref) {
        if (!child || !(child instanceof Node)) throw new TypeError("Failed to execute 'insertBefore' on 'Node': parameter 1 is not of type 'Node'.");
        if (child.nodeType === 11) {
            var kids = child.childNodes.slice();
            for (var k = 0; k < kids.length; k++) this.insertBefore(kids[k], ref);
            return child;
        }
        detach(child);
        var index = ref ? this.childNodes.indexOf(ref) : -1;
        if (ref && index < 0) throw new Error("NotFoundError: The node before which the new node is to be inserted is not a child of this node.");
        if (index < 0) this.childNodes.push(child); else this.childNodes.splice(index, 0, child);
        child.parentNode = this;
        return child;
    };
    Node.prototype.removeChild = function (child) {
        if (!child || child.parentNode !== this) throw new Error('NotFoundError: The node to be removed is not a child of this node.');
        detach(child);
        return child;
    };
    Node.prototype.replaceChild = function (newChild, oldChild) {
        this.insertBefore(newChild, oldChild);
        return this.removeChild(oldChild);
    };
    Node.prototype.remove = function () { detach(this); };
    Node.prototype.hasChildNodes = function () { return this.childNodes.length > 0; };
    Node.prototype.contains = function (other) {
        for (var n = other; n; n = n.parentNode) if (n === this) return true;
        return false;
    };
    Node.prototype.getRootNode = function () { var n = this; while (n.parentNode) n = n.parentNode; return n; };
    Node.prototype.compareDocumentPosition = function (other) {
        if (this === other) return 0;
        if (this.contains(other)) return 20;
        if (other.contains(this)) return 10;
        if (this.getRootNode() !== other.getRootNode()) return 1;
        var all = [];
        (function walk(n) { all.push(n); for (var i = 0; i < n.childNodes.length; i++) walk(n.childNodes[i]); })(this.getRootNode());
        return all.indexOf(other) < all.indexOf(this) ? 2 : 4;
    };
    Node.prototype.cloneNode = function (deep) {
        var copy;
        if (this.nodeType === 3) copy = document.createTextNode(this.data);
        else if (this.nodeType === 8) copy = document.createComment(this.data);
        else if (this.nodeType === 11) copy = document.createDocumentFragment();
        else {
            copy = document.createElementNS(this.namespaceURI, this.tagName.toLowerCase());
            for (var name in this._attrs) copy.setAttribute(name, this._attrs[name]);
        }
        if (deep) for (var i = 0; i < this.childNodes.length; i++) copy.appendChild(this.childNodes[i].cloneNode(true));
        return copy;
    };
    Node.prototype.normalize = function () { };
    Node.prototype.isSameNode = function (o) { return this === o; };

    function CharacterData(data) { Node.call(this); this.data = String(data); }
    inherit(CharacterData, Node);
    Object.defineProperty(CharacterData.prototype, 'length', { get: function () { return this.data.length; } });

    function Text(data) { CharacterData.call(this, data === undefined ? '' : data); }
    inherit(Text, CharacterData);
    Text.prototype.nodeType = 3;
    Text.prototype.nodeName = '#text';

    function Comment(data) { CharacterData.call(this, data === undefined ? '' : data); }
    inherit(Comment, CharacterData);
    Comment.prototype.nodeType = 8;
    Comment.prototype.nodeName = '#comment';

    function DocumentFragment() { Node.call(this); }
    inherit(DocumentFragment, Node);
    DocumentFragment.prototype.nodeType = 11;
    DocumentFragment.prototype.nodeName = '#document-fragment';

    // ---- Styles -------------------------------------------------------------------------------------------
    function cssName(prop) {
        if (prop.indexOf('--') === 0) return prop;
        return prop.replace(/[A-Z]/g, function (c) { return '-' + c.toLowerCase(); }).replace(/^ms-/, '-ms-');
    }

    function CSSStyleDeclaration() { defineHidden(this, '_props', {}); }
    CSSStyleDeclaration.prototype.setProperty = function (name, value) {
        if (value === null || value === undefined || value === '') delete this._props[name];
        else this._props[name] = String(value);
    };
    CSSStyleDeclaration.prototype.getPropertyValue = function (name) { return this._props[name] || ''; };
    CSSStyleDeclaration.prototype.removeProperty = function (name) { var v = this._props[name] || ''; delete this._props[name]; return v; };
    Object.defineProperty(CSSStyleDeclaration.prototype, 'cssText', {
        get: function () {
            var parts = [];
            for (var k in this._props) parts.push(k + ': ' + this._props[k] + ';');
            return parts.join(' ');
        },
        set: function (text) {
            this._props = {};
            String(text).split(';').forEach(function (decl) {
                var i = decl.indexOf(':');
                if (i > 0) this._props[decl.slice(0, i).trim()] = decl.slice(i + 1).trim();
            }, this);
        }
    });
    Object.defineProperty(CSSStyleDeclaration.prototype, 'length', { get: function () { return Object.keys(this._props).length; } });

    // Property-style access (el.style.marginTop = '4px') goes through accessors for the common properties.
    ['display', 'position', 'top', 'left', 'right', 'bottom', 'width', 'height', 'minWidth', 'minHeight', 'maxWidth',
        'maxHeight', 'margin', 'marginTop', 'marginRight', 'marginBottom', 'marginLeft', 'padding', 'paddingTop',
        'paddingRight', 'paddingBottom', 'paddingLeft', 'color', 'background', 'backgroundColor', 'border', 'opacity',
        'overflow', 'overflowX', 'overflowY', 'transform', 'transition', 'visibility', 'zIndex', 'cursor', 'fontSize',
        'fontWeight', 'fontFamily', 'lineHeight', 'textAlign', 'whiteSpace', 'boxSizing', 'pointerEvents', 'flex',
        'flexDirection', 'alignItems', 'justifyContent', 'gap', 'animation', 'WebkitTransform', 'MozTransform',
        'msTransform', 'WebkitTransition', 'userSelect', 'WebkitAppearance', 'outline', 'content', 'float', 'clip'
    ].forEach(function (prop) {
        var name = cssName(prop);
        Object.defineProperty(CSSStyleDeclaration.prototype, prop, {
            get: function () { return this._props[name] || ''; },
            set: function (v) { this.setProperty(name, v); },
            configurable: true
        });
    });
    defineHidden(CSSStyleDeclaration.prototype, 'cssFloat', '');

    function CSSStyleSheet(ownerNode) { this.ownerNode = ownerNode; this.cssRules = []; this.disabled = false; }
    CSSStyleSheet.prototype.insertRule = function (rule, index) {
        if (index === undefined) index = 0;
        if (index < 0 || index > this.cssRules.length) throw new Error('IndexSizeError: insertRule index out of range');
        this.cssRules.splice(index, 0, { cssText: String(rule) });
        stats.cssRules++;
        return index;
    };
    CSSStyleSheet.prototype.deleteRule = function (index) { this.cssRules.splice(index, 1); };
    Object.defineProperty(CSSStyleSheet.prototype, 'rules', { get: function () { return this.cssRules; } });

    // ---- Elements -----------------------------------------------------------------------------------------
    var HTML_NS = 'http://www.w3.org/1999/xhtml';
    var VOID = { area: 1, base: 1, br: 1, col: 1, embed: 1, hr: 1, img: 1, input: 1, link: 1, meta: 1, source: 1, track: 1, wbr: 1 };

    function DOMTokenList(el) { defineHidden(this, '_el', el); }
    DOMTokenList.prototype._get = function () { return (this._el.getAttribute('class') || '').split(/\s+/).filter(Boolean); };
    DOMTokenList.prototype._set = function (list) { this._el.setAttribute('class', list.join(' ')); };
    DOMTokenList.prototype.contains = function (c) { return this._get().indexOf(c) >= 0; };
    DOMTokenList.prototype.add = function () {
        var list = this._get();
        for (var i = 0; i < arguments.length; i++) if (list.indexOf(arguments[i]) < 0) list.push(arguments[i]);
        this._set(list);
    };
    DOMTokenList.prototype.remove = function () {
        var remove = Array.prototype.slice.call(arguments);
        this._set(this._get().filter(function (c) { return remove.indexOf(c) < 0; }));
    };
    DOMTokenList.prototype.toggle = function (c, force) {
        var has = this.contains(c);
        var want = force === undefined ? !has : !!force;
        if (want && !has) this.add(c); else if (!want && has) this.remove(c);
        return want;
    };
    DOMTokenList.prototype.item = function (i) { return this._get()[i] || null; };
    Object.defineProperty(DOMTokenList.prototype, 'length', { get: function () { return this._get().length; } });
    Object.defineProperty(DOMTokenList.prototype, 'value', { get: function () { return this._get().join(' '); } });

    function Element(tagName, ns) {
        Node.call(this);
        this.namespaceURI = ns === undefined ? HTML_NS : ns;
        var lower = String(tagName);
        this.localName = this.namespaceURI === HTML_NS ? lower.toLowerCase() : lower;
        this.tagName = this.namespaceURI === HTML_NS ? lower.toUpperCase() : lower;
        defineHidden(this, '_attrs', {});
        defineHidden(this, 'style', new CSSStyleDeclaration());
        defineHidden(this, 'dataset', {});
        defineHidden(this, 'classList', new DOMTokenList(this));
        if (this.localName === 'style') defineHidden(this, 'sheet', new CSSStyleSheet(this));
    }
    inherit(Element, Node);
    Element.prototype.nodeType = 1;
    Object.defineProperty(Element.prototype, 'nodeName', { get: function () { return this.tagName; } });

    function reflect(prop, attr, kind) {
        Object.defineProperty(Element.prototype, prop, {
            get: function () {
                var v = this.getAttribute(attr);
                if (kind === 'bool') return v !== null;
                if (kind === 'num') return v === null ? 0 : Number(v);
                return v === null ? '' : v;
            },
            set: function (v) {
                if (kind === 'bool') { if (v) this.setAttribute(attr, ''); else this.removeAttribute(attr); }
                else this.setAttribute(attr, String(v));
            },
            configurable: true
        });
    }
    reflect('id', 'id'); reflect('className', 'class'); reflect('title', 'title'); reflect('lang', 'lang');
    reflect('href', 'href'); reflect('src', 'src'); reflect('alt', 'alt'); reflect('name', 'name'); reflect('type', 'type');
    reflect('placeholder', 'placeholder'); reflect('htmlFor', 'for'); reflect('rel', 'rel'); reflect('role', 'role');
    reflect('disabled', 'disabled', 'bool'); reflect('hidden', 'hidden', 'bool'); reflect('required', 'required', 'bool');
    reflect('readOnly', 'readonly', 'bool'); reflect('multiple', 'multiple', 'bool'); reflect('autofocus', 'autofocus', 'bool');
    reflect('tabIndex', 'tabindex', 'num');

    Element.prototype.getAttribute = function (name) {
        name = String(name).toLowerCase();
        return Object.prototype.hasOwnProperty.call(this._attrs, name) ? this._attrs[name] : null;
    };
    Element.prototype.setAttribute = function (name, value) {
        name = String(name).toLowerCase();
        this._attrs[name] = String(value);
        if (name.indexOf('data-') === 0) this.dataset[name.slice(5).replace(/-([a-z])/g, function (_, c) { return c.toUpperCase(); })] = String(value);
        if (name === 'style') this.style.cssText = value;
    };
    Element.prototype.removeAttribute = function (name) { delete this._attrs[String(name).toLowerCase()]; };
    Element.prototype.hasAttribute = function (name) { return this.getAttribute(name) !== null; };
    Element.prototype.getAttributeNS = function (ns, name) { return this.getAttribute(name); };
    Element.prototype.setAttributeNS = function (ns, name, value) { this.setAttribute(name, value); };
    Element.prototype.removeAttributeNS = function (ns, name) { this.removeAttribute(name); };
    Element.prototype.hasAttributes = function () { return Object.keys(this._attrs).length > 0; };
    Element.prototype.getAttributeNames = function () { return Object.keys(this._attrs); };
    Element.prototype.toggleAttribute = function (name, force) {
        var want = force === undefined ? !this.hasAttribute(name) : !!force;
        if (want) this.setAttribute(name, ''); else this.removeAttribute(name);
        return want;
    };
    Object.defineProperty(Element.prototype, 'attributes', {
        get: function () {
            var self = this;
            var list = Object.keys(this._attrs).map(function (k) { return { name: k, value: self._attrs[k], nodeName: k, nodeValue: self._attrs[k] }; });
            list.item = function (i) { return list[i] || null; };
            list.getNamedItem = function (n) { return list.filter(function (a) { return a.name === n; })[0] || null; };
            return list;
        }
    });

    Object.defineProperties(Element.prototype, {
        children: { get: function () { return this.childNodes.filter(function (n) { return n.nodeType === 1; }); } },
        childElementCount: { get: function () { return this.children.length; } },
        firstElementChild: { get: function () { return this.children[0] || null; } },
        lastElementChild: { get: function () { var c = this.children; return c[c.length - 1] || null; } },
        nextElementSibling: { get: function () { var n = this.nextSibling; while (n && n.nodeType !== 1) n = n.nextSibling; return n; } },
        previousElementSibling: { get: function () { var n = this.previousSibling; while (n && n.nodeType !== 1) n = n.previousSibling; return n; } },
        innerHTML: {
            get: function () { return this.childNodes.map(serialize).join(''); },
            set: function (html) {
                while (this.childNodes.length) this.removeChild(this.childNodes[0]);
                html = String(html);
                if (html) this.appendChild(document.createTextNode(html.replace(/<[^>]*>/g, '')));
            }
        },
        outerHTML: { get: function () { return serialize(this); } },
        innerText: {
            get: function () { return this.textContent; },
            set: function (v) { this.textContent = v; }
        },
        value: {
            get: function () { return this._value !== undefined ? this._value : (this.getAttribute('value') || ''); },
            set: function (v) { defineHidden(this, '_value', String(v)); }
        },
        checked: {
            get: function () { return this._checked !== undefined ? this._checked : this.hasAttribute('checked'); },
            set: function (v) { defineHidden(this, '_checked', !!v); }
        },
        offsetWidth: { get: function () { return 0; } }, offsetHeight: { get: function () { return 0; } },
        offsetTop: { get: function () { return 0; } }, offsetLeft: { get: function () { return 0; } },
        offsetParent: { get: function () { return null; } },
        clientWidth: { get: function () { return 0; } }, clientHeight: { get: function () { return 0; } },
        scrollWidth: { get: function () { return 0; } }, scrollHeight: { get: function () { return 0; } }
    });
    Element.prototype.scrollTop = 0;
    Element.prototype.scrollLeft = 0;
    Element.prototype.getBoundingClientRect = function () {
        return { x: 0, y: 0, top: 0, left: 0, right: 0, bottom: 0, width: 0, height: 0, toJSON: function () { return this; } };
    };
    Element.prototype.getClientRects = function () { return []; };
    Element.prototype.scrollIntoView = function () { };
    Element.prototype.scrollTo = function () { };
    Element.prototype.focus = function () {
        if (document.activeElement === this) return;
        var previous = document.activeElement;
        document.activeElement = this;
        if (previous && previous.dispatchEvent) previous.dispatchEvent(new FocusEvent('blur'));
        this.dispatchEvent(new FocusEvent('focus'));
    };
    Element.prototype.blur = function () { if (document.activeElement === this) document.activeElement = document.body; };
    Element.prototype.click = function () { this.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true })); };
    Element.prototype.attachShadow = function () { var f = document.createDocumentFragment(); defineHidden(this, 'shadowRoot', f); return f; };
    Element.prototype.animate = function () { return { cancel: function () { }, finished: Promise.resolve(), onfinish: null }; };
    Element.prototype.getAnimations = function () { return []; };
    Element.prototype.setPointerCapture = function () { };
    Element.prototype.releasePointerCapture = function () { };
    Element.prototype.append = function () {
        for (var i = 0; i < arguments.length; i++) {
            var a = arguments[i];
            this.appendChild(a instanceof Node ? a : document.createTextNode(String(a)));
        }
    };
    Element.prototype.prepend = function () {
        var first = this.firstChild;
        for (var i = 0; i < arguments.length; i++) {
            var a = arguments[i];
            this.insertBefore(a instanceof Node ? a : document.createTextNode(String(a)), first);
        }
    };
    Element.prototype.closest = function (selector) {
        for (var n = this; n && n.nodeType === 1; n = n.parentNode) if (n.matches(selector)) return n;
        return null;
    };
    Element.prototype.matches = function (selector) {
        var self = this;
        return String(selector).split(',').some(function (part) { return matchesSimple(self, part.trim()); });
    };
    Element.prototype.webkitMatchesSelector = Element.prototype.matches;
    Element.prototype.msMatchesSelector = Element.prototype.matches;
    Element.prototype.getElementsByTagName = function (tag) {
        tag = String(tag).toLowerCase();
        return descendants(this).filter(function (el) { return tag === '*' || el.localName.toLowerCase() === tag; });
    };
    Element.prototype.getElementsByClassName = function (cls) {
        return descendants(this).filter(function (el) { return el.classList.contains(cls); });
    };
    Element.prototype.querySelectorAll = function (selector) {
        var found = descendants(this).filter(function (el) { return el.matches(selector); });
        found.item = function (i) { return found[i] || null; };
        return found;
    };
    Element.prototype.querySelector = function (selector) { return this.querySelectorAll(selector)[0] || null; };

    // Selector support: one compound selector per comma-separated part (tag, #id, .class, [attr], [attr=value]).
    // Descendant combinators match on the last compound only, which is enough for what libraries probe for.
    function matchesSimple(el, selector) {
        // Hide [attr="a b"] contents while splitting on combinators, then put them back.
        var brackets = [];
        var masked = selector.replace(/\[[^\]]*\]/g, function (b) { brackets.push(b); return '\u0001' + (brackets.length - 1) + '\u0002'; });
        var parts = masked.split(/\s+|>|\+|~(?!=)/).filter(Boolean);
        var compound = (parts[parts.length - 1] || '').replace(/\u0001(\d+)\u0002/g, function (_, i) { return brackets[+i]; });
        if (!compound) return false;
        var re = /([#.]?[\w-]+|\[[^\]]+\]|\*|:[\w-]+(\([^)]*\))?)/g;
        var m;
        while ((m = re.exec(compound))) {
            var t = m[0];
            if (t === '*') continue;
            if (t[0] === '#') { if (el.getAttribute('id') !== t.slice(1)) return false; }
            else if (t[0] === '.') { if (!el.classList.contains(t.slice(1))) return false; }
            else if (t[0] === '[') {
                var inner = t.slice(1, -1);
                var eq = inner.indexOf('=');
                if (eq < 0) { if (!el.hasAttribute(inner.trim())) return false; }
                else {
                    var op = inner[eq - 1];
                    var name = inner.slice(0, /[~|^$*]/.test(op) ? eq - 1 : eq).trim();
                    var want = inner.slice(eq + 1).trim().replace(/^["']|["']$/g, '');
                    var have = el.getAttribute(name);
                    if (have === null) return false;
                    if (op === '^') { if (have.indexOf(want) !== 0) return false; }
                    else if (op === '*') { if (have.indexOf(want) < 0) return false; }
                    else if (op === '$') { if (have.slice(-want.length) !== want) return false; }
                    else if (op === '~') { if (have.split(/\s+/).indexOf(want) < 0) return false; }
                    else if (have !== want) return false;
                }
            }
            else if (t[0] === ':') { if (t === ':focus' && document.activeElement !== el) return false; }
            else if (el.localName.toLowerCase() !== t.toLowerCase()) return false;
        }
        return true;
    }

    function descendants(root) {
        var out = [];
        (function walk(n) {
            for (var i = 0; i < n.childNodes.length; i++) {
                var c = n.childNodes[i];
                if (c.nodeType === 1) { out.push(c); walk(c); }
                else if (c.nodeType === 11) walk(c);
            }
        })(root);
        return out;
    }

    function escapeText(s) { return String(s).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;'); }
    function serialize(node) {
        if (node.nodeType === 3) return escapeText(node.data);
        if (node.nodeType === 8) return '<!--' + node.data + '-->';
        if (node.nodeType === 11) return node.childNodes.map(serialize).join('');
        var tag = node.localName;
        var attrs = '';
        for (var k in node._attrs) attrs += ' ' + k + '="' + String(node._attrs[k]).replace(/&/g, '&amp;').replace(/"/g, '&quot;') + '"';
        var css = node.style.cssText;
        if (css && !node._attrs.style) attrs += ' style="' + css.replace(/"/g, '&quot;') + '"';
        if (VOID[tag]) return '<' + tag + attrs + '>';
        return '<' + tag + attrs + '>' + node.childNodes.map(serialize).join('') + '</' + tag + '>';
    }

    function HTMLElement(tag) { Element.call(this, tag, HTML_NS); }
    inherit(HTMLElement, Element);
    function SVGElement(tag) { Element.call(this, tag, 'http://www.w3.org/2000/svg'); }
    inherit(SVGElement, Element);
    SVGElement.prototype.getBBox = function () { return { x: 0, y: 0, width: 0, height: 0 }; };

    // Named subclasses so `instanceof HTMLInputElement` and friends work.
    var elementClasses = {};
    ['Div', 'Span', 'Anchor', 'Button', 'Input', 'TextArea', 'Select', 'Option', 'Form', 'Label', 'Image', 'Style',
        'Script', 'Link', 'Meta', 'Head', 'Body', 'Html', 'Paragraph', 'Heading', 'UList', 'LI', 'Table', 'IFrame',
        'Media', 'Video', 'Audio', 'Canvas', 'Template', 'Title'].forEach(function (name) {
        var parent = name === 'Video' || name === 'Audio' ? elementClasses.Media : HTMLElement;
        var ctor = function (tag) { HTMLElement.call(this, tag); };
        inherit(ctor, parent);
        Object.defineProperty(ctor, 'name', { value: 'HTML' + name + 'Element' });
        elementClasses[name] = ctor;
        global['HTML' + name + 'Element'] = ctor;
    });
    var TAG_CLASS = {
        div: 'Div', span: 'Span', a: 'Anchor', button: 'Button', input: 'Input', textarea: 'TextArea', select: 'Select',
        option: 'Option', form: 'Form', label: 'Label', img: 'Image', style: 'Style', script: 'Script', link: 'Link',
        meta: 'Meta', head: 'Head', body: 'Body', html: 'Html', p: 'Paragraph', h1: 'Heading', h2: 'Heading',
        h3: 'Heading', h4: 'Heading', h5: 'Heading', h6: 'Heading', ul: 'UList', li: 'LI', table: 'Table',
        iframe: 'IFrame', video: 'Video', audio: 'Audio', canvas: 'Canvas', template: 'Template', title: 'Title'
    };
    elementClasses.Canvas.prototype.getContext = function () { return null; };
    elementClasses.Canvas.prototype.toDataURL = function () { return 'data:,'; };
    elementClasses.Media.prototype.canPlayType = function () { return ''; };
    elementClasses.Media.prototype.play = function () { return Promise.resolve(); };
    elementClasses.Media.prototype.pause = function () { };
    elementClasses.Media.prototype.load = function () { };
    Object.defineProperty(elementClasses.IFrame.prototype, 'contentWindow', { get: function () { return null; } });
    elementClasses.Form.prototype.submit = function () { };
    elementClasses.Form.prototype.reset = function () { };
    elementClasses.Input.prototype.select = function () { };
    elementClasses.Input.prototype.setSelectionRange = function () { };
    elementClasses.TextArea.prototype.select = function () { };
    Object.defineProperty(elementClasses.Template.prototype, 'content', {
        get: function () { if (!this._content) defineHidden(this, '_content', document.createDocumentFragment()); return this._content; }
    });

    // ---- Document -----------------------------------------------------------------------------------------
    function Document() {
        Node.call(this);
        this.documentElement = null;
        this.activeElement = null;
        this.readyState = 'complete';
        this.visibilityState = 'visible';
        this.hidden = false;
        this.cookie = '';
        this.referrer = '';
        this.characterSet = 'UTF-8';
        this.compatMode = 'CSS1Compat';
        this.contentType = 'text/html';
        this.title = 'HomeScript stub DOM';
    }
    inherit(Document, Node);
    Document.prototype.nodeType = 9;
    Document.prototype.nodeName = '#document';
    Document.prototype.createElement = function (tag, options) {
        tag = String(tag);
        var cls = elementClasses[TAG_CLASS[tag.toLowerCase()]] || HTMLElement;
        var el = new cls(tag);
        if (options && options.is) el.setAttribute('is', options.is);
        return el;
    };
    Document.prototype.createElementNS = function (ns, tag) {
        if (ns === HTML_NS || ns === null || ns === undefined) return this.createElement(tag);
        if (ns === 'http://www.w3.org/2000/svg') return new SVGElement(tag);
        return new Element(tag, ns);
    };
    Document.prototype.createTextNode = function (data) { return new Text(data); };
    Document.prototype.createComment = function (data) { return new Comment(data); };
    Document.prototype.createDocumentFragment = function () { return new DocumentFragment(); };
    Document.prototype.createEvent = function () {
        var e = new Event('');
        e.initEvent = function (type, bubbles, cancelable) { e.type = type; e.bubbles = !!bubbles; e.cancelable = !!cancelable; };
        e.initCustomEvent = function (type, bubbles, cancelable, detail) { e.initEvent(type, bubbles, cancelable); e.detail = detail; };
        return e;
    };
    Document.prototype.createRange = function () {
        return {
            setStart: function () { }, setEnd: function () { }, selectNodeContents: function () { }, collapse: function () { },
            getBoundingClientRect: Element.prototype.getBoundingClientRect, getClientRects: function () { return []; },
            createContextualFragment: function (html) { var f = new DocumentFragment(); f.appendChild(new Text(String(html).replace(/<[^>]*>/g, ''))); return f; },
            commonAncestorContainer: document.body
        };
    };
    Document.prototype.createTreeWalker = function (root) {
        var nodes = descendants(root), i = -1;
        return { currentNode: root, nextNode: function () { i++; this.currentNode = nodes[i] || null; return this.currentNode; } };
    };
    Document.prototype.createNodeIterator = function (root) {
        var nodes = [root].concat(descendants(root)), i = -1;
        return { nextNode: function () { i++; return nodes[i] || null; }, detach: function () { } };
    };
    Document.prototype.importNode = function (node, deep) { return node.cloneNode(deep); };
    Document.prototype.adoptNode = function (node) { detach(node); return node; };
    Document.prototype.getElementById = function (id) {
        var all = descendants(this);
        for (var i = 0; i < all.length; i++) if (all[i].getAttribute('id') === String(id)) return all[i];
        return null;
    };
    Document.prototype.getElementsByTagName = Element.prototype.getElementsByTagName;
    Document.prototype.getElementsByClassName = Element.prototype.getElementsByClassName;
    Document.prototype.getElementsByName = function (name) { return descendants(this).filter(function (el) { return el.getAttribute('name') === name; }); };
    Document.prototype.querySelectorAll = Element.prototype.querySelectorAll;
    Document.prototype.querySelector = Element.prototype.querySelector;
    Document.prototype.hasFocus = function () { return true; };
    Document.prototype.execCommand = function () { return false; };
    Document.prototype.getSelection = function () { return global.getSelection(); };
    Object.defineProperties(Document.prototype, {
        head: { get: function () { return this.documentElement && this.documentElement.firstElementChild; } },
        body: { get: function () { return this.documentElement && this.documentElement.lastElementChild; } },
        defaultView: { get: function () { return global; } },
        styleSheets: {
            get: function () {
                return descendants(this).filter(function (el) { return el.sheet; }).map(function (el) { return el.sheet; });
            }
        },
        location: { get: function () { return global.location; }, set: function (v) { global.location.href = v; } },
        fonts: { get: function () { return { ready: Promise.resolve(), addEventListener: function () { }, check: function () { return true; } }; } }
    });

    // ownerDocument for every node points at the one document.
    Object.defineProperty(Node.prototype, 'ownerDocument', { get: function () { return this.nodeType === 9 ? null : document; } });

    function createSkeleton(doc) {
        var htmlEl = doc.createElement('html');
        doc.appendChild(htmlEl);
        doc.documentElement = htmlEl;
        htmlEl.appendChild(doc.createElement('head'));
        htmlEl.appendChild(doc.createElement('body'));
        return htmlEl;
    }
    Document.prototype.implementation = {
        createHTMLDocument: function (titleText) {
            var doc = new Document();
            createSkeleton(doc);
            if (titleText !== undefined) doc.title = String(titleText);
            return doc;
        },
        createDocument: function () { var doc = new Document(); return doc; },
        createDocumentType: function (name) { return { name: name, nodeType: 10 }; },
        hasFeature: function () { return true; }
    };

    var document = new Document();
    var html = createSkeleton(document);
    html.setAttribute('lang', 'en');
    var head = html.firstElementChild;
    var body = html.lastElementChild;
    var title = document.createElement('title');
    title.textContent = document.title;
    head.appendChild(title);
    var root = document.createElement('div');
    root.setAttribute('id', 'root');
    body.appendChild(root);
    document.activeElement = body;

    // ---- Window -------------------------------------------------------------------------------------------
    function Location(url) { this._set(url); }
    Location.prototype._set = function (url) {
        var m = /^(\w+:)\/\/([^/:?#]+)(:\d+)?([^?#]*)(\?[^#]*)?(#.*)?$/.exec(url);
        if (!m) {
            var base = this.origin || 'http://homenet.local';
            if (url.charAt(0) === '#') { this.hash = url; return; }
            if (url.charAt(0) !== '/') url = '/' + url;
            m = /^(\w+:)\/\/([^/:?#]+)(:\d+)?([^?#]*)(\?[^#]*)?(#.*)?$/.exec(base + url);
        }
        this.protocol = m[1];
        this.hostname = m[2];
        this.port = m[3] ? m[3].slice(1) : '';
        this.host = this.hostname + (this.port ? ':' + this.port : '');
        this.origin = this.protocol + '//' + this.host;
        this.pathname = m[4] || '/';
        this.search = m[5] && m[5] !== '?' ? m[5] : '';
        this.hash = m[6] && m[6] !== '#' ? m[6] : '';
    };
    Object.defineProperty(Location.prototype, 'href', {
        get: function () { return this.origin + this.pathname + this.search + this.hash; },
        set: function (v) { this._set(String(v)); }
    });
    Location.prototype.toString = function () { return this.href; };
    Location.prototype.assign = function (v) { this._set(String(v)); };
    Location.prototype.replace = function (v) { this._set(String(v)); };
    Location.prototype.reload = function () { };

    var location = new Location('http://homenet.local/');
    var historyEntries = [{ state: null, url: location.href }];
    var historyIndex = 0;
    var history = {
        get length() { return historyEntries.length; },
        get state() { return historyEntries[historyIndex].state; },
        scrollRestoration: 'auto',
        pushState: function (state, _, url) {
            if (url !== undefined && url !== null) location._set(String(url));
            historyEntries.splice(historyIndex + 1);
            historyEntries.push({ state: state, url: location.href });
            historyIndex = historyEntries.length - 1;
        },
        replaceState: function (state, _, url) {
            if (url !== undefined && url !== null) location._set(String(url));
            historyEntries[historyIndex] = { state: state, url: location.href };
        },
        go: function (delta) {
            var next = historyIndex + (delta || 0);
            if (next < 0 || next >= historyEntries.length || next === historyIndex) return;
            historyIndex = next;
            location._set(historyEntries[next].url);
            var e = new Event('popstate');
            e.state = historyEntries[next].state;
            setTimeout(function () { global.dispatchEvent(e); }, 0);
        },
        back: function () { this.go(-1); },
        forward: function () { this.go(1); }
    };

    function Storage() { defineHidden(this, '_data', {}); }
    Storage.prototype.getItem = function (k) { k = String(k); return Object.prototype.hasOwnProperty.call(this._data, k) ? this._data[k] : null; };
    Storage.prototype.setItem = function (k, v) { this._data[String(k)] = String(v); };
    Storage.prototype.removeItem = function (k) { delete this._data[String(k)]; };
    Storage.prototype.clear = function () { this._data = {}; };
    Storage.prototype.key = function (i) { return Object.keys(this._data)[i] || null; };
    Object.defineProperty(Storage.prototype, 'length', { get: function () { return Object.keys(this._data).length; } });

    // fetch: every request resolves to an empty JSON 200 so login flows and API clients can proceed.
    function Headers(init) {
        defineHidden(this, '_map', {});
        if (init) {
            if (typeof init.forEach === 'function' && !Array.isArray(init)) { var self = this; init.forEach(function (v, k) { self.set(k, v); }); }
            else if (Array.isArray(init)) for (var i = 0; i < init.length; i++) this.set(init[i][0], init[i][1]);
            else for (var k in init) this.set(k, init[k]);
        }
    }
    Headers.prototype.get = function (k) { var v = this._map[String(k).toLowerCase()]; return v === undefined ? null : v; };
    Headers.prototype.set = function (k, v) { this._map[String(k).toLowerCase()] = String(v); };
    Headers.prototype.append = function (k, v) { var o = this.get(k); this.set(k, o === null ? v : o + ', ' + v); };
    Headers.prototype.has = function (k) { return this.get(k) !== null; };
    Headers.prototype['delete'] = function (k) { delete this._map[String(k).toLowerCase()]; };
    Headers.prototype.forEach = function (fn, thisArg) { for (var k in this._map) fn.call(thisArg, this._map[k], k, this); };
    Headers.prototype.entries = function () { var m = this._map; return Object.keys(m).map(function (k) { return [k, m[k]]; })[Symbol.iterator](); };
    Headers.prototype[Symbol.iterator] = Headers.prototype.entries;

    function Response(body, init) {
        init = init || {};
        this._body = body === undefined || body === null ? '' : String(body);
        this.status = init.status === undefined ? 200 : init.status;
        this.statusText = init.statusText || 'OK';
        this.ok = this.status >= 200 && this.status < 300;
        this.headers = new Headers(init.headers || { 'content-type': 'application/json' });
        this.url = init.url || '';
        this.redirected = false;
        this.type = 'basic';
        this.bodyUsed = false;
    }
    Response.prototype.text = function () { this.bodyUsed = true; return Promise.resolve(this._body); };
    Response.prototype.json = function () {
        this.bodyUsed = true;
        var body = this._body;
        return new Promise(function (resolve) { resolve(JSON.parse(body)); });
    };
    Response.prototype.clone = function () { return new Response(this._body, { status: this.status, headers: this.headers, url: this.url }); };
    Response.prototype.arrayBuffer = function () { return Promise.resolve(new ArrayBuffer(0)); };
    Response.prototype.blob = function () { return Promise.resolve({ size: this._body.length, type: 'application/json' }); };

    function Request(input, init) {
        this.url = typeof input === 'string' ? input : input.url;
        this.method = (init && init.method || 'GET').toUpperCase();
        this.headers = new Headers(init && init.headers);
        this.body = init && init.body;
    }

    global.fetch = function (input, init) {
        var url = typeof input === 'string' ? input : input && input.url;
        var method = (init && init.method || input && input.method || 'GET').toUpperCase();
        stats.fetches.push(method + ' ' + url);
        return new Promise(function (resolve) {
            setTimeout(function () { resolve(new Response('{}', { status: 200, url: String(url) })); }, 0);
        });
    };

    function XMLHttpRequest() {
        EventTarget.call(this);
        this.readyState = 0; this.status = 0; this.responseText = ''; this.response = ''; this.responseType = '';
        this.onload = null; this.onerror = null; this.onreadystatechange = null; this.timeout = 0; this.withCredentials = false;
    }
    inherit(XMLHttpRequest, EventTarget);
    XMLHttpRequest.prototype.open = function (method, url) { this._req = method + ' ' + url; this.readyState = 1; };
    XMLHttpRequest.prototype.setRequestHeader = function () { };
    XMLHttpRequest.prototype.getResponseHeader = function () { return null; };
    XMLHttpRequest.prototype.getAllResponseHeaders = function () { return ''; };
    XMLHttpRequest.prototype.abort = function () { };
    XMLHttpRequest.prototype.send = function () {
        var xhr = this;
        stats.fetches.push('XHR ' + this._req);
        setTimeout(function () {
            xhr.readyState = 4; xhr.status = 200; xhr.responseText = xhr.response = '{}';
            if (xhr.onreadystatechange) xhr.onreadystatechange();
            if (xhr.onload) xhr.onload();
            xhr.dispatchEvent(new Event('load'));
        }, 0);
    };
    XMLHttpRequest.UNSENT = 0; XMLHttpRequest.OPENED = 1; XMLHttpRequest.DONE = 4;

    var rafId = 0;
    var mediaQueryList = function (query) {
        return {
            matches: false, media: String(query), onchange: null,
            addListener: function () { }, removeListener: function () { },
            addEventListener: function () { }, removeEventListener: function () { }, dispatchEvent: function () { return true; }
        };
    };

    function Observer() { }
    Observer.prototype.observe = function () { };
    Observer.prototype.unobserve = function () { };
    Observer.prototype.disconnect = function () { };
    Observer.prototype.takeRecords = function () { return []; };
    function MutationObserver(cb) { this.cb = cb; }
    inherit(MutationObserver, Observer);
    function ResizeObserver(cb) { this.cb = cb; }
    inherit(ResizeObserver, Observer);
    function IntersectionObserver(cb) { this.cb = cb; }
    inherit(IntersectionObserver, Observer);

    // The window is the global object itself, so `window.foo = 1` and a top-level `var foo` are the same thing.
    var winListeners = {};
    defineHidden(global, '_listeners', winListeners);
    var windowApi = {
        window: global, self: global, top: global, parent: global, frames: global, globalThis: global,
        document: document, location: location, history: history, opener: null, frameElement: null,
        navigator: {
            userAgent: 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) HomeNet/0.4 HomeScript/0.3',
            appVersion: '5.0 (Windows NT 10.0; Win64; x64) HomeNet/0.4', appName: 'Netscape', vendor: '',
            platform: 'Win32', language: 'en-US', languages: ['en-US', 'en'], onLine: true, cookieEnabled: true,
            hardwareConcurrency: 4, maxTouchPoints: 0, product: 'Gecko', webdriver: false,
            mediaDevices: undefined, serviceWorker: undefined,
            sendBeacon: function () { return true; }
        },
        screen: { width: 1920, height: 1080, availWidth: 1920, availHeight: 1040, colorDepth: 24, pixelDepth: 24, orientation: { type: 'landscape-primary', angle: 0 } },
        innerWidth: 1280, innerHeight: 800, outerWidth: 1280, outerHeight: 800, devicePixelRatio: 1,
        scrollX: 0, scrollY: 0, pageXOffset: 0, pageYOffset: 0, screenX: 0, screenY: 0, isSecureContext: true, origin: location.origin,
        localStorage: new Storage(), sessionStorage: new Storage(),
        Node: Node, Element: Element, HTMLElement: HTMLElement, SVGElement: SVGElement, Text: Text, Comment: Comment,
        CharacterData: CharacterData, Document: Document, HTMLDocument: Document, DocumentFragment: DocumentFragment,
        EventTarget: EventTarget, Event: Event, CustomEvent: CustomEvent, UIEvent: UIEvent, MouseEvent: MouseEvent,
        PointerEvent: MouseEvent, KeyboardEvent: KeyboardEvent, FocusEvent: FocusEvent, TouchEvent: UIEvent,
        CSSStyleDeclaration: CSSStyleDeclaration, CSSStyleSheet: CSSStyleSheet, DOMTokenList: DOMTokenList,
        Storage: Storage, Headers: Headers, Response: Response, Request: Request, XMLHttpRequest: XMLHttpRequest,
        MutationObserver: MutationObserver, ResizeObserver: ResizeObserver, IntersectionObserver: IntersectionObserver,
        getComputedStyle: function (el) {
            var s = new CSSStyleDeclaration();
            if (el && el.style) for (var k in el.style._props) s._props[k] = el.style._props[k];
            return s;
        },
        matchMedia: mediaQueryList,
        requestAnimationFrame: function (cb) { rafId++; setTimeout(function () { cb(Date.now()); }, 16); return rafId; },
        cancelAnimationFrame: function () { },
        requestIdleCallback: function (cb) { return setTimeout(function () { cb({ didTimeout: false, timeRemaining: function () { return 50; } }); }, 1); },
        cancelIdleCallback: function (id) { clearTimeout(id); },
        scrollTo: function () { }, scroll: function () { }, scrollBy: function () { },
        alert: function (m) { console.log('[alert] ' + m); }, confirm: function () { return true; }, prompt: function () { return null; },
        open: function () { return null; }, close: function () { }, focus: function () { }, blur: function () { }, print: function () { },
        postMessage: function (data) { var e = new Event('message'); e.data = data; e.origin = location.origin; e.source = global; setTimeout(function () { global.dispatchEvent(e); }, 0); },
        getSelection: function () { return { rangeCount: 0, removeAllRanges: function () { }, addRange: function () { }, toString: function () { return ''; } }; },
        addEventListener: EventTarget.prototype.addEventListener,
        removeEventListener: EventTarget.prototype.removeEventListener,
        dispatchEvent: function (event) { event.target = global; event.eventPhase = 2; this._invoke(event, true); this._invoke(event, false); event.eventPhase = 0; return !event.defaultPrevented; },
        _invoke: EventTarget.prototype._invoke,
        performance: { now: (function () { var start = Date.now(); return function () { return Date.now() - start; }; })(), timeOrigin: Date.now(), mark: function () { }, measure: function () { }, getEntriesByName: function () { return []; } },
        crypto: { getRandomValues: function (arr) { for (var i = 0; i < arr.length; i++) arr[i] = Math.floor(Math.random() * 256); return arr; }, randomUUID: function () { return 'xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx'.replace(/[xy]/g, function (c) { var r = Math.random() * 16 | 0; return (c === 'x' ? r : (r & 3 | 8)).toString(16); }); } },
        atob: function (s) { return decodeBase64(String(s)); },
        btoa: function (s) { return encodeBase64(String(s)); },
        __stubDomStats: stats
    };
    for (var key in windowApi) {
        if (key === 'globalThis') continue;
        Object.defineProperty(global, key, { value: windowApi[key], writable: true, configurable: true, enumerable: key.charAt(0) !== '_' });
    }

    var B64 = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/';
    function encodeBase64(s) {
        var out = '';
        for (var i = 0; i < s.length; i += 3) {
            var a = s.charCodeAt(i), b = s.charCodeAt(i + 1), c = s.charCodeAt(i + 2);
            if (a > 255 || b > 255 || c > 255) throw new Error('InvalidCharacterError: btoa');
            var n = (a << 16) | ((b || 0) << 8) | (c || 0);
            out += B64[(n >> 18) & 63] + B64[(n >> 12) & 63] + (i + 1 < s.length ? B64[(n >> 6) & 63] : '=') + (i + 2 < s.length ? B64[n & 63] : '=');
        }
        return out;
    }
    function decodeBase64(s) {
        s = s.replace(/[\s=]/g, '');
        var out = '', bits = 0, value = 0;
        for (var i = 0; i < s.length; i++) {
            value = (value << 6) | B64.indexOf(s[i]);
            bits += 6;
            if (bits >= 8) { bits -= 8; out += String.fromCharCode((value >> bits) & 255); }
        }
        return out;
    }
})(this);
