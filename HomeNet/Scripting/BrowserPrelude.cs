namespace HomeNet.Scripting
{
    // JavaScript that runs before a page's own scripts and builds the browser globals on top of the natives
    // PageScriptHost provides (passed in as `native`). It covers what milestone 4 owns: window/self, events on
    // window and document, location (navigation and hash changes), navigator, screen, performance.now,
    // requestAnimationFrame, alert/confirm/prompt, document.cookie and the rest of the console API.
    // The live DOM (document.createElement, getElementById, ...) arrives with milestone 5.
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
    EventTarget.prototype.addEventListener = function (type, listener, options) {
        if (listener == null) return;
        if (!this._listeners) hidden(this, '_listeners', {});
        var capture = typeof options === 'boolean' ? options : !!(options && options.capture);
        var list = this._listeners[type] || (this._listeners[type] = []);
        for (var i = 0; i < list.length; i++) if (list[i].listener === listener && list[i].capture === capture) return;
        list.push({ listener: listener, capture: capture, once: !!(options && typeof options === 'object' && options.once) });
    };
    EventTarget.prototype.removeEventListener = function (type, listener, options) {
        var list = this._listeners && this._listeners[type];
        if (!list) return;
        var capture = typeof options === 'boolean' ? options : !!(options && options.capture);
        for (var i = 0; i < list.length; i++) {
            if (list[i].listener === listener && list[i].capture === capture) { list.splice(i, 1); return; }
        }
    };
    // Window and document have no parents yet, so dispatch is target-only. Errors in one listener are reported
    // to the console and the remaining listeners still run, like in browsers.
    EventTarget.prototype.dispatchEvent = function (event) {
        if (!(event instanceof Event)) throw new TypeError("Failed to execute 'dispatchEvent': parameter 1 is not of type 'Event'.");
        event.target = this;
        event.currentTarget = this;
        event.eventPhase = 2;
        var list = this._listeners && this._listeners[event.type];
        if (list) {
            list = list.slice();
            for (var i = 0; i < list.length && !event._stopNow; i++) {
                var entry = list[i];
                if (entry.once) this.removeEventListener(event.type, entry.listener, entry.capture);
                try {
                    if (typeof entry.listener === 'function') entry.listener.call(this, event);
                    else if (entry.listener && typeof entry.listener.handleEvent === 'function') entry.listener.handleEvent(event);
                } catch (e) {
                    native.reportError(e);
                }
            }
        }
        var handler = this['on' + event.type];
        if (typeof handler === 'function' && !event._stopNow) {
            try {
                if (handler.call(this, event) === false) event.preventDefault();
            } catch (e) {
                native.reportError(e);
            }
        }
        event.eventPhase = 0;
        event.currentTarget = null;
        return !event.defaultPrevented;
    };

    // ---- Location ------------------------------------------------------------------------------------------
    var current = native.parseUrl(native.page.url, null);

    function Location() { }
    function setLocation(href, replace) {
        var next = native.parseUrl(String(href), current.href);
        if (!next) throw new SyntaxError("Failed to set the 'href' property on 'Location': '" + href + "' is not a valid URL.");
        // Only the #fragment changed: no page load, just a hashchange event
        if (next.href.split('#')[0] === current.href.split('#')[0] && next.hash !== '' ) {
            if (next.hash !== current.hash) {
                var old = current.href;
                current = next;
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

    // ---- Document (events, readyState, cookie; the element tree comes in milestone 5) ------------------------
    function Document() { EventTarget.call(this); }
    Document.prototype = Object.create(EventTarget.prototype);
    hidden(Document.prototype, 'constructor', Document);
    var document = new Document();
    var readyState = 'loading';
    var title = native.page.title;
    getter(document, 'readyState', function () { return readyState; });
    getter(document, 'URL', function () { return current.href; });
    getter(document, 'documentURI', function () { return current.href; });
    getter(document, 'location', function () { return location; }, function (v) { setLocation(v); });
    getter(document, 'title', function () { return title; }, function (v) { title = String(v); });
    getter(document, 'cookie', function () { return native.getCookie(); }, function (v) { native.setCookie(String(v)); });
    getter(document, 'defaultView', function () { return global; });
    document.referrer = native.page.referrer;
    document.characterSet = 'UTF-8';
    document.charset = 'UTF-8';
    document.compatMode = 'CSS1Compat';
    document.contentType = 'text/html';
    document.visibilityState = 'visible';
    document.hidden = false;
    document.hasFocus = function () { return true; };
    hidden(global, '__setReadyState', function (state) {
        readyState = state;
        document.dispatchEvent(new Event('readystatechange'));
    });
    hidden(global, '__fireEvent', function (target, type) {
        (target === 'document' ? document : global).dispatchEvent(new Event(type));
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
        EventTarget: EventTarget, Location: Location, Document: Document, HTMLDocument: Document,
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
