using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HomeNet.Parsing;
using HomeScript.Runtime;
using HomeScript.Runtime.Builtins;

namespace HomeNet.Scripting.Web
{
    // What the web APIs need from the page that runs them (PageScriptHost, or the test harness).
    public interface IWebHost
    {
        Uri PageUri { get; }

        // Queues work for the script thread. Work posted after the page went away is dropped.
        void Post(Action work);

        IScriptNetwork Network { get; }

        // Null where a page has no storage (pages that aren't http, https or file)
        StorageArea? LocalStorage { get; }
        StorageArea? SessionStorage { get; }

        double ViewportWidth { get; }
        double ViewportHeight { get; }

        // history.pushState / replaceState changed the address without loading a page (stateId: the entry's state)
        void HistoryChanged(string url, bool replace, int stateId);

        // history.back() / forward() / go(n)
        void HistoryGo(int delta);

        // Entries in the tab's history (history.length)
        int HistoryLength { get; }

        // "error", "warn" or "info", for the console
        void Log(string level, string message);
    }

    // The native half of XMLHttpRequest, fetch, Blob, TextEncoder, crypto, localStorage, matchMedia and history.
    // WebPrelude builds the browser objects on top of what CreateNativeApi() returns. Runs on the script thread,
    // except network requests, which run on the thread pool and hand their result back with IWebHost.Post.
    public sealed class WebApi : IDisposable
    {
        private readonly JsEngine _engine;
        private readonly IWebHost _host;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly Dictionary<int, CancellationTokenSource> _requests = new Dictionary<int, CancellationTokenSource>();
        private const double SlowRequestMs = 500;
        private int _nextRequest;
        private StorageObject? _local;
        private StorageObject? _session;
        private JsValue _storageListener = JsValue.Undefined;
        private Action<StorageChange>? _localChanged;

        public WebApi(JsEngine engine, IWebHost host)
        {
            _engine = engine;
            _host = host;
        }

        private Realm Realm => _engine.Realm;

        public string ToStr(JsValue value) => TypeConverter.ToString(Realm, value);

        public void Dispose()
        {
            _cts.Cancel();
            if (_localChanged != null && _host.LocalStorage != null) _host.LocalStorage.Changed -= _localChanged;
            _localChanged = null;
        }

        public JsObject CreateNativeApi()
        {
            JsObject api = _engine.CreateObject();
            void Fn(string name, int length, NativeCall body) => api.Set(name, _engine.CreateFunction(name, body, length));
            string Arg(JsValue[] a, int i) => i < a.Length && !a[i].IsUndefined && !a[i].IsNull ? ToStr(a[i]) : string.Empty;

            // ---- network
            Fn("send", 2, (t, a) => Send(a.Length > 0 && a[0].IsObject ? a[0].AsObject : throw Realm.TypeError("send: no request"), a.Length > 1 ? a[1] : JsValue.Undefined));
            Fn("sendSync", 1, (t, a) => SendSync(a.Length > 0 && a[0].IsObject ? a[0].AsObject : throw Realm.TypeError("sendSync: no request")));
            Fn("abort", 1, (t, a) =>
            {
                int id = a.Length > 0 ? (int)TypeConverter.ToNumber(Realm, a[0]) : -1;
                if (_requests.Remove(id, out CancellationTokenSource? cts)) cts.Cancel();
                return JsValue.Undefined;
            });
            Fn("isForbiddenHeader", 1, (t, a) => HttpScriptNetwork.IsForbiddenHeader(Arg(a, 0)));

            // ---- bytes and text
            Fn("encode", 1, (t, a) => Buffer(Encoding.UTF8.GetBytes(Arg(a, 0))));
            Fn("decode", 3, (t, a) => Decode(BytesOf(a.Length > 0 ? a[0] : JsValue.Undefined), Arg(a, 1), a.Length > 2 && TypeConverter.ToBoolean(a[2])));
            Fn("latin1", 1, (t, a) =>
            {
                byte[] bytes = BytesOf(a.Length > 0 ? a[0] : JsValue.Undefined);
                var chars = new char[bytes.Length];
                for (int i = 0; i < bytes.Length; i++) chars[i] = (char)bytes[i];
                return new string(chars);
            });
            Fn("base64", 1, (t, a) => Convert.ToBase64String(BytesOf(a.Length > 0 ? a[0] : JsValue.Undefined)));
            Fn("randomBytes", 1, (t, a) =>
            {
                int count = (int)Math.Clamp(a.Length > 0 ? TypeConverter.ToNumber(Realm, a[0]) : 0, 0, 65536);
                return Buffer(RandomNumberGenerator.GetBytes(count));
            });
            Fn("uuid", 0, (t, a) => Guid.NewGuid().ToString("D"));

            // ---- URLs
            Fn("parseUrl", 2, (t, a) => ScriptUrls.Parse(_engine, Arg(a, 0), a.Length > 1 && a[1].IsString ? a[1].AsString : null));
            Fn("withUrlPart", 3, (t, a) => ScriptUrls.WithPart(Arg(a, 0), Arg(a, 1), Arg(a, 2)));

            // ---- storage
            Fn("storage", 1, (t, a) => GetStorage(Arg(a, 0)) is StorageObject storage ? storage : JsValue.Null);
            Fn("storageGet", 2, (t, a) => OrNull(StorageOf(a).Area.GetItem(Arg(a, 1))));
            Fn("storageSet", 3, (t, a) => { StorageSet(StorageOf(a), Arg(a, 1), a.Length > 2 ? a[2] : JsValue.Undefined); return JsValue.Undefined; });
            Fn("storageRemove", 2, (t, a) => { StorageRemove(StorageOf(a), Arg(a, 1)); return JsValue.Undefined; });
            Fn("storageClear", 1, (t, a) => { StorageOf(a).Area.Clear(_host.PageUri.AbsoluteUri, this); return JsValue.Undefined; });
            Fn("storageKey", 2, (t, a) => OrNull(StorageOf(a).Area.Key((int)TypeConverter.ToNumber(Realm, a.Length > 1 ? a[1] : JsValue.Undefined))));
            Fn("storageLength", 1, (t, a) => StorageOf(a).Area.Count);
            Fn("onStorage", 1, (t, a) => { ListenForStorage(a.Length > 0 ? a[0] : JsValue.Undefined); return JsValue.Undefined; });

            // ---- media queries and the viewport
            Fn("matchMedia", 1, (t, a) => MatchMedia(Arg(a, 0)));
            Fn("viewportWidth", 0, (t, a) => Math.Round(_host.ViewportWidth));
            Fn("viewportHeight", 0, (t, a) => Math.Round(_host.ViewportHeight));

            // ---- history
            Fn("historyChanged", 3, (t, a) =>
            {
                _host.HistoryChanged(Arg(a, 0), a.Length > 1 && TypeConverter.ToBoolean(a[1]), a.Length > 2 ? (int)TypeConverter.ToNumber(Realm, a[2]) : 0);
                return JsValue.Undefined;
            });
            Fn("historyLength", 0, (t, a) => _host.HistoryLength);
            Fn("historyGo", 1, (t, a) => { _host.HistoryGo(a.Length > 0 ? (int)TypeConverter.ToNumber(Realm, a[0]) : 0); return JsValue.Undefined; });

            Fn("log", 2, (t, a) => { _host.Log(Arg(a, 0), Arg(a, 1)); return JsValue.Undefined; });
            return api;
        }

        private static JsValue OrNull(string? value) => value == null ? JsValue.Null : value;

        // ============================================================== media queries

        // A media query list against the page's viewport. Beyond sizes: a light, colour screen with a mouse.
        public bool MatchMedia(string query)
        {
            if (string.IsNullOrWhiteSpace(query)) return true;
            string lower = query.Trim().ToLowerInvariant();
            foreach (string part in lower.Split(','))
            {
                if (MatchOne(part.Trim())) return true;
            }
            return false;
        }

        private bool MatchOne(string query)
        {
            // Features CssParser doesn't know about: answer them here, then let it judge sizes and media types
            var features = System.Text.RegularExpressions.Regex.Matches(query, @"\(([^()]*)\)");
            bool negate = query.StartsWith("not ");
            foreach (System.Text.RegularExpressions.Match feature in features)
            {
                string text = feature.Groups[1].Value.Trim();
                bool? known = KnownFeature(text);
                if (known == false) return negate;
                if (known == true) query = query.Replace(feature.Value, string.Empty);
            }
            query = System.Text.RegularExpressions.Regex.Replace(query, @"\s+and\s*$|^\s*and\s+|\s+and\s+(?=\s*and\b)", " ").Trim();
            query = System.Text.RegularExpressions.Regex.Replace(query, @"(\band\s+)+$", string.Empty).Trim();
            query = System.Text.RegularExpressions.Regex.Replace(query, @"^(not\s+|only\s+)?and\s+", "$1").Trim();
            if (query.Length == 0 || query == "not" || query == "only") return query != "not";
            return CssParser.EvaluateMediaQuery(query, _host.ViewportWidth, _host.ViewportHeight);
        }

        private bool? KnownFeature(string feature)
        {
            int colon = feature.IndexOf(':');
            string name = (colon < 0 ? feature : feature.Substring(0, colon)).Trim();
            string value = colon < 0 ? string.Empty : feature.Substring(colon + 1).Trim();
            switch (name)
            {
                case "orientation": return value == (_host.ViewportHeight >= _host.ViewportWidth ? "portrait" : "landscape");
                case "prefers-color-scheme": return value == "light";
                case "prefers-reduced-motion": return value == "no-preference";
                case "prefers-contrast": return value == "no-preference";
                case "prefers-reduced-transparency": return value == "no-preference";
                case "forced-colors": return value == "none";
                case "inverted-colors": return value == "none";
                case "hover":
                case "any-hover": return value.Length == 0 || value == "hover";
                case "pointer":
                case "any-pointer": return value.Length == 0 || value == "fine";
                case "display-mode": return value == "browser";
                case "scripting": return value.Length == 0 || value == "enabled";
                case "update": return value.Length == 0 || value == "fast";
                case "color": return true;
                case "min-color": return true;
                case "monochrome": return value == "0";
                case "color-gamut": return value == "srgb";
                case "dynamic-range": return value == "standard";
                case "min-resolution":
                case "max-resolution":
                case "resolution":
                case "-webkit-min-device-pixel-ratio":
                case "-webkit-max-device-pixel-ratio":
                case "min-device-pixel-ratio":
                case "max-device-pixel-ratio":
                    return ResolutionMatches(name, value);
                default: return null;
            }
        }

        // devicePixelRatio is 1
        private static bool ResolutionMatches(string name, string value)
        {
            var match = System.Text.RegularExpressions.Regex.Match(value, @"^([\d.]+)\s*(dppx|x|dpi|dpcm)?$");
            if (!match.Success || !double.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double number)) return false;
            double dppx = match.Groups[2].Value switch { "dpi" => number / 96, "dpcm" => number * 2.54 / 96, _ => number };
            if (name.Contains("min")) return 1 >= dppx - 1e-9;
            if (name.Contains("max")) return 1 <= dppx + 1e-9;
            return Math.Abs(dppx - 1) < 1e-9;
        }

        // ============================================================== storage

        private StorageObject? GetStorage(string kind)
        {
            if (kind == "localStorage")
            {
                if (_local == null && _host.LocalStorage != null) _local = new StorageObject(this, _host.LocalStorage, kind);
                return _local;
            }
            if (_session == null && _host.SessionStorage != null) _session = new StorageObject(this, _host.SessionStorage, "sessionStorage");
            return _session;
        }

        private StorageObject StorageOf(JsValue[] args) =>
            args.Length > 0 && args[0].IsObject && args[0].AsObject is StorageObject storage ? storage : throw Realm.TypeError("Illegal invocation");

        internal void StorageSet(StorageObject storage, string key, JsValue value)
        {
            if (storage.Area.SetItem(key, ToStr(value), _host.PageUri.AbsoluteUri, this) == StorageWriteResult.QuotaExceeded)
            {
                throw DomException($"Failed to execute 'setItem' on 'Storage': Setting the value of '{key}' exceeded the quota.", "QuotaExceededError");
            }
        }

        internal void StorageRemove(StorageObject storage, string key) => storage.Area.RemoveItem(key, _host.PageUri.AbsoluteUri, this);

        // Other tabs of the same site changing localStorage: a storage event here (never for this page's own changes)
        private void ListenForStorage(JsValue callback)
        {
            _storageListener = callback;
            StorageArea? area = _host.LocalStorage;
            if (area == null || _localChanged != null) return;
            _localChanged = change =>
            {
                if (ReferenceEquals(change.Source, this) || _cts.IsCancellationRequested) return;
                _host.Post(() =>
                {
                    if (_storageListener.IsObject && _storageListener.AsObject is JsFunction)
                    {
                        _engine.Call(_storageListener, JsValue.Undefined,
                            OrNull(change.Key), OrNull(change.OldValue), OrNull(change.NewValue),
                            change.Url);
                    }
                });
            };
            area.Changed += _localChanged;
        }

        private JavaScriptException DomException(string message, string name)
        {
            JsValue ctor = _engine.GetGlobal("DOMException");
            if (ctor.IsObject && ctor.AsObject is JsFunction)
            {
                JsValue error = Realm.Construct(ctor, message, name);
                return new JavaScriptException(error);
            }
            return Realm.Throw(ErrorType.Error, name + ": " + message);
        }

        // ============================================================== network

        private ScriptHttpRequest? ReadRequest(JsObject request, out string? refusal)
        {
            refusal = null;
            string method = ToStr(request.Get("method"));
            string url = ToStr(request.Get("url"));
            var headers = new List<KeyValuePair<string, string>>();
            JsValue list = request.Get("headers");
            if (list.IsObject)
            {
                JsObject array = list.AsObject;
                int length = (int)TypeConverter.ToNumber(Realm, array.Get("length"));
                for (int i = 0; i < length; i++)
                {
                    JsValue pair = array.Get(i.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    if (!pair.IsObject) continue;
                    headers.Add(new KeyValuePair<string, string>(ToStr(pair.AsObject.Get("0")), ToStr(pair.AsObject.Get("1"))));
                }
            }
            JsValue bodyValue = request.Get("body");
            byte[]? body = bodyValue.IsUndefined || bodyValue.IsNull ? null
                : bodyValue.IsString ? Encoding.UTF8.GetBytes(bodyValue.AsString)
                : BytesOf(bodyValue);
            double timeout = TypeConverter.ToNumber(Realm, request.Get("timeout"));

            Uri? uri;
            if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                uri = null; // handled without a Uri: data URLs can be longer than Uri allows
            }
            else
            {
                uri = ScriptUrls.Resolve(url, _host.PageUri.AbsoluteUri);
                if (uri == null)
                {
                    refusal = $"Failed to load '{url}': not a valid URL.";
                    return null;
                }
            }
            return new ScriptHttpRequest
            {
                Method = string.IsNullOrEmpty(method) ? "GET" : method,
                Url = uri ?? new Uri("data:,"),
                Headers = headers,
                Body = body,
                PageUri = _host.PageUri,
                Credentials = request.Get("credentials").IsString ? request.Get("credentials").AsString : "same-origin",
                Mode = request.Get("mode").IsString ? request.Get("mode").AsString : "cors",
                Timeout = timeout > 0 && !double.IsNaN(timeout) ? TimeSpan.FromMilliseconds(timeout) : null
            };
        }

        private Task<ScriptHttpResponse> Start(JsObject request, CancellationToken token, out string? refusal)
        {
            ScriptHttpRequest? parsed = ReadRequest(request, out refusal);
            if (parsed == null) return Task.FromException<ScriptHttpResponse>(new ScriptNetworkException(ScriptNetworkErrorKind.Network, refusal!));
            string url = ToStr(request.Get("url"));
            if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    return Task.FromResult(HttpScriptNetwork.DataUrl(url));
                }
                catch (ScriptNetworkException ex)
                {
                    return Task.FromException<ScriptHttpResponse>(ex);
                }
            }
            try
            {
                // HttpScriptNetwork does its real work after its first await, off the script thread
                return _host.Network.SendAsync(parsed, token);
            }
            catch (Exception ex)
            {
                return Task.FromException<ScriptHttpResponse>(ex);
            }
        }

        // Starts a request; callback(result) runs on the script thread later. Returns an id for abort(id).
        private JsValue Send(JsObject request, JsValue callback)
        {
            int id = ++_nextRequest;
            var cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            _requests[id] = cts;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            Task<ScriptHttpResponse> task = Start(request, cts.Token, out _);
            task.ContinueWith(done =>
            {
                TimeSpan network = clock.Elapsed;
                _host.Post(() =>
                {
                    // Slow requests, and how long the answer then waited for the busy script thread
                    TimeSpan queued = clock.Elapsed - network;
                    if (network.TotalMilliseconds >= SlowRequestMs || queued.TotalMilliseconds >= SlowRequestMs)
                    {
                        _host.Log("timing", $"{ToStr(request.Get("method")).ToUpperInvariant()} {ToStr(request.Get("url"))}: " +
                            $"{network.TotalMilliseconds:0} ms on the network, then {queued.TotalMilliseconds:0} ms waiting for the page's scripts");
                    }
                    bool aborted = !_requests.Remove(id);
                    cts.Dispose();
                    if (aborted) return; // abort() already told the script
                    JsValue result = Result(done);
                    if (callback.IsObject && callback.AsObject is JsFunction) _engine.Call(callback, JsValue.Undefined, result);
                });
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return id;
        }

        // Synchronous XMLHttpRequest: blocks the script (not the window) until the answer arrives
        private JsValue SendSync(JsObject request)
        {
            Task<ScriptHttpResponse> task = Start(request, _cts.Token, out _);
            _engine.ExcludeFromTimeLimit(() =>
            {
                try { task.Wait(_cts.Token); } catch (Exception) { }
                return 0;
            });
            return Result(task);
        }

        private JsValue Result(Task<ScriptHttpResponse> done)
        {
            JsObject result = _engine.CreateObject();
            if (done.IsCompletedSuccessfully)
            {
                ScriptHttpResponse response = done.Result;
                result.Set("status", response.Status);
                result.Set("statusText", response.StatusText);
                result.Set("url", response.Url.Scheme == "data" ? string.Empty : response.Url.AbsoluteUri);
                result.Set("redirected", response.Redirected);
                result.Set("type", response.Type);
                result.Set("headers", _engine.CreateArray(response.Headers.Select(h => (JsValue)_engine.CreateArray(new JsValue[] { h.Key, h.Value }))));
                result.Set("body", Buffer(response.Body));
                return result;
            }

            Exception? error = done.Exception?.GetBaseException();
            if (done.IsCanceled) error = new ScriptNetworkException(ScriptNetworkErrorKind.Aborted, "The request was aborted.");
            var network = error as ScriptNetworkException;
            ScriptNetworkErrorKind kind = network?.Kind ?? ScriptNetworkErrorKind.Network;
            string message = network?.Message ?? error?.Message ?? "The request failed.";
            if (kind == ScriptNetworkErrorKind.Cors || kind == ScriptNetworkErrorKind.Network) _host.Log("error", message);
            result.Set("error", kind switch
            {
                ScriptNetworkErrorKind.Timeout => "timeout",
                ScriptNetworkErrorKind.Aborted => "abort",
                _ => "network"
            });
            result.Set("message", message);
            return result;
        }

        // ============================================================== bytes

        public JsValue Buffer(byte[] bytes) => new JsArrayBuffer(Realm.ArrayBufferPrototype, bytes);

        // The bytes of an ArrayBuffer, typed array or DataView (a copy); strings as UTF-8
        public byte[] BytesOf(JsValue value)
        {
            if (value.IsString) return Encoding.UTF8.GetBytes(value.AsString);
            if (!value.IsObject) return Array.Empty<byte>();
            switch (value.AsObject)
            {
                case JsArrayBuffer buffer:
                    return (byte[])buffer.Data.Clone();
                case JsTypedArray typed:
                    return typed.Buffer.Data.AsSpan(typed.ByteOffset, typed.ByteLength).ToArray();
                case JsDataView view:
                    return view.Buffer.Data.AsSpan(view.ByteOffset, view.ByteLength).ToArray();
                default:
                    return Array.Empty<byte>();
            }
        }

        private string Decode(byte[] bytes, string label, bool keepBom)
        {
            Encoding encoding = EncodingFor(label);
            int skip = 0;
            if (!keepBom)
            {
                byte[] preamble = encoding.GetPreamble();
                if (preamble.Length > 0 && bytes.AsSpan().StartsWith(preamble)) skip = preamble.Length;
            }
            return encoding.GetString(bytes, skip, bytes.Length - skip);
        }

        private static Encoding EncodingFor(string label)
        {
            switch ((label ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "":
                case "utf-8":
                case "utf8":
                case "unicode-1-1-utf-8":
                    return new UTF8Encoding(true);
                case "utf-16le":
                case "utf-16":
                    return new UnicodeEncoding(false, true);
                case "utf-16be":
                    return new UnicodeEncoding(true, true);
                case "iso-8859-1":
                case "latin1":
                case "us-ascii":
                case "ascii":
                case "windows-1252":
                    return Encoding.Latin1;
                default:
                    try { return Encoding.GetEncoding(label!.Trim()); }
                    catch (ArgumentException) { return new UTF8Encoding(true); }
            }
        }
    }
}
