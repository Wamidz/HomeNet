using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using HomeNet.Networking;
using HomeNet.Parsing;
using HomeNet.Scripting.Dom;
using HomeNet.Scripting.Web;
using HomeScript.Runtime;
using HomeScript.Runtime.Hosting;
using HomeScript.Syntax;
using HomeScript.Text;

namespace HomeNet.Scripting
{
    // Everything PageScriptHost needs to know about the page it runs scripts for.
    public sealed class PageScriptOptions
    {
        public Uri PageUri { get; init; } = null!;
        public string BaseUrl { get; init; } = string.Empty;   // after <base href>, for resolving script src

        // The page's live DOM: a copy of the rendered tree that from now on belongs to the script thread
        public DomNode Document { get; init; } = null!;
        public string Title { get; init; } = string.Empty;
        public string Referrer { get; init; } = string.Empty;
        public ConsoleLog Console { get; init; } = null!;
        public Dispatcher Dispatcher { get; init; } = null!;
        public Window? DialogOwner { get; init; }
        public double ViewportWidth { get; init; }
        public double ViewportHeight { get; init; }
        public double ScreenWidth { get; init; } = 1920;
        public double ScreenHeight { get; init; } = 1080;

        // Called on the UI thread when a script sets location (absolute URL, replace = location.replace()).
        public Action<string, bool> Navigate { get; init; } = (url, replace) => { };

        // Called on the UI thread for window.open(url).
        public Action<string> OpenWindow { get; init; } = url => { };

        // Called on the UI thread when a form was submitted and no script stopped it: url, "GET" or "POST", POST fields.
        public Action<string, string, Dictionary<string, string>?> SubmitForm { get; init; } = (url, method, fields) => { };

        // False for a host started just for the console: the page's own scripts don't run.
        public bool RunPageScripts { get; init; } = true;

        // Called on the UI thread with a new snapshot of the live DOM to render (batched, at most every 100 ms).
        public Action<DomRenderUpdate> Render { get; init; } = update => { };

        // The tab's sessionStorage (null: a fresh one just for this page)
        public SessionStorageSet? SessionStorage { get; init; }

        // Called on the UI thread for history.pushState / replaceState / location.hash: url, replace, state id
        public Action<string, bool, int> HistoryChanged { get; init; } = (url, replace, stateId) => { };

        // Called on the UI thread for history.back() / forward() / go(n)
        public Action<int> HistoryGo { get; init; } = delta => { };

        // history.length when the page starts (the UI keeps PageScriptHost.HistoryLength up to date afterwards)
        public int HistoryLength { get; init; } = 1;

        // Where XMLHttpRequest and fetch() go (null: the real network)
        public IScriptNetwork? Network { get; init; }

        // The page's external stylesheets the UI already downloaded (absolute URL -> CSS), for getComputedStyle
        // and document.styleSheets
        public IReadOnlyDictionary<string, string>? Stylesheets { get; init; }
    }

    // Runs one page's JavaScript. Each page gets its own script thread, which owns the page's JsEngine and runs
    // an EventLoop: page scripts, timers, events and console input are all tasks on that loop, and promise jobs
    // run after each task. The UI thread never touches the engine; it posts work with Post().
    //
    // Lifetime: the host lives as long as its page is on screen. Dispose() (new page, error page, tab closed)
    // cancels the loop, stops a running script at its next step, and abandons pending downloads and timers.
    //
    // Script order follows HTML for a fully parsed document: parser-inserted classic scripts (inline and src) run
    // in document order, then defer scripts, then DOMContentLoaded; async scripts run as soon as they arrive;
    // load fires once everything has run. All src downloads start at once. type="module" scripts are skipped
    // (HomeScript has no modules yet), so nomodule fallbacks run instead, like in an older browser.
    //
    // The live DOM (PageDom) belongs to the script thread. After each task that changed it, the host sends the UI
    // a snapshot to render (at most every 100 ms, and not at all while the tab is in the background). What the
    // user does in the rendered page comes back through IDomEventSink and becomes DOM events on the script thread.
    public sealed class PageScriptHost : IDisposable, IPageDomHost, IDomEventSink, IWebHost
    {
        // The interpreter recurses on the C# stack, so scripts get a thread with a large one (as the CLI does)
        private const int ScriptThreadStackSize = 256 * 1024 * 1024;
        private const int MaxScriptBytes = 25 * 1024 * 1024;
        private const int MaxScripts = 400;

        // One task (a script file, a timer callback, an event) may not run longer than this
        private static readonly TimeSpan TaskTimeLimit = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan SlowScriptWarning = TimeSpan.FromSeconds(15);
        private const double SlowStepMs = 200;
        private static readonly TimeSpan ScriptDownloadBudget = TimeSpan.FromSeconds(30);

        // Snapshots for the UI are at least this far apart, so a burst of DOM changes renders once
        private const double RenderInterval = 100;

        private static readonly HashSet<string> JavaScriptTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "", "text/javascript", "application/javascript", "application/x-javascript", "text/ecmascript",
            "application/ecmascript", "text/x-javascript", "text/jscript", "text/livescript", "text/x-ecmascript",
            "text/javascript1.0", "text/javascript1.1", "text/javascript1.2", "text/javascript1.3",
            "text/javascript1.4", "text/javascript1.5", "application/x-ecmascript"
        };

        // Turned off from the console panel; applies to pages loaded afterwards.
        public static bool ScriptsEnabled { get; set; } = true;

        private readonly PageScriptOptions _options;
        private readonly ConsoleLog _console;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly EventLoop _loop = new EventLoop();
        private JsEngine? _engine;
        private PageDom? _dom;
        private WebApi? _web;
        private Thread? _thread;
        private double _viewportWidth;
        private double _viewportHeight;
        private int _historyLength;
        private readonly StorageArea? _localStorage;
        private readonly StorageArea? _sessionStorage;
        private int _disposed;

        // Script thread only: batched rendering
        private bool _background;
        private bool _renderScheduled;
        private double _lastRender = double.NegativeInfinity;
        // The UI is still showing the last snapshot: the next waits, so snapshots never pile up faster than the
        // UI can render them (each is a copy of the whole page; a backlog made big apps slow, then crash)
        private bool _uiRendering;

        // For the activity line in the console: screen updates and drawing time since the last report
        private readonly object _activityLock = new object();
        private int _drawCount;
        private double _drawMs;
        private double _lastBusyMs;
        private int _lastTasks;
        private const double ActivityReportMs = 10_000;

        public PageScriptHost(PageScriptOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _console = options.Console;
            _loop.OnError = ReportError;
            _loop.AfterTask = AfterTask;
            _viewportWidth = options.ViewportWidth > 0 ? options.ViewportWidth : 1280;
            _viewportHeight = options.ViewportHeight > 0 ? options.ViewportHeight : 800;
            _historyLength = options.HistoryLength;

            // Storage belongs to the page's origin; pages that aren't web pages or files get none
            Uri uri = options.PageUri;
            if (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps || uri.IsFile)
            {
                string origin = StorageArea.OriginOf(uri);
                _localStorage = StorageStore.Local(origin);
                _sessionStorage = (options.SessionStorage ?? new SessionStorageSet()).For(origin);
            }
        }

        // history.length, kept up to date by the UI thread
        public int HistoryLength
        {
            get => Volatile.Read(ref _historyLength);
            set => Volatile.Write(ref _historyLength, value);
        }

        // The page viewer changed size: window.innerWidth/innerHeight, a resize event and matchMedia listeners
        public void SetViewport(double width, double height)
        {
            if (width <= 0 || height <= 0) return;
            if (Math.Abs(width - _viewportWidth) < 1 && Math.Abs(height - _viewportHeight) < 1) return;
            _viewportWidth = width;
            _viewportHeight = height;
            Post(() =>
            {
                if (_dom != null)
                {
                    _dom.ViewportWidth = width;
                    _dom.ViewportHeight = height;
                }
                CallGlobal("__resize", Math.Round(width), Math.Round(height));
            });
        }

        // Back/Forward to a history entry this page made with pushState: popstate instead of a page load
        public void PopState(string url, int stateId) => Post(() => CallGlobal("__popState", url, stateId));

        public Uri PageUri => _options.PageUri;

        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        // True if the document has anything this host would run (callers can skip starting a host for static pages).
        public static bool HasScripts(DomNode document) =>
            document.Descendants().Any(node => node.IsElement && node.TagName == "script");

        // Starts the script thread and the page's script pipeline. Call once, from the UI thread.
        public void Start()
        {
            if (_thread != null) throw new InvalidOperationException("Already started.");
            _thread = new Thread(ThreadMain, ScriptThreadStackSize)
            {
                IsBackground = true,
                Name = "HomeNet script: " + _options.PageUri.Host,
                Priority = ThreadPriority.BelowNormal
            };
            _thread.Start();
            if (_options.RunPageScripts)
            {
                _ = RunPageScriptsAsync();
            }
            else
            {
                Post(() =>
                {
                    _dom!.Loading = false;
                    CallGlobal("__setReadyState", "complete");
                });
            }
        }

        // Background tabs: timers and requestAnimationFrame slow down to once a second, like other browsers.
        // A background tab also stops rendering; it catches up when it comes back to the front.
        public void SetBackground(bool background)
        {
            _loop.MinimumTimerDelay = background ? 1000 : 0;
            Post(() =>
            {
                _background = background;
                CallGlobal("__setVisible", !background);
            });
        }

        // Thread-safe: queues work for the script thread.
        public void Post(Action task)
        {
            if (IsDisposed) return;
            _loop.Post(task);
        }

        // Runs code typed into the console panel and echoes its value.
        public void EvaluateFromConsole(string code)
        {
            _console.Add(ConsoleEntryKind.Input, code);
            Post(() =>
            {
                JsValue result = _engine!.Evaluate(code, "<console>");
                _console.Add(ConsoleEntryKind.Result, _engine.Inspect(result));
            });
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _cts.Cancel();          // the loop exits; a running script stops at its next step
            _loop.ClearAllTimers();
            _web?.Dispose();        // pending requests are abandoned and storage events stop
            // The thread ends by itself; the CTS stays undisposed because the thread may still be reading its token
        }

        // ============================================================== script thread

        private void ThreadMain()
        {
            try
            {
                _engine = new JsEngine(new ExecutionLimits { Timeout = TaskTimeLimit, CancellationToken = _cts.Token });
                _engine.ConsoleOutput = (level, text) => _console.Add(level switch
                {
                    ConsoleLevel.Info => ConsoleEntryKind.Info,
                    ConsoleLevel.Warn => ConsoleEntryKind.Warn,
                    ConsoleLevel.Error => ConsoleEntryKind.Error,
                    ConsoleLevel.Debug => ConsoleEntryKind.Debug,
                    _ => ConsoleEntryKind.Log
                }, text);
                _loop.InstallTimerGlobals(_engine);
                _loop.SetTimer(ReportActivity, ActivityReportMs, repeat: true);
                _dom = new PageDom(_engine, _options.Document, this)
                {
                    ViewportWidth = _viewportWidth,
                    ViewportHeight = _viewportHeight,
                    ExternalStylesheet = url => _options.Stylesheets != null && _options.Stylesheets.TryGetValue(url, out string? css) ? css : null!
                };
                _web = new WebApi(_engine, this);
                InstallBrowserGlobals(_engine);
                _loop.Run(_cts.Token);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // The prelude failing is a HomeNet bug; say so in the page's console instead of dying silently
                if (!IsDisposed) _console.Add(ConsoleEntryKind.Error, "HomeNet script host stopped: " + ex.Message);
                Debug.WriteLine($"[HomeNet] Script thread failed: {ex}");
            }
        }

        private void InstallBrowserGlobals(JsEngine engine)
        {
            Realm realm = engine.Realm;
            JsObject native = engine.CreateObject();

            JsObject page = engine.CreateObject();
            page.Set("url", _options.PageUri.AbsoluteUri);
            page.Set("title", _options.Title ?? string.Empty);
            page.Set("referrer", _options.Referrer ?? string.Empty);
            page.Set("userAgent", SharedHttp.UserAgent);
            page.Set("languages", engine.CreateArray(BrowserLanguages().Select(l => (JsValue)l)));
            page.Set("processors", Math.Clamp(Environment.ProcessorCount, 1, 16));
            page.Set("viewportWidth", Math.Round(_options.ViewportWidth > 0 ? _options.ViewportWidth : 1280));
            page.Set("viewportHeight", Math.Round(_options.ViewportHeight > 0 ? _options.ViewportHeight : 800));
            page.Set("screenWidth", Math.Round(_options.ScreenWidth));
            page.Set("screenHeight", Math.Round(_options.ScreenHeight));
            native.Set("page", page);

            void Fn(string name, int length, NativeCall body) => native.Set(name, engine.CreateFunction(name, body, length));
            string Str(JsValue[] a, int i) => i < a.Length && !a[i].IsUndefined ? TypeConverter.ToString(realm, a[i]) : string.Empty;

            Fn("now", 0, (t, a) => _loop.Now);
            Fn("parseUrl", 2, (t, a) => ScriptUrls.Parse(engine, Str(a, 0), a.Length > 1 && a[1].IsString ? a[1].AsString : null));
            Fn("withUrlPart", 3, (t, a) => ScriptUrls.WithPart(Str(a, 0), Str(a, 1), Str(a, 2)));
            Fn("navigate", 2, (t, a) =>
            {
                string url = Str(a, 0);
                bool replace = a.Length > 1 && TypeConverter.ToBoolean(a[1]);
                OnUiThread(() => _options.Navigate(url, replace));
                return JsValue.Undefined;
            });
            Fn("openWindow", 1, (t, a) =>
            {
                JsValue resolved = ScriptUrls.Parse(engine, Str(a, 0), _options.PageUri.AbsoluteUri);
                if (resolved.IsObject)
                {
                    string url = TypeConverter.ToString(realm, resolved.AsObject.Get("href"));
                    OnUiThread(() => _options.OpenWindow(url));
                }
                return JsValue.Undefined;
            });
            Fn("consoleClear", 0, (t, a) => { _console.Clear(); return JsValue.Undefined; });
            Fn("reportError", 1, (t, a) =>
            {
                ReportError(new JavaScriptException(a.Length > 0 ? a[0] : JsValue.Undefined));
                return JsValue.Undefined;
            });
            Fn("alert", 1, (t, a) =>
            {
                string message = Str(a, 0);
                ShowDialog(engine, message, MessageBoxButton.OK, MessageBoxImage.None, MessageBoxResult.OK);
                return JsValue.Undefined;
            });
            Fn("confirm", 1, (t, a) =>
            {
                string message = Str(a, 0);
                MessageBoxResult result = ShowDialog(engine, message, MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
                return result == MessageBoxResult.OK;
            });
            Fn("prompt", 2, (t, a) =>
            {
                // No text-input dialog yet; behave like a user who pressed Cancel, but leave a trace
                _console.Add(ConsoleEntryKind.Warn, "prompt() is not supported yet and returned null: " + Str(a, 0));
                return JsValue.Null;
            });
            Fn("getCookie", 0, (t, a) => GetDocumentCookie());
            Fn("setCookie", 1, (t, a) => { SetDocumentCookie(Str(a, 0)); return JsValue.Undefined; });
            Fn("atob", 1, (t, a) => Atob(realm, Str(a, 0)));
            Fn("btoa", 1, (t, a) => Btoa(realm, Str(a, 0)));
            native.Set("dom", _dom!.CreateNativeApi());
            native.Set("web", _web!.CreateNativeApi());

            engine.SetGlobal("__homenet", native);
            try
            {
                engine.Evaluate(BrowserPrelude.Source, BrowserPrelude.FileName);
                engine.Evaluate(DomPrelude.Source, DomPrelude.FileName);
                engine.Evaluate(WebPrelude.Source, WebPrelude.FileName);
            }
            finally
            {
                engine.Global.Delete("__homenet");
            }
        }

        private void CallGlobal(string name, params JsValue[] args)
        {
            if (_engine == null) return;
            JsValue fn = _engine.GetGlobal(name);
            if (fn.IsObject && fn.AsObject is JsFunction) _engine.Call(fn, JsValue.Undefined, args);
        }

        // Fires an Event on window or document ("DOMContentLoaded", "load").
        private void DispatchEvent(string target, string type)
        {
            if (_engine == null) return;
            CallGlobal("__fireEvent", target, type);
        }

        // ============================================================== page scripts

        private sealed class PageScript
        {
            public DomNode Element = null!;  // the live <script> element (document.currentScript while it runs)
            public string? Inline;           // null for src scripts
            public Uri? Src;
            public string Name = string.Empty; // file name shown in errors and stack traces
            public bool Async;
            public bool Defer;
            public Task<string?>? Download;
        }

        private async Task RunPageScriptsAsync()
        {
            CancellationToken token = _cts.Token;
            try
            {
                // The live tree belongs to the script thread, so the scripts are collected there
                List<PageScript> scripts = new List<PageScript>();
                await OnScriptThreadAsync(() => scripts = CollectScripts(), token).ConfigureAwait(false);
                foreach (PageScript script in scripts)
                {
                    if (script.Src != null) script.Download = DownloadScriptAsync(script.Src, token);
                }

                // Walk the document like the HTML parser does: parser-blocking scripts run in order, and an async
                // script only becomes eligible once the parser has reached it (every blocking script before it has
                // run). From then on it runs as soon as it has downloaded, in arrival order.
                var asyncRuns = new List<Task>();
                foreach (PageScript script in scripts)
                {
                    if (script.Async && script.Download != null)
                    {
                        asyncRuns.Add(RunWhenDownloadedAsync(script, token));
                    }
                    else if (!script.Defer || script.Inline != null)
                    {
                        await RunInOrderAsync(script, token).ConfigureAwait(false);
                    }
                }
                foreach (PageScript script in scripts.Where(s => s.Defer && !s.Async && s.Inline == null))
                {
                    await RunInOrderAsync(script, token).ConfigureAwait(false);
                }

                await OnScriptThreadAsync(() =>
                {
                    _dom!.Loading = false;
                    CallGlobal("__setReadyState", "interactive");
                    DispatchEvent("document", "DOMContentLoaded");
                }, token).ConfigureAwait(false);

                await Task.WhenAll(asyncRuns).ConfigureAwait(false);

                await OnScriptThreadAsync(() =>
                {
                    CallGlobal("__setReadyState", "complete");
                    DispatchEvent("window", "load");
                }, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (!IsDisposed) _console.Add(ConsoleEntryKind.Error, "HomeNet couldn't run this page's scripts: " + ex.Message);
                Debug.WriteLine($"[HomeNet] Script pipeline failed: {ex}");
            }
        }

        // IPageDomHost: a <script src> a page inserted (webpack chunks, JSONP, analytics). Downloads src, runs it on
        // the script thread as that element (document.currentScript), then calls completed(true) there, or
        // completed(false) if it couldn't be loaded, so PageDom can fire the element's load or error event.
        public void LoadScript(DomNode element, string src, Action<bool> completed)
        {
            Uri baseUri = Uri.TryCreate(_options.BaseUrl, UriKind.Absolute, out Uri? b) ? b : _options.PageUri;
            if (src.StartsWith("//")) src = baseUri.Scheme + ":" + src;
            if (!Uri.TryCreate(baseUri, src, out Uri? uri) || !MayLoad(uri))
            {
                _console.Add(ConsoleEntryKind.Error, $"Refused to load the script '{src}'.");
                Post(() => completed(false));
                return;
            }

            CancellationToken token = _cts.Token;
            _ = Task.Run(async () =>
            {
                // A script that takes long to arrive is the usual reason an app sits on a blank page; say which one
                using var slow = new Timer(_ => _console.Add(ConsoleEntryKind.Warn,
                    $"Still loading the script after {SlowScriptWarning.TotalSeconds:0} seconds.", uri.AbsoluteUri),
                    null, SlowScriptWarning, Timeout.InfiniteTimeSpan);
                string? code = await DownloadScriptAsync(uri, token).ConfigureAwait(false);
                if (code == null)
                {
                    Post(() => completed(false));
                    return;
                }
                string name = uri.IsFile ? Path.GetFileName(uri.LocalPath) : uri.AbsoluteUri;
                ParseResult parsed;
                var clock = Stopwatch.StartNew();
                try
                {
                    parsed = Parser.Parse(new SourceText(code, name));
                    ReportTiming($"Parsed the script ({code.Length / 1024} KB)", clock.Elapsed, uri.AbsoluteUri);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // Never leave the page waiting for a load or error event that will not come
                    _console.Add(ConsoleEntryKind.Error, $"HomeNet couldn't parse the script: {ex.GetType().Name}: {ex.Message}", uri.AbsoluteUri);
                    Post(() => completed(false));
                    return;
                }
                Post(() =>
                {
                    _dom!.CurrentScript = element;
                    var run = Stopwatch.StartNew();
                    try
                    {
                        _engine!.Execute(parsed);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        ReportError(ex);
                    }
                    finally
                    {
                        _dom.CurrentScript = null;
                        ReportTiming("Ran the script", run.Elapsed, uri.AbsoluteUri);
                        // Like browsers: a script that throws still counts as loaded
                        completed(true);
                    }
                });
            }, token);
        }

        // IPageDomHost: the CSS of a <link rel=stylesheet> a script inserted (href null: already loaded, just
        // report success as a later task)
        public void LoadStylesheet(DomNode element, string? href, Action<string?> completed)
        {
            if (href == null)
            {
                Post(() => completed(string.Empty));
                return;
            }
            if (!Uri.TryCreate(href, UriKind.Absolute, out Uri? uri) || !MayLoad(uri))
            {
                _console.Add(ConsoleEntryKind.Error, $"Refused to load the stylesheet '{href}'.");
                Post(() => completed(null));
                return;
            }

            CancellationToken token = _cts.Token;
            _ = Task.Run(async () =>
            {
                string? css = await DownloadScriptAsync(uri, token, "stylesheet").ConfigureAwait(false);
                Post(() => completed(css));
            }, token);
        }

        // IPageDomHost: an image a script gave a src. The page's renderer downloads and caches pictures itself, so
        // the load event comes right away for http(s) and data: URLs instead of fetching every picture twice.
        public void LoadImage(DomNode element, string url, Action<bool> completed)
        {
            bool ok = Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == "data" || uri.Scheme == "blob");
            Post(() => completed(ok));
        }

        private async Task RunWhenDownloadedAsync(PageScript script, CancellationToken token)
        {
            string? code = await script.Download!.ConfigureAwait(false);
            if (code != null) await ExecuteAsync(code, script, token).ConfigureAwait(false);
        }

        private async Task RunInOrderAsync(PageScript script, CancellationToken token)
        {
            string? code = script.Inline ?? (script.Download != null ? await script.Download.ConfigureAwait(false) : null);
            if (code != null) await ExecuteAsync(code, script, token).ConfigureAwait(false);
        }

        private List<PageScript> CollectScripts()
        {
            var result = new List<PageScript>();
            Uri.TryCreate(string.IsNullOrEmpty(_options.BaseUrl) ? _options.PageUri.AbsoluteUri : _options.BaseUrl, UriKind.Absolute, out Uri? baseUri);
            baseUri ??= _options.PageUri;
            int inlineCount = 0;
            bool warnedModules = false;

            foreach (DomNode node in _options.Document.Descendants())
            {
                if (!node.IsElement || node.TagName != "script") continue;

                string type = node.GetAttribute("type").Trim();
                int semicolon = type.IndexOf(';');
                if (semicolon >= 0) type = type.Substring(0, semicolon).Trim();
                if (type.Equals("module", StringComparison.OrdinalIgnoreCase))
                {
                    if (!warnedModules) _console.Add(ConsoleEntryKind.Info, "Skipped <script type=\"module\">: HomeScript doesn't support modules yet, so nomodule scripts run instead.");
                    warnedModules = true;
                    continue;
                }
                if (!JavaScriptTypes.Contains(type)) continue; // JSON data, templates, ...

                if (result.Count >= MaxScripts)
                {
                    _console.Add(ConsoleEntryKind.Warn, $"This page has more than {MaxScripts} scripts; the rest were skipped.");
                    break;
                }

                string src = node.GetAttribute("src").Trim();
                if (node.HasAttribute("src"))
                {
                    if (src.Length == 0) continue;
                    if (src.StartsWith("//")) src = baseUri.Scheme + ":" + src;
                    if (!Uri.TryCreate(baseUri, src, out Uri? uri) || !MayLoad(uri))
                    {
                        _console.Add(ConsoleEntryKind.Error, $"Refused to load the script '{src}'.");
                        continue;
                    }
                    result.Add(new PageScript
                    {
                        Element = node,
                        Src = uri,
                        Name = uri.IsFile ? Path.GetFileName(uri.LocalPath) : uri.AbsoluteUri,
                        Async = node.HasAttribute("async"),
                        Defer = node.HasAttribute("defer")
                    });
                }
                else
                {
                    string code = node.GetTextContent();
                    if (string.IsNullOrWhiteSpace(code)) continue;
                    inlineCount++;
                    // Inline scripts can't be async or defer
                    result.Add(new PageScript { Element = node, Inline = code, Name = $"{PageName()} (inline script {inlineCount})" });
                }
            }
            return result;
        }

        private string PageName()
        {
            Uri uri = _options.PageUri;
            if (uri.IsFile) return Path.GetFileName(uri.LocalPath);
            string path = uri.AbsolutePath.TrimEnd('/');
            int slash = path.LastIndexOf('/');
            string last = slash >= 0 ? path.Substring(slash + 1) : path;
            return last.Length > 0 ? last : uri.Host;
        }

        // A web page may load scripts from the web; only a page opened from disk may load scripts from disk.
        private bool MayLoad(Uri uri) =>
            uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps || (uri.IsFile && _options.PageUri.IsFile);

        // Parses off the script thread (it can take a while for big bundles), then runs on it as its element.
        private Task ExecuteAsync(string code, PageScript script, CancellationToken token)
        {
            var clock = Stopwatch.StartNew();
            ParseResult parsed = Parser.Parse(new SourceText(code, script.Name));
            ReportTiming($"Parsed the script ({code.Length / 1024} KB)", clock.Elapsed, script.Name);
            return OnScriptThreadAsync(() =>
            {
                _dom!.CurrentScript = script.Element;
                var run = Stopwatch.StartNew();
                try
                {
                    _engine!.Execute(parsed);
                }
                finally
                {
                    _dom.CurrentScript = null;
                    ReportTiming("Ran the script", run.Elapsed, script.Name);
                }
            }, token);
        }

        // Posts work to the script thread and completes when it has run (errors are reported, not thrown).
        private Task OnScriptThreadAsync(Action work, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationTokenRegistration registration = token.Register(() => done.TrySetCanceled(token));
            Post(() =>
            {
                try
                {
                    if (!token.IsCancellationRequested) work();
                }
                finally
                {
                    registration.Dispose();
                    done.TrySetResult();
                }
            });
            return done.Task;
        }

        private async Task<string?> DownloadScriptAsync(Uri uri, CancellationToken token, string what = "script")
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                cts.CancelAfter(ScriptDownloadBudget);
                var clock = Stopwatch.StartNew();

                if (uri.IsFile)
                {
                    var info = new FileInfo(uri.LocalPath);
                    if (info.Exists && info.Length > MaxScriptBytes) throw new IOException($"the file is larger than {MaxScriptBytes / (1024 * 1024)} MB");
                    return await File.ReadAllTextAsync(uri.LocalPath, cts.Token).ConfigureAwait(false);
                }

                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                request.Headers.Referrer = _options.PageUri.IsFile ? null : _options.PageUri;
                request.Headers.TryAddWithoutValidation("Accept", "*/*");
                using HttpResponseMessage response = await SharedHttp.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    _console.Add(ConsoleEntryKind.Error, $"Failed to load the {what}: the server answered {(int)response.StatusCode} {response.ReasonPhrase}.", uri.AbsoluteUri);
                    return null;
                }
                if (response.Content.Headers.ContentLength > MaxScriptBytes) throw new IOException($"the {what} is larger than {MaxScriptBytes / (1024 * 1024)} MB");
                byte[] body = await response.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
                if (body.Length > MaxScriptBytes) throw new IOException($"the {what} is larger than {MaxScriptBytes / (1024 * 1024)} MB");
                ReportTiming($"Downloaded the {what} ({body.Length / 1024} KB)", clock.Elapsed, uri.AbsoluteUri);
                return DecodeScript(body, response.Content.Headers.ContentType?.CharSet);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception ex)
            {
                string reason = ex is OperationCanceledException ? "it took too long" : ex.Message;
                _console.Add(ConsoleEntryKind.Error, $"Failed to load the {what}: {reason}", uri.AbsoluteUri);
                return null;
            }
        }

        // UTF-8 unless a BOM or the Content-Type charset says otherwise (the HTML spec's default for scripts).
        private static string DecodeScript(byte[] body, string? charset)
        {
            Encoding encoding = Encoding.UTF8;
            if (!string.IsNullOrWhiteSpace(charset))
            {
                try { encoding = Encoding.GetEncoding(charset.Trim('"', ' ')); } catch (ArgumentException) { }
            }
            using var reader = new StreamReader(new MemoryStream(body), encoding, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }

        // ============================================================== live DOM: rendering and user actions

        // After every task: if the DOM changed, send the UI a snapshot now, or once RenderInterval has passed
        private void AfterTask()
        {
            if (_dom == null || _background || _renderScheduled || _uiRendering || !_dom.HasPendingUpdate || IsDisposed) return;
            double wait = _lastRender + RenderInterval - _loop.Now;
            if (wait <= 0)
            {
                SendUpdate();
                return;
            }
            _renderScheduled = true;
            _loop.SetTimer(() =>
            {
                _renderScheduled = false;
                if (!_background) SendUpdate();
            }, wait, repeat: false);
        }

        private void SendUpdate()
        {
            if (_dom == null || _uiRendering || !_dom.HasPendingUpdate) return;
            var clock = Stopwatch.StartNew();
            DomRenderUpdate update = _dom.TakeUpdate();
            ReportTiming("Copied the page for the screen", clock.Elapsed);
            _lastRender = _loop.Now;
            _uiRendering = true;
            if (IsDisposed) return;
            _options.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (IsDisposed) return;
                bool handedOver = false;
                try
                {
                    _options.Render(update);
                    handedOver = true;
                }
                finally
                {
                    // A Render that throws must not stop all later updates
                    if (!handedOver) RenderCompleted();
                }
            }));
        }

        // Thread-safe (UI thread): how long showing one snapshot took, for the activity line
        public void AddDrawTime(TimeSpan elapsed)
        {
            lock (_activityLock)
            {
                _drawCount++;
                _drawMs += elapsed.TotalMilliseconds;
            }
        }

        // Every 10 s on the script thread: when the page kept the computer busy, say how (scripts or drawing).
        // A page that looks idle but uses CPU shows up here.
        private void ReportActivity()
        {
            double busy = _loop.BusyMilliseconds - _lastBusyMs;
            int tasks = _loop.TasksRun - _lastTasks;
            _lastBusyMs = _loop.BusyMilliseconds;
            _lastTasks = _loop.TasksRun;
            int draws;
            double drawMs;
            lock (_activityLock)
            {
                draws = _drawCount;
                drawMs = _drawMs;
                _drawCount = 0;
                _drawMs = 0;
            }
            if (busy < 500 && drawMs < 500) return;
            _console.Add(ConsoleEntryKind.System,
                $"Last 10 s: scripts busy {busy:0} ms ({tasks} tasks, {_loop.PendingTimers} timers waiting), " +
                $"{draws} screen updates taking {drawMs:0} ms" + (_background ? " (background tab)" : ""));
        }

        // Thread-safe. The UI calls this once it has shown (or dropped) the snapshot Render gave it; then the
        // next snapshot can go, after RenderInterval since the last one at the earliest.
        public void RenderCompleted()
        {
            Post(() =>
            {
                _uiRendering = false;
                AfterTask();
            });
        }

        string IPageDomHost.PageUrl => _options.PageUri.AbsoluteUri;

        string IPageDomHost.BaseUrl => string.IsNullOrEmpty(_options.BaseUrl) ? _options.PageUri.AbsoluteUri : _options.BaseUrl;

        void IPageDomHost.Log(string level, string message) => _console.Add(level switch
        {
            "error" => ConsoleEntryKind.Error,
            "warn" => ConsoleEntryKind.Warn,
            "timing" => ConsoleEntryKind.System,
            _ => ConsoleEntryKind.Info
        }, message);

        // Thread-safe. Puts how long a step took in the console when it was slow enough to notice, so a slow
        // page shows where its time goes (downloads, parsing, running scripts, drawing).
        public void ReportTiming(string what, TimeSpan elapsed, string source = "")
        {
            if (elapsed.TotalMilliseconds < SlowStepMs || IsDisposed) return;
            _console.Add(ConsoleEntryKind.System, $"{what}: {elapsed.TotalMilliseconds:0} ms", source);
        }

        void IPageDomHost.SubmitForm(string url, string method, Dictionary<string, string> fields) =>
            OnUiThread(() => _options.SubmitForm(url, method, fields));

        // IDomEventSink (UI thread): the rendered node's live counterpart gets the events on the script thread

        private void OnLiveNode(DomNode rendered, Action<PageDom, DomNode> action)
        {
            DomNode? live = rendered?.ScriptNode;
            if (live == null) return;
            Post(() =>
            {
                if (_dom != null) action(_dom, live);
            });
        }

        void IDomEventSink.Click(DomNode node) => OnLiveNode(node, (dom, live) => dom.UiClick(live));

        void IDomEventSink.Toggle(DomNode node, bool isChecked) => OnLiveNode(node, (dom, live) => dom.UiToggle(live, isChecked));

        void IDomEventSink.Input(DomNode node, string value) => OnLiveNode(node, (dom, live) => dom.UiInput(live, value));

        void IDomEventSink.Change(DomNode node, string value) => OnLiveNode(node, (dom, live) => dom.UiChange(live, value));

        void IDomEventSink.Key(DomNode node, string type, string key, string code, int keyCode, DomKeyModifiers modifiers) =>
            OnLiveNode(node, (dom, live) => dom.UiKey(live, type, key, code, keyCode, modifiers));

        void IDomEventSink.Focus(DomNode node, bool focused) => OnLiveNode(node, (dom, live) => dom.UiFocus(live, focused));

        // ============================================================== IWebHost (XHR, fetch, storage, history)

        Uri IWebHost.PageUri => _options.PageUri;

        IScriptNetwork IWebHost.Network => _options.Network ?? HttpScriptNetwork.Shared;

        StorageArea? IWebHost.LocalStorage => _localStorage;

        StorageArea? IWebHost.SessionStorage => _sessionStorage;

        double IWebHost.ViewportWidth => _viewportWidth;

        double IWebHost.ViewportHeight => _viewportHeight;

        void IWebHost.HistoryChanged(string url, bool replace, int stateId) => OnUiThread(() => _options.HistoryChanged(url, replace, stateId));

        void IWebHost.HistoryGo(int delta) => OnUiThread(() => _options.HistoryGo(delta));

        void IWebHost.Log(string level, string message) => ((IPageDomHost)this).Log(level, message);

        // ============================================================== errors

        // IPageDomHost too: errors from listeners, callbacks and inserted scripts
        public void ReportError(Exception ex)
        {
            switch (ex)
            {
                case JavaScriptException js:
                    _console.Add(ConsoleEntryKind.Error, JsEngine.FormatUncaught(js));
                    break;
                case ScriptSyntaxException syntax:
                    _console.Add(ConsoleEntryKind.Error, "Uncaught " + syntax.Message);
                    break;
                case ExecutionLimitException limit when limit.Kind == LimitKind.Cancelled:
                    break; // the page went away
                case ExecutionLimitException limit when limit.Kind == LimitKind.Timeout:
                    _console.Add(ConsoleEntryKind.Warn, $"A script ran for more than {TaskTimeLimit.TotalSeconds:0} seconds and was stopped.");
                    break;
                case ExecutionLimitException limit:
                    _console.Add(ConsoleEntryKind.Warn, "A script was stopped: " + limit.Message);
                    break;
                default:
                    // A bug in HomeNet's native code; show it rather than lose it
                    _console.Add(ConsoleEntryKind.Error, $"HomeNet error while running a script: {ex.GetType().Name}: {ex.Message}");
                    Debug.WriteLine($"[HomeNet] Script host error: {ex}");
                    break;
            }
        }

        // ============================================================== natives

        private void OnUiThread(Action action)
        {
            if (IsDisposed) return;
            _options.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!IsDisposed) action();
            }));
        }

        // Shows a modal dialog on the UI thread and blocks the script until it closes, like browsers do.
        // The time the dialog is open doesn't count against the script's time limit.
        private MessageBoxResult ShowDialog(JsEngine engine, string message, MessageBoxButton buttons, MessageBoxImage image, MessageBoxResult whenGone)
        {
            if (IsDisposed) return whenGone;
            string text = DialogText(message);
            string caption = DialogCaption();
            return engine.ExcludeFromTimeLimit(() =>
            {
                try
                {
                    return _options.Dispatcher.Invoke(() =>
                    {
                        if (IsDisposed) return whenGone;
                        Window? owner = _options.DialogOwner;
                        // With an owner the dialog is modal to the browser window, as page dialogs should be
                        return owner != null && owner.IsLoaded
                            ? MessageBox.Show(owner, text, caption, buttons, image)
                            : MessageBox.Show(text, caption, buttons, image);
                    }, DispatcherPriority.Normal, _cts.Token);
                }
                catch (OperationCanceledException)
                {
                    return whenGone;
                }
            });
        }

        private string DialogCaption() => _options.PageUri.IsFile ? "This page says" : _options.PageUri.Host + " says";

        private static string DialogText(string message) => message.Length > 4000 ? message.Substring(0, 4000) + "\u2026" : message;

        private static IEnumerable<string> BrowserLanguages()
        {
            // Same order as the Accept-Language header HomeNet sends
            foreach (string part in SharedHttp.AcceptLanguage.Split(','))
            {
                string tag = part.Split(';')[0].Trim();
                if (tag.Length > 0) yield return tag;
            }
        }

        // document.cookie: the cookies scripts may see (not HttpOnly) for this page, from the shared jar.
        private string GetDocumentCookie()
        {
            Uri uri = _options.PageUri;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return string.Empty;
            return string.Join("; ", SharedHttp.Cookies.GetCookies(uri).Cast<Cookie>()
                .Where(c => !c.HttpOnly && !c.Expired)
                .Select(c => c.Name + "=" + c.Value));
        }

        private void SetDocumentCookie(string value)
        {
            Uri uri = _options.PageUri;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return;
            // Scripts can't create HttpOnly cookies
            if (value.IndexOf("httponly", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                value = string.Join(";", value.Split(';').Where(p => !p.Trim().Equals("httponly", StringComparison.OrdinalIgnoreCase)));
            }
            try
            {
                // SetCookies reads commas as cookie separators; a single document.cookie write is one cookie
                SharedHttp.Cookies.SetCookies(uri, value.Replace(",", "%2C"));
            }
            catch (CookieException)
            {
                // Browsers ignore malformed cookie strings too
            }
        }

        private static JsValue Atob(Realm realm, string data)
        {
            string cleaned = new string(data.Where(c => !(c == ' ' || c == '\t' || c == '\n' || c == '\f' || c == '\r')).ToArray());
            if (cleaned.Length % 4 == 0 && cleaned.EndsWith("==")) cleaned = cleaned.Substring(0, cleaned.Length - 2);
            else if (cleaned.Length % 4 == 0 && cleaned.EndsWith("=")) cleaned = cleaned.Substring(0, cleaned.Length - 1);
            if (cleaned.Length % 4 == 1 || cleaned.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '+' || c == '/')))
            {
                throw realm.Throw(ErrorType.Error, "InvalidCharacterError: Failed to execute 'atob': The string to be decoded is not correctly encoded.");
            }
            string padded = cleaned.PadRight(cleaned.Length + (4 - cleaned.Length % 4) % 4, '=');
            byte[] bytes = Convert.FromBase64String(padded);
            var chars = new char[bytes.Length];
            for (int i = 0; i < bytes.Length; i++) chars[i] = (char)bytes[i];
            return new string(chars);
        }

        private static JsValue Btoa(Realm realm, string data)
        {
            var bytes = new byte[data.Length];
            for (int i = 0; i < data.Length; i++)
            {
                if (data[i] > 255) throw realm.Throw(ErrorType.Error, "InvalidCharacterError: Failed to execute 'btoa': The string to be encoded contains characters outside of the Latin1 range.");
                bytes[i] = (byte)data[i];
            }
            return Convert.ToBase64String(bytes);
        }
    }
}
