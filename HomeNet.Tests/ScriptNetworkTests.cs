using System.Net;
using System.Text;
using HomeNet.Scripting.Web;

namespace HomeNet.Tests
{
    // HttpScriptNetwork with a stand-in server: the same-origin and CORS rules that keep a page from using your
    // logged-in sessions on other sites.
    public class ScriptNetworkTests
    {
        private sealed class FakeServer : HttpMessageHandler
        {
            public readonly List<HttpRequestMessage> Requests = new();
            public Func<HttpRequestMessage, HttpResponseMessage> Respond = r => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Requests.Add(request);
                HttpResponseMessage response = Respond(request);
                response.RequestMessage ??= request;
                return Task.FromResult(response);
            }
        }

        private static readonly Uri Page = new Uri("https://media.example/web/index.html");

        private static (HttpScriptNetwork Network, FakeServer WithCookies, FakeServer WithoutCookies) Create()
        {
            var withCookies = new FakeServer();
            var withoutCookies = new FakeServer();
            return (new HttpScriptNetwork(withCookies, withoutCookies), withCookies, withoutCookies);
        }

        private static ScriptHttpRequest Request(string url, string method = "GET", string credentials = "same-origin", params (string, string)[] headers) => new ScriptHttpRequest
        {
            Method = method,
            Url = new Uri(url),
            PageUri = Page,
            Credentials = credentials,
            Headers = headers.Select(h => new KeyValuePair<string, string>(h.Item1, h.Item2)).ToList(),
            Body = method == "GET" ? null : Encoding.UTF8.GetBytes("{}")
        };

        private static string? Header(HttpRequestMessage message, string name) =>
            message.Headers.TryGetValues(name, out var values) ? string.Join(",", values)
            : message.Content != null && message.Content.Headers.TryGetValues(name, out var content) ? string.Join(",", content) : null;

        [Fact]
        public async Task Same_origin_requests_send_cookies_and_keep_their_headers()
        {
            var (network, withCookies, withoutCookies) = Create();
            withCookies.Respond = r =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"a\":1}", Encoding.UTF8, "application/json") };
                response.Headers.Add("X-Custom", "yes");
                response.Headers.Add("Set-Cookie", "session=1");
                return response;
            };
            ScriptHttpResponse result = await network.SendAsync(Request("https://media.example/Users/AuthenticateByName", "POST",
                headers: new[] { ("Content-Type", "application/json"), ("X-Emby-Authorization", "MediaBrowser Token=\"t\""), ("Host", "evil"), ("Cookie", "x=1") }), CancellationToken.None);

            HttpRequestMessage sent = Assert.Single(withCookies.Requests);
            Assert.Empty(withoutCookies.Requests);
            Assert.Equal(HttpMethod.Post, sent.Method);
            Assert.Equal("MediaBrowser Token=\"t\"", Header(sent, "X-Emby-Authorization"));
            Assert.Equal("application/json", Header(sent, "Content-Type"));
            Assert.Equal("https://media.example", Header(sent, "Origin"));
            Assert.Null(Header(sent, "Cookie"));
            Assert.NotEqual("evil", sent.Headers.Host);
            Assert.Equal(200, result.Status);
            Assert.Equal("basic", result.Type);
            Assert.Contains(result.Headers, h => h.Key == "x-custom" && h.Value == "yes");
            Assert.DoesNotContain(result.Headers, h => h.Key == "set-cookie");
            Assert.Equal("{\"a\":1}", Encoding.UTF8.GetString(result.Body));
        }

        [Fact]
        public async Task Other_origins_must_allow_the_page()
        {
            var (network, withCookies, withoutCookies) = Create();
            var error = await Assert.ThrowsAsync<ScriptNetworkException>(() => network.SendAsync(Request("https://bank.example/account"), CancellationToken.None));
            Assert.Equal(ScriptNetworkErrorKind.Cors, error.Kind);
            Assert.Contains("No 'Access-Control-Allow-Origin' header", error.Message);
            Assert.Empty(withCookies.Requests);   // no cookies for another site by default

            withoutCookies.Respond = r =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("public") };
                response.Headers.Add("Access-Control-Allow-Origin", "*");
                response.Headers.Add("X-Hidden", "1");
                return response;
            };
            ScriptHttpResponse open = await network.SendAsync(Request("https://cdn.example/data"), CancellationToken.None);
            Assert.Equal("cors", open.Type);
            Assert.Equal("public", Encoding.UTF8.GetString(open.Body));
            Assert.DoesNotContain(open.Headers, h => h.Key == "x-hidden");
            Assert.Contains(open.Headers, h => h.Key == "content-type");
        }

        [Fact]
        public async Task Non_simple_requests_are_preflighted()
        {
            var (network, withCookies, withoutCookies) = Create();
            withoutCookies.Respond = r =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.NoContent) { Content = new StringContent("") };
                response.Headers.Add("Access-Control-Allow-Origin", "https://media.example");
                if (r.Method == HttpMethod.Options)
                {
                    response.Headers.Add("Access-Control-Allow-Methods", "GET, DELETE");
                    response.Headers.Add("Access-Control-Allow-Headers", "x-token");
                }
                return response;
            };

            await network.SendAsync(Request("https://api.example/items/1", "DELETE", headers: ("X-Token", "1")), CancellationToken.None);
            Assert.Equal(2, withoutCookies.Requests.Count);
            HttpRequestMessage preflight = withoutCookies.Requests[0];
            Assert.Equal(HttpMethod.Options, preflight.Method);
            Assert.Equal("DELETE", Header(preflight, "Access-Control-Request-Method"));
            Assert.Equal("x-token", Header(preflight, "Access-Control-Request-Headers"));
            Assert.Equal(HttpMethod.Delete, withoutCookies.Requests[1].Method);

            withoutCookies.Requests.Clear();
            var refused = await Assert.ThrowsAsync<ScriptNetworkException>(() => network.SendAsync(Request("https://api.example/items/1", "PUT"), CancellationToken.None));
            Assert.Contains("Method PUT is not allowed", refused.Message);
            Assert.Single(withoutCookies.Requests);   // only the preflight went out
        }

        [Fact]
        public async Task Credentials_include_needs_the_servers_consent()
        {
            var (network, withCookies, withoutCookies) = Create();
            withCookies.Respond = r =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("me") };
                response.Headers.Add("Access-Control-Allow-Origin", "*");
                return response;
            };
            var error = await Assert.ThrowsAsync<ScriptNetworkException>(() => network.SendAsync(Request("https://api.example/me", credentials: "include"), CancellationToken.None));
            Assert.Contains("must not be '*'", error.Message);
            Assert.Single(withCookies.Requests);

            withCookies.Respond = r =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("me") };
                response.Headers.Add("Access-Control-Allow-Origin", "https://media.example");
                response.Headers.Add("Access-Control-Allow-Credentials", "true");
                return response;
            };
            ScriptHttpResponse ok = await network.SendAsync(Request("https://api.example/me", credentials: "include"), CancellationToken.None);
            Assert.Equal("me", Encoding.UTF8.GetString(ok.Body));

            // Same origin with credentials "omit" goes out without cookies
            await network.SendAsync(Request("https://media.example/x", credentials: "omit"), CancellationToken.None);
            Assert.Single(withoutCookies.Requests);
        }

        [Fact]
        public void LocalStorage_is_saved_to_disk_per_site()
        {
            string folder = Path.Combine(Path.GetTempPath(), "homenet-storage-" + Guid.NewGuid().ToString("N"));
            try
            {
                StorageStore.Directory = folder;
                StorageArea area = StorageStore.Local("https://persist.example:8920");
                Assert.Same(area, StorageStore.Local("https://persist.example:8920"));
                area.SetItem("jellyfin_credentials", "{\"Servers\":[]}");
                StorageStore.Flush();
                string json = File.ReadAllText(Path.Combine(folder, "https___persist.example_8920.json"));
                Assert.Contains("\"origin\":\"https://persist.example:8920\"", json);
                Assert.Contains("jellyfin_credentials", json);

                // Clear site data: open sites are emptied and saved files of other sites are deleted too
                File.WriteAllText(Path.Combine(folder, "https___other.example.json"), "{\"origin\":\"https://other.example\",\"items\":[[\"a\",\"1\"]]}");
                Assert.Equal(2, StorageStore.ClearAll());
                Assert.Equal(0, area.Count);
                Assert.Empty(Directory.GetFiles(folder));
                Assert.Equal(0, StorageStore.Local("https://other.example").Count);
            }
            finally
            {
                if (Directory.Exists(folder)) Directory.Delete(folder, true);
            }
        }

        [Fact]
        public async Task Web_pages_cant_read_files_but_data_urls_work()
        {
            var (network, _, _) = Create();
            var error = await Assert.ThrowsAsync<ScriptNetworkException>(() => network.SendAsync(new ScriptHttpRequest { Url = new Uri("file:///C:/Windows/win.ini"), PageUri = Page }, CancellationToken.None));
            Assert.Contains("Not allowed to load local resource", error.Message);

            ScriptHttpResponse data = HttpScriptNetwork.DataUrl("data:application/json,%7B%22a%22%3A1%7D");
            Assert.Equal("{\"a\":1}", Encoding.UTF8.GetString(data.Body));
            Assert.Equal("application/json", data.Headers[0].Value);
        }
    }
}
