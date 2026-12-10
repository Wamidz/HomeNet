namespace HomeNet.Scripting.Web
{
    // JavaScript that runs after BrowserPrelude and DomPrelude: URL and URLSearchParams, TextEncoder/TextDecoder,
    // Blob/File/FileReader, FormData, Headers/Request/Response/fetch, XMLHttpRequest, localStorage/sessionStorage,
    // crypto, history (pushState, popstate), matchMedia, and stand-ins for WebSocket, IntersectionObserver and
    // ResizeObserver. The native half is WebApi (native.web). ES5, like the other preludes.
    internal static class WebPrelude
    {
        public const string FileName = "<homenet-web>";

        public const string Source = """
(function (global, native) {
    'use strict';
    var web = native.web;
    var document = global.document;
    var DOMException = global.DOMException;

    function hidden(obj, name, value) {
        Object.defineProperty(obj, name, { value: value, writable: true, configurable: true, enumerable: false });
    }
    function getter(obj, name, get, set) {
        Object.defineProperty(obj, name, { get: get, set: set, configurable: true, enumerable: true });
    }
    function defineGlobal(name, value) {
        Object.defineProperty(global, name, { value: value, writable: true, configurable: true, enumerable: false });
    }
    function methods(proto, table) {
        Object.keys(table).forEach(function (key) { hidden(proto, key, table[key]); });
    }
    function illegal() { throw new TypeError('Illegal constructor'); }
    function iteratorOf(items) {
        var i = 0;
        var it = { next: function () { return i < items.length ? { value: items[i++], done: false } : { value: undefined, done: true }; } };
        it[Symbol.iterator] = function () { return this; };
        return it;
    }
    function isBufferSource(v) { return v instanceof ArrayBuffer || ArrayBuffer.isView(v); }
    function toBytes(v) {
        if (v instanceof ArrayBuffer) return new Uint8Array(v.slice(0));
        if (ArrayBuffer.isView(v)) return new Uint8Array(v.buffer.slice(v.byteOffset, v.byteOffset + v.byteLength));
        return new Uint8Array(web.encode(String(v)));
    }
    function concatBytes(chunks) {
        var total = 0, i;
        for (i = 0; i < chunks.length; i++) total += chunks[i].length;
        var out = new Uint8Array(total), at = 0;
        for (i = 0; i < chunks.length; i++) { out.set(chunks[i], at); at += chunks[i].length; }
        return out;
    }
    function baseUrl() { return (document && document.baseURI) || global.location.href; }

    // ---- URLSearchParams -----------------------------------------------------------------------------------
    function formEncode(s) {
        return encodeURIComponent(s).replace(/[!'()~]/g, function (c) { return '%' + c.charCodeAt(0).toString(16).toUpperCase(); }).replace(/%20/g, '+');
    }
    function formDecode(s) {
        s = s.replace(/\+/g, ' ');
        try { return decodeURIComponent(s); } catch (e) {
            return s.replace(/%([0-9a-fA-F]{2})/g, function (m, h) { return String.fromCharCode(parseInt(h, 16)); });
        }
    }
    function parseQuery(text) {
        var list = [];
        if (text.charAt(0) === '?') text = text.slice(1);
        text.split('&').forEach(function (part) {
            if (!part) return;
            var eq = part.indexOf('=');
            list.push(eq < 0 ? [formDecode(part), ''] : [formDecode(part.slice(0, eq)), formDecode(part.slice(eq + 1))]);
        });
        return list;
    }
    function URLSearchParams(init) {
        if (!(this instanceof URLSearchParams)) throw new TypeError("Failed to construct 'URLSearchParams': Please use the 'new' operator.");
        var list = [];
        if (init instanceof URLSearchParams) list = init._list.map(function (p) { return p.slice(); });
        else if (init != null && typeof init === 'object' && typeof init[Symbol.iterator] === 'function') {
            var it = init[Symbol.iterator](), step;
            while (!(step = it.next()).done) {
                var pair = Array.prototype.slice.call(step.value);
                if (pair.length !== 2) throw new TypeError("Failed to construct 'URLSearchParams': Sequence initializer must only contain pair elements");
                list.push([String(pair[0]), String(pair[1])]);
            }
        } else if (init != null && typeof init === 'object') {
            Object.keys(init).forEach(function (k) { list.push([k, String(init[k])]); });
        } else if (init !== undefined && init !== null) {
            list = parseQuery(String(init));
        }
        hidden(this, '_list', list);
        hidden(this, '_url', null);
    }
    function paramsChanged(params) {
        if (params._url) {
            var query = params.toString();
            params._url._setSearch(query ? '?' + query : '');
        }
    }
    methods(URLSearchParams.prototype, {
        append: function (name, value) { this._list.push([String(name), String(value)]); paramsChanged(this); },
        'delete': function (name, value) {
            name = String(name);
            this._list = this._list.filter(function (p) { return p[0] !== name || (value !== undefined && p[1] !== String(value)); });
            paramsChanged(this);
        },
        get: function (name) { name = String(name); for (var i = 0; i < this._list.length; i++) if (this._list[i][0] === name) return this._list[i][1]; return null; },
        getAll: function (name) { name = String(name); return this._list.filter(function (p) { return p[0] === name; }).map(function (p) { return p[1]; }); },
        has: function (name, value) { name = String(name); return this._list.some(function (p) { return p[0] === name && (value === undefined || p[1] === String(value)); }); },
        set: function (name, value) {
            name = String(name); value = String(value);
            var found = false;
            this._list = this._list.filter(function (p) {
                if (p[0] !== name) return true;
                if (found) return false;
                found = true; p[1] = value; return true;
            });
            if (!found) this._list.push([name, value]);
            paramsChanged(this);
        },
        sort: function () {
            var indexed = this._list.map(function (p, i) { return [p, i]; });
            indexed.sort(function (a, b) { return a[0][0] < b[0][0] ? -1 : a[0][0] > b[0][0] ? 1 : a[1] - b[1]; });
            this._list = indexed.map(function (x) { return x[0]; });
            paramsChanged(this);
        },
        forEach: function (callback, thisArg) { var list = this._list.slice(); for (var i = 0; i < list.length; i++) callback.call(thisArg, list[i][1], list[i][0], this); },
        keys: function () { return iteratorOf(this._list.map(function (p) { return p[0]; })); },
        values: function () { return iteratorOf(this._list.map(function (p) { return p[1]; })); },
        entries: function () { return iteratorOf(this._list.map(function (p) { return [p[0], p[1]]; })); },
        toString: function () { return this._list.map(function (p) { return formEncode(p[0]) + '=' + formEncode(p[1]); }).join('&'); }
    });
    hidden(URLSearchParams.prototype, Symbol.iterator, URLSearchParams.prototype.entries);
    getter(URLSearchParams.prototype, 'size', function () { return this._list.length; });
    defineGlobal('URLSearchParams', URLSearchParams);

    // ---- URL -----------------------------------------------------------------------------------------------
    var blobUrls = {};
    function URL(url, base) {
        if (!(this instanceof URL)) throw new TypeError("Failed to construct 'URL': Please use the 'new' operator.");
        if (arguments.length === 0) throw new TypeError("Failed to construct 'URL': 1 argument required, but only 0 present.");
        var parsedBase = null;
        if (base !== undefined) {
            parsedBase = web.parseUrl(String(base), null);
            if (!parsedBase) throw new TypeError("Failed to construct 'URL': Invalid base URL");
        }
        var record = web.parseUrl(String(url), parsedBase ? parsedBase.href : null);
        if (!record) throw new TypeError("Failed to construct 'URL': Invalid URL");
        hidden(this, '_r', record);
        var params = new URLSearchParams(record.search);
        params._url = this;
        hidden(this, '_params', params);
    }
    function reparse(url, href) {
        var record = web.parseUrl(href, null);
        if (!record) return false;
        url._r = record;
        url._params._list = parseQuery(record.search);
        return true;
    }
    hidden(URL.prototype, '_setSearch', function (search) { reparse(this, web.withUrlPart(this._r.href, 'search', search)); });
    getter(URL.prototype, 'href', function () { return this._r.href; }, function (v) {
        if (!reparse(this, String(v))) throw new TypeError("Failed to set the 'href' property on 'URL': Invalid URL");
    });
    ['protocol', 'username', 'password', 'host', 'hostname', 'port', 'pathname', 'search', 'hash'].forEach(function (part) {
        getter(URL.prototype, part, function () { return this._r[part]; }, function (v) { reparse(this, web.withUrlPart(this._r.href, part, String(v))); });
    });
    getter(URL.prototype, 'origin', function () { return this._r.origin; });
    getter(URL.prototype, 'searchParams', function () { return this._params; });
    methods(URL.prototype, {
        toString: function () { return this._r.href; },
        toJSON: function () { return this._r.href; }
    });
    URL.canParse = function (url, base) { try { new URL(url, base); return true; } catch (e) { return false; } };
    URL.parse = function (url, base) { try { return new URL(url, base); } catch (e) { return null; } };
    URL.createObjectURL = function (object) {
        if (!(object instanceof Blob)) throw new TypeError("Failed to execute 'createObjectURL' on 'URL': Overload resolution failed.");
        var origin = global.location.origin === 'null' ? 'null' : global.location.origin;
        var url = 'blob:' + origin + '/' + web.uuid();
        blobUrls[url] = object;
        return url;
    };
    URL.revokeObjectURL = function (url) { delete blobUrls[String(url)]; };
    defineGlobal('URL', URL);
    defineGlobal('webkitURL', URL);

    // ---- TextEncoder / TextDecoder --------------------------------------------------------------------------
    function TextEncoder() { if (!(this instanceof TextEncoder)) throw new TypeError("Failed to construct 'TextEncoder': Please use the 'new' operator."); }
    getter(TextEncoder.prototype, 'encoding', function () { return 'utf-8'; });
    methods(TextEncoder.prototype, {
        encode: function (input) { return new Uint8Array(web.encode(input === undefined ? '' : String(input))); },
        encodeInto: function (source, destination) {
            var bytes = new Uint8Array(web.encode(String(source)));
            var n = Math.min(bytes.length, destination.length);
            // Never cut a character in half
            while (n > 0 && n < bytes.length && (bytes[n] & 0xC0) === 0x80) n--;
            destination.set(bytes.subarray(0, n));
            return { read: web.decode(bytes.subarray(0, n), 'utf-8', true).length, written: n };
        }
    });
    defineGlobal('TextEncoder', TextEncoder);
    function TextDecoder(label, options) {
        if (!(this instanceof TextDecoder)) throw new TypeError("Failed to construct 'TextDecoder': Please use the 'new' operator.");
        hidden(this, '_label', label === undefined ? 'utf-8' : String(label).toLowerCase().trim());
        hidden(this, '_ignoreBOM', !!(options && options.ignoreBOM));
        hidden(this, '_fatal', !!(options && options.fatal));
    }
    getter(TextDecoder.prototype, 'encoding', function () { return this._label === 'utf8' || this._label === 'unicode-1-1-utf-8' ? 'utf-8' : this._label; });
    getter(TextDecoder.prototype, 'fatal', function () { return this._fatal; });
    getter(TextDecoder.prototype, 'ignoreBOM', function () { return this._ignoreBOM; });
    methods(TextDecoder.prototype, {
        decode: function (input) { return input === undefined ? '' : web.decode(input, this._label, this._ignoreBOM); }
    });
    defineGlobal('TextDecoder', TextDecoder);

    // ---- Blob / File / FileReader ---------------------------------------------------------------------------
    function Blob(parts, options) {
        if (!(this instanceof Blob)) throw new TypeError("Failed to construct 'Blob': Please use the 'new' operator.");
        var chunks = [];
        if (parts !== undefined) {
            if (parts === null || typeof parts !== 'object') throw new TypeError("Failed to construct 'Blob': The provided value cannot be converted to a sequence.");
            Array.prototype.forEach.call(parts, function (part) {
                if (part instanceof Blob) chunks.push(part._bytes);
                else chunks.push(toBytes(part));
            });
        }
        hidden(this, '_bytes', concatBytes(chunks));
        var type = options && options.type !== undefined ? String(options.type) : '';
        hidden(this, '_type', /[^ -~]/.test(type) ? '' : type.toLowerCase());
    }
    function blobFromBytes(bytes, type) {
        var blob = Object.create(Blob.prototype);
        hidden(blob, '_bytes', bytes);
        hidden(blob, '_type', type || '');
        return blob;
    }
    getter(Blob.prototype, 'size', function () { return this._bytes.length; });
    getter(Blob.prototype, 'type', function () { return this._type; });
    methods(Blob.prototype, {
        slice: function (start, end, type) {
            var size = this._bytes.length;
            start = start === undefined ? 0 : start < 0 ? Math.max(size + start, 0) : Math.min(start, size);
            end = end === undefined ? size : end < 0 ? Math.max(size + end, 0) : Math.min(end, size);
            return blobFromBytes(this._bytes.slice(start, Math.max(start, end)), type === undefined ? '' : String(type).toLowerCase());
        },
        text: function () { return Promise.resolve(web.decode(this._bytes, 'utf-8', false)); },
        arrayBuffer: function () { return Promise.resolve(this._bytes.slice(0).buffer); },
        bytes: function () { return Promise.resolve(this._bytes.slice(0)); }
    });
    hidden(Blob.prototype, Symbol.toStringTag, 'Blob');
    defineGlobal('Blob', Blob);
    function File(bits, name, options) {
        if (!(this instanceof File)) throw new TypeError("Failed to construct 'File': Please use the 'new' operator.");
        if (arguments.length < 2) throw new TypeError("Failed to construct 'File': 2 arguments required, but only " + arguments.length + ' present.');
        Blob.call(this, bits, options);
        hidden(this, '_name', String(name));
        hidden(this, '_lastModified', options && options.lastModified !== undefined ? Number(options.lastModified) : Date.now());
    }
    File.prototype = Object.create(Blob.prototype);
    hidden(File.prototype, 'constructor', File);
    getter(File.prototype, 'name', function () { return this._name; });
    getter(File.prototype, 'lastModified', function () { return this._lastModified; });
    getter(File.prototype, 'webkitRelativePath', function () { return ''; });
    hidden(File.prototype, Symbol.toStringTag, 'File');
    defineGlobal('File', File);

    var ProgressEvent = function ProgressEvent(type, init) {
        Event.call(this, type, init);
        init = init || {};
        this.lengthComputable = !!init.lengthComputable;
        this.loaded = init.loaded || 0;
        this.total = init.total || 0;
    };
    ProgressEvent.prototype = Object.create(Event.prototype);
    hidden(ProgressEvent.prototype, 'constructor', ProgressEvent);
    defineGlobal('ProgressEvent', ProgressEvent);

    function FileReader() {
        EventTarget.call(this);
        this.readyState = 0;
        this.result = null;
        this.error = null;
        hidden(this, '_timer', null);
    }
    FileReader.EMPTY = 0; FileReader.LOADING = 1; FileReader.DONE = 2;
    FileReader.prototype = Object.create(EventTarget.prototype);
    hidden(FileReader.prototype, 'constructor', FileReader);
    function readBlob(reader, blob, convert) {
        if (!(blob instanceof Blob)) throw new TypeError("Failed to execute 'read' on 'FileReader': parameter 1 is not of type 'Blob'.");
        if (reader.readyState === 1) throw new DOMException("Failed to execute 'read' on 'FileReader': The object is already busy reading Blobs.", 'InvalidStateError');
        reader.readyState = 1;
        reader.result = null;
        reader._timer = global.setTimeout(function () {
            reader._timer = null;
            var total = blob.size;
            reader.dispatchEvent(new ProgressEvent('loadstart', { lengthComputable: true, loaded: 0, total: total }));
            reader.result = convert(blob);
            reader.readyState = 2;
            reader.dispatchEvent(new ProgressEvent('progress', { lengthComputable: true, loaded: total, total: total }));
            reader.dispatchEvent(new ProgressEvent('load', { lengthComputable: true, loaded: total, total: total }));
            reader.dispatchEvent(new ProgressEvent('loadend', { lengthComputable: true, loaded: total, total: total }));
        }, 0);
    }
    methods(FileReader.prototype, {
        readAsText: function (blob, encoding) { readBlob(this, blob, function (b) { return web.decode(b._bytes, encoding || 'utf-8', false); }); },
        readAsArrayBuffer: function (blob) { readBlob(this, blob, function (b) { return b._bytes.slice(0).buffer; }); },
        readAsBinaryString: function (blob) { readBlob(this, blob, function (b) { return web.latin1(b._bytes); }); },
        readAsDataURL: function (blob) { readBlob(this, blob, function (b) { return 'data:' + (b.type || 'application/octet-stream') + ';base64,' + web.base64(b._bytes); }); },
        abort: function () {
            if (this.readyState !== 1) return;
            global.clearTimeout(this._timer);
            this.readyState = 2;
            this.result = null;
            this.dispatchEvent(new ProgressEvent('abort'));
            this.dispatchEvent(new ProgressEvent('loadend'));
        }
    });
    defineGlobal('FileReader', FileReader);

    // ---- FormData -------------------------------------------------------------------------------------------
    function formEntryValue(value, filename) {
        if (value instanceof Blob) {
            if (!(value instanceof File) || filename !== undefined) {
                var file = new File([value], filename !== undefined ? String(filename) : (value instanceof File ? value.name : 'blob'), { type: value.type });
                return file;
            }
            return value;
        }
        return String(value);
    }
    function FormData(form, submitter) {
        if (!(this instanceof FormData)) throw new TypeError("Failed to construct 'FormData': Please use the 'new' operator.");
        var list = [];
        if (form !== undefined && form !== null) {
            if (!native.dom.isNode(form) || form.localName !== 'form') throw new TypeError("Failed to construct 'FormData': parameter 1 is not of type 'HTMLFormElement'.");
            collectForm(form, submitter, list);
        }
        hidden(this, '_list', list);
    }
    function collectForm(form, submitter, list) {
        var controls = form.querySelectorAll('input, select, textarea, button');
        var formId = form.id;
        if (formId) {
            var outside = document.querySelectorAll('[form="' + formId.replace(/"/g, '\\"') + '"]');
            controls = Array.prototype.slice.call(controls).concat(Array.prototype.slice.call(outside));
        }
        Array.prototype.forEach.call(controls, function (el) {
            var name = el.getAttribute('name');
            if (!name || el.disabled || (el.closest && el.closest('fieldset[disabled]'))) return;
            var tag = el.localName, type = (el.type || '').toLowerCase();
            if (tag === 'button' || (tag === 'input' && /^(submit|image|reset|button)$/.test(type))) {
                if (el === submitter && type !== 'reset' && type !== 'button') list.push([name, el.value || '']);
                return;
            }
            if (tag === 'input' && (type === 'checkbox' || type === 'radio')) {
                if (el.checked) list.push([name, el.hasAttribute('value') ? el.value : 'on']);
                return;
            }
            if (tag === 'input' && type === 'file') { list.push([name, new File([], '', { type: 'application/octet-stream' })]); return; }
            if (tag === 'select') {
                Array.prototype.forEach.call(el.options, function (option) { if (option.selected && !option.disabled) list.push([name, option.value]); });
                return;
            }
            list.push([name, el.value === undefined ? '' : String(el.value)]);
        });
    }
    methods(FormData.prototype, {
        append: function (name, value, filename) { this._list.push([String(name), formEntryValue(value, filename)]); },
        'delete': function (name) { name = String(name); this._list = this._list.filter(function (p) { return p[0] !== name; }); },
        get: function (name) { name = String(name); for (var i = 0; i < this._list.length; i++) if (this._list[i][0] === name) return this._list[i][1]; return null; },
        getAll: function (name) { name = String(name); return this._list.filter(function (p) { return p[0] === name; }).map(function (p) { return p[1]; }); },
        has: function (name) { name = String(name); return this._list.some(function (p) { return p[0] === name; }); },
        set: function (name, value, filename) {
            name = String(name);
            var entry = [name, formEntryValue(value, filename)], placed = false;
            this._list = this._list.filter(function (p, i, all) {
                if (p[0] !== name) return true;
                if (placed) return false;
                placed = true; all[i] = entry; p[1] = entry[1]; return true;
            });
            if (!placed) this._list.push(entry);
        },
        forEach: function (callback, thisArg) { var list = this._list.slice(); for (var i = 0; i < list.length; i++) callback.call(thisArg, list[i][1], list[i][0], this); },
        keys: function () { return iteratorOf(this._list.map(function (p) { return p[0]; })); },
        values: function () { return iteratorOf(this._list.map(function (p) { return p[1]; })); },
        entries: function () { return iteratorOf(this._list.map(function (p) { return [p[0], p[1]]; })); }
    });
    hidden(FormData.prototype, Symbol.iterator, FormData.prototype.entries);
    defineGlobal('FormData', FormData);
    function multipart(formData) {
        var boundary = '----HomeNetFormBoundary' + web.uuid().replace(/-/g, '').slice(0, 16);
        var chunks = [];
        function text(s) { chunks.push(new Uint8Array(web.encode(s))); }
        function escapeName(s) { return s.replace(/\r\n|\r|\n/g, '\r\n').replace(/"/g, '%22').replace(/\r/g, '%0D').replace(/\n/g, '%0A'); }
        formData._list.forEach(function (entry) {
            text('--' + boundary + '\r\nContent-Disposition: form-data; name="' + escapeName(entry[0]) + '"');
            if (entry[1] instanceof Blob) {
                text('; filename="' + escapeName(entry[1].name || 'blob') + '"\r\nContent-Type: ' + (entry[1].type || 'application/octet-stream') + '\r\n\r\n');
                chunks.push(entry[1]._bytes);
                text('\r\n');
            } else {
                text('\r\n\r\n' + String(entry[1]).replace(/\r\n|\r|\n/g, '\r\n') + '\r\n');
            }
        });
        text('--' + boundary + '--\r\n');
        return { bytes: concatBytes(chunks), type: 'multipart/form-data; boundary=' + boundary };
    }

    // A request or response body: { bytes: Uint8Array or null, type: the Content-Type it implies, or null }
    function extractBody(body) {
        if (body === undefined || body === null) return { bytes: null, type: null };
        if (typeof body === 'string') return { bytes: new Uint8Array(web.encode(body)), type: 'text/plain;charset=UTF-8' };
        if (body instanceof URLSearchParams) return { bytes: new Uint8Array(web.encode(body.toString())), type: 'application/x-www-form-urlencoded;charset=UTF-8' };
        if (body instanceof FormData) return multipart(body);
        if (body instanceof Blob) return { bytes: body._bytes, type: body.type || null };
        if (isBufferSource(body)) return { bytes: toBytes(body), type: null };
        if (native.dom.isNode(body) && body.nodeType === 9) {
            return { bytes: new Uint8Array(web.encode(new global.XMLSerializer().serializeToString(body))), type: 'text/html;charset=UTF-8' };
        }
        return { bytes: new Uint8Array(web.encode(String(body))), type: 'text/plain;charset=UTF-8' };
    }
    function charsetOf(contentType) {
        var m = /charset\s*=\s*"?([^";\s]+)/i.exec(contentType || '');
        return m ? m[1] : 'utf-8';
    }

    // ---- Headers --------------------------------------------------------------------------------------------
    var headerName = /^[!#$%&'*+\-.^_`|~0-9A-Za-z]+$/;
    function Headers(init) {
        if (!(this instanceof Headers)) throw new TypeError("Failed to construct 'Headers': Please use the 'new' operator.");
        hidden(this, '_list', []);
        hidden(this, '_guard', 'none');
        fillHeaders(this, init);
    }
    function fillHeaders(headers, init) {
        if (init === undefined || init === null) return;
        if (init instanceof Headers) { init._list.forEach(function (p) { headers.append(p[0], p[1]); }); return; }
        if (typeof init !== 'object') throw new TypeError("Failed to construct 'Headers': The provided value is not of type '(record<ByteString, ByteString> or sequence<sequence<ByteString>>)'.");
        if (typeof init[Symbol.iterator] === 'function') {
            var it = init[Symbol.iterator](), step;
            while (!(step = it.next()).done) {
                var pair = Array.prototype.slice.call(step.value);
                if (pair.length !== 2) throw new TypeError("Failed to construct 'Headers': Invalid value");
                headers.append(pair[0], pair[1]);
            }
            return;
        }
        Object.keys(init).forEach(function (k) { headers.append(k, init[k]); });
    }
    function checkHeader(headers, name, value, method) {
        name = String(name);
        if (!headerName.test(name)) throw new TypeError("Failed to execute '" + method + "' on 'Headers': Invalid name");
        if (headers._guard === 'immutable') throw new TypeError("Failed to execute '" + method + "' on 'Headers': Headers are immutable");
        if (headers._guard === 'request' && web.isForbiddenHeader(name)) return null;
        return name.toLowerCase();
    }
    function normalizeValue(v) { return String(v).replace(/^[\t\n\r ]+|[\t\n\r ]+$/g, ''); }
    methods(Headers.prototype, {
        append: function (name, value) {
            var key = checkHeader(this, name, value, 'append');
            if (key !== null) this._list.push([key, normalizeValue(value)]);
        },
        set: function (name, value) {
            var key = checkHeader(this, name, value, 'set');
            if (key === null) return;
            value = normalizeValue(value);
            var placed = false;
            this._list = this._list.filter(function (p) {
                if (p[0] !== key) return true;
                if (placed) return false;
                placed = true; p[1] = value; return true;
            });
            if (!placed) this._list.push([key, value]);
        },
        get: function (name) {
            name = String(name).toLowerCase();
            var values = this._list.filter(function (p) { return p[0] === name; }).map(function (p) { return p[1]; });
            return values.length ? values.join(', ') : null;
        },
        getSetCookie: function () { return []; },
        has: function (name) { name = String(name).toLowerCase(); return this._list.some(function (p) { return p[0] === name; }); },
        'delete': function (name) {
            var key = checkHeader(this, name, '', 'delete');
            if (key !== null) this._list = this._list.filter(function (p) { return p[0] !== key; });
        },
        forEach: function (callback, thisArg) { var all = sortedHeaders(this); for (var i = 0; i < all.length; i++) callback.call(thisArg, all[i][1], all[i][0], this); },
        keys: function () { return iteratorOf(sortedHeaders(this).map(function (p) { return p[0]; })); },
        values: function () { return iteratorOf(sortedHeaders(this).map(function (p) { return p[1]; })); },
        entries: function () { return iteratorOf(sortedHeaders(this)); }
    });
    hidden(Headers.prototype, Symbol.iterator, Headers.prototype.entries);
    function sortedHeaders(headers) {
        var names = [];
        headers._list.forEach(function (p) { if (names.indexOf(p[0]) < 0) names.push(p[0]); });
        names.sort();
        return names.map(function (n) { return [n, headers.get(n)]; });
    }
    defineGlobal('Headers', Headers);

    // ---- Body (shared by Request and Response) -------------------------------------------------------------
    function consume(owner) {
        if (owner._used) return Promise.reject(new TypeError("Failed to execute 'text' on '" + (owner instanceof Request ? 'Request' : 'Response') + "': body stream already read"));
        if (owner._bytes) owner._used = true;
        return Promise.resolve(owner._bytes || new Uint8Array(0));
    }
    var bodyMethods = {
        text: function () { var self = this; return consume(this).then(function (b) { return web.decode(b, charsetOf(self.headers.get('content-type')), false); }); },
        json: function () { return this.text().then(function (t) { return JSON.parse(t); }); },
        arrayBuffer: function () { return consume(this).then(function (b) { return b.slice(0).buffer; }); },
        bytes: function () { return consume(this).then(function (b) { return b.slice(0); }); },
        blob: function () { var self = this; return consume(this).then(function (b) { return blobFromBytes(b.slice(0), (self.headers.get('content-type') || '').toLowerCase()); }); },
        formData: function () {
            var self = this;
            return this.text().then(function (t) {
                var type = self.headers.get('content-type') || '';
                if (!/application\/x-www-form-urlencoded/i.test(type)) throw new TypeError("Failed to execute 'formData': only url-encoded bodies are supported by HomeNet yet");
                var data = new FormData();
                parseQuery(t).forEach(function (p) { data.append(p[0], p[1]); });
                return data;
            });
        }
    };
    function bodyGetters(proto) {
        getter(proto, 'bodyUsed', function () { return !!this._used; });
        getter(proto, 'body', function () { return this._bytes ? makeStream(this) : null; });
    }
    // A minimal ReadableStream: one chunk with the whole body, enough for code that reads response.body
    function makeStream(owner) {
        return {
            locked: false,
            getReader: function () {
                var done = false;
                return {
                    read: function () {
                        if (done) return Promise.resolve({ value: undefined, done: true });
                        done = true;
                        return consume(owner).then(function (b) { return { value: b.slice(0), done: false }; });
                    },
                    releaseLock: function () { }, cancel: function () { done = true; return Promise.resolve(); }, closed: Promise.resolve()
                };
            },
            cancel: function () { return Promise.resolve(); }
        };
    }

    // ---- Request --------------------------------------------------------------------------------------------
    var standardMethods = /^(delete|get|head|options|post|put|patch)$/i;
    function Request(input, init) {
        if (!(this instanceof Request)) throw new TypeError("Failed to construct 'Request': Please use the 'new' operator.");
        init = init || {};
        var from = input instanceof Request ? input : null;
        var url;
        if (from) url = from.url;
        else {
            var record = web.parseUrl(String(input), baseUrl());
            if (!record) throw new TypeError("Failed to construct 'Request': Failed to parse URL from " + String(input));
            if (record.username || record.password) throw new TypeError("Failed to construct 'Request': Request cannot be constructed from a URL that includes credentials: " + String(input));
            url = record.href;
        }
        var method = init.method !== undefined ? String(init.method) : (from ? from.method : 'GET');
        if (standardMethods.test(method)) method = method.toUpperCase();
        if (/^(CONNECT|TRACE|TRACK)$/i.test(method)) throw new TypeError("Failed to construct 'Request': '" + method + "' HTTP method is unsupported.");
        hidden(this, '_url', url);
        hidden(this, '_method', method);
        var headers = new Headers(init.headers !== undefined ? init.headers : (from ? from.headers : undefined));
        headers._guard = 'request';
        headers._list = headers._list.filter(function (p) { return !web.isForbiddenHeader(p[0]); });
        hidden(this, '_headers', headers);
        var bodyInit = init.body !== undefined ? init.body : null;
        if (bodyInit !== null && (method === 'GET' || method === 'HEAD')) throw new TypeError("Failed to construct 'Request': Request with GET/HEAD method cannot have body.");
        var body = bodyInit !== null ? extractBody(bodyInit) : (from ? { bytes: from._bytes, type: null } : { bytes: null, type: null });
        if (from && init.body === undefined && from._used) throw new TypeError("Failed to construct 'Request': Cannot construct a Request with a Request object that has already been used.");
        if (body.type && !headers.has('content-type')) headers.append('content-type', body.type);
        hidden(this, '_bytes', body.bytes);
        hidden(this, '_used', false);
        hidden(this, '_credentials', init.credentials || (from ? from.credentials : 'same-origin'));
        hidden(this, '_mode', init.mode || (from ? from.mode : 'cors'));
        hidden(this, '_signal', init.signal !== undefined ? init.signal : (from ? from.signal : null));
        hidden(this, '_cache', init.cache || (from ? from.cache : 'default'));
        hidden(this, '_redirect', init.redirect || (from ? from.redirect : 'follow'));
        hidden(this, '_referrer', init.referrer !== undefined ? String(init.referrer) : 'about:client');
        hidden(this, '_integrity', init.integrity || '');
        hidden(this, '_keepalive', !!init.keepalive);
    }
    methods(Request.prototype, bodyMethods);
    bodyGetters(Request.prototype);
    getter(Request.prototype, 'url', function () { return this._url; });
    getter(Request.prototype, 'method', function () { return this._method; });
    getter(Request.prototype, 'headers', function () { return this._headers; });
    getter(Request.prototype, 'credentials', function () { return this._credentials; });
    getter(Request.prototype, 'mode', function () { return this._mode; });
    getter(Request.prototype, 'signal', function () { return this._signal || (this._signal = new global.AbortController().signal); });
    getter(Request.prototype, 'cache', function () { return this._cache; });
    getter(Request.prototype, 'redirect', function () { return this._redirect; });
    getter(Request.prototype, 'referrer', function () { return this._referrer; });
    getter(Request.prototype, 'referrerPolicy', function () { return ''; });
    getter(Request.prototype, 'integrity', function () { return this._integrity; });
    getter(Request.prototype, 'keepalive', function () { return this._keepalive; });
    getter(Request.prototype, 'destination', function () { return ''; });
    hidden(Request.prototype, 'clone', function () {
        if (this._used) throw new TypeError("Failed to execute 'clone' on 'Request': Request body is already used");
        return new Request(this);
    });
    defineGlobal('Request', Request);

    // ---- Response -------------------------------------------------------------------------------------------
    var nullBodyStatus = { 101: 1, 103: 1, 204: 1, 205: 1, 304: 1 };
    function Response(body, init) {
        if (!(this instanceof Response)) throw new TypeError("Failed to construct 'Response': Please use the 'new' operator.");
        init = init || {};
        var status = init.status !== undefined ? Number(init.status) : 200;
        if (!(status >= 200 && status <= 599)) throw new RangeError("Failed to construct 'Response': The status provided (" + status + ') is outside the range [200, 599].');
        var extracted = extractBody(body === undefined ? null : body);
        if (extracted.bytes && nullBodyStatus[status]) throw new TypeError("Failed to construct 'Response': Response with null body status cannot have body");
        var headers = new Headers(init.headers);
        if (extracted.type && !headers.has('content-type')) headers.append('content-type', extracted.type);
        initResponse(this, status, init.statusText !== undefined ? String(init.statusText) : '', headers, extracted.bytes, 'default', '', false);
    }
    function initResponse(r, status, statusText, headers, bytes, type, url, redirected) {
        hidden(r, '_status', status);
        hidden(r, '_statusText', statusText);
        hidden(r, '_headers', headers);
        hidden(r, '_bytes', bytes);
        hidden(r, '_used', false);
        hidden(r, '_type', type);
        hidden(r, '_url', url);
        hidden(r, '_redirected', redirected);
    }
    methods(Response.prototype, bodyMethods);
    bodyGetters(Response.prototype);
    getter(Response.prototype, 'status', function () { return this._status; });
    getter(Response.prototype, 'statusText', function () { return this._statusText; });
    getter(Response.prototype, 'ok', function () { return this._status >= 200 && this._status <= 299; });
    getter(Response.prototype, 'headers', function () { return this._headers; });
    getter(Response.prototype, 'type', function () { return this._type; });
    getter(Response.prototype, 'url', function () { return this._url; });
    getter(Response.prototype, 'redirected', function () { return this._redirected; });
    hidden(Response.prototype, 'clone', function () {
        if (this._used) throw new TypeError("Failed to execute 'clone' on 'Response': Response body is already used");
        var copy = Object.create(Response.prototype);
        var headers = new Headers(this._headers);
        headers._guard = this._headers._guard;
        initResponse(copy, this._status, this._statusText, headers, this._bytes ? this._bytes.slice(0) : null, this._type, this._url, this._redirected);
        return copy;
    });
    Response.error = function () {
        var r = Object.create(Response.prototype);
        var headers = new Headers();
        headers._guard = 'immutable';
        initResponse(r, 0, '', headers, null, 'error', '', false);
        return r;
    };
    Response.json = function (data, init) {
        var text = JSON.stringify(data);
        if (text === undefined) throw new TypeError("Failed to execute 'json' on 'Response': The data is not JSON serializable");
        var headers = new Headers(init && init.headers);
        if (!headers.has('content-type')) headers.set('content-type', 'application/json');
        var merged = {};
        if (init) Object.keys(init).forEach(function (k) { merged[k] = init[k]; });
        merged.headers = headers;
        return new Response(text, merged);
    };
    Response.redirect = function (url, status) {
        status = status === undefined ? 302 : status;
        if ([301, 302, 303, 307, 308].indexOf(status) < 0) throw new RangeError("Failed to execute 'redirect' on 'Response': Invalid status code");
        var r = new Response(null, { status: status, headers: { location: new URL(url, baseUrl()).href } });
        r._headers._guard = 'immutable';
        return r;
    };
    defineGlobal('Response', Response);

    function responseFrom(result) {
        var headers = new Headers();
        result.headers.forEach(function (p) { headers._list.push([p[0], p[1]]); });
        headers._guard = 'immutable';
        var r = Object.create(Response.prototype);
        var bytes = nullBodyStatus[result.status] || result.type === 'opaque' ? null : new Uint8Array(result.body);
        initResponse(r, result.status, result.type === 'opaque' ? '' : result.statusText, headers, bytes, result.type, result.type === 'opaque' ? '' : result.url, result.redirected);
        return r;
    }
    // blob: URLs this page made are answered here, without the network
    function blobResult(url, method) {
        var blob = blobUrls[url.split('#')[0]];
        if (!blob || method !== 'GET') return { error: 'network', message: 'Failed to load ' + url };
        return {
            status: 200, statusText: 'OK', url: url, redirected: false, type: 'basic', body: blob._bytes.slice(0).buffer,
            headers: [['content-type', blob.type || ''], ['content-length', String(blob.size)]]
        };
    }

    // ---- fetch ----------------------------------------------------------------------------------------------
    function abortError(signal) {
        return signal && signal.reason !== undefined ? signal.reason : new DOMException('The user aborted a request.', 'AbortError');
    }
    defineGlobal('fetch', function fetch(input, init) {
        return new Promise(function (resolve, reject) {
            var request = new Request(input, init);
            var signal = request._signal;
            if (signal && signal.aborted) { reject(abortError(signal)); return; }
            if (request._used) { reject(new TypeError("Failed to execute 'fetch' on 'Window': Cannot construct a Request with a Request object that has already been used.")); return; }
            if (request._bytes) request._used = true;
            if (/^blob:/i.test(request.url)) {
                var r = blobResult(request.url, request.method);
                if (r.error) reject(new TypeError('Failed to fetch')); else resolve(responseFrom(r));
                return;
            }
            var settled = false;
            var id = web.send({
                method: request.method, url: request.url, headers: request.headers._list.slice(),
                body: request._bytes || undefined, credentials: request.credentials, mode: request.mode
            }, function (result) {
                if (settled) return;
                settled = true;
                if (result.error === 'abort') reject(abortError(signal));
                else if (result.error) reject(new TypeError('Failed to fetch'));
                else resolve(responseFrom(result));
            });
            if (signal && typeof signal.addEventListener === 'function') {
                signal.addEventListener('abort', function () {
                    if (settled) return;
                    settled = true;
                    web.abort(id);
                    reject(abortError(signal));
                });
            }
        });
    });

    // ---- XMLHttpRequest -------------------------------------------------------------------------------------
    function XMLHttpRequestEventTarget() { illegal(); }
    XMLHttpRequestEventTarget.prototype = Object.create(EventTarget.prototype);
    hidden(XMLHttpRequestEventTarget.prototype, 'constructor', XMLHttpRequestEventTarget);
    function XMLHttpRequestUpload() { illegal(); }
    XMLHttpRequestUpload.prototype = Object.create(XMLHttpRequestEventTarget.prototype);
    hidden(XMLHttpRequestUpload.prototype, 'constructor', XMLHttpRequestUpload);
    ['loadstart', 'progress', 'abort', 'error', 'load', 'timeout', 'loadend'].forEach(function (type) {
        XMLHttpRequestEventTarget.prototype['on' + type] = null;
    });

    function XMLHttpRequest() {
        if (!(this instanceof XMLHttpRequest)) throw new TypeError("Failed to construct 'XMLHttpRequest': Please use the 'new' operator.");
        EventTarget.call(this);
        var upload = Object.create(XMLHttpRequestUpload.prototype);
        EventTarget.call(upload);
        hidden(this, '_upload', upload);
        hidden(this, '_state', 0);
        hidden(this, '_x', {
            method: 'GET', url: '', async: true, headers: [], sent: false, id: 0, result: null, mime: null,
            responseType: '', timeout: 0, withCredentials: false, cached: undefined, error: false
        });
        this.onreadystatechange = null;
    }
    XMLHttpRequest.prototype = Object.create(XMLHttpRequestEventTarget.prototype);
    hidden(XMLHttpRequest.prototype, 'constructor', XMLHttpRequest);
    ['UNSENT', 'OPENED', 'HEADERS_RECEIVED', 'LOADING', 'DONE'].forEach(function (name, i) {
        XMLHttpRequest[name] = i;
        Object.defineProperty(XMLHttpRequest.prototype, name, { value: i, enumerable: true });
    });
    function xhrState(xhr, state) {
        xhr._state = state;
        xhr.dispatchEvent(new Event('readystatechange'));
    }
    function xhrProgress(target, type, loaded, total) {
        target.dispatchEvent(new ProgressEvent(type, { lengthComputable: total > 0, loaded: loaded, total: total }));
    }
    function xhrFail(xhr, kind) {
        var x = xhr._x;
        x.result = null;
        x.error = true;
        x.sent = false;
        xhrState(xhr, 4);
        if (x.hasUploadListeners) { xhrProgress(xhr._upload, kind, 0, 0); xhrProgress(xhr._upload, 'loadend', 0, 0); }
        xhrProgress(xhr, kind, 0, 0);
        xhrProgress(xhr, 'loadend', 0, 0);
    }
    function xhrComplete(xhr, result) {
        var x = xhr._x;
        x.id = 0;
        if (result.error) { xhrFail(xhr, result.error === 'timeout' ? 'timeout' : result.error === 'abort' ? 'abort' : 'error'); return; }
        x.result = result;
        x.cached = undefined;
        var total = result.body ? result.body.byteLength : 0;
        if (x.uploadSize > 0 && x.hasUploadListeners) {
            xhrProgress(xhr._upload, 'progress', x.uploadSize, x.uploadSize);
            xhrProgress(xhr._upload, 'load', x.uploadSize, x.uploadSize);
            xhrProgress(xhr._upload, 'loadend', x.uploadSize, x.uploadSize);
        }
        xhrState(xhr, 2);
        if (xhr._state !== 2 || x.result !== result) return; // a listener aborted or reopened it
        xhrState(xhr, 3);
        if (xhr._state !== 3 || x.result !== result) return;
        xhrProgress(xhr, 'progress', total, total);
        x.sent = false;
        xhrState(xhr, 4);
        xhrProgress(xhr, 'load', total, total);
        xhrProgress(xhr, 'loadend', total, total);
    }
    function xhrHeader(result, name) {
        name = String(name).toLowerCase();
        var values = result.headers.filter(function (p) { return p[0] === name; }).map(function (p) { return p[1]; });
        return values.length ? values.join(', ') : null;
    }
    function xhrText(xhr) {
        var x = xhr._x;
        if (!x.result || !x.result.body) return '';
        var type = x.mime || xhrHeader(x.result, 'content-type') || '';
        return web.decode(new Uint8Array(x.result.body), charsetOf(type), false);
    }
    methods(XMLHttpRequest.prototype, {
        open: function (method, url, async, user, password) {
            if (arguments.length < 2) throw new TypeError("Failed to execute 'open' on 'XMLHttpRequest': 2 arguments required, but only " + arguments.length + ' present.');
            method = String(method);
            if (!/^[!#$%&'*+\-.^_`|~0-9A-Za-z]+$/.test(method)) throw new DOMException("Failed to execute 'open' on 'XMLHttpRequest': '" + method + "' is not a valid HTTP method.", 'SyntaxError');
            if (/^(CONNECT|TRACE|TRACK)$/i.test(method)) throw new DOMException("Failed to execute 'open' on 'XMLHttpRequest': '" + method + "' HTTP method is unsupported.", 'SecurityError');
            if (standardMethods.test(method)) method = method.toUpperCase();
            var record = web.parseUrl(String(url), baseUrl());
            if (!record) throw new DOMException("Failed to execute 'open' on 'XMLHttpRequest': Invalid URL", 'SyntaxError');
            var x = this._x;
            if (x.id) { web.abort(x.id); x.id = 0; }
            x.method = method;
            x.url = record.href;
            x.async = async === undefined ? true : !!async;
            x.headers = [];
            x.sent = false;
            x.result = null;
            x.error = false;
            x.cached = undefined;
            if (this._state !== 1) xhrState(this, 1);
        },
        setRequestHeader: function (name, value) {
            if (this._state !== 1 || this._x.sent) throw new DOMException("Failed to execute 'setRequestHeader' on 'XMLHttpRequest': The object's state must be OPENED.", 'InvalidStateError');
            name = String(name);
            if (!headerName.test(name)) throw new DOMException("Failed to execute 'setRequestHeader' on 'XMLHttpRequest': '" + name + "' is not a valid HTTP header field name.", 'SyntaxError');
            if (web.isForbiddenHeader(name)) { web.log('warn', 'Refused to set unsafe header "' + name + '"'); return; }
            var key = name.toLowerCase(), list = this._x.headers;
            value = normalizeValue(value);
            for (var i = 0; i < list.length; i++) {
                if (list[i][0].toLowerCase() === key) { list[i][1] = list[i][1] + ', ' + value; return; }
            }
            list.push([name, value]);
        },
        send: function (body) {
            var x = this._x, xhr = this;
            if (this._state !== 1 || x.sent) throw new DOMException("Failed to execute 'send' on 'XMLHttpRequest': The object's state must be OPENED.", 'InvalidStateError');
            var bytes;
            if (x.method === 'GET' || x.method === 'HEAD' || body === undefined || body === null) bytes = undefined;
            else {
                var extracted = extractBody(body);
                bytes = extracted.bytes || undefined;
                var hasType = x.headers.some(function (h) { return h[0].toLowerCase() === 'content-type'; });
                if (!hasType && extracted.type) x.headers.push(['Content-Type', extracted.type]);
            }
            x.sent = true;
            x.error = false;
            x.uploadSize = bytes ? bytes.length : 0;
            x.hasUploadListeners = !!(this._upload._listeners && Object.keys(this._upload._listeners).length);
            var request = {
                method: x.method, url: x.url, headers: x.headers.slice(), body: bytes,
                credentials: x.withCredentials ? 'include' : 'same-origin', mode: 'cors', timeout: x.timeout
            };
            if (/^blob:/i.test(x.url)) {
                var blob = blobResult(x.url, x.method);
                if (!x.async) { xhrComplete(xhr, blob); return; }
                xhrProgress(xhr, 'loadstart', 0, 0);
                global.setTimeout(function () { if (x.sent) xhrComplete(xhr, blob); }, 0);
                return;
            }
            if (!x.async) {
                xhrComplete(xhr, web.sendSync(request));
                if (x.error) throw new DOMException("Failed to execute 'send' on 'XMLHttpRequest': Failed to load '" + x.url + "'.", 'NetworkError');
                return;
            }
            xhrProgress(xhr, 'loadstart', 0, 0);
            if (x.uploadSize > 0 && x.hasUploadListeners) xhrProgress(xhr._upload, 'loadstart', 0, x.uploadSize);
            var id = web.send(request, function (result) {
                if (x.id !== id) return;
                xhrComplete(xhr, result);
            });
            x.id = id;
        },
        abort: function () {
            var x = this._x;
            if (x.id) { web.abort(x.id); x.id = 0; }
            if ((this._state === 1 && x.sent) || this._state === 2 || this._state === 3) {
                xhrFail(this, 'abort');
            }
            if (this._state === 4) { this._state = 0; x.result = null; }
        },
        getResponseHeader: function (name) {
            var r = this._x.result;
            return r && this._state >= 2 ? xhrHeader(r, name) : null;
        },
        getAllResponseHeaders: function () {
            var r = this._x.result;
            if (!r || this._state < 2) return '';
            var names = [];
            r.headers.forEach(function (p) { if (names.indexOf(p[0]) < 0) names.push(p[0]); });
            names.sort();
            return names.map(function (n) { return n + ': ' + xhrHeader(r, n) + '\r\n'; }).join('');
        },
        overrideMimeType: function (mime) {
            if (this._state >= 3) throw new DOMException("Failed to execute 'overrideMimeType' on 'XMLHttpRequest': MimeType cannot be overridden when the state is LOADING or DONE.", 'InvalidStateError');
            this._x.mime = String(mime);
        }
    });
    getter(XMLHttpRequest.prototype, 'readyState', function () { return this._state; });
    getter(XMLHttpRequest.prototype, 'upload', function () { return this._upload; });
    getter(XMLHttpRequest.prototype, 'status', function () { return this._x.result ? this._x.result.status : 0; });
    getter(XMLHttpRequest.prototype, 'statusText', function () { return this._x.result ? this._x.result.statusText : ''; });
    getter(XMLHttpRequest.prototype, 'responseURL', function () { return this._x.result ? this._x.result.url : ''; });
    getter(XMLHttpRequest.prototype, 'timeout', function () { return this._x.timeout; }, function (v) { this._x.timeout = Math.max(0, Number(v) || 0); });
    getter(XMLHttpRequest.prototype, 'withCredentials', function () { return this._x.withCredentials; }, function (v) {
        if (this._state > 1 || this._x.sent) throw new DOMException("Failed to set the 'withCredentials' property on 'XMLHttpRequest': The value may only be set if the object's state is UNSENT or OPENED.", 'InvalidStateError');
        this._x.withCredentials = !!v;
    });
    getter(XMLHttpRequest.prototype, 'responseType', function () { return this._x.responseType; }, function (v) {
        v = String(v);
        if (['', 'text', 'json', 'arraybuffer', 'blob', 'document'].indexOf(v) < 0) return;
        if (this._state >= 3) throw new DOMException("Failed to set the 'responseType' property on 'XMLHttpRequest': The response type cannot be set if the object's state is LOADING or DONE.", 'InvalidStateError');
        this._x.responseType = v;
    });
    getter(XMLHttpRequest.prototype, 'responseText', function () {
        var type = this._x.responseType;
        if (type !== '' && type !== 'text') throw new DOMException("Failed to read the 'responseText' property from 'XMLHttpRequest': The value is only accessible if the object's 'responseType' is '' or 'text' (was '" + type + "').", 'InvalidStateError');
        return this._state >= 3 ? xhrText(this) : '';
    });
    getter(XMLHttpRequest.prototype, 'response', function () {
        var x = this._x, type = x.responseType;
        if (type === '' || type === 'text') return this._state >= 3 ? xhrText(this) : '';
        if (this._state !== 4 || !x.result) return null;
        if (x.cached !== undefined) return x.cached;
        var bytes = new Uint8Array(x.result.body);
        var contentType = x.mime || xhrHeader(x.result, 'content-type') || '';
        if (type === 'json') { try { x.cached = JSON.parse(xhrText(this)); } catch (e) { x.cached = null; } }
        else if (type === 'arraybuffer') x.cached = bytes.slice(0).buffer;
        else if (type === 'blob') x.cached = blobFromBytes(bytes.slice(0), contentType.split(';')[0].trim().toLowerCase());
        else if (type === 'document') x.cached = native.dom.parseHTML(xhrText(this));
        return x.cached;
    });
    getter(XMLHttpRequest.prototype, 'responseXML', function () {
        var type = this._x.responseType;
        if (type !== '' && type !== 'document') throw new DOMException("Failed to read the 'responseXML' property from 'XMLHttpRequest': The value is only accessible if the object's 'responseType' is '' or 'document'.", 'InvalidStateError');
        if (this._state !== 4 || !this._x.result) return null;
        var contentType = (this._x.mime || xhrHeader(this._x.result, 'content-type') || '').toLowerCase();
        if (type === '' && !/html|xml/.test(contentType)) return null;
        return native.dom.parseHTML(xhrText(this));
    });
    defineGlobal('XMLHttpRequest', XMLHttpRequest);
    defineGlobal('XMLHttpRequestEventTarget', XMLHttpRequestEventTarget);
    defineGlobal('XMLHttpRequestUpload', XMLHttpRequestUpload);

    // ---- localStorage / sessionStorage ----------------------------------------------------------------------
    function Storage() { illegal(); }
    function checkStorage(s) { if (!(s instanceof Storage)) throw new TypeError('Illegal invocation'); return s; }
    methods(Storage.prototype, {
        getItem: function (key) { return web.storageGet(checkStorage(this), String(key)); },
        setItem: function (key, value) {
            if (arguments.length < 2) throw new TypeError("Failed to execute 'setItem' on 'Storage': 2 arguments required, but only " + arguments.length + ' present.');
            web.storageSet(checkStorage(this), String(key), String(value));
        },
        removeItem: function (key) { web.storageRemove(checkStorage(this), String(key)); },
        clear: function () { web.storageClear(checkStorage(this)); },
        key: function (index) { return web.storageKey(checkStorage(this), Number(index) || 0); }
    });
    getter(Storage.prototype, 'length', function () { return web.storageLength(checkStorage(this)); });
    hidden(Storage.prototype, Symbol.toStringTag, 'Storage');
    defineGlobal('Storage', Storage);
    var StorageEvent = function StorageEvent(type, init) {
        Event.call(this, type, init);
        init = init || {};
        this.key = init.key !== undefined ? init.key : null;
        this.oldValue = init.oldValue !== undefined ? init.oldValue : null;
        this.newValue = init.newValue !== undefined ? init.newValue : null;
        this.url = init.url || '';
        this.storageArea = init.storageArea || null;
    };
    StorageEvent.prototype = Object.create(Event.prototype);
    hidden(StorageEvent.prototype, 'constructor', StorageEvent);
    defineGlobal('StorageEvent', StorageEvent);
    var storages = {};
    ['localStorage', 'sessionStorage'].forEach(function (kind) {
        Object.defineProperty(global, kind, {
            get: function () {
                if (storages[kind]) return storages[kind];
                var store = web.storage(kind);
                if (!store) throw new DOMException("Failed to read the '" + kind + "' property from 'Window': Access is denied for this document.", 'SecurityError');
                Object.setPrototypeOf(store, Storage.prototype);
                storages[kind] = store;
                return store;
            },
            configurable: true, enumerable: true
        });
    });
    web.onStorage(function (key, oldValue, newValue, url) {
        var area = null;
        try { area = global.localStorage; } catch (e) { }
        global.dispatchEvent(new StorageEvent('storage', { key: key, oldValue: oldValue, newValue: newValue, url: url, storageArea: area }));
    });

    // ---- crypto ---------------------------------------------------------------------------------------------
    function Crypto() { illegal(); }
    var integerArray = /^(Int8|Uint8|Uint8Clamped|Int16|Uint16|Int32|Uint32|BigInt64|BigUint64)Array$/;
    methods(Crypto.prototype, {
        getRandomValues: function (array) {
            if (!ArrayBuffer.isView(array) || !integerArray.test(Object.prototype.toString.call(array).slice(8, -1))) {
                throw new DOMException("Failed to execute 'getRandomValues' on 'Crypto': The provided ArrayBufferView is of type '" + Object.prototype.toString.call(array).slice(8, -1) + "', which is not an integer array type.", 'TypeMismatchError');
            }
            if (array.byteLength > 65536) throw new DOMException("Failed to execute 'getRandomValues' on 'Crypto': The ArrayBufferView's byte length (" + array.byteLength + ') exceeds the number of bytes of entropy available via this API (65536).', 'QuotaExceededError');
            new Uint8Array(array.buffer, array.byteOffset, array.byteLength).set(new Uint8Array(web.randomBytes(array.byteLength)));
            return array;
        },
        randomUUID: function () { return web.uuid(); }
    });
    var crypto = Object.create(Crypto.prototype);
    defineGlobal('Crypto', Crypto);
    Object.defineProperty(global, 'crypto', { get: function () { return crypto; }, configurable: true, enumerable: true });

    // ---- history --------------------------------------------------------------------------------------------
    var loc = global.__homenetLocation;
    delete global.__homenetLocation;
    var states = { 0: null };
    var currentState = 0, nextState = 0;
    function cloneState(state) {
        if (state === undefined || state === null) return null;
        try {
            var text = JSON.stringify(state);
            return text === undefined ? null : JSON.parse(text);
        } catch (e) {
            throw new DOMException("Failed to execute 'pushState' on 'History': An object could not be cloned.", 'DataCloneError');
        }
    }
    function History() { illegal(); }
    function changeHistory(state, url, replace, method) {
        var target = loc.href();
        if (url !== undefined && url !== null) {
            var record = web.parseUrl(String(url), baseUrl());
            var here = web.parseUrl(loc.href(), null);
            if (!record) throw new DOMException("Failed to execute '" + method + "' on 'History': Invalid URL", 'SecurityError');
            if (record.origin !== here.origin || record.protocol !== here.protocol || (record.protocol === 'file:' && record.pathname !== here.pathname)) {
                throw new DOMException("Failed to execute '" + method + "' on 'History': A history state object with URL '" + record.href + "' cannot be created in a document with origin '" + here.origin + "' and URL '" + here.href + "'.", 'SecurityError');
            }
            target = record.href;
        }
        var cloned = cloneState(state);
        var id = ++nextState;
        states[id] = cloned;
        if (replace) delete states[currentState];
        currentState = id;
        loc.set(target);
        web.historyChanged(target, !!replace, id);
    }
    methods(History.prototype, {
        pushState: function (state, unused, url) { changeHistory(state, url, false, 'pushState'); },
        replaceState: function (state, unused, url) { changeHistory(state, url, true, 'replaceState'); },
        back: function () { web.historyGo(-1); },
        forward: function () { web.historyGo(1); },
        go: function (delta) { web.historyGo(Number(delta) || 0); }
    });
    getter(History.prototype, 'length', function () { return Math.max(1, web.historyLength()); });
    getter(History.prototype, 'state', function () { var s = states[currentState]; return s === undefined ? null : cloneState(s); });
    var scrollRestoration = 'auto';
    getter(History.prototype, 'scrollRestoration', function () { return scrollRestoration; }, function (v) { if (v === 'auto' || v === 'manual') scrollRestoration = v; });
    var history = Object.create(History.prototype);
    defineGlobal('History', History);
    Object.defineProperty(global, 'history', { get: function () { return history; }, configurable: true, enumerable: true });
    // location.hash = '#x' adds a history entry too, so Back returns to the previous fragment
    loc.onSameDocument(function (href, replace) {
        var id = ++nextState;
        states[id] = null;
        if (replace) delete states[currentState];
        currentState = id;
        web.historyChanged(href, replace, id);
    });
    // Back/Forward to an entry this document made: no page load, a popstate (and hashchange) instead
    hidden(global, '__popState', function (href, id) {
        var old = loc.href();
        loc.set(href);
        currentState = id;
        var state = states[id];
        global.dispatchEvent(new global.PopStateEvent('popstate', { state: state === undefined ? null : cloneState(state) }));
        if (old !== href && old.split('#')[0] === href.split('#')[0]) {
            global.dispatchEvent(new global.HashChangeEvent('hashchange', { oldURL: old, newURL: href }));
        }
    });

    // ---- matchMedia and resizing ----------------------------------------------------------------------------
    var MediaQueryListEvent = function MediaQueryListEvent(type, init) {
        Event.call(this, type, init);
        this.media = init && init.media !== undefined ? String(init.media) : '';
        this.matches = !!(init && init.matches);
    };
    MediaQueryListEvent.prototype = Object.create(Event.prototype);
    hidden(MediaQueryListEvent.prototype, 'constructor', MediaQueryListEvent);
    defineGlobal('MediaQueryListEvent', MediaQueryListEvent);
    var watchedLists = [];
    function MediaQueryList() { illegal(); }
    MediaQueryList.prototype = Object.create(EventTarget.prototype);
    hidden(MediaQueryList.prototype, 'constructor', MediaQueryList);
    getter(MediaQueryList.prototype, 'media', function () { return this._media; });
    getter(MediaQueryList.prototype, 'matches', function () { return web.matchMedia(this._media); });
    methods(MediaQueryList.prototype, {
        addListener: function (listener) { this.addEventListener('change', listener); },
        removeListener: function (listener) { this.removeEventListener('change', listener); },
        addEventListener: function (type, listener, options) {
            EventTarget.prototype.addEventListener.call(this, type, listener, options);
            if (watchedLists.indexOf(this) < 0) { this._last = this.matches; watchedLists.push(this); }
        }
    });
    defineGlobal('MediaQueryList', MediaQueryList);
    defineGlobal('matchMedia', function matchMedia(query) {
        if (arguments.length === 0) throw new TypeError("Failed to execute 'matchMedia' on 'Window': 1 argument required, but only 0 present.");
        var list = Object.create(MediaQueryList.prototype);
        EventTarget.call(list);
        hidden(list, '_media', String(query).replace(/\s+/g, ' ').trim());
        hidden(list, '_last', undefined);
        // Setting onchange also starts watching the query
        var onchange = null;
        Object.defineProperty(list, 'onchange', {
            get: function () { return onchange; },
            set: function (f) { onchange = f; if (watchedLists.indexOf(list) < 0) { list._last = list.matches; watchedLists.push(list); } },
            enumerable: true, configurable: true
        });
        return list;
    });
    // The window was resized (PageScriptHost.SetViewport): new sizes, a resize event and media query changes
    hidden(global, '__resize', function (width, height) {
        ['innerWidth', 'outerWidth'].forEach(function (k) { global[k] = width; });
        ['innerHeight', 'outerHeight'].forEach(function (k) { global[k] = height; });
        global.dispatchEvent(new Event('resize'));
        watchedLists.slice().forEach(function (list) {
            var now = list.matches;
            if (now === list._last) return;
            list._last = now;
            list.dispatchEvent(new MediaQueryListEvent('change', { media: list._media, matches: now }));
        });
    });

    // ---- WebSocket (not supported yet: every connection fails, so pages fall back to polling) ----------------
    var warnedSockets = false;
    function WebSocket(url, protocols) {
        if (!(this instanceof WebSocket)) throw new TypeError("Failed to construct 'WebSocket': Please use the 'new' operator.");
        var record = web.parseUrl(String(url), baseUrl());
        if (!record) throw new DOMException("Failed to construct 'WebSocket': The URL '" + url + "' is invalid.", 'SyntaxError');
        var href = record.href.replace(/^http(s?):/, 'ws$1:');
        if (!/^wss?:/.test(href)) throw new DOMException("Failed to construct 'WebSocket': The URL's scheme must be either 'http', 'https', 'ws', or 'wss'. '" + record.protocol + "' is not allowed.", 'SyntaxError');
        EventTarget.call(this);
        this.url = href;
        this.readyState = 0;
        this.protocol = '';
        this.extensions = '';
        this.bufferedAmount = 0;
        this.binaryType = 'blob';
        this.onopen = this.onmessage = this.onerror = this.onclose = null;
        var socket = this;
        if (!warnedSockets) { warnedSockets = true; web.log('warn', "WebSockets aren't supported by HomeNet yet; connections to " + href + ' fail.'); }
        global.setTimeout(function () {
            if (socket.readyState === 3) return;
            socket.readyState = 3;
            socket.dispatchEvent(new Event('error'));
            var close = new Event('close');
            close.code = 1006; close.reason = ''; close.wasClean = false;
            socket.dispatchEvent(close);
        }, 0);
    }
    WebSocket.prototype = Object.create(EventTarget.prototype);
    hidden(WebSocket.prototype, 'constructor', WebSocket);
    ['CONNECTING', 'OPEN', 'CLOSING', 'CLOSED'].forEach(function (name, i) { WebSocket[name] = i; Object.defineProperty(WebSocket.prototype, name, { value: i }); });
    methods(WebSocket.prototype, {
        send: function () {
            if (this.readyState === 0) throw new DOMException("Failed to execute 'send' on 'WebSocket': Still in CONNECTING state.", 'InvalidStateError');
        },
        close: function () { if (this.readyState < 2) this.readyState = 2; }
    });
    defineGlobal('WebSocket', WebSocket);

    // ---- Worker (not supported yet) ---------------------------------------------------------------------------
    // A worker that never starts: messages to it are dropped and it never answers, so a page that uses one for
    // optional work (Jellyfin decodes image placeholders in one) keeps working without it.
    var warnedWorkers = false;
    function Worker(url, options) {
        if (!(this instanceof Worker)) throw new TypeError("Failed to construct 'Worker': Please use the 'new' operator.");
        EventTarget.call(this);
        this.onmessage = this.onmessageerror = this.onerror = null;
        if (!warnedWorkers) { warnedWorkers = true; web.log('warn', "Web Workers aren't supported by HomeNet yet; the page's worker won't run."); }
    }
    Worker.prototype = Object.create(EventTarget.prototype);
    hidden(Worker.prototype, 'constructor', Worker);
    methods(Worker.prototype, {
        postMessage: function () { },
        terminate: function () { }
    });
    defineGlobal('Worker', Worker);

    // ---- IntersectionObserver / ResizeObserver --------------------------------------------------------------
    // HomeNet doesn't track layout from scripts yet: every observed element counts as visible (so lazy-loaded
    // images load) and is reported once at its estimated size.
    function rectOf(el) { return el.getBoundingClientRect ? el.getBoundingClientRect() : { x: 0, y: 0, width: 0, height: 0, top: 0, left: 0, right: 0, bottom: 0 }; }
    function observerQueue(observer, make) {
        if (observer._timer) return;
        observer._timer = global.setTimeout(function () {
            observer._timer = null;
            var entries = observer._pending.map(make);
            observer._pending = [];
            if (entries.length) {
                try { observer._callback.call(observer, entries, observer); } catch (e) { global.reportError(e); }
            }
        }, 0);
    }
    function IntersectionObserver(callback, options) {
        if (typeof callback !== 'function') throw new TypeError("Failed to construct 'IntersectionObserver': The callback provided as parameter 1 is not a function.");
        options = options || {};
        hidden(this, '_callback', callback);
        hidden(this, '_targets', []);
        hidden(this, '_pending', []);
        hidden(this, '_timer', null);
        this.root = options.root || null;
        this.rootMargin = options.rootMargin || '0px 0px 0px 0px';
        this.thresholds = [].concat(options.threshold === undefined ? 0 : options.threshold);
    }
    methods(IntersectionObserver.prototype, {
        observe: function (target) {
            if (this._targets.indexOf(target) >= 0) return;
            this._targets.push(target);
            this._pending.push(target);
            observerQueue(this, function (el) {
                var rect = rectOf(el);
                return { target: el, isIntersecting: true, intersectionRatio: 1, boundingClientRect: rect, intersectionRect: rect, rootBounds: null, time: global.performance.now(), isVisible: true };
            });
        },
        unobserve: function (target) {
            this._targets = this._targets.filter(function (t) { return t !== target; });
            this._pending = this._pending.filter(function (t) { return t !== target; });
        },
        disconnect: function () { this._targets = []; this._pending = []; },
        takeRecords: function () { return []; }
    });
    defineGlobal('IntersectionObserver', IntersectionObserver);
    defineGlobal('IntersectionObserverEntry', function IntersectionObserverEntry() { illegal(); });
    function ResizeObserver(callback) {
        if (typeof callback !== 'function') throw new TypeError("Failed to construct 'ResizeObserver': The callback provided as parameter 1 is not a function.");
        hidden(this, '_callback', callback);
        hidden(this, '_targets', []);
        hidden(this, '_pending', []);
        hidden(this, '_timer', null);
    }
    methods(ResizeObserver.prototype, {
        observe: function (target) {
            if (this._targets.indexOf(target) >= 0) return;
            this._targets.push(target);
            this._pending.push(target);
            observerQueue(this, function (el) {
                var rect = rectOf(el);
                var size = [{ inlineSize: rect.width, blockSize: rect.height }];
                return { target: el, contentRect: rect, borderBoxSize: size, contentBoxSize: size, devicePixelContentBoxSize: size };
            });
        },
        unobserve: function (target) {
            this._targets = this._targets.filter(function (t) { return t !== target; });
            this._pending = this._pending.filter(function (t) { return t !== target; });
        },
        disconnect: function () { this._targets = []; this._pending = []; }
    });
    defineGlobal('ResizeObserver', ResizeObserver);
})(globalThis, __homenet);
""";
    }
}
