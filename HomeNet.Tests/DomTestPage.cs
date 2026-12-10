using System.Globalization;
using HomeNet.Parsing;
using HomeNet.Scripting;
using HomeNet.Scripting.Dom;
using HomeScript.Runtime;
using HomeScript.Runtime.Hosting;

namespace HomeNet.Tests
{
    // A page with HomeNet's live DOM and browser preludes, without WPF: what PageScriptHost sets up, minus the
    // network and the UI. Timers use virtual time, so tests run instantly and in a fixed order.
    public sealed class DomTestPage : IPageDomHost
    {
        public const string Url = "https://example.test/app/index.html";

        private readonly EventLoop _loop = new EventLoop { VirtualTime = true };

        public JsEngine Engine { get; }
        public PageDom Dom { get; }
        public List<string> Console { get; } = new List<string>();
        public List<string> Errors { get; } = new List<string>();
        public List<string> Navigations { get; } = new List<string>();
        public List<(string Url, string Method, Dictionary<string, string>? Fields)> Submissions { get; } = new();
        public Dictionary<string, string> ScriptFiles { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

        public DomTestPage(string html = "<!DOCTYPE html><html><head><title>Test</title></head><body></body></html>")
        {
            Engine = new JsEngine(new ExecutionLimits { Timeout = TimeSpan.FromSeconds(20) });
            Engine.ConsoleOutput = (level, text) => Console.Add(text);
            _loop.OnError = ex => Errors.Add(Describe(ex));
            _loop.InstallTimerGlobals(Engine);
            Dom = new PageDom(Engine, HtmlTreeBuilder.Parse(html), this);
            InstallPreludes();
        }

        string IPageDomHost.PageUrl => Url;
        string IPageDomHost.BaseUrl => Url;

        void IPageDomHost.LoadScript(DomNode element, string src, Action<bool> completed)
        {
            string url = Dom.ResolveUrl(src);
            _loop.Post(() =>
            {
                if (!ScriptFiles.TryGetValue(url, out string? code))
                {
                    completed(false);
                    return;
                }
                Dom.RunScriptElement(element, code, url);
                completed(true);
            });
        }

        public void ReportError(Exception error) => Errors.Add(Describe(error));

        void IPageDomHost.Log(string level, string message) => Console.Add(level + ": " + message);

        void IPageDomHost.SubmitForm(string url, string method, Dictionary<string, string> fields) => Submissions.Add((url, method, fields));

        private static string Describe(Exception ex) => ex is JavaScriptException js ? JsEngine.FormatUncaught(js) : ex.Message;

        // Runs code as a task, then everything it queued (timers, microtasks), like the page's event loop would
        public JsValue Run(string code)
        {
            JsValue result = JsValue.Undefined;
            _loop.Post(() => result = Engine.Evaluate(code, "test.js"));
            _loop.RunUntilIdle(maxTasks: 100_000);
            return result;
        }

        public string Eval(string expression) => Engine.ToDisplayString(Run(expression));

        // Runs the page's own <script> elements in document order (inline only), then DOMContentLoaded and load
        public void RunPageScripts()
        {
            foreach (DomNode script in Dom.Document.Descendants().Where(n => n.IsElement && n.TagName == "script").ToList())
            {
                if (!PageDom.IsClassicScriptType(script.GetAttribute("type")) || script.HasAttribute("src")) continue;
                DomNode element = script;
                _loop.Post(() => Dom.RunScriptElement(element, element.GetTextContent(), "page script"));
            }
            _loop.Post(() =>
            {
                Dom.Loading = false;
                Engine.Call(Engine.GetGlobal("__setReadyState"), JsValue.Undefined, "interactive");
                Engine.Call(Engine.GetGlobal("__fireEvent"), JsValue.Undefined, "document", "DOMContentLoaded");
                Engine.Call(Engine.GetGlobal("__setReadyState"), JsValue.Undefined, "complete");
                Engine.Call(Engine.GetGlobal("__fireEvent"), JsValue.Undefined, "window", "load");
            });
            _loop.RunUntilIdle(maxTasks: 100_000);
        }

        // A user action from the UI (posted like PageScriptHost does), then everything it triggered
        public void User(Action<PageDom> action)
        {
            _loop.Post(() => action(Dom));
            _loop.RunUntilIdle(maxTasks: 100_000);
        }

        public DomNode Find(string selector) => Dom.QuerySelector(Dom.Document, selector) ?? throw new InvalidOperationException("No element matches " + selector);

        public void AssertNoErrors()
        {
            Assert.True(Errors.Count == 0, "Script errors:\n" + string.Join("\n", Errors));
        }

        private void InstallPreludes()
        {
            Realm realm = Engine.Realm;
            JsObject native = Engine.CreateObject();
            JsObject page = Engine.CreateObject();
            page.Set("url", Url);
            page.Set("title", "Test");
            page.Set("referrer", string.Empty);
            page.Set("userAgent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) HomeNet/0.5");
            page.Set("languages", Engine.CreateArray(new JsValue[] { "en-US", "en" }));
            page.Set("processors", 4);
            page.Set("viewportWidth", 1280);
            page.Set("viewportHeight", 800);
            page.Set("screenWidth", 1920);
            page.Set("screenHeight", 1080);
            native.Set("page", page);

            void Fn(string name, int length, NativeCall body) => native.Set(name, Engine.CreateFunction(name, body, length));
            string Str(JsValue[] a, int i) => i < a.Length && !a[i].IsUndefined ? TypeConverter.ToString(realm, a[i]) : string.Empty;

            Fn("now", 0, (t, a) => _loop.Now);
            Fn("parseUrl", 2, (t, a) => ParseUrl(Str(a, 0), a.Length > 1 && a[1].IsString ? a[1].AsString : null));
            Fn("withUrlPart", 3, (t, a) => Str(a, 0));
            Fn("navigate", 2, (t, a) => { Navigations.Add(Str(a, 0)); return JsValue.Undefined; });
            Fn("openWindow", 1, (t, a) => { Navigations.Add("open:" + Str(a, 0)); return JsValue.Undefined; });
            Fn("consoleClear", 0, (t, a) => JsValue.Undefined);
            Fn("reportError", 1, (t, a) => { ReportError(new JavaScriptException(a.Length > 0 ? a[0] : JsValue.Undefined)); return JsValue.Undefined; });
            Fn("alert", 1, (t, a) => { Console.Add("alert: " + Str(a, 0)); return JsValue.Undefined; });
            Fn("confirm", 1, (t, a) => true);
            Fn("prompt", 2, (t, a) => JsValue.Null);
            Fn("getCookie", 0, (t, a) => string.Empty);
            Fn("setCookie", 1, (t, a) => JsValue.Undefined);
            Fn("atob", 1, (t, a) => Str(a, 0));
            Fn("btoa", 1, (t, a) => Str(a, 0));
            native.Set("dom", Dom.CreateNativeApi());

            Engine.SetGlobal("__homenet", native);
            try
            {
                Engine.Evaluate(BrowserPrelude.Source, BrowserPrelude.FileName);
                Engine.Evaluate(DomPrelude.Source, DomPrelude.FileName);
            }
            finally
            {
                Engine.Global.Delete("__homenet");
            }
        }

        private JsValue ParseUrl(string url, string? baseUrl)
        {
            Uri? uri;
            if (baseUrl != null && Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? baseUri))
            {
                if (!Uri.TryCreate(baseUri, url, out uri)) return JsValue.Null;
            }
            else if (!Uri.TryCreate(url, UriKind.Absolute, out uri))
            {
                return JsValue.Null;
            }
            JsObject result = Engine.CreateObject();
            string host = uri.IsDefaultPort ? uri.IdnHost : uri.IdnHost + ":" + uri.Port.ToString(CultureInfo.InvariantCulture);
            result.Set("href", uri.AbsoluteUri);
            result.Set("protocol", uri.Scheme + ":");
            result.Set("host", host);
            result.Set("hostname", uri.IdnHost);
            result.Set("port", uri.IsDefaultPort ? string.Empty : uri.Port.ToString(CultureInfo.InvariantCulture));
            result.Set("pathname", uri.AbsolutePath);
            result.Set("search", uri.Query.Length > 1 ? uri.Query : string.Empty);
            result.Set("hash", uri.Fragment.Length > 1 ? uri.Fragment : string.Empty);
            result.Set("origin", uri.Scheme + "://" + host);
            result.Set("username", string.Empty);
            result.Set("password", string.Empty);
            return result;
        }
    }
}
