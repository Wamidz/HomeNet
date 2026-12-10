using System.Text;
using HomeNet.Scripting.Web;

namespace HomeNet.Tests
{
    // Milestone 6: what page scripts use to talk to servers and remember things (fetch, XMLHttpRequest, storage),
    // plus URL, Blob, FormData, crypto, history and matchMedia.
    public class WebApiTests
    {
        private static ScriptHttpResponse Json(ScriptHttpRequest request, string json, int status = 200, params (string, string)[] headers)
        {
            var list = new List<KeyValuePair<string, string>> { new("content-type", "application/json; charset=utf-8") };
            list.AddRange(headers.Select(h => new KeyValuePair<string, string>(h.Item1, h.Item2)));
            return new ScriptHttpResponse
            {
                Status = status,
                StatusText = status == 200 ? "OK" : "Not Found",
                Url = request.Url,
                Headers = list,
                Body = Encoding.UTF8.GetBytes(json)
            };
        }

        private static string Header(ScriptHttpRequest request, string name) =>
            request.Headers.FirstOrDefault(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value ?? "";

        [Fact]
        public void URL_and_URLSearchParams_parse_resolve_and_serialize()
        {
            var page = new DomTestPage();
            Assert.Equal("https://example.test/Users/AuthenticateByName?x=1|/Users/AuthenticateByName|?x=1|example.test|https://example.test",
                page.Eval("var u = new URL('../Users/AuthenticateByName?x=1', location.href); u.href + '|' + u.pathname + '|' + u.search + '|' + u.host + '|' + u.origin"));
            Assert.Equal("https://example.test/a?x=1&q=a+b%26c&n=%C3%A6|a b&c",
                page.Eval("var v = new URL('https://example.test/a?x=1'); v.searchParams.append('q', 'a b&c'); v.searchParams.set('n', 'æ'); v.href + '|' + v.searchParams.get('q')"));
            Assert.Equal("a=1&b=2&b=3|2|true|a,b,b", page.Eval(@"
                var p = new URLSearchParams('?a=1&b=2'); p.append('b', '3');
                var keys = []; for (var k of p.keys()) keys.push(k);
                p.toString() + '|' + p.get('b') + '|' + p.has('a') + '|' + keys.join()"));
            Assert.Equal("x=1&y=two", page.Eval("new URLSearchParams({ x: 1, y: 'two' }).toString()"));
            Assert.Equal("TypeError", page.Eval("try { new URL('not a url'); 'no' } catch (e) { e.name }"));
            Assert.Equal("true false", page.Eval("URL.canParse('/x', 'https://a.b') + ' ' + URL.canParse('/x')"));
            Assert.Equal("https://example.test/app/index.html#top", page.Eval("var w = new URL(location.href); w.hash = 'top'; w.href"));
            page.AssertNoErrors();
        }

        [Fact]
        public void TextEncoder_Blob_and_FileReader_handle_bytes()
        {
            var page = new DomTestPage();
            Assert.Equal("3,195,166|æ|2", page.Eval("var b = new TextEncoder().encode('aæ'); b.length + ',' + b[1] + ',' + b[2] + '|' + new TextDecoder().decode(b.subarray(1)) + '|' + new TextDecoder().decode(new Uint8Array([0xEF, 0xBB, 0xBF, 0x68, 0x69])).length"));
            page.Run(@"
                var out = [];
                var blob = new Blob(['hello ', new Uint8Array([119, 111]), new Blob(['rld'])], { type: 'Text/Plain' });
                out.push(blob.size, blob.type);
                blob.slice(6).text().then(function (t) { out.push(t); });
                var reader = new FileReader();
                reader.onload = function () { out.push(reader.result); };
                reader.readAsDataURL(new Blob(['hi'], { type: 'text/plain' }));
                var file = new File(['x'], 'a.txt', { type: 'text/plain' });
                out.push(file.name, file instanceof Blob);");
            Assert.Equal("11,text/plain,a.txt,true,world,data:text/plain;base64,aGk=", page.Eval("out.join()"));
            page.AssertNoErrors();
        }

        [Fact]
        public void Fetch_gets_json_and_sends_headers_and_bodies()
        {
            var page = new DomTestPage();
            page.Server = request => request.Url.AbsolutePath switch
            {
                "/System/Info/Public" => Json(request, "{\"ServerName\":\"Home\",\"Version\":\"10.10\"}", headers: ("x-powered", "test")),
                "/Users/AuthenticateByName" => Json(request, "{\"AccessToken\":\"abc\",\"echo\":" + Encoding.UTF8.GetString(request.Body!) + "}"),
                _ => Json(request, "{}", 404)
            };
            page.Run(@"
                var log = [];
                fetch('/System/Info/Public').then(function (r) {
                    log.push(r.status, r.ok, r.headers.get('Content-Type'), r.headers.get('x-powered'), r.url);
                    return r.json();
                }).then(function (info) { log.push(info.ServerName + ' ' + info.Version); });
                fetch(new Request('/Users/AuthenticateByName', {
                    method: 'post',
                    headers: { 'Content-Type': 'application/json', 'X-Emby-Authorization': 'MediaBrowser Client=""HomeNet""', 'Cookie': 'evil=1' },
                    body: JSON.stringify({ Username: 'anna', Pw: 'pw' })
                })).then(function (r) { return r.json(); }).then(function (j) { log.push(j.AccessToken, j.echo.Username); });
                fetch('/missing').then(function (r) { log.push(r.status, r.ok); });");
            Assert.Equal("200,true,application/json; charset=utf-8,test,https://example.test/System/Info/Public,Home 10.10,abc,anna,404,false", page.Eval("log.join()"));

            ScriptHttpRequest post = page.Requests[1];
            Assert.Equal("POST", post.Method);
            Assert.Equal("application/json", Header(post, "content-type"));
            Assert.Equal("MediaBrowser Client=\"HomeNet\"", Header(post, "x-emby-authorization"));
            Assert.Equal("", Header(post, "cookie"));
            Assert.Equal("same-origin", post.Credentials);
            page.AssertNoErrors();
        }

        [Fact]
        public void Fetch_failures_and_aborts_reject()
        {
            var page = new DomTestPage();
            page.Run(@"
                var log = [];
                fetch('https://down.test/').catch(function (e) { log.push(e.name + ': ' + e.message); });
                var controller = new AbortController();
                controller.abort();
                fetch('/x', { signal: controller.signal }).catch(function (e) { log.push(e.name); });
                try { new Request('/x', { method: 'GET', body: 'no' }); } catch (e) { log.push(e.name); }");
            Assert.Equal("AbortError,TypeError,TypeError: Failed to fetch", page.Eval("log.sort().join()"));
            Assert.Contains(page.Console, line => line.Contains("no server"));
        }

        [Fact]
        public void Fetch_reads_blob_urls_and_data_urls()
        {
            var page = new DomTestPage();
            page.Run(@"
                var log = [];
                var url = URL.createObjectURL(new Blob(['{""a"":1}'], { type: 'application/json' }));
                log.push(url.indexOf('blob:https://example.test/') === 0);
                fetch(url).then(function (r) { return r.json(); }).then(function (j) { log.push(j.a); });
                fetch('data:text/plain;base64,SGk=').then(function (r) { return r.text(); }).then(function (t) { log.push(t); });");
            Assert.Equal("true,1,Hi", page.Eval("log.join()"));
            page.AssertNoErrors();
        }

        [Fact]
        public void XMLHttpRequest_goes_through_its_states_and_events()
        {
            var page = new DomTestPage();
            page.Server = request => Json(request, "{\"ok\":true}", headers: ("x-b", "2"));
            page.Run(@"
                var log = [];
                var xhr = new XMLHttpRequest();
                xhr.onreadystatechange = function () { log.push('rs' + xhr.readyState); };
                xhr.addEventListener('loadstart', function () { log.push('loadstart'); });
                xhr.onload = function () { log.push('load:' + xhr.status + ':' + xhr.response.ok + ':' + xhr.getResponseHeader('X-B')); };
                xhr.addEventListener('loadend', function () { log.push('loadend'); });
                xhr.open('GET', 'config.json');
                xhr.responseType = 'json';
                xhr.setRequestHeader('Accept', 'application/json');
                xhr.send();
                log.push('sent');");
            Assert.Equal("rs1,loadstart,sent,rs2,rs3,rs4,load:200:true:2,loadend", page.Eval("log.join()"));
            Assert.Equal("https://example.test/app/config.json", page.Requests[0].Url.AbsoluteUri);
            Assert.Equal("content-type: application/json; charset=utf-8\r\nx-b: 2\r\n", page.Eval("xhr.getAllResponseHeaders()"));

            page.Server = null;
            page.Run(@"
                var failed = [];
                var x2 = new XMLHttpRequest();
                x2.open('POST', '/api');
                x2.onreadystatechange = function () { failed.push('rs' + x2.readyState); };
                x2.onerror = function () { failed.push('error', x2.status); };
                x2.send('body');");
            Assert.Equal("rs4,error,0", page.Eval("failed.join()"));
        }

        [Fact]
        public void Synchronous_XMLHttpRequest_and_text_responses()
        {
            var page = new DomTestPage();
            page.Server = request => new ScriptHttpResponse
            {
                Status = 200, StatusText = "OK", Url = request.Url,
                Headers = new() { new("content-type", "text/plain; charset=utf-8") },
                Body = Encoding.UTF8.GetBytes("blåbær")
            };
            Assert.Equal("4 blåbær 6", page.Eval("var s = new XMLHttpRequest(); s.open('GET', '/t', false); s.send(); s.readyState + ' ' + s.responseText + ' ' + s.responseText.length"));
            page.Run(@"
                var n = 0; var b = new XMLHttpRequest(); b.open('GET', '/t'); b.responseType = 'arraybuffer';
                b.onload = function () { n = b.response.byteLength; }; b.send();");
            Assert.Equal("8", page.Eval("n"));
        }

        [Fact]
        public void FormData_posts_as_multipart()
        {
            var page = new DomTestPage("<body><form id=f><input name=user value=anna><input type=checkbox name=keep checked><input type=checkbox name=no><select name=lang><option>en<option selected>nb</select></form></body>");
            page.Server = request => Json(request, "{}");
            Assert.Equal("user=anna,keep=on,lang=nb,extra=1", page.Eval(@"
                var fd = new FormData(document.getElementById('f'));
                fd.append('extra', 1);
                fd.append('file', new Blob(['data'], { type: 'text/plain' }), 'note.txt');
                var pairs = [];
                fd.forEach(function (v, k) { if (typeof v === 'string') pairs.push(k + '=' + v); });
                fetch('/upload', { method: 'POST', body: fd });
                pairs.join()"));
            ScriptHttpRequest upload = page.Requests.Single();
            string type = Header(upload, "content-type");
            Assert.StartsWith("multipart/form-data; boundary=", type);
            string body = Encoding.UTF8.GetString(upload.Body!);
            string boundary = type.Substring(type.IndexOf('=') + 1);
            Assert.Contains("--" + boundary + "\r\nContent-Disposition: form-data; name=\"user\"\r\n\r\nanna\r\n", body);
            Assert.Contains("Content-Disposition: form-data; name=\"file\"; filename=\"note.txt\"\r\nContent-Type: text/plain\r\n\r\ndata\r\n", body);
            Assert.EndsWith("--" + boundary + "--\r\n", body);
        }

        [Fact]
        public void LocalStorage_keeps_strings_and_tells_other_pages()
        {
            var shared = new StorageArea("https://example.test");
            var first = new DomTestPage(localStorage: shared);
            var second = new DomTestPage(localStorage: shared);
            second.Run("var events = []; addEventListener('storage', function (e) { events.push(e.key + '=' + e.newValue + ' was ' + e.oldValue + ' ' + (e.storageArea === localStorage)); });");

            Assert.Equal("{\"a\":1}|2|true|null|3", first.Eval(@"
                localStorage.setItem('jellyfin_credentials', JSON.stringify({ a: 1 }));
                localStorage.count = 2;
                localStorage['flag'] = true;
                localStorage.getItem('jellyfin_credentials') + '|' + localStorage.count + '|' + localStorage.flag + '|' + localStorage.getItem('nothing') + '|' + localStorage.length"));
            Assert.Equal("jellyfin_credentials,count,flag|count", first.Eval("var ks = Object.keys(localStorage).join(); delete localStorage.flag; localStorage.removeItem('jellyfin_credentials'); ks + '|' + Object.keys(localStorage).join()"));
            Assert.Equal("function 1", first.Eval("localStorage.setItem('getItem', 'x'); typeof localStorage.getItem + ' ' + (localStorage.key(1) === 'getItem' ? 1 : 0)"));

            second.Run("");
            Assert.Equal("jellyfin_credentials={\"a\":1} was null true|count=2 was null true|flag=true was null true|flag=null was true true|jellyfin_credentials=null was {\"a\":1} true|getItem=x was null true",
                second.Eval("events.join('|')"));
            Assert.Equal("2", second.Eval("localStorage.length"));
            Assert.Equal("", first.Eval("var mine = []; addEventListener('storage', function () { mine.push(1); }); localStorage.setItem('z', '1'); mine.join()"));

            Assert.Equal("QuotaExceededError", first.Eval("try { localStorage.setItem('big', new Array(6 * 1024 * 1024).join('x')); 'no' } catch (e) { e.name }"));
            Assert.Equal("s 0", first.Eval("sessionStorage.setItem('s', '1'); sessionStorage.key(0) + ' ' + (sessionStorage === localStorage ? 1 : 0)"));
            first.AssertNoErrors();
            second.AssertNoErrors();
        }

        [Fact]
        public void Crypto_gives_random_values_and_uuids()
        {
            var page = new DomTestPage();
            Assert.Equal("16 true true", page.Eval(@"
                var a = crypto.getRandomValues(new Uint8Array(16));
                var id = crypto.randomUUID();
                a.length + ' ' + /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/.test(id) + ' ' + (crypto.randomUUID() !== id)"));
            Assert.Equal("TypeMismatchError", page.Eval("try { crypto.getRandomValues(new Float32Array(2)); 'no' } catch (e) { e.name }"));
        }

        [Fact]
        public void History_pushState_changes_the_address_and_popstate_comes_back()
        {
            var page = new DomTestPage();
            Assert.Equal("https://example.test/app/home|/app/home|{\"page\":1}", page.Eval(@"
                var pops = [];
                addEventListener('popstate', function (e) { pops.push(JSON.stringify(e.state) + ' ' + location.pathname + location.hash); });
                addEventListener('hashchange', function (e) { pops.push('hash ' + e.newURL); });
                history.pushState({ page: 1 }, '', 'home');
                location.href + '|' + location.pathname + '|' + JSON.stringify(history.state)"));
            Assert.Equal(("https://example.test/app/home", false, 1), page.HistoryChanges[0]);

            page.Run("history.replaceState({ page: 2 }, '', '/app/details?id=5');");
            Assert.Equal(("https://example.test/app/details?id=5", true, 2), page.HistoryChanges[1]);
            Assert.Equal("SecurityError", page.Eval("try { history.pushState(null, '', 'https://other.test/'); 'no' } catch (e) { e.name }"));

            page.Run("location.hash = '#/tv';");
            Assert.Equal(("https://example.test/app/details?id=5#/tv", false, 3), page.HistoryChanges[2]);

            page.PopState("https://example.test/app/details?id=5", 2);
            page.PopState("https://example.test/app/index.html", 0);
            Assert.Equal("hash https://example.test/app/details?id=5#/tv|{\"page\":2} /app/details|hash https://example.test/app/details?id=5|null /app/index.html", page.Eval("pops.join('|')"));
            Assert.Equal("/app/index.html", page.Eval("location.pathname"));

            page.Run("history.back(); history.go(2);");
            Assert.Equal(new[] { -1, 2 }, page.HistoryGoes);
            page.AssertNoErrors();
        }

        [Fact]
        public void MatchMedia_follows_the_viewport_and_reports_changes()
        {
            var page = new DomTestPage();
            Assert.Equal("true false true true false", page.Eval(@"
                var wide = matchMedia('(min-width: 1000px)');
                var changes = [];
                wide.addEventListener('change', function (e) { changes.push(e.matches + ' ' + e.media); });
                var resized = 0; addEventListener('resize', function () { resized++; });
                [wide.matches, matchMedia('(max-width: 600px)').matches, matchMedia('(prefers-color-scheme: light)').matches,
                 matchMedia('screen and (hover: hover) and (min-width: 800px)').matches, matchMedia('(prefers-color-scheme: dark)').matches].join(' ')"));
            page.Resize(500, 900);
            Assert.Equal("false (min-width: 1000px)|1|500|true", page.Eval("changes.join() + '|' + resized + '|' + innerWidth + '|' + matchMedia('(orientation: portrait)').matches"));
            page.AssertNoErrors();
        }

        [Fact]
        public void WebSockets_fail_politely_and_observers_report_elements()
        {
            var page = new DomTestPage("<body><img id=i></body>");
            page.Run(@"
                var log = [];
                var ws = new WebSocket('wss://example.test/socket');
                ws.onerror = function () { log.push('error'); };
                ws.onclose = function (e) { log.push('close ' + e.code + ' ' + ws.readyState); };
                new IntersectionObserver(function (entries) { log.push('visible ' + entries[0].isIntersecting + ' ' + entries[0].target.id); }).observe(document.getElementById('i'));
                new ResizeObserver(function (entries) { log.push('size ' + entries.length); }).observe(document.body);");
            Assert.Equal("error,close 1006 3,visible true i,size 1", page.Eval("log.join()"));
            Assert.Contains(page.Console, line => line.Contains("WebSockets aren't supported"));
        }

        [Fact]
        public void MessageChannel_delivers_messages_between_ports_as_tasks()
        {
            var page = new DomTestPage();
            page.Run(@"
                var out = [];
                var ch = new MessageChannel();
                ch.port1.onmessage = function (e) { out.push('1:' + e.data); };
                ch.port2.addEventListener('message', function (e) { out.push('2:' + e.data); });
                ch.port2.postMessage('a');
                ch.port1.postMessage('b');      // port2 isn't started yet, so this waits
                out.push('sync');
                setTimeout(function () { out.push('start'); ch.port2.start(); }, 5);");
            Assert.Equal("sync,1:a,start,2:b", page.Eval("out.join()"));
            Assert.Equal("true|true", page.Eval("(ch.port1 instanceof MessagePort) + '|' + (typeof MessageChannel === 'function')"));
        }

        [Fact]
        public void Webpack_style_chunk_loading_resolves_through_script_onload()
        {
            // How Jellyfin (webpack 5) loads code split chunks: a <script data-webpack> whose onload settles a promise
            var page = new DomTestPage();
            page.ScriptFiles["https://example.test/chunk-1.js"] = "(self.webpackChunk = self.webpackChunk || []).push([[1], { m: 1 }]);";
            page.Run(@"
                var log = [];
                self.webpackChunk = [];
                self.webpackChunk.push = function (c) { log.push('chunk ' + c[0][0]); };
                function load(url) {
                    return new Promise(function (resolve, reject) {
                        var found = null, scripts = document.getElementsByTagName('script');
                        for (var i = 0; i < scripts.length; i++) if (scripts[i].getAttribute('src') == url) found = scripts[i];
                        if (found) { reject(new Error('stale script reused')); return; }
                        var s = document.createElement('script');
                        s.charset = 'utf-8'; s.timeout = 120;
                        s.setAttribute('data-webpack', 'app:chunk-1');
                        s.src = url;
                        var done = function (e) { s.onerror = s.onload = null; s.parentNode && s.parentNode.removeChild(s); e.type === 'load' ? resolve() : reject(new Error(e.type)); };
                        s.onload = done; s.onerror = done;
                        document.head.appendChild(s);
                    });
                }
                load('https://example.test/chunk-1.js').then(function () {
                    log.push('loaded ' + document.querySelectorAll('script[data-webpack]').length);
                    return load('https://example.test/missing.js');
                }).catch(function (e) { log.push('failed ' + e.message); });");
            Assert.Equal("chunk 1,loaded 0,failed error", page.Eval("log.join()"));
        }

        [Fact]
        public void Worker_constructs_but_never_runs()
        {
            // Jellyfin's image loader creates a worker when its module loads; that must not throw
            var page = new DomTestPage();
            Assert.Equal("true|0", page.Eval(@"
                var got = 0, w = new Worker('blurhash.worker.js');
                w.addEventListener('message', function () { got++; });
                w.postMessage({ hash: 'x' }); w.terminate();
                (w instanceof EventTarget) + '|' + got"));
            Assert.Contains(page.Console, line => line.Contains("Web Workers aren't supported"));
        }
    }
}
