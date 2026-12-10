namespace HomeNet.Scripting
{
    // JavaScript that runs before a page's own scripts and builds the browser globals on top of the natives
    // PageScriptHost provides (passed in as `native`): window/self, events and their dispatch through the DOM tree,
    // location (navigation and hash changes), the document object's page-level properties, navigator, screen,
    // performance.now, requestAnimationFrame, alert/confirm/prompt, document.cookie and the rest of the console API.
    // The element side of the DOM is PageDom (native.dom) plus DomPrelude, which runs right after this.
    internal static class BrowserPrelude
    {
        public const string FileName = "<homenet-prelude>";

        public const string Source = """
(function (global, native) {
    'use strict';

    function hidden(obj, name, value) {
        Object.defineProperty(obj, name, { value: value, writable: true, configurable: true, enumerable: false });
    }
    function getter(obj, name, get, set) {
        Object.defineProperty(obj, name, { get: get, set: set, configurable: true, enumerable: true });
    }

    // ---- Events --------------------------------------------------------------------------------------------
    function Event(type, init) {
        if (!(this instanceof Event)) throw new TypeError("Failed to construct 'Event': Please use the 'new' operator.");
        if (arguments.length === 0) throw new TypeError("Failed to construct 'Event': 1 argument required, but only 0 present.");
        init = init || {};
        this.type = String(type);
        this.bubbles = !!init.bubbles;
        this.cancelable = !!init.cancelable;
        this.composed = !!init.composed;
        this.defaultPrevented = false;
        this.isTrusted = false;
        this.timeStamp = native.now();
        this.target = null;
        this.currentTarget = null;
        this.eventPhase = 0;
        hidden(this, '_stop', false);
        hidden(this, '_stopNow', false);
    }
    Event.NONE = 0; Event.CAPTURING_PHASE = 1; Event.AT_TARGET = 2; Event.BUBBLING_PHASE = 3;
    Event.prototype.preventDefault = function () { if (this.cancelable) this.defaultPrevented = true; };
    Event.prototype.stopPropagation = function () { this._stop = true; };
    Event.prototype.stopImmediatePropagation = function () { this._stop = true; this._stopNow = true; };
    Event.prototype.composedPath = function () { return this.target ? [this.target] : []; };
    Event.prototype.initEvent = function (type, bubbles, cancelable) { this.type = String(type); this.bubbles = !!bubbles; this.cancelable = !!cancelable; };
    getter(Event.prototype, 'returnValue', function () { return !this.defaultPrevented; }, function (v) { if (!v) this.preventDefault(); });

    function subEvent(name, fields) {
        var ctor = function (type, init) {
            Event.call(this, type, init);
            init = init || {};
            for (var i = 0; i < fields.length; i++) {
                var f = fields[i];
                this[f[0]] = init[f[0]] !== undefined ? init[f[0]] : f[1];
            }
        };
        ctor.prototype = Object.create(Event.prototype);
        hidden(ctor.prototype, 'constructor', ctor);
        Object.defineProperty(ctor, 'name', { value: name });
        return ctor;
    }
    var CustomEvent = subEvent('CustomEvent', [['detail', null]]);
    CustomEvent.prototype.initCustomEvent = function (type, bubbles, cancelable, detail) { this.initEvent(type, bubbles, cancelable); this.detail = detail; };
    var ErrorEvent = subEvent('ErrorEvent', [['message', ''], ['filename', ''], ['lineno', 0], ['colno', 0], ['error', null]]);
    var HashChangeEvent = subEvent('HashChangeEvent', [['oldURL', ''], ['newURL', '']]);
    var PopStateEvent = subEvent('PopStateEvent', [['state', null]]);
    var PromiseRejectionEvent = subEvent('PromiseRejectionEvent', [['promise', null], ['reason', undefined]]);
    var MessageEvent = subEvent('MessageEvent', [['data', null], ['origin', ''], ['source', null]]);

    function EventTarget() { hidden(this, '_listeners', {}); }
    function captureOf(options) { return typeof options === 'boolean' ? options : !!(options && options.capture); }
    EventTarget.prototype.addEventListener = function (type, listener, options) {
        if (listener == null) return;
        if (!this._listeners) hidden(this, '_listeners', {});
        var capture = captureOf(options);
        type = String(type);
        var list = this._listeners[type] || (this._listeners[type] = []);
        for (var i = 0; i < list.length; i++) if (list[i].listener === listener && list[i].capture === capture) return;
        var signal = options && typeof options === 'object' ? options.signal : null;
        if (signal && signal.aborted) return;
        var entry = { listener: listener, capture: capture, once: !!(options && typeof options === 'object' && options.once), removed: false };
        list.push(entry);
        if (signal && typeof signal.addEventListener === 'function') {
            var target = this;
            signal.addEventListener('abort', function () { target.removeEventListener(type, listener, capture); });
        }
    };
    EventTarget.prototype.removeEventListener = function (type, listener, options) {
        var list = this._listeners && this._listeners[type];
        if (!list) return;
        var capture = captureOf(options);
        for (var i = 0; i < list.length; i++) {
            if (list[i].listener === listener && list[i].capture === capture) {
                list[i].removed = true;
                list.splice(i, 1);
                return;
            }
        }
    };

    // Inline handlers: el.onclick = fn, or <button onclick="..."> compiled on first use like browsers do
    var bodyHandlerEvents = { load: 1, unload: 1, beforeunload: 1, hashchange: 1, popstate: 1, resize: 1, message: 1, online: 1, offline: 1, pageshow: 1, pagehide: 1, storage: 1 };
    function handlerFor(target, type) {
        var handler = target['on' + type];
        if (typeof handler === 'function') return handler;
        var element = target;
        if (target === global) {
            if (!bodyHandlerEvents[type] || !global.document || !global.document.body) return null;
            element = global.document.body;
        }
        if (!element.getAttribute || !native.dom.isNode(element)) return null;
        var code = element.getAttribute('on' + type);
        if (code === null || code === '') return null;
        var cache = element.__inlineHandlers || (hidden(element, '__inlineHandlers', {}), element.__inlineHandlers);
        var cached = cache[type];
        if (cached && cached.code === code) return cached.fn;
        var fn;
        try {
            fn = new Function('event', code);
        } catch (e) {
            native.reportError(e);
            fn = null;
        }
        cache[type] = { code: code, fn: fn };
        return fn;
    }

    function invokeListeners(target, event, phase) {
        event.currentTarget = target;
        event.eventPhase = phase;
        var list = target._listeners && target._listeners[event.type];
        if (list && list.length) {
            list = list.slice();
            for (var i = 0; i < list.length && !event._stopNow; i++) {
                var entry = list[i];
                if (entry.removed) continue;
                if (phase === 1 && !entry.capture) continue;
                if (phase === 3 && entry.capture) continue;
                if (entry.once) target.removeEventListener(event.type, entry.listener, entry.capture);
                try {
                    if (typeof entry.listener === 'function') entry.listener.call(target, event);
                    else if (entry.listener && typeof entry.listener.handleEvent === 'function') entry.listener.handleEvent(event);
                } catch (e) {
                    native.reportError(e);
                }
            }
        }
        if (phase !== 1 && !event._stopNow) {
            var handler = handlerFor(target, event.type);
            if (handler) {
                try {
                    var result = handler.call(target, event);
                    if (result === false) event.preventDefault();
                } catch (e) {
                    native.reportError(e);
                }
            }
        }
    }

    // DOM event dispatch: capture from the window down to the target, then the target, then bubbling back up.
    // Errors in one listener are reported to the console and the remaining listeners still run, like in browsers.
    EventTarget.prototype.dispatchEvent = function (event) {
        if (!(event instanceof Event)) throw new TypeError("Failed to execute 'dispatchEvent' on 'EventTarget': parameter 1 is not of type 'Event'.");
        if (event._dispatching) throw new global.DOMException("Failed to execute 'dispatchEvent' on 'EventTarget': The event is already being dispatched.", 'InvalidStateError');
        var path = [this];
        if (native.dom.isNode(this)) {
            for (var node = this.parentNode; node; node = node.parentNode) path.push(node);
            if (path[path.length - 1] === document) path.push(global);
        }
        hidden(event, '_dispatching', true);
        hidden(event, '_path', path);
        event._stop = false;
        event._stopNow = false;
        event.target = this;
        try {
            for (var i = path.length - 1; i > 0 && !event._stop; i--) invokeListeners(path[i], event, 1);
            if (!event._stop) invokeListeners(path[0], event, 2);
            if (event.bubbles) {
                for (var j = 1; j < path.length && !event._stop; j++) invokeListeners(path[j], event, 3);
            }
        } finally {
            event._dispatching = false;
            event.eventPhase = 0;
            event.currentTarget = null;
        }
        return !event.defaultPrevented;
    };
    Event.prototype.composedPath = function () { return this._path ? this._path.slice() : []; };

    // ---- Location ------------------------------------------------------------------------------------------
    var current = native.parseUrl(native.page.url, null);

    function Location() { }
    function setLocation(href, replace) {
        var next = native.parseUrl(String(href), current.href);
        if (!next) throw new SyntaxError("Failed to set the 'href' property on 'Location': '" + href + "' is not a valid URL.");
        // Only the #fragment changed: no page load, just a hashchange event (and a history entry, see WebPrelude)
        if (next.href.split('#')[0] === current.href.split('#')[0] && next.hash !== '' ) {
            if (next.hash !== current.hash) {
                var old = current.href;
                current = next;
                if (sameDocument) sameDocument(next.href, !!replace);
                global.setTimeout(function () {
                    global.dispatchEvent(new HashChangeEvent('hashchange', { oldURL: old, newURL: next.href }));
                }, 0);
            }
            return;
        }
        native.navigate(next.href, !!replace);
    }
    ['protocol', 'host', 'hostname', 'port', 'pathname', 'search', 'hash', 'origin', 'username', 'password'].forEach(function (part) {
        getter(Location.prototype, part, function () { return current[part]; }, part === 'origin' ? undefined : function (value) {
            if (part === 'hash') { value = String(value); setLocation(current.href.split('#')[0] + (value === '' ? '' : (value.charAt(0) === '#' ? value : '#' + value))); return; }
            if (part === 'search') { value = String(value); setLocation(current.href.split(/[?#]/)[0] + (value === '' ? '' : (value.charAt(0) === '?' ? value : '?' + value)) + current.hash); return; }
            if (part === 'pathname') { setLocation(current.origin + (String(value).charAt(0) === '/' ? '' : '/') + value + current.search + current.hash); return; }
            setLocation(native.withUrlPart(current.href, part, String(value)));
        });
    });
    getter(Location.prototype, 'href', function () { return current.href; }, function (v) { setLocation(v); });
    Location.prototype.assign = function (url) { setLocation(url); };
    Location.prototype.replace = function (url) { setLocation(url, true); };
    Location.prototype.reload = function () { native.navigate(current.href, true); };
    Location.prototype.toString = function () { return current.href; };
    hidden(Location.prototype, 'valueOf', function () { return this; });
    var location = new Location();
    // For history.pushState and popstate (WebPrelude takes this and deletes it)
    var sameDocument = null;
    hidden(global, '__homenetLocation', {
        href: function () { return current.href; },
        set: function (href) { var next = native.parseUrl(String(href), current.href); if (next) current = next; },
        onSameDocument: function (callback) { sameDocument = callback; }
    });

    // ---- Document: the live DOM's document object (PageDom); the DOM prelude adds the rest of the DOM -------
    var dom = native.dom;
    Object.setPrototypeOf(dom.ctors.Node.prototype, EventTarget.prototype);
    Object.setPrototypeOf(dom.ctors.Node, EventTarget);
    var document = dom.document;
    var readyState = 'loading';
    getter(document, 'readyState', function () { return readyState; });
    getter(document, 'URL', function () { return current.href; });
    getter(document, 'documentURI', function () { return current.href; });
    getter(document, 'location', function () { return location; }, function (v) { setLocation(v); });
    getter(document, 'cookie', function () { return native.getCookie(); }, function (v) { native.setCookie(String(v)); });
    getter(document, 'defaultView', function () { return global; });
    getter(document, 'domain', function () { return current.hostname; });
    document.referrer = native.page.referrer;
    document.characterSet = 'UTF-8';
    document.charset = 'UTF-8';
    document.inputEncoding = 'UTF-8';
    document.compatMode = 'CSS1Compat';
    document.contentType = 'text/html';
    document.designMode = 'off';
    document.visibilityState = 'visible';
    document.hidden = false;
    document.hasFocus = function () { return true; };
    hidden(global, '__setReadyState', function (state) {
        readyState = state;
        document.dispatchEvent(new Event('readystatechange'));
    });
    hidden(global, '__fireEvent', function (target, type) {
        // DOMContentLoaded bubbles from the document to the window, where many scripts listen for it
        (target === 'document' ? document : global).dispatchEvent(new Event(type, { bubbles: target === 'document' }));
    });
    hidden(global, '__setVisible', function (visible) {
        var state = visible ? 'visible' : 'hidden';
        if (document.visibilityState === state) return;
        document.visibilityState = state;
        document.hidden = !visible;
        document.dispatchEvent(new Event('visibilitychange'));
    });

    // ---- Window --------------------------------------------------------------------------------------------
    var listeners = {};
    hidden(global, '_listeners', listeners);
    // Bound to window, so a bare addEventListener(...) call (no `window.`) works from strict code too
    hidden(global, 'addEventListener', function addEventListener(type, listener, options) { return EventTarget.prototype.addEventListener.call(global, type, listener, options); });
    hidden(global, 'removeEventListener', function removeEventListener(type, listener, options) { return EventTarget.prototype.removeEventListener.call(global, type, listener, options); });
    hidden(global, 'dispatchEvent', function dispatchEvent(event) { return EventTarget.prototype.dispatchEvent.call(global, event); });

    var navigator = {
        userAgent: native.page.userAgent,
        appVersion: native.page.userAgent.replace(/^Mozilla\//, ''),
        appName: 'Netscape', appCodeName: 'Mozilla', product: 'Gecko', productSub: '20030107',
        vendor: '', vendorSub: '', platform: 'Win32', oscpu: 'Windows NT 10.0; Win64; x64',
        language: native.page.languages[0], languages: Object.freeze(native.page.languages.slice()),
        onLine: true, cookieEnabled: true, doNotTrack: null, webdriver: false,
        hardwareConcurrency: native.page.processors, maxTouchPoints: 0, pdfViewerEnabled: false,
        javaEnabled: function () { return false; },
        sendBeacon: function () { return false; }
    };
    var screen = {
        width: native.page.screenWidth, height: native.page.screenHeight,
        availWidth: native.page.screenWidth, availHeight: native.page.screenHeight,
        colorDepth: 24, pixelDepth: 24, orientation: { type: 'landscape-primary', angle: 0 }
    };
    var performance = {
        timeOrigin: Date.now() - native.now(),
        now: function () { return native.now(); },
        mark: function () { }, measure: function () { }, clearMarks: function () { }, clearMeasures: function () { },
        getEntries: function () { return []; }, getEntriesByName: function () { return []; }, getEntriesByType: function () { return []; }
    };

    // MessageChannel: two entangled ports; a message posted on one arrives on the other as a task (React's
    // scheduler and many libraries use this to yield). Messages queue until the port is started, like browsers.
    function MessagePort() {
        EventTarget.call(this);
        hidden(this, '_other', null);
        hidden(this, '_queue', []);
        hidden(this, '_started', false);
        hidden(this, '_closed', false);
        hidden(this, '_onmessage', null);
    }
    MessagePort.prototype = Object.create(EventTarget.prototype);
    hidden(MessagePort.prototype, 'constructor', MessagePort);
    function deliverPort(port) {
        while (port._started && !port._closed && port._queue.length) {
            port.dispatchEvent(new MessageEvent('message', { data: port._queue.shift(), origin: '', source: null }));
        }
    }
    MessagePort.prototype.postMessage = function (data) {
        var target = this._other;
        if (this._closed || !target || target._closed) return;
        global.setTimeout(function () { target._queue.push(data); deliverPort(target); }, 0);
    };
    MessagePort.prototype.start = function () {
        if (this._started) return;
        this._started = true;
        var self = this;
        global.setTimeout(function () { deliverPort(self); }, 0);
    };
    MessagePort.prototype.close = function () { this._closed = true; };
    // Setting onmessage starts the port (addEventListener alone does not), as the HTML spec says
    getter(MessagePort.prototype, 'onmessage', function () { return this._onmessage; }, function (v) {
        // dispatchEvent calls on<type> handlers itself
        this._onmessage = typeof v === 'function' ? v : null;
        if (this._onmessage) this.start();
    });
    getter(MessagePort.prototype, 'onmessageerror', function () { return null; }, function () { });
    function MessageChannel() {
        if (!(this instanceof MessageChannel)) throw new TypeError("Failed to construct 'MessageChannel': Please use the 'new' operator.");
        var a = new MessagePort(), b = new MessagePort();
        a._other = b; b._other = a;
        Object.defineProperty(this, 'port1', { value: a, enumerable: true });
        Object.defineProperty(this, 'port2', { value: b, enumerable: true });
    }

    var values = {
        window: global, self: global, top: global, parent: global, frames: global,
        opener: null, frameElement: null, closed: false, name: '', length: 0, status: '',
        document: document, location: location, navigator: navigator, clientInformation: navigator,
        screen: screen, performance: performance, isSecureContext: current.protocol === 'https:' || current.hostname === 'localhost',
        origin: current.origin, devicePixelRatio: 1,
        innerWidth: native.page.viewportWidth, innerHeight: native.page.viewportHeight,
        outerWidth: native.page.viewportWidth, outerHeight: native.page.viewportHeight,
        scrollX: 0, scrollY: 0, pageXOffset: 0, pageYOffset: 0, screenX: 0, screenY: 0, screenLeft: 0, screenTop: 0,
        Event: Event, CustomEvent: CustomEvent, ErrorEvent: ErrorEvent, HashChangeEvent: HashChangeEvent,
        PopStateEvent: PopStateEvent, PromiseRejectionEvent: PromiseRejectionEvent, MessageEvent: MessageEvent,
        EventTarget: EventTarget, Location: Location, MessageChannel: MessageChannel, MessagePort: MessagePort,
        alert: function (message) { native.alert(message === undefined ? '' : String(message)); },
        confirm: function (message) { return native.confirm(message === undefined ? '' : String(message)); },
        prompt: function (message, value) { return native.prompt(message === undefined ? '' : String(message), value === undefined ? '' : String(value)); },
        print: function () { }, stop: function () { }, focus: function () { }, blur: function () { },
        open: function (url) { if (url) native.openWindow(String(url)); return null; },
        close: function () { },
        scroll: function () { }, scrollTo: function () { }, scrollBy: function () { },
        moveTo: function () { }, moveBy: function () { }, resizeTo: function () { }, resizeBy: function () { },
        requestAnimationFrame: function (callback) {
            if (typeof callback !== 'function') throw new TypeError("Failed to execute 'requestAnimationFrame': The callback provided as parameter 1 is not a function.");
            return global.setTimeout(function () { callback(native.now()); }, 16);
        },
        cancelAnimationFrame: function (id) { global.clearTimeout(id); },
        requestIdleCallback: function (callback, options) {
            var start = native.now();
            return global.setTimeout(function () {
                callback({ didTimeout: false, timeRemaining: function () { return Math.max(0, 50 - (native.now() - start)); } });
            }, 1);
        },
        cancelIdleCallback: function (id) { global.clearTimeout(id); },
        postMessage: function (data) {
            var event = new MessageEvent('message', { data: data, origin: current.origin, source: global });
            global.setTimeout(function () { global.dispatchEvent(event); }, 0);
        },
        reportError: function (error) { native.reportError(error); },
        structuredClone: function (value) { return value === undefined ? undefined : JSON.parse(JSON.stringify(value)); },
        atob: function (data) { return native.atob(String(data)); },
        btoa: function (data) { return native.btoa(String(data)); }
    };
    for (var key in values) {
        Object.defineProperty(global, key, { value: values[key], writable: true, configurable: true, enumerable: true });
    }
    // The real browsers' window.location and document.location are setters too
    Object.defineProperty(global, 'location', { get: function () { return location; }, set: function (v) { setLocation(v); }, configurable: true, enumerable: true });

    // ---- Console extras ------------------------------------------------------------------------------------
    var console = global.console;
    var groupDepth = 0;
    ['log', 'info', 'warn', 'error', 'debug'].forEach(function (level) {
        var original = console[level];
        console[level] = function () {
            var args = Array.prototype.slice.call(arguments);
            if (groupDepth > 0) {
                var indent = new Array(groupDepth + 1).join('  ');
                if (typeof args[0] === 'string') args[0] = indent + args[0]; else args.unshift(indent.slice(0, -1));
            }
            return original.apply(console, args);
        };
    });
    console.trace = function () { console.debug.apply(console, ['Trace:'].concat(Array.prototype.slice.call(arguments))); };
    console.dir = console.dirxml = console.table = function () { console.log.apply(console, arguments); };
    console.assert = function (condition) {
        if (condition) return;
        var rest = Array.prototype.slice.call(arguments, 1);
        console.error.apply(console, ['Assertion failed:'].concat(rest.length ? rest : ['console.assert']));
    };
    var counts = {}, timers = {};
    console.count = function (label) { label = label === undefined ? 'default' : String(label); counts[label] = (counts[label] || 0) + 1; console.info(label + ': ' + counts[label]); };
    console.countReset = function (label) { counts[label === undefined ? 'default' : String(label)] = 0; };
    console.time = function (label) { timers[label === undefined ? 'default' : String(label)] = native.now(); };
    console.timeLog = function (label) {
        label = label === undefined ? 'default' : String(label);
        if (!(label in timers)) { console.warn("Timer '" + label + "' does not exist"); return; }
        console.info(label + ': ' + (native.now() - timers[label]).toFixed(3) + ' ms');
    };
    console.timeEnd = function (label) { label = label === undefined ? 'default' : String(label); console.timeLog(label); delete timers[label]; };
    console.group = console.groupCollapsed = function () {
        if (arguments.length) console.log.apply(console, arguments);
        groupDepth++;
    };
    console.groupEnd = function () { if (groupDepth > 0) groupDepth--; };
    console.clear = function () { native.consoleClear(); };
})(globalThis, __homenet);
""";
    }
}
