namespace HomeNet.Scripting.Dom
{
    // JavaScript that runs right after BrowserPrelude and completes the live DOM: the DOM interfaces as globals,
    // DOMException, the UI event classes, classList, style, attributes, focus and click with the browser's default
    // actions (follow a link, toggle a checkbox, submit a form), MutationObserver, customElements, and smaller
    // pieces scripts expect (createEvent, createRange, TreeWalker, DOMParser, AbortController).
    //
    // native.dom is PageDom.CreateNativeApi(). The three hooks registered at the end are how PageDom reaches back
    // into JavaScript: mutation records, simple events (load / error), and what the user did in the page.
    internal static class DomPrelude
    {
        public const string FileName = "<homenet-dom>";

        public const string Source = """
(function (global, native) {
    'use strict';

    var dom = native.dom;
    var document = dom.document;
    var Event = global.Event;
    var EventTarget = global.EventTarget;

    function hidden(obj, name, value) {
        Object.defineProperty(obj, name, { value: value, writable: true, configurable: true, enumerable: false });
    }
    function getter(obj, name, get, set) {
        Object.defineProperty(obj, name, { get: get, set: set, configurable: true, enumerable: true });
    }
    function defineGlobal(name, value) {
        Object.defineProperty(global, name, { value: value, writable: true, configurable: true, enumerable: false });
    }

    // ---- Interfaces --------------------------------------------------------------------------------------
    var ctors = dom.ctors;
    Object.keys(ctors).forEach(function (name) { defineGlobal(name, ctors[name]); });
    var Node = ctors.Node, Element = ctors.Element, HTMLElement = ctors.HTMLElement, SVGElement = ctors.SVGElement;
    var HTMLFormElement = ctors.HTMLFormElement;

    // ---- DOMException --------------------------------------------------------------------------------------
    var exceptionCodes = {
        IndexSizeError: 1, HierarchyRequestError: 3, WrongDocumentError: 4, InvalidCharacterError: 5, NoModificationAllowedError: 7,
        NotFoundError: 8, NotSupportedError: 9, InvalidStateError: 11, SyntaxError: 12, InvalidModificationError: 13,
        NamespaceError: 14, InvalidAccessError: 15, TypeMismatchError: 17, SecurityError: 18, NetworkError: 19, AbortError: 20,
        URLMismatchError: 21, QuotaExceededError: 22, TimeoutError: 23, InvalidNodeTypeError: 24, DataCloneError: 25
    };
    function DOMException(message, name) {
        if (!(this instanceof DOMException)) throw new TypeError("Failed to construct 'DOMException': Please use the 'new' operator.");
        var error = new Error(message === undefined ? '' : String(message));
        hidden(this, 'message', error.message);
        hidden(this, 'name', name === undefined ? 'Error' : String(name));
        hidden(this, 'code', exceptionCodes[this.name] || 0);
        hidden(this, 'stack', this.name + ': ' + this.message);
    }
    DOMException.prototype = Object.create(Error.prototype);
    hidden(DOMException.prototype, 'constructor', DOMException);
    hidden(DOMException.prototype, 'toString', function () { return this.name + ': ' + this.message; });
    Object.keys(exceptionCodes).forEach(function (key) {
        var constant = key.replace(/([a-z])([A-Z])/g, '$1_$2').toUpperCase().replace(/_ERROR$/, '_ERR');
        DOMException[constant] = exceptionCodes[key];
    });
    defineGlobal('DOMException', DOMException);

    // ---- Event classes ---------------------------------------------------------------------------------------
    function defineEvent(name, Parent, fields, methods) {
        var ctor = function (type, init) {
            Parent.call(this, type, init);
            init = init || {};
            for (var i = 0; i < fields.length; i++) {
                var f = fields[i];
                this[f[0]] = init[f[0]] !== undefined ? init[f[0]] : f[1];
            }
        };
        ctor.prototype = Object.create(Parent.prototype);
        hidden(ctor.prototype, 'constructor', ctor);
        Object.defineProperty(ctor, 'name', { value: name });
        if (methods) Object.keys(methods).forEach(function (m) { hidden(ctor.prototype, m, methods[m]); });
        defineGlobal(name, ctor);
        return ctor;
    }
    var modifiers = [['ctrlKey', false], ['shiftKey', false], ['altKey', false], ['metaKey', false]];
    function getModifierState(key) {
        return key === 'Control' ? this.ctrlKey : key === 'Shift' ? this.shiftKey : key === 'Alt' ? this.altKey : key === 'Meta' ? this.metaKey : false;
    }
    var UIEvent = defineEvent('UIEvent', Event, [['view', null], ['detail', 0], ['which', 0]], {
        initUIEvent: function (type, bubbles, cancelable, view, detail) { this.initEvent(type, bubbles, cancelable); this.view = view; this.detail = detail; }
    });
    var MouseEvent = defineEvent('MouseEvent', UIEvent, [
        ['screenX', 0], ['screenY', 0], ['clientX', 0], ['clientY', 0], ['pageX', 0], ['pageY', 0], ['offsetX', 0], ['offsetY', 0],
        ['x', 0], ['y', 0], ['movementX', 0], ['movementY', 0], ['button', 0], ['buttons', 0], ['relatedTarget', null]
    ].concat(modifiers), {
        getModifierState: getModifierState,
        initMouseEvent: function (type, bubbles, cancelable, view, detail, screenX, screenY, clientX, clientY, ctrlKey, altKey, shiftKey, metaKey, button, relatedTarget) {
            this.initEvent(type, bubbles, cancelable);
            this.view = view; this.detail = detail; this.screenX = screenX; this.screenY = screenY; this.clientX = clientX; this.clientY = clientY;
            this.ctrlKey = !!ctrlKey; this.altKey = !!altKey; this.shiftKey = !!shiftKey; this.metaKey = !!metaKey; this.button = button || 0; this.relatedTarget = relatedTarget || null;
        }
    });
    defineEvent('PointerEvent', MouseEvent, [['pointerId', 1], ['pointerType', 'mouse'], ['isPrimary', true], ['width', 1], ['height', 1], ['pressure', 0], ['tiltX', 0], ['tiltY', 0]]);
    defineEvent('WheelEvent', MouseEvent, [['deltaX', 0], ['deltaY', 0], ['deltaZ', 0], ['deltaMode', 0]]);
    defineEvent('DragEvent', MouseEvent, [['dataTransfer', null]]);
    var KeyboardEvent = defineEvent('KeyboardEvent', UIEvent, [
        ['key', ''], ['code', ''], ['location', 0], ['repeat', false], ['isComposing', false], ['charCode', 0], ['keyCode', 0]
    ].concat(modifiers), {
        getModifierState: getModifierState,
        initKeyboardEvent: function (type, bubbles, cancelable, view, key) { this.initEvent(type, bubbles, cancelable); this.view = view; this.key = key || ''; }
    });
    var FocusEvent = defineEvent('FocusEvent', UIEvent, [['relatedTarget', null]]);
    var InputEvent = defineEvent('InputEvent', UIEvent, [['data', null], ['inputType', ''], ['isComposing', false], ['dataTransfer', null]]);
    defineEvent('CompositionEvent', UIEvent, [['data', '']]);
    defineEvent('TouchEvent', UIEvent, [['touches', []], ['targetTouches', []], ['changedTouches', []]].concat(modifiers));
    var SubmitEvent = defineEvent('SubmitEvent', Event, [['submitter', null]]);
    defineEvent('AnimationEvent', Event, [['animationName', ''], ['elapsedTime', 0], ['pseudoElement', '']]);
    defineEvent('TransitionEvent', Event, [['propertyName', ''], ['elapsedTime', 0], ['pseudoElement', '']]);
    defineEvent('ProgressEvent', Event, [['lengthComputable', false], ['loaded', 0], ['total', 0]]);
    defineEvent('ToggleEvent', Event, [['oldState', ''], ['newState', '']]);
    defineEvent('StorageEvent', Event, [['key', null], ['oldValue', null], ['newValue', null], ['url', ''], ['storageArea', null]]);

    var createEventTypes = {
        event: Event, events: Event, htmlevents: Event, customevent: global.CustomEvent, uievent: UIEvent, uievents: UIEvent,
        mouseevent: MouseEvent, mouseevents: MouseEvent, keyboardevent: KeyboardEvent, keyevents: KeyboardEvent,
        focusevent: FocusEvent, inputevent: InputEvent, hashchangeevent: global.HashChangeEvent, messageevent: global.MessageEvent,
        popstateevent: global.PopStateEvent, errorevent: global.ErrorEvent, touchevent: global.TouchEvent
    };
    document.createEvent = function createEvent(type) {
        var ctor = createEventTypes[String(type).toLowerCase()];
        if (!ctor) throw new DOMException("Failed to execute 'createEvent' on 'Document': The provided event type ('" + type + "') is invalid.", 'NotSupportedError');
        return new ctor('');
    };

    function fire(target, event) { return target.dispatchEvent(event); }
    function fireSimple(target, type, bubbles, cancelable) {
        return target.dispatchEvent(new Event(type, { bubbles: !!bubbles, cancelable: !!cancelable }));
    }

    // ---- AbortController ------------------------------------------------------------------------------------
    if (typeof global.AbortController !== 'function') {
        var AbortSignal = function AbortSignal() {
            EventTarget.call(this);
            this.aborted = false;
            this.reason = undefined;
            this.onabort = null;
        };
        AbortSignal.prototype = Object.create(EventTarget.prototype);
        hidden(AbortSignal.prototype, 'constructor', AbortSignal);
        hidden(AbortSignal.prototype, 'throwIfAborted', function () { if (this.aborted) throw this.reason; });
        var abortSignal = function (signal, reason) {
            if (signal.aborted) return;
            signal.aborted = true;
            signal.reason = reason === undefined ? new DOMException('signal is aborted without reason', 'AbortError') : reason;
            signal.dispatchEvent(new Event('abort'));
        };
        AbortSignal.abort = function (reason) { var s = new AbortSignal(); abortSignal(s, reason); return s; };
        AbortSignal.timeout = function (ms) {
            var s = new AbortSignal();
            global.setTimeout(function () { abortSignal(s, new DOMException('signal timed out', 'TimeoutError')); }, ms);
            return s;
        };
        var AbortController = function AbortController() { this.signal = new AbortSignal(); };
        AbortController.prototype.abort = function (reason) { abortSignal(this.signal, reason); };
        defineGlobal('AbortSignal', AbortSignal);
        defineGlobal('AbortController', AbortController);
    }

    // ---- classList (DOMTokenList) ---------------------------------------------------------------------------
    function DOMTokenList() { throw new TypeError('Illegal constructor'); }
    function tokenList(element, attribute) {
        var list = Object.create(DOMTokenList.prototype);
        hidden(list, '_el', element);
        hidden(list, '_attr', attribute);
        return list;
    }
    function readTokens(list) {
        var value = list._el.getAttribute(list._attr);
        if (!value) return [];
        var parts = value.split(/[ \t\n\f\r]+/), result = [];
        for (var i = 0; i < parts.length; i++) if (parts[i] && result.indexOf(parts[i]) < 0) result.push(parts[i]);
        return result;
    }
    function checkToken(token, method) {
        token = String(token);
        if (token === '') throw new DOMException("Failed to execute '" + method + "' on 'DOMTokenList': The token provided must not be empty.", 'SyntaxError');
        if (/[ \t\n\f\r]/.test(token)) throw new DOMException("Failed to execute '" + method + "' on 'DOMTokenList': The token provided ('" + token + "') contains HTML space characters, which are not valid in tokens.", 'InvalidCharacterError');
        return token;
    }
    function writeTokens(list, tokens) {
        var value = tokens.join(' ');
        if (list._el.getAttribute(list._attr) !== value) list._el.setAttribute(list._attr, value);
    }
    DOMTokenList.prototype = {
        constructor: DOMTokenList,
        item: function (index) { var t = readTokens(this); return index >= 0 && index < t.length ? t[index] : null; },
        contains: function (token) { return readTokens(this).indexOf(String(token)) >= 0; },
        add: function () {
            var tokens = readTokens(this);
            for (var i = 0; i < arguments.length; i++) {
                var token = checkToken(arguments[i], 'add');
                if (tokens.indexOf(token) < 0) tokens.push(token);
            }
            writeTokens(this, tokens);
        },
        remove: function () {
            var tokens = readTokens(this);
            for (var i = 0; i < arguments.length; i++) {
                var token = checkToken(arguments[i], 'remove');
                var at = tokens.indexOf(token);
                if (at >= 0) tokens.splice(at, 1);
            }
            if (this._el.hasAttribute(this._attr)) writeTokens(this, tokens);
        },
        toggle: function (token, force) {
            token = checkToken(token, 'toggle');
            var tokens = readTokens(this);
            var has = tokens.indexOf(token) >= 0;
            var want = force === undefined ? !has : !!force;
            if (want && !has) { tokens.push(token); writeTokens(this, tokens); }
            else if (!want && has) { tokens.splice(tokens.indexOf(token), 1); writeTokens(this, tokens); }
            return want;
        },
        replace: function (oldToken, newToken) {
            oldToken = checkToken(oldToken, 'replace');
            newToken = checkToken(newToken, 'replace');
            var tokens = readTokens(this);
            var at = tokens.indexOf(oldToken);
            if (at < 0) return false;
            if (tokens.indexOf(newToken) >= 0) tokens.splice(at, 1); else tokens[at] = newToken;
            writeTokens(this, tokens);
            return true;
        },
        supports: function () { return true; },
        forEach: function (callback, thisArg) { readTokens(this).forEach(callback, thisArg); },
        entries: function () { return readTokens(this).entries(); },
        keys: function () { return readTokens(this).keys(); },
        values: function () { return readTokens(this).values(); },
        toString: function () { return this._el.getAttribute(this._attr) || ''; }
    };
    getter(DOMTokenList.prototype, 'length', function () { return readTokens(this).length; });
    getter(DOMTokenList.prototype, 'value', function () { return this._el.getAttribute(this._attr) || ''; }, function (v) { this._el.setAttribute(this._attr, String(v)); });
    for (var tokenIndex = 0; tokenIndex < 32; tokenIndex++) {
        (function (i) { Object.defineProperty(DOMTokenList.prototype, i, { get: function () { return readTokens(this)[i]; }, configurable: true }); })(tokenIndex);
    }
    DOMTokenList.prototype[Symbol.iterator] = function () { return readTokens(this)[Symbol.iterator](); };
    Object.keys(DOMTokenList.prototype).forEach(function (k) { Object.defineProperty(DOMTokenList.prototype, k, { enumerable: false }); });
    defineGlobal('DOMTokenList', DOMTokenList);

    function tokenListProperty(proto, name, attribute) {
        getter(proto, name, function () {
            var key = '__' + name;
            return this[key] || (hidden(this, key, tokenList(this, attribute)), this[key]);
        }, function (v) { this.setAttribute(attribute, String(v)); });
    }
    tokenListProperty(Element.prototype, 'classList', 'class');
    tokenListProperty(ctors.HTMLAnchorElement.prototype, 'relList', 'rel');
    tokenListProperty(ctors.HTMLLinkElement.prototype, 'relList', 'rel');
    tokenListProperty(ctors.HTMLIFrameElement.prototype, 'sandbox', 'sandbox');

    // ---- style (CSSStyleDeclaration over the style attribute) ------------------------------------------------
    function splitDeclarations(text) {
        var parts = [], depth = 0, quote = '', start = 0;
        for (var i = 0; i < text.length; i++) {
            var c = text.charAt(i);
            if (quote) { if (c === '\\') i++; else if (c === quote) quote = ''; continue; }
            if (c === '"' || c === "'") quote = c;
            else if (c === '(') depth++;
            else if (c === ')') depth--;
            else if (c === ';' && depth <= 0) { parts.push(text.slice(start, i)); start = i + 1; }
        }
        parts.push(text.slice(start));
        return parts;
    }
    function parseDeclarations(text) {
        var result = [];
        splitDeclarations(text || '').forEach(function (part) {
            var colon = part.indexOf(':');
            if (colon <= 0) return;
            var name = part.slice(0, colon).trim();
            var value = part.slice(colon + 1).trim();
            if (!name || !value) return;
            if (name.slice(0, 2) !== '--') name = name.toLowerCase();
            var important = false;
            var bang = value.search(/!\s*important\s*$/i);
            if (bang >= 0) { important = true; value = value.slice(0, bang).trim(); }
            for (var i = 0; i < result.length; i++) if (result[i][0] === name) { result.splice(i, 1); break; }
            result.push([name, value, important]);
        });
        return result;
    }
    function serializeDeclarations(list) {
        return list.map(function (d) { return d[0] + ': ' + d[1] + (d[2] ? ' !important' : '') + ';'; }).join(' ');
    }
    function CSSStyleDeclaration() { throw new TypeError('Illegal constructor'); }
    function styleFor(element) {
        var style = Object.create(CSSStyleDeclaration.prototype);
        hidden(style, '_el', element);
        hidden(style, '_src', null);
        hidden(style, '_list', []);
        return style;
    }
    function declarations(style) {
        var text = style._el ? (style._el.getAttribute('style') || '') : style._src;
        if (text !== style._src) { style._src = text; style._list = parseDeclarations(text); }
        return style._list;
    }
    function writeDeclarations(style, list) {
        if (style._readOnly) throw new DOMException("Failed to set the 'cssText' property on 'CSSStyleDeclaration': These styles are computed, and therefore read-only.", 'NoModificationAllowedError');
        var text = serializeDeclarations(list);
        style._list = list;
        style._src = text;
        if (style._onWrite) style._onWrite(text);
        if (!style._el) return;
        if (text) { if (style._el.getAttribute('style') !== text) style._el.setAttribute('style', text); }
        else if (style._el.hasAttribute('style')) style._el.removeAttribute('style');
    }
    function cssName(name) {
        name = String(name);
        if (name.slice(0, 2) === '--') return name;
        if (name === 'cssFloat') return 'float';
        if (/[A-Z]/.test(name)) name = name.replace(/[A-Z]/g, function (c) { return '-' + c.toLowerCase(); });
        if (/^(webkit|moz|ms|o)-/.test(name)) name = '-' + name;
        return name.toLowerCase();
    }
    CSSStyleDeclaration.prototype = {
        constructor: CSSStyleDeclaration,
        getPropertyValue: function (name) {
            name = cssName(name);
            var list = declarations(this);
            for (var i = 0; i < list.length; i++) if (list[i][0] === name) return list[i][1];
            return '';
        },
        getPropertyPriority: function (name) {
            name = cssName(name);
            var list = declarations(this);
            for (var i = 0; i < list.length; i++) if (list[i][0] === name) return list[i][2] ? 'important' : '';
            return '';
        },
        setProperty: function (name, value, priority) {
            if (this._readOnly) throw new DOMException("Failed to execute 'setProperty' on 'CSSStyleDeclaration': These styles are computed, and therefore read-only.", 'NoModificationAllowedError');
            name = cssName(name);
            value = value === null || value === undefined ? '' : String(value).trim();
            if (value === '') { this.removeProperty(name); return; }
            var important = String(priority || '').toLowerCase() === 'important';
            var list = declarations(this).slice();
            var found = false;
            for (var i = 0; i < list.length; i++) {
                if (list[i][0] === name) { list[i] = [name, value, important]; found = true; break; }
            }
            if (!found) list.push([name, value, important]);
            writeDeclarations(this, list);
        },
        removeProperty: function (name) {
            name = cssName(name);
            var list = declarations(this).slice();
            for (var i = 0; i < list.length; i++) {
                if (list[i][0] === name) {
                    var old = list[i][1];
                    list.splice(i, 1);
                    writeDeclarations(this, list);
                    return old;
                }
            }
            return '';
        },
        item: function (index) { var list = declarations(this); return index >= 0 && index < list.length ? list[index][0] : ''; }
    };
    getter(CSSStyleDeclaration.prototype, 'length', function () { return declarations(this).length; });
    getter(CSSStyleDeclaration.prototype, 'cssText', function () { return serializeDeclarations(declarations(this)); },
        function (v) { writeDeclarations(this, parseDeclarations(v === null ? '' : String(v))); });
    getter(CSSStyleDeclaration.prototype, 'parentRule', function () { return null; });
    var cssProperties = (
        'align-content align-items align-self all animation animation-delay animation-direction animation-duration animation-fill-mode ' +
        'animation-iteration-count animation-name animation-play-state animation-timing-function appearance aspect-ratio backdrop-filter ' +
        'backface-visibility background background-attachment background-blend-mode background-clip background-color background-image ' +
        'background-origin background-position background-position-x background-position-y background-repeat background-size block-size ' +
        'border border-block border-bottom border-bottom-color border-bottom-left-radius border-bottom-right-radius border-bottom-style ' +
        'border-bottom-width border-collapse border-color border-image border-inline border-left border-left-color border-left-style ' +
        'border-left-width border-radius border-right border-right-color border-right-style border-right-width border-spacing border-style ' +
        'border-top border-top-color border-top-left-radius border-top-right-radius border-top-style border-top-width border-width bottom ' +
        'box-shadow box-sizing break-after break-before break-inside caption-side caret-color clear clip clip-path color color-scheme ' +
        'column-count column-gap column-rule column-span column-width columns contain content content-visibility counter-increment ' +
        'counter-reset cursor direction display empty-cells fill fill-opacity filter flex flex-basis flex-direction flex-flow flex-grow ' +
        'flex-shrink flex-wrap float font font-family font-feature-settings font-kerning font-size font-size-adjust font-stretch ' +
        'font-style font-variant font-variant-numeric font-weight gap grid grid-area grid-auto-columns grid-auto-flow grid-auto-rows ' +
        'grid-column grid-column-end grid-column-gap grid-column-start grid-gap grid-row grid-row-end grid-row-gap grid-row-start ' +
        'grid-template grid-template-areas grid-template-columns grid-template-rows height hyphens image-rendering inline-size inset ' +
        'isolation justify-content justify-items justify-self left letter-spacing line-break line-clamp line-height list-style ' +
        'list-style-image list-style-position list-style-type margin margin-block margin-bottom margin-inline margin-inline-end ' +
        'margin-inline-start margin-left margin-right margin-top mask max-block-size max-height max-inline-size max-width min-block-size ' +
        'min-height min-inline-size min-width mix-blend-mode object-fit object-position opacity order orphans outline outline-color ' +
        'outline-offset outline-style outline-width overflow overflow-anchor overflow-wrap overflow-x overflow-y overscroll-behavior ' +
        'padding padding-block padding-bottom padding-inline padding-inline-end padding-inline-start padding-left padding-right padding-top ' +
        'page-break-after page-break-before page-break-inside perspective perspective-origin place-content place-items place-self ' +
        'pointer-events position quotes resize right rotate row-gap scale scroll-behavior scroll-margin scroll-padding scroll-snap-align ' +
        'scroll-snap-type scrollbar-color scrollbar-width shape-outside speak stroke stroke-dasharray stroke-dashoffset stroke-linecap ' +
        'stroke-linejoin stroke-opacity stroke-width tab-size table-layout text-align text-align-last text-decoration text-decoration-color ' +
        'text-decoration-line text-decoration-style text-indent text-overflow text-rendering text-shadow text-transform text-underline-offset ' +
        'top touch-action transform transform-origin transform-style transition transition-delay transition-duration transition-property ' +
        'transition-timing-function translate unicode-bidi user-select vertical-align visibility white-space widows width will-change ' +
        'word-break word-spacing word-wrap writing-mode z-index zoom -webkit-appearance -webkit-transform -webkit-transition ' +
        '-webkit-user-select -webkit-box-orient -webkit-line-clamp -webkit-overflow-scrolling -webkit-tap-highlight-color ' +
        '-webkit-font-smoothing -webkit-backdrop-filter -webkit-mask -moz-appearance -moz-user-select -ms-transform -ms-user-select'
    ).split(' ');
    cssProperties.forEach(function (name) {
        var camel = name.replace(/^-/, '').replace(/-([a-z])/g, function (m, c) { return c.toUpperCase(); });
        if (name.charAt(0) === '-' && name.indexOf('-ms-') !== 0) camel = camel.charAt(0).toUpperCase() + camel.slice(1);
        var accessor = { get: function () { return this.getPropertyValue(name); }, set: function (v) { this.setProperty(name, v); }, configurable: true, enumerable: true };
        Object.defineProperty(CSSStyleDeclaration.prototype, camel, accessor);
        if (name.charAt(0) === '-') Object.defineProperty(CSSStyleDeclaration.prototype, camel.charAt(0).toLowerCase() + camel.slice(1), accessor);
        if (camel !== name) Object.defineProperty(CSSStyleDeclaration.prototype, name, accessor);
    });
    Object.defineProperty(CSSStyleDeclaration.prototype, 'cssFloat', { get: function () { return this.getPropertyValue('float'); }, set: function (v) { this.setProperty('float', v); }, configurable: true, enumerable: true });
    Object.keys(CSSStyleDeclaration.prototype).forEach(function (k) {
        var d = Object.getOwnPropertyDescriptor(CSSStyleDeclaration.prototype, k);
        if (typeof d.value === 'function') Object.defineProperty(CSSStyleDeclaration.prototype, k, { enumerable: false });
    });
    defineGlobal('CSSStyleDeclaration', CSSStyleDeclaration);
    [HTMLElement.prototype, SVGElement.prototype].forEach(function (proto) {
        getter(proto, 'style', function () {
            return this.__style || (hidden(this, '__style', styleFor(this)), this.__style);
        }, function (v) { this.setAttribute('style', String(v)); });
    });

    // getComputedStyle: the cascade from PageDom (stylesheets, style attribute, inheritance, browser defaults)
    function ComputedStyle(element) {
        var values = dom.computedStyle(element);
        var style = Object.create(CSSStyleDeclaration.prototype);
        hidden(style, '_el', null);
        hidden(style, '_src', null);
        hidden(style, '_list', Object.keys(values).map(function (k) { return [k, values[k], false]; }));
        hidden(style, '_readOnly', true);
        return style;
    }
    defineGlobal('getComputedStyle', function getComputedStyle(element, pseudo) {
        if (!dom.isNode(element) || element.nodeType !== 1) throw new TypeError("Failed to execute 'getComputedStyle' on 'Window': parameter 1 is not of type 'Element'.");
        return ComputedStyle(element);
    });

    // ---- CSSOM: document.styleSheets, CSSStyleSheet and its rules (insertRule reaches the rendered page) -----
    function CSSRule() { throw new TypeError('Illegal constructor'); }
    ['', 'STYLE_RULE', 'CHARSET_RULE', 'IMPORT_RULE', 'MEDIA_RULE', 'FONT_FACE_RULE', 'PAGE_RULE', 'KEYFRAMES_RULE', 'KEYFRAME_RULE', '', 'NAMESPACE_RULE', '', 'SUPPORTS_RULE'].forEach(function (name, i) {
        if (name) { CSSRule[name] = i; Object.defineProperty(CSSRule.prototype, name, { value: i }); }
    });
    function ruleClass(name, type) {
        var ctor = function () { throw new TypeError('Illegal constructor'); };
        Object.defineProperty(ctor, 'name', { value: name });
        ctor.prototype = Object.create(CSSRule.prototype);
        hidden(ctor.prototype, 'constructor', ctor);
        Object.defineProperty(ctor.prototype, 'type', { value: type });
        defineGlobal(name, ctor);
        return ctor;
    }
    var CSSStyleRule = ruleClass('CSSStyleRule', 1), CSSImportRule = ruleClass('CSSImportRule', 3), CSSMediaRule = ruleClass('CSSMediaRule', 4),
        CSSFontFaceRule = ruleClass('CSSFontFaceRule', 5), CSSPageRule = ruleClass('CSSPageRule', 6), CSSKeyframesRule = ruleClass('CSSKeyframesRule', 7),
        CSSNamespaceRule = ruleClass('CSSNamespaceRule', 10), CSSSupportsRule = ruleClass('CSSSupportsRule', 12), CSSOtherRule = ruleClass('CSSLayerBlockRule', 0);
    defineGlobal('CSSRule', CSSRule);
    function ruleList(items) {
        hidden(items, 'item', function (i) { return this[i] || null; });
        return items;
    }
    function mediaList(text) {
        var parts = text ? text.split(',').map(function (m) { return m.trim(); }).filter(Boolean) : [];
        var list = { mediaText: parts.join(', '), length: parts.length, item: function (i) { return parts[i] || null; }, toString: function () { return parts.join(', '); } };
        parts.forEach(function (p, i) { list[i] = p; });
        return list;
    }
    function makeRule(text, sheet, index, parentRule) {
        var at = /^@(-webkit-|-moz-)?([\w-]+)\s*([^{;]*)/.exec(text);
        var brace = text.indexOf('{');
        var inner = brace >= 0 ? text.slice(brace + 1, text.lastIndexOf('}')) : '';
        var rule;
        if (!at) {
            rule = Object.create(CSSStyleRule.prototype);
            var selector = text.slice(0, brace).trim();
            hidden(rule, '_selector', selector);
            var style = Object.create(CSSStyleDeclaration.prototype);
            hidden(style, '_el', null);
            hidden(style, '_src', inner.trim());
            hidden(style, '_list', parseDeclarations(inner));
            hidden(style, '_onWrite', function (declarationsText) {
                if (sheet && sheet._owner && index >= 0 && !parentRule) dom.replaceRule(sheet._owner, index, rule._selector + ' { ' + declarationsText + ' }');
            });
            hidden(rule, '_style', style);
        } else {
            var name = at[2].toLowerCase(), prelude = at[3].trim();
            var ctor = { media: CSSMediaRule, 'import': CSSImportRule, 'font-face': CSSFontFaceRule, keyframes: CSSKeyframesRule, supports: CSSSupportsRule, page: CSSPageRule, namespace: CSSNamespaceRule }[name] || CSSOtherRule;
            rule = Object.create(ctor.prototype);
            if (name === 'media') { rule.media = mediaList(prelude); rule.conditionText = prelude; }
            if (name === 'supports') rule.conditionText = prelude;
            if (name === 'keyframes') rule.name = prelude;
            if (name === 'import') { var m = /url\(\s*['"]?([^'")]+)|['"]([^'"]+)/.exec(prelude); rule.href = m ? (m[1] || m[2]) : ''; }
            if (brace >= 0 && name !== 'font-face' && name !== 'page') {
                var children = dom.splitRules(inner).map(function (child) { return makeRule(child, sheet, -1, rule); });
                hidden(rule, '_children', ruleList(children));
            }
        }
        hidden(rule, '_text', text);
        rule.parentStyleSheet = sheet;
        rule.parentRule = parentRule || null;
        return rule;
    }
    getter(CSSRule.prototype, 'cssText', function () { return this._text; });
    getter(CSSStyleRule.prototype, 'selectorText', function () { return this._selector; }, function (v) {
        var text = String(v) + ' { ' + this._style.cssText + ' }';
        this._selector = String(v);
        if (this.parentStyleSheet && this.parentStyleSheet._owner && !this.parentRule) {
            var i = Array.prototype.indexOf.call(this.parentStyleSheet.cssRules, this);
            if (i >= 0) dom.replaceRule(this.parentStyleSheet._owner, i, text);
        }
    });
    getter(CSSStyleRule.prototype, 'style', function () { return this._style; }, function (v) { this._style.cssText = v; });
    getter(CSSStyleRule.prototype, 'cssText', function () { return this._selector + ' { ' + this._style.cssText + ' }'; });
    [CSSMediaRule, CSSSupportsRule, CSSKeyframesRule, CSSOtherRule].forEach(function (ctor) {
        getter(ctor.prototype, 'cssRules', function () { return this._children || ruleList([]); });
    });

    function CSSStyleSheet(options) {
        if (!(this instanceof CSSStyleSheet)) throw new TypeError("Failed to construct 'CSSStyleSheet': Please use the 'new' operator.");
        hidden(this, '_owner', null);
        hidden(this, '_rules', []);   // a constructed sheet keeps its rules here until it is adopted
        hidden(this, '_media', options && options.media ? String(options.media) : '');
        hidden(this, '_cache', null);
        this.disabled = !!(options && options.disabled);
    }
    function sheetFor(owner) {
        if (owner.__sheet) return owner.__sheet;
        var sheet = Object.create(CSSStyleSheet.prototype);
        hidden(sheet, '_owner', owner);
        hidden(sheet, '_rules', null);
        hidden(sheet, '_media', null);
        hidden(sheet, '_cache', null);
        sheet.disabled = false;
        hidden(owner, '__sheet', sheet);
        return sheet;
    }
    function sheetTexts(sheet) { return sheet._owner ? dom.sheetRules(sheet._owner) : sheet._rules; }
    getter(CSSStyleSheet.prototype, 'cssRules', function () {
        var texts = sheetTexts(this);
        var key = texts.join('\u0000');
        if (this._cache && this._cache.key === key) return this._cache.rules;
        var sheet = this;
        var rules = ruleList(texts.map(function (t, i) { return makeRule(t, sheet, i, null); }));
        this._cache = { key: key, rules: rules };
        return rules;
    });
    getter(CSSStyleSheet.prototype, 'rules', function () { return this.cssRules; });
    getter(CSSStyleSheet.prototype, 'ownerNode', function () { return this._adopted ? null : this._owner; });
    getter(CSSStyleSheet.prototype, 'href', function () {
        return this._owner && this._owner.localName === 'link' ? this._owner.href : null;
    });
    getter(CSSStyleSheet.prototype, 'title', function () { return this._owner ? this._owner.getAttribute('title') : null; });
    getter(CSSStyleSheet.prototype, 'media', function () { return mediaList(this._owner ? (this._owner.getAttribute('media') || '') : this._media); });
    getter(CSSStyleSheet.prototype, 'type', function () { return 'text/css'; });
    getter(CSSStyleSheet.prototype, 'parentStyleSheet', function () { return null; });
    getter(CSSStyleSheet.prototype, 'ownerRule', function () { return null; });
    hidden(CSSStyleSheet.prototype, 'insertRule', function (rule, index) {
        index = index === undefined ? 0 : Number(index) || 0;
        if (this._owner) return dom.insertRule(this._owner, String(rule), index);
        var parsed = dom.splitRules(String(rule));
        if (parsed.length !== 1) throw new DOMException("Failed to execute 'insertRule' on 'CSSStyleSheet': Failed to parse the rule '" + rule + "'.", 'SyntaxError');
        if (index < 0 || index > this._rules.length) throw new DOMException("Failed to execute 'insertRule' on 'CSSStyleSheet': The index provided (" + index + ') is larger than the maximum index (' + this._rules.length + ').', 'IndexSizeError');
        this._rules.splice(index, 0, parsed[0]);
        return index;
    });
    hidden(CSSStyleSheet.prototype, 'deleteRule', function (index) {
        index = Number(index) || 0;
        if (this._owner) { dom.deleteRule(this._owner, index); return; }
        if (index < 0 || index >= this._rules.length) throw new DOMException("Failed to execute 'deleteRule' on 'CSSStyleSheet': The index provided (" + index + ') is larger than the maximum index.', 'IndexSizeError');
        this._rules.splice(index, 1);
    });
    hidden(CSSStyleSheet.prototype, 'addRule', function (selector, style, index) {
        this.insertRule(String(selector) + ' { ' + (style === undefined ? '' : String(style)) + ' }', index === undefined ? this.cssRules.length : index);
        return -1;
    });
    hidden(CSSStyleSheet.prototype, 'removeRule', function (index) { this.deleteRule(index === undefined ? 0 : index); });
    hidden(CSSStyleSheet.prototype, 'replaceSync', function (text) {
        if (this._owner && !this._adopted) throw new DOMException("Failed to execute 'replaceSync' on 'CSSStyleSheet': Can't call replaceSync on non-constructed CSSStyleSheets.", 'NotAllowedError');
        if (this._owner) dom.replaceSheet(this._owner, String(text));
        else this._rules = dom.splitRules(String(text));
    });
    hidden(CSSStyleSheet.prototype, 'replace', function (text) {
        try { this.replaceSync(text); return Promise.resolve(this); } catch (e) { return Promise.reject(e); }
    });
    defineGlobal('CSSStyleSheet', CSSStyleSheet);
    [global.HTMLStyleElement, global.HTMLLinkElement].forEach(function (ctor) {
        if (!ctor) return;
        getter(ctor.prototype, 'sheet', function () {
            if (!this.isConnected) return null;
            if (this.localName === 'link' && !/(^|\s)stylesheet(\s|$)/i.test(this.rel || '')) return null;
            return sheetFor(this);
        });
    });
    defineGlobal('StyleSheet', CSSStyleSheet);
    defineGlobal('CSSRuleList', function CSSRuleList() { throw new TypeError('Illegal constructor'); });
    defineGlobal('StyleSheetList', function StyleSheetList() { throw new TypeError('Illegal constructor'); });

    // ---- attributes (NamedNodeMap / Attr) --------------------------------------------------------------------
    function Attr() { throw new TypeError('Illegal constructor'); }
    function makeAttr(element, name) {
        var attr = Object.create(Attr.prototype);
        hidden(attr, '_el', element);
        hidden(attr, '_name', name);
        return attr;
    }
    Attr.prototype = { constructor: Attr, nodeType: 2, namespaceURI: null, prefix: null, specified: true };
    getter(Attr.prototype, 'name', function () { return this._name; });
    getter(Attr.prototype, 'localName', function () { return this._name; });
    getter(Attr.prototype, 'nodeName', function () { return this._name; });
    getter(Attr.prototype, 'ownerElement', function () { return this._el; });
    getter(Attr.prototype, 'value', function () { var v = this._el ? this._el.getAttribute(this._name) : this._value; return v === null ? '' : v; },
        function (v) { if (this._el) this._el.setAttribute(this._name, String(v)); else hidden(this, '_value', String(v)); });
    getter(Attr.prototype, 'nodeValue', function () { return this.value; }, function (v) { this.value = v; });
    getter(Attr.prototype, 'textContent', function () { return this.value; }, function (v) { this.value = v; });
    function NamedNodeMap() { throw new TypeError('Illegal constructor'); }
    NamedNodeMap.prototype = {
        constructor: NamedNodeMap,
        item: function (i) { return this[i] || null; },
        getNamedItem: function (name) { return this._el.hasAttribute(name) ? makeAttr(this._el, String(name).toLowerCase()) : null; },
        getNamedItemNS: function (ns, name) { return this.getNamedItem(name); },
        setNamedItem: function (attr) { this._el.setAttribute(attr.name, attr.value); return null; },
        removeNamedItem: function (name) {
            var old = this.getNamedItem(name);
            if (!old) throw new DOMException("Failed to execute 'removeNamedItem' on 'NamedNodeMap': No item with name '" + name + "' was found.", 'NotFoundError');
            var value = old.value;
            this._el.removeAttribute(name);
            hidden(old, '_el', null);
            hidden(old, '_value', value);
            return old;
        },
        removeNamedItemNS: function (ns, name) { return this.removeNamedItem(name); }
    };
    NamedNodeMap.prototype[Symbol.iterator] = Array.prototype.values;
    getter(Element.prototype, 'attributes', function () {
        var map = Object.create(NamedNodeMap.prototype);
        hidden(map, '_el', this);
        var names = this.getAttributeNames();
        for (var i = 0; i < names.length; i++) {
            Object.defineProperty(map, i, { value: makeAttr(this, names[i]), enumerable: true, configurable: true });
            if (!(names[i] in map)) hidden(map, names[i], map[i]);
        }
        hidden(map, 'length', names.length);
        return map;
    });
    Element.prototype.getAttributeNode = function (name) { return this.hasAttribute(name) ? makeAttr(this, String(name).toLowerCase()) : null; };
    Element.prototype.setAttributeNode = function (attr) { this.setAttribute(attr.name, attr.value); return null; };
    Element.prototype.removeAttributeNode = function (attr) { this.removeAttribute(attr.name); return attr; };
    document.createAttribute = function (name) { var attr = makeAttr(null, String(name).toLowerCase()); hidden(attr, '_value', ''); return attr; };
    ['Attr', 'NamedNodeMap'].forEach(function (name) { defineGlobal(name, name === 'Attr' ? Attr : NamedNodeMap); });

    // ---- focus, click and the browser's default actions ------------------------------------------------------
    function isDisabled(element) {
        if (!element.hasAttribute('disabled')) return false;
        return /^(button|input|select|textarea|optgroup|option|fieldset)$/.test(element.localName);
    }
    function fireFocus(target, type, wrapperType, related) {
        fire(target, new FocusEvent(type, { relatedTarget: related || null, view: global, composed: true }));
        fire(target, new FocusEvent(wrapperType, { bubbles: true, relatedTarget: related || null, view: global, composed: true }));
    }
    function focusElement(element) {
        var previous = dom.activeElement();
        if (!dom.focus(element)) return;
        if (previous && previous !== element) fireFocus(previous, 'blur', 'focusout', element);
        fireFocus(element, 'focus', 'focusin', previous);
    }
    function blurElement(element) {
        if (dom.blur(element)) fireFocus(element, 'blur', 'focusout', null);
    }
    [HTMLElement.prototype, SVGElement.prototype].forEach(function (proto) {
        hidden(proto, 'focus', function focus() { focusElement(this); });
        hidden(proto, 'blur', function blur() { blurElement(this); });
    });

    // What a click on node activates: the nearest link, button, input, label or summary around it
    function activationTarget(node) {
        for (var n = node; n && n.nodeType === 1; n = n.parentNode) {
            var tag = n.localName;
            if ((tag === 'a' || tag === 'area') && n.hasAttribute('href')) return n;
            if (tag === 'button' || tag === 'input' || tag === 'label' || tag === 'summary' || tag === 'select' || tag === 'textarea') return n;
        }
        return null;
    }
    function isToggle(element) {
        return element && element.localName === 'input' && (element.type === 'checkbox' || element.type === 'radio');
    }
    function mouse(type, cancelable) {
        return new MouseEvent(type, { bubbles: true, cancelable: cancelable, composed: true, view: global, detail: 1, button: 0 });
    }

    // A click: the click event, then (unless a listener cancelled it) the activated element's default action.
    // uiChecked: for a checkbox/radio the user clicked, the state HomeNet's control already switched to.
    function runClick(target, uiChecked) {
        var act = activationTarget(target);
        if (act && isDisabled(act)) return false;
        var toggle = isToggle(act);
        var oldChecked, newChecked;
        if (toggle) {
            oldChecked = uiChecked === undefined ? act.checked : (act.type === 'checkbox' ? !uiChecked : dom.isChecked(act));
            newChecked = uiChecked === undefined ? (act.type === 'checkbox' ? !oldChecked : true) : uiChecked;
            if (uiChecked === undefined) act.checked = newChecked; else dom.setCheckedQuiet(act, newChecked);
        }
        var ok = fire(target, mouse('click', true));
        if (toggle) {
            if (!ok) { act.checked = oldChecked; return false; }
            if (newChecked !== oldChecked) {
                fire(act, new InputEvent('input', { bubbles: true, composed: true }));
                fireSimple(act, 'change', true, false);
            }
            return true;
        }
        if (ok && act) activate(act, target);
        return ok;
    }

    function activate(element, clicked) {
        var tag = element.localName;
        if (tag === 'a' || tag === 'area') { followLink(element); return; }
        if (tag === 'button' || (tag === 'input' && /^(submit|image|reset)$/.test(element.type))) {
            var form = element.form;
            if (!form) return;
            var type = element.type;
            if (type === 'submit' || type === 'image') submitForm(form, element);
            else if (type === 'reset') form.reset();
            return;
        }
        if (tag === 'label') {
            var control = element.control;
            if (control && control !== clicked && !control.contains(clicked)) {
                runClick(control);
                if (/^(input|select|textarea)$/.test(control.localName) && !isToggle(control)) focusElement(control);
            }
            return;
        }
        if (tag === 'summary') {
            var details = element.parentNode;
            if (details && details.localName === 'details') {
                if (details.hasAttribute('open')) details.removeAttribute('open'); else details.setAttribute('open', '');
                fire(details, new global.ToggleEvent('toggle', { oldState: details.open ? 'closed' : 'open', newState: details.open ? 'open' : 'closed' }));
            }
        }
    }

    function followLink(link) {
        var raw = link.getAttribute('href');
        if (raw === null) return;
        var trimmed = raw.trim();
        if (/^javascript:/i.test(trimmed)) {
            var code = trimmed.slice(11);
            try { code = decodeURIComponent(code); } catch (e) { }
            try { (0, eval)(code); } catch (e) { native.reportError(e); }
            return;
        }
        var target = (link.getAttribute('target') || '').toLowerCase();
        if (target === '_blank' || (target && target !== '_self' && target !== '_top' && target !== '_parent')) {
            global.open(link.href);
            return;
        }
        global.location.href = link.href;
    }

    function submitForm(form, submitter) {
        var event = new SubmitEvent('submit', { bubbles: true, cancelable: true, submitter: submitter || null });
        if (!fire(form, event)) return;
        form._homenetSubmit(submitter || null);
    }
    hidden(HTMLFormElement.prototype, 'submit', function submit() { this._homenetSubmit(null); });
    hidden(HTMLFormElement.prototype, 'requestSubmit', function requestSubmit(submitter) {
        if (submitter && submitter.form !== this) throw new DOMException("Failed to execute 'requestSubmit' on 'HTMLFormElement': The specified element is not owned by this form element.", 'NotFoundError');
        submitForm(this, submitter || null);
    });
    hidden(HTMLFormElement.prototype, 'reset', function reset() {
        if (fireSimple(this, 'reset', true, true)) this._homenetReset();
    });
    [HTMLElement.prototype, SVGElement.prototype].forEach(function (proto) {
        hidden(proto, 'click', function click() {
            if (isDisabled(this) || this.__clicking) return;
            hidden(this, '__clicking', true);
            try { runClick(this); } finally { this.__clicking = false; }
        });
    });

    // Enter in a text field submits its form: through its default button if it has one
    var implicitSubmitTypes = /^(text|search|url|tel|email|password|date|month|week|time|datetime-local|number)$/;
    function implicitSubmit(field) {
        var form = field.form;
        if (!form) return;
        var elements = form.elements;
        for (var i = 0; i < elements.length; i++) {
            var e = elements[i];
            if ((e.localName === 'button' && e.type === 'submit') || (e.localName === 'input' && (e.type === 'submit' || e.type === 'image'))) {
                if (!isDisabled(e)) runClick(e);
                return;
            }
        }
        submitForm(form, null);
    }

    // ---- what the user did (from PageDom.Ui*) -----------------------------------------------------------------
    function userKey(target, init) {
        var key = init.key;
        var charCode = key.length === 1 ? key.charCodeAt(0) : key === 'Enter' ? 13 : 0;
        var options = {
            key: key, code: init.code, keyCode: init.keyCode, which: init.keyCode, charCode: init.type === 'keypress' ? charCode : 0,
            shiftKey: init.shiftKey, ctrlKey: init.ctrlKey, altKey: init.altKey, metaKey: init.metaKey,
            bubbles: true, cancelable: true, composed: true, view: global
        };
        var ok = fire(target, new KeyboardEvent(init.type, options));
        if (init.type !== 'keydown' || !ok) return;
        if (charCode && !init.ctrlKey && !init.altKey && !init.metaKey) {
            options.charCode = charCode;
            options.keyCode = charCode;
            options.which = charCode;
            ok = fire(target, new KeyboardEvent('keypress', options));
        }
        if (ok && key === 'Enter' && target.localName === 'input' && implicitSubmitTypes.test(target.type)) implicitSubmit(target);
    }

    function uiHook(kind, target, argument) {
        switch (kind) {
            case 'click':
                fire(target, new global.PointerEvent('pointerdown', { bubbles: true, cancelable: true, composed: true, view: global, button: 0, buttons: 1 }));
                fire(target, mouse('mousedown', true));
                fire(target, new global.PointerEvent('pointerup', { bubbles: true, cancelable: true, composed: true, view: global, button: 0 }));
                fire(target, mouse('mouseup', true));
                runClick(target);
                break;
            case 'toggle':
                runClick(target, argument);
                break;
            case 'input':
                fire(target, new InputEvent('input', { bubbles: true, composed: true, inputType: 'insertText' }));
                break;
            case 'change':
                if (target.localName === 'select') fire(target, new InputEvent('input', { bubbles: true, composed: true }));
                fireSimple(target, 'change', true, false);
                break;
            case 'key':
                userKey(target, argument);
                break;
            case 'focus':
                if (argument) fireFocus(argument, 'blur', 'focusout', target);
                fireFocus(target, 'focus', 'focusin', argument);
                break;
            case 'blur':
                fireFocus(target, 'blur', 'focusout', null);
                break;
        }
    }

    // ---- MutationObserver -----------------------------------------------------------------------------------
    var observers = [];
    var deliveryQueued = false;
    function MutationObserver(callback) {
        if (!(this instanceof MutationObserver)) throw new TypeError("Failed to construct 'MutationObserver': Please use the 'new' operator.");
        if (typeof callback !== 'function') throw new TypeError("Failed to construct 'MutationObserver': The callback provided as parameter 1 is not a function.");
        hidden(this, '_callback', callback);
        hidden(this, '_registrations', []);
        hidden(this, '_records', []);
    }
    MutationObserver.prototype.observe = function (target, options) {
        if (!dom.isNode(target)) throw new TypeError("Failed to execute 'observe' on 'MutationObserver': parameter 1 is not of type 'Node'.");
        options = options || {};
        var o = {
            childList: !!options.childList,
            attributes: options.attributes !== undefined ? !!options.attributes : (options.attributeOldValue !== undefined || options.attributeFilter !== undefined),
            characterData: options.characterData !== undefined ? !!options.characterData : options.characterDataOldValue !== undefined,
            subtree: !!options.subtree,
            attributeOldValue: !!options.attributeOldValue,
            characterDataOldValue: !!options.characterDataOldValue,
            attributeFilter: options.attributeFilter ? Array.prototype.slice.call(options.attributeFilter).map(String) : null
        };
        if (!o.childList && !o.attributes && !o.characterData) {
            throw new TypeError("Failed to execute 'observe' on 'MutationObserver': The options object must set at least one of 'attributes', 'characterData', or 'childList' to true.");
        }
        for (var i = 0; i < this._registrations.length; i++) {
            if (this._registrations[i].target === target) { this._registrations[i].options = o; return; }
        }
        this._registrations.push({ target: target, options: o });
        if (observers.indexOf(this) < 0) observers.push(this);
        dom.setObserving(true);
    };
    MutationObserver.prototype.disconnect = function () {
        this._registrations = [];
        this._records = [];
        var at = observers.indexOf(this);
        if (at >= 0) observers.splice(at, 1);
        if (observers.length === 0) dom.setObserving(false);
    };
    MutationObserver.prototype.takeRecords = function () {
        var records = this._records;
        this._records = [];
        return records;
    };
    defineGlobal('MutationObserver', MutationObserver);
    defineGlobal('WebKitMutationObserver', MutationObserver);
    function MutationRecord() { }
    function nodeArray(items) {
        hidden(items, 'item', function (i) { return this[i] || null; });
        return items;
    }
    function deliverMutations() {
        deliveryQueued = false;
        var list = observers.slice();
        for (var i = 0; i < list.length; i++) {
            var records = list[i].takeRecords();
            if (records.length === 0) continue;
            try { list[i]._callback.call(list[i], records, list[i]); } catch (e) { native.reportError(e); }
        }
    }
    function mutationHook(type, target, added, removed, previous, next, attributeName, oldValue) {
        for (var i = 0; i < observers.length; i++) {
            var observer = observers[i], matched = false, wantOld = false;
            for (var r = 0; r < observer._registrations.length; r++) {
                var reg = observer._registrations[r], o = reg.options;
                if (reg.target !== target && !(o.subtree && reg.target.contains(target))) continue;
                if (type === 'attributes' && (!o.attributes || (o.attributeFilter && o.attributeFilter.indexOf(attributeName) < 0))) continue;
                if (type === 'characterData' && !o.characterData) continue;
                if (type === 'childList' && !o.childList) continue;
                matched = true;
                if ((type === 'attributes' && o.attributeOldValue) || (type === 'characterData' && o.characterDataOldValue)) wantOld = true;
            }
            if (!matched) continue;
            var record = Object.create(MutationRecord.prototype);
            record.type = type;
            record.target = target;
            record.addedNodes = nodeArray(added.slice());
            record.removedNodes = nodeArray(removed.slice());
            record.previousSibling = previous;
            record.nextSibling = next;
            record.attributeName = attributeName;
            record.attributeNamespace = null;
            record.oldValue = wantOld ? oldValue : null;
            observer._records.push(record);
            if (!deliveryQueued) {
                deliveryQueued = true;
                global.queueMicrotask(deliverMutations);
            }
        }
    }

    // ---- custom elements ------------------------------------------------------------------------------------
    var definedConstructors = {};
    var whenDefinedPromises = {};
    function CustomElementRegistry() { throw new TypeError('Illegal constructor'); }
    var validName = /^[a-z][a-z0-9._·À-￿]*-[a-z0-9._·À-￿-]*$/;
    var reservedNames = ['annotation-xml', 'color-profile', 'font-face', 'font-face-src', 'font-face-uri', 'font-face-format', 'font-face-name', 'missing-glyph'];
    CustomElementRegistry.prototype = {
        constructor: CustomElementRegistry,
        define: function (name, constructor, options) {
            name = String(name);
            if (typeof constructor !== 'function') throw new TypeError("Failed to execute 'define' on 'CustomElementRegistry': The provided value is not of type 'Function'.");
            if (!validName.test(name) || reservedNames.indexOf(name) >= 0) {
                throw new DOMException("Failed to execute 'define' on 'CustomElementRegistry': \"" + name + "\" is not a valid custom element name", 'SyntaxError');
            }
            var proto = constructor.prototype;
            if (proto === null || (typeof proto !== 'object' && typeof proto !== 'function')) throw new TypeError("Failed to execute 'define' on 'CustomElementRegistry': The 'prototype' property of the constructor is not an object.");
            var observed = constructor.observedAttributes;
            var list = observed ? Array.prototype.slice.call(observed).map(String) : null;
            dom.defineElement(name, constructor, proto, options && options['extends'] ? String(options['extends']) : null, list, false);
            definedConstructors[name] = constructor;
            var pending = whenDefinedPromises[name];
            if (pending) { pending.resolve(constructor); delete whenDefinedPromises[name]; }
        },
        get: function (name) { return definedConstructors[String(name)]; },
        getName: function (constructor) {
            for (var name in definedConstructors) if (definedConstructors[name] === constructor) return name;
            return null;
        },
        whenDefined: function (name) {
            name = String(name);
            if (definedConstructors[name]) return Promise.resolve(definedConstructors[name]);
            if (!validName.test(name)) return Promise.reject(new DOMException('"' + name + '" is not a valid custom element name', 'SyntaxError'));
            var entry = whenDefinedPromises[name];
            if (!entry) {
                entry = whenDefinedPromises[name] = {};
                entry.promise = new Promise(function (resolve) { entry.resolve = resolve; });
            }
            return entry.promise;
        },
        upgrade: function (root) { dom.upgrade(root); }
    };
    Object.keys(CustomElementRegistry.prototype).forEach(function (k) { Object.defineProperty(CustomElementRegistry.prototype, k, { enumerable: false }); });
    defineGlobal('CustomElementRegistry', CustomElementRegistry);
    defineGlobal('customElements', Object.create(CustomElementRegistry.prototype));

    // The older custom elements API (v0), still used by polyfilled bundles: createdCallback, attachedCallback, ...
    document.registerElement = function registerElement(name, options) {
        name = String(name).toLowerCase();
        options = options || {};
        var base = options['extends'] ? String(options['extends']).toLowerCase() : null;
        var proto = options.prototype || Object.create(HTMLElement.prototype);
        dom.defineElement(name, null, proto, base, null, true);
        var ctor = function () { return base ? document.createElement(base, { is: name }) : document.createElement(name); };
        ctor.prototype = proto;
        if (!Object.prototype.hasOwnProperty.call(proto, 'constructor')) hidden(proto, 'constructor', ctor);
        return ctor;
    };

    // ---- smaller DOM pieces ---------------------------------------------------------------------------------
    var NodeFilter = {
        FILTER_ACCEPT: 1, FILTER_REJECT: 2, FILTER_SKIP: 3, SHOW_ALL: 0xFFFFFFFF, SHOW_ELEMENT: 0x1, SHOW_ATTRIBUTE: 0x2,
        SHOW_TEXT: 0x4, SHOW_CDATA_SECTION: 0x8, SHOW_PROCESSING_INSTRUCTION: 0x40, SHOW_COMMENT: 0x80, SHOW_DOCUMENT: 0x100,
        SHOW_DOCUMENT_TYPE: 0x200, SHOW_DOCUMENT_FRAGMENT: 0x400
    };
    defineGlobal('NodeFilter', NodeFilter);
    function acceptNode(walker, node) {
        var bit = 1 << (node.nodeType - 1);
        if (!(walker.whatToShow & bit)) return NodeFilter.FILTER_SKIP;
        var filter = walker.filter;
        if (!filter) return NodeFilter.FILTER_ACCEPT;
        return typeof filter === 'function' ? filter(node) : filter.acceptNode(node);
    }
    function TreeWalker(root, whatToShow, filter) {
        this.root = root;
        this.whatToShow = whatToShow === undefined ? NodeFilter.SHOW_ALL : whatToShow >>> 0;
        this.filter = filter || null;
        this.currentNode = root;
    }
    TreeWalker.prototype.nextNode = function () {
        var node = this.currentNode, result = NodeFilter.FILTER_ACCEPT;
        while (true) {
            while (result !== NodeFilter.FILTER_REJECT && node.firstChild) {
                node = node.firstChild;
                result = acceptNode(this, node);
                if (result === NodeFilter.FILTER_ACCEPT) { this.currentNode = node; return node; }
            }
            var temp = node, sibling = null;
            while (temp) {
                if (temp === this.root) return null;
                sibling = temp.nextSibling;
                if (sibling) break;
                temp = temp.parentNode;
            }
            if (!sibling) return null;
            node = sibling;
            result = acceptNode(this, node);
            if (result === NodeFilter.FILTER_ACCEPT) { this.currentNode = node; return node; }
        }
    };
    TreeWalker.prototype.previousNode = function () {
        var node = this.currentNode;
        while (node && node !== this.root) {
            var previous = node.previousSibling;
            if (previous) { node = previous; while (node.lastChild) node = node.lastChild; }
            else node = node.parentNode;
            if (node && acceptNode(this, node) === NodeFilter.FILTER_ACCEPT) { this.currentNode = node; return node; }
        }
        return null;
    };
    TreeWalker.prototype.parentNode = function () {
        for (var node = this.currentNode; node && node !== this.root;) {
            node = node.parentNode;
            if (node && acceptNode(this, node) === NodeFilter.FILTER_ACCEPT) { this.currentNode = node; return node; }
        }
        return null;
    };
    function walkerStep(first, next) {
        return function () {
            for (var node = this.currentNode[first]; node; node = node[next]) {
                if (acceptNode(this, node) === NodeFilter.FILTER_ACCEPT) { this.currentNode = node; return node; }
            }
            return null;
        };
    }
    TreeWalker.prototype.firstChild = walkerStep('firstChild', 'nextSibling');
    TreeWalker.prototype.lastChild = walkerStep('lastChild', 'previousSibling');
    TreeWalker.prototype.nextSibling = function () { var n = this.currentNode.nextSibling; for (; n; n = n.nextSibling) if (acceptNode(this, n) === 1) { this.currentNode = n; return n; } return null; };
    TreeWalker.prototype.previousSibling = function () { var n = this.currentNode.previousSibling; for (; n; n = n.previousSibling) if (acceptNode(this, n) === 1) { this.currentNode = n; return n; } return null; };
    defineGlobal('TreeWalker', TreeWalker);
    document.createTreeWalker = function (root, whatToShow, filter) { return new TreeWalker(root, whatToShow, filter); };
    document.createNodeIterator = function (root, whatToShow, filter) {
        var walker = new TreeWalker(root, whatToShow, filter);
        var started = false;
        return {
            root: root, whatToShow: walker.whatToShow, filter: walker.filter,
            nextNode: function () {
                if (!started) { started = true; if (acceptNode(walker, root) === 1) return root; }
                return walker.nextNode();
            },
            previousNode: function () { return walker.previousNode(); },
            detach: function () { }
        };
    };

    // Range: enough for createContextualFragment, selectNodeContents and deleteContents
    function Range() {
        this.startContainer = document; this.startOffset = 0;
        this.endContainer = document; this.endOffset = 0;
        this.collapsed = true;
    }
    Range.START_TO_START = 0; Range.START_TO_END = 1; Range.END_TO_END = 2; Range.END_TO_START = 3;
    Range.prototype = {
        constructor: Range,
        setStart: function (node, offset) { this.startContainer = node; this.startOffset = offset; this._update(); },
        setEnd: function (node, offset) { this.endContainer = node; this.endOffset = offset; this._update(); },
        setStartBefore: function (node) { this.setStart(node.parentNode, Array.prototype.indexOf.call(node.parentNode.childNodes, node)); },
        setStartAfter: function (node) { this.setStart(node.parentNode, Array.prototype.indexOf.call(node.parentNode.childNodes, node) + 1); },
        setEndBefore: function (node) { this.setEnd(node.parentNode, Array.prototype.indexOf.call(node.parentNode.childNodes, node)); },
        setEndAfter: function (node) { this.setEnd(node.parentNode, Array.prototype.indexOf.call(node.parentNode.childNodes, node) + 1); },
        selectNode: function (node) { this.setStartBefore(node); this.setEndAfter(node); },
        selectNodeContents: function (node) { this.setStart(node, 0); this.setEnd(node, node.nodeType === 1 || node.nodeType === 9 || node.nodeType === 11 ? node.childNodes.length : node.length); },
        collapse: function (toStart) { if (toStart) this.setEnd(this.startContainer, this.startOffset); else this.setStart(this.endContainer, this.endOffset); },
        _update: function () { this.collapsed = this.startContainer === this.endContainer && this.startOffset === this.endOffset; },
        _nodes: function () {
            if (this.startContainer !== this.endContainer || this.startContainer.nodeType === 3) return [];
            return Array.prototype.slice.call(this.startContainer.childNodes, this.startOffset, this.endOffset);
        },
        createContextualFragment: function (html) {
            var context = this.startContainer.nodeType === 1 ? this.startContainer : (this.startContainer.parentNode || document.body);
            return dom.parseFragment(String(html), context);
        },
        deleteContents: function () { this._nodes().forEach(function (n) { n.remove(); }); this.collapse(true); },
        extractContents: function () {
            var fragment = document.createDocumentFragment();
            this._nodes().forEach(function (n) { fragment.appendChild(n); });
            this.collapse(true);
            return fragment;
        },
        cloneContents: function () {
            var fragment = document.createDocumentFragment();
            this._nodes().forEach(function (n) { fragment.appendChild(n.cloneNode(true)); });
            return fragment;
        },
        insertNode: function (node) {
            var container = this.startContainer;
            if (container.nodeType === 3) container.parentNode.insertBefore(node, container.nextSibling);
            else container.insertBefore(node, container.childNodes[this.startOffset] || null);
        },
        surroundContents: function (parent) { parent.appendChild(this.extractContents()); this.insertNode(parent); },
        cloneRange: function () { var r = new Range(); r.setStart(this.startContainer, this.startOffset); r.setEnd(this.endContainer, this.endOffset); return r; },
        detach: function () { },
        getBoundingClientRect: function () { return { x: 0, y: 0, width: 0, height: 0, top: 0, left: 0, right: 0, bottom: 0 }; },
        getClientRects: function () { return []; },
        toString: function () { return this._nodes().map(function (n) { return n.textContent; }).join(''); }
    };
    getter(Range.prototype, 'commonAncestorContainer', function () {
        for (var node = this.startContainer; node; node = node.parentNode) if (node.contains(this.endContainer)) return node;
        return document;
    });
    defineGlobal('Range', Range);
    document.createRange = function () { return new Range(); };

    var selection = {
        rangeCount: 0, isCollapsed: true, type: 'None', anchorNode: null, focusNode: null, anchorOffset: 0, focusOffset: 0,
        addRange: function () { }, removeAllRanges: function () { }, removeRange: function () { }, empty: function () { },
        collapse: function () { }, collapseToStart: function () { }, collapseToEnd: function () { }, selectAllChildren: function () { },
        extend: function () { }, setBaseAndExtent: function () { }, containsNode: function () { return false; },
        getRangeAt: function () { throw new DOMException("Failed to execute 'getRangeAt' on 'Selection': 0 is not a valid index.", 'IndexSizeError'); },
        toString: function () { return ''; }
    };
    document.getSelection = function () { return selection; };
    defineGlobal('getSelection', function getSelection() { return selection; });

    var implementation = {
        createHTMLDocument: function (title) { return dom.createHTMLDocument(title); },
        createDocument: function () { return dom.createHTMLDocument(undefined); },
        createDocumentType: function (name, publicId, systemId) { return { nodeType: 10, name: name, publicId: publicId || '', systemId: systemId || '' }; },
        hasFeature: function () { return true; }
    };
    getter(document, 'implementation', function () { return implementation; });
    getter(document, 'styleSheets', function () {
        var sheets = dom.sheetOwners().filter(function (owner) { return !owner.__adoptedFor; }).map(sheetFor);
        hidden(sheets, 'item', function (i) { return this[i] || null; });
        return sheets;
    });
    // Constructed sheets (new CSSStyleSheet()) a page adopts are rendered through a <style> element of their own
    var adopted = [];
    getter(document, 'adoptedStyleSheets', function () { return adopted.slice(); }, function (list) {
        var next = Array.prototype.slice.call(list || []);
        adopted.forEach(function (sheet) {
            if (next.indexOf(sheet) < 0 && sheet._owner) {
                var texts = dom.sheetRules(sheet._owner);
                sheet._owner.remove();
                sheet._owner = null;
                sheet._adopted = false;
                sheet._rules = texts;
            }
        });
        next.forEach(function (sheet) {
            if (!(sheet instanceof CSSStyleSheet)) throw new TypeError("Failed to set the 'adoptedStyleSheets' property on 'Document': Failed to convert value to 'CSSStyleSheet'.");
            if (sheet._owner) return;
            var style = document.createElement('style');
            hidden(style, '__adoptedFor', sheet);
            (document.head || document.documentElement).appendChild(style);
            sheet._owner = style;
            sheet._adopted = true;
            dom.replaceSheet(style, (sheet._rules || []).join('\n'));
        });
        adopted = next;
    });
    var fonts = {
        status: 'loaded', size: 0, ready: Promise.resolve(),
        add: function () { return fonts; }, delete: function () { return false; }, clear: function () { }, has: function () { return false; },
        check: function () { return true; }, load: function () { return Promise.resolve([]); }, forEach: function () { },
        addEventListener: function () { }, removeEventListener: function () { }
    };
    fonts.ready = Promise.resolve(fonts);
    getter(document, 'fonts', function () { return fonts; });

    function DOMParser() { }
    DOMParser.prototype.parseFromString = function (text, type) { return dom.parseHTML(String(text)); };
    defineGlobal('DOMParser', DOMParser);
    function XMLSerializer() { }
    XMLSerializer.prototype.serializeToString = function (node) {
        if (node.nodeType === 9) return node.documentElement ? node.documentElement.outerHTML : '';
        if (node.nodeType === 11) { var div = document.createElement('div'); div.appendChild(node.cloneNode(true)); return div.innerHTML; }
        if (node.nodeType === 3) { var span = document.createElement('span'); span.textContent = node.data; return span.innerHTML; }
        return node.outerHTML;
    };
    defineGlobal('XMLSerializer', XMLSerializer);

    // ---- hooks PageDom calls --------------------------------------------------------------------------------
    dom.setHooks(mutationHook, function (target, type) { fireSimple(target, type, false, false); }, uiHook);
})(globalThis, __homenet);
""";
    }
}
