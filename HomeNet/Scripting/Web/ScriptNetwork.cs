using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HomeNet.Networking;

namespace HomeNet.Scripting.Web
{
    // A request a page script made with XMLHttpRequest or fetch()
    public sealed class ScriptHttpRequest
    {
        public string Method { get; init; } = "GET";
        public Uri Url { get; init; } = null!;
        public List<KeyValuePair<string, string>> Headers { get; init; } = new List<KeyValuePair<string, string>>();
        public byte[]? Body { get; init; }
        public Uri PageUri { get; init; } = null!;          // the document that asked: its origin decides CORS and cookies
        public string Credentials { get; init; } = "same-origin";  // "omit", "same-origin" or "include"
        public string Mode { get; init; } = "cors";         // "cors", "no-cors" or "same-origin"
        public TimeSpan? Timeout { get; init; }
    }

    public sealed class ScriptHttpResponse
    {
        public int Status { get; init; }
        public string StatusText { get; init; } = string.Empty;
        public Uri Url { get; init; } = null!;              // after redirects
        public bool Redirected { get; init; }
        public List<KeyValuePair<string, string>> Headers { get; init; } = new List<KeyValuePair<string, string>>();
        public byte[] Body { get; init; } = Array.Empty<byte>();
        public string Type { get; init; } = "basic";        // "basic" (same origin), "cors" or "opaque"
    }

    public enum ScriptNetworkErrorKind
    {
        Network,
        Timeout,
        Cors,
        Aborted
    }

    // Why a request failed. Scripts only learn "it failed" (as in browsers); the message goes to the console.
    public sealed class ScriptNetworkException : Exception
    {
        public ScriptNetworkException(ScriptNetworkErrorKind kind, string message) : base(message)
        {
            Kind = kind;
        }

        public ScriptNetworkErrorKind Kind { get; }
    }

    public interface IScriptNetwork
    {
        Task<ScriptHttpResponse> SendAsync(ScriptHttpRequest request, CancellationToken cancellationToken);
    }

    // XMLHttpRequest and fetch() for page scripts, over HttpClient with HomeNet's shared cookie jar.
    //
    // The same rules as other browsers, so a page can't use your logged-in sessions on other sites:
    // - Same origin: anything goes, with cookies (unless credentials is "omit").
    // - Another origin: the server must allow it (Access-Control-Allow-Origin), and requests that aren't "simple"
    //   (PUT, DELETE, JSON bodies, custom headers) are checked first with an OPTIONS preflight. Cookies are only sent
    //   with credentials "include" (withCredentials), and then the server must allow that too.
    // - Pages opened from disk may read files from disk; web pages may not. data: URLs work everywhere.
    // - Scripts can't set headers like Cookie, Host or Origin, and never see Set-Cookie.
    public sealed class HttpScriptNetwork : IScriptNetwork
    {
        public const int MaxResponseBytes = 64 * 1024 * 1024;
        private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(5);

        private static readonly Lazy<HttpScriptNetwork> SharedInstance = new Lazy<HttpScriptNetwork>(() => new HttpScriptNetwork(
            CreateHandler(useCookies: true), CreateHandler(useCookies: false)));

        public static HttpScriptNetwork Shared => SharedInstance.Value;

        // The request headers a script may not set (the browser owns them)
        private static readonly HashSet<string> ForbiddenHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "accept-charset", "accept-encoding", "access-control-request-headers", "access-control-request-method",
            "connection", "content-length", "cookie", "cookie2", "date", "dnt", "expect", "host", "keep-alive", "origin",
            "referer", "set-cookie", "te", "trailer", "transfer-encoding", "upgrade", "via", "user-agent"
        };

        private static readonly HashSet<string> SimpleMethods = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "GET", "HEAD", "POST" };

        private static readonly HashSet<string> SafelistedResponseHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "cache-control", "content-language", "content-length", "content-type", "expires", "last-modified", "pragma"
        };

        private readonly HttpClient _withCookies;
        private readonly HttpClient _withoutCookies;

        // withCookies sends and stores cookies from the shared jar; withoutCookies never does
        public HttpScriptNetwork(HttpMessageHandler withCookies, HttpMessageHandler withoutCookies)
        {
            _withCookies = new HttpClient(withCookies) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
            _withoutCookies = new HttpClient(withoutCookies) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        }

        private static HttpMessageHandler CreateHandler(bool useCookies) => new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = useCookies,
            CookieContainer = useCookies ? SharedHttp.Cookies : new CookieContainer(),
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 20
        };

        public static bool IsForbiddenHeader(string name) =>
            ForbiddenHeaders.Contains(name) || name.StartsWith("proxy-", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("sec-", StringComparison.OrdinalIgnoreCase);

        public async Task<ScriptHttpResponse> SendAsync(ScriptHttpRequest request, CancellationToken cancellationToken)
        {
            Uri url = request.Url;
            if (url.Scheme == "data") return DataUrl(url.OriginalString);
            if (url.IsFile) return await ReadFileAsync(request, cancellationToken).ConfigureAwait(false);
            if (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps)
            {
                throw new ScriptNetworkException(ScriptNetworkErrorKind.Network, $"HomeNet can't load {url.Scheme}: addresses from scripts.");
            }

            string pageOrigin = StorageArea.OriginOf(request.PageUri);
            bool sameOrigin = !request.PageUri.IsFile && StorageArea.OriginOf(url) == pageOrigin;
            string serializedOrigin = request.PageUri.IsFile ? "null" : pageOrigin;
            if (!sameOrigin && request.Mode == "same-origin")
            {
                throw new ScriptNetworkException(ScriptNetworkErrorKind.Cors, $"Fetch API cannot load {url.AbsoluteUri}. Request mode is \"same-origin\" but the URL's origin is not same as the request origin {serializedOrigin}.");
            }

            var headers = request.Headers.Where(h => !IsForbiddenHeader(h.Key)).ToList();
            bool sendCookies = request.Credentials == "include" || (sameOrigin && request.Credentials != "omit");
            bool cors = !sameOrigin && request.Mode != "no-cors";

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(request.Timeout ?? DefaultTimeout);
            CancellationToken token = timeout.Token;
            HttpClient client = sendCookies ? _withCookies : _withoutCookies;

            try
            {
                if (cors && NeedsPreflight(request.Method, headers))
                {
                    await PreflightAsync(client, request, headers, serializedOrigin, sendCookies, token).ConfigureAwait(false);
                }

                using HttpRequestMessage message = BuildMessage(request.Method, url, headers, request.Body, request.PageUri, sameOrigin, serializedOrigin);
                using HttpResponseMessage response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                Uri finalUrl = response.RequestMessage?.RequestUri ?? url;
                List<KeyValuePair<string, string>> responseHeaders = AllHeaders(response);

                // A same-origin request that was redirected to another origin is checked like a cross-origin one
                bool finalSameOrigin = sameOrigin && StorageArea.OriginOf(finalUrl) == pageOrigin;
                string type = "basic";
                if (!finalSameOrigin && request.Mode != "no-cors")
                {
                    CheckCorsResponse(responseHeaders, serializedOrigin, sendCookies, finalUrl, sameOrigin ? "redirected " : string.Empty);
                    responseHeaders = ExposedHeaders(responseHeaders);
                    type = "cors";
                }
                else if (!finalSameOrigin)
                {
                    // no-cors: the script gets an empty, unreadable answer (it can still "send and forget")
                    return new ScriptHttpResponse { Status = 0, Url = finalUrl, Type = "opaque" };
                }

                if (response.Content.Headers.ContentLength > MaxResponseBytes) throw TooLarge(finalUrl);
                byte[] body = await ReadBodyAsync(response.Content, token).ConfigureAwait(false);
                if (body.Length > MaxResponseBytes) throw TooLarge(finalUrl);

                return new ScriptHttpResponse
                {
                    Status = (int)response.StatusCode,
                    StatusText = response.ReasonPhrase ?? string.Empty,
                    Url = finalUrl,
                    Redirected = !UrlEquals(finalUrl, url),
                    Headers = responseHeaders.Where(h => !h.Key.Equals("set-cookie", StringComparison.OrdinalIgnoreCase) && !h.Key.Equals("set-cookie2", StringComparison.OrdinalIgnoreCase)).ToList(),
                    Body = body,
                    Type = type
                };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw new ScriptNetworkException(ScriptNetworkErrorKind.Aborted, "The request was aborted.");
            }
            catch (OperationCanceledException)
            {
                throw new ScriptNetworkException(ScriptNetworkErrorKind.Timeout, $"{url.Host} did not answer in time.");
            }
            catch (HttpRequestException ex)
            {
                throw new ScriptNetworkException(ScriptNetworkErrorKind.Network, $"{url.AbsoluteUri}: {ex.Message}");
            }
        }

        private static bool UrlEquals(Uri a, Uri b) => string.Equals(a.GetLeftPart(UriPartial.Query), b.GetLeftPart(UriPartial.Query), StringComparison.Ordinal);

        private static ScriptNetworkException TooLarge(Uri url) =>
            new ScriptNetworkException(ScriptNetworkErrorKind.Network, $"{url.AbsoluteUri}: the response is larger than {MaxResponseBytes / (1024 * 1024)} MB.");

        private static async Task<byte[]> ReadBodyAsync(HttpContent content, CancellationToken token)
        {
            using Stream stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            byte[] chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, token).ConfigureAwait(false)) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > MaxResponseBytes) break;
            }
            return buffer.ToArray();
        }

        // A "simple" request (GET/HEAD/POST with only safelisted headers and a form-like content type) goes straight
        // to the server; anything else asks with OPTIONS first
        private static bool NeedsPreflight(string method, List<KeyValuePair<string, string>> headers)
        {
            if (!SimpleMethods.Contains(method)) return true;
            return headers.Any(h => !IsSafelistedRequestHeader(h.Key, h.Value));
        }

        private static bool IsSafelistedRequestHeader(string name, string value)
        {
            switch (name.ToLowerInvariant())
            {
                case "accept":
                case "accept-language":
                case "content-language":
                    return value.Length <= 128;
                case "content-type":
                    string type = value.Split(';')[0].Trim().ToLowerInvariant();
                    return type == "application/x-www-form-urlencoded" || type == "multipart/form-data" || type == "text/plain";
                default:
                    return false;
            }
        }

        private async Task PreflightAsync(HttpClient client, ScriptHttpRequest request, List<KeyValuePair<string, string>> headers, string origin, bool credentials, CancellationToken token)
        {
            string[] unsafeHeaders = headers.Where(h => !IsSafelistedRequestHeader(h.Key, h.Value))
                .Select(h => h.Key.ToLowerInvariant()).Distinct().OrderBy(h => h, StringComparer.Ordinal).ToArray();

            using var message = new HttpRequestMessage(HttpMethod.Options, request.Url);
            message.Headers.TryAddWithoutValidation("Origin", origin);
            message.Headers.TryAddWithoutValidation("Access-Control-Request-Method", request.Method.ToUpperInvariant());
            if (unsafeHeaders.Length > 0) message.Headers.TryAddWithoutValidation("Access-Control-Request-Headers", string.Join(",", unsafeHeaders));
            message.Headers.TryAddWithoutValidation("Accept", "*/*");
            if (!request.PageUri.IsFile) message.Headers.Referrer = request.PageUri;

            // The preflight itself never carries cookies
            using HttpResponseMessage response = await _withoutCookies.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            string blocked = $"Access to {request.Url.AbsoluteUri} from origin '{origin}' has been blocked by CORS policy: Response to preflight request doesn't pass access control check: ";
            int status = (int)response.StatusCode;
            if (status < 200 || status > 299) throw new ScriptNetworkException(ScriptNetworkErrorKind.Cors, blocked + $"It does not have HTTP ok status ({status}).");

            List<KeyValuePair<string, string>> preflightHeaders = AllHeaders(response);
            CheckCorsResponse(preflightHeaders, origin, credentials, request.Url, "preflight ");

            string method = request.Method.ToUpperInvariant();
            HashSet<string> methods = HeaderList(preflightHeaders, "access-control-allow-methods", upper: true);
            bool anyMethod = methods.Contains("*") && !credentials;
            if (!SimpleMethods.Contains(method) && !anyMethod && !methods.Contains(method))
            {
                throw new ScriptNetworkException(ScriptNetworkErrorKind.Cors, blocked + $"Method {method} is not allowed by Access-Control-Allow-Methods.");
            }

            HashSet<string> allowed = HeaderList(preflightHeaders, "access-control-allow-headers", upper: false);
            bool anyHeader = allowed.Contains("*") && !credentials;
            foreach (string header in unsafeHeaders)
            {
                if (anyHeader || allowed.Contains(header)) continue;
                throw new ScriptNetworkException(ScriptNetworkErrorKind.Cors, blocked + $"Request header field {header} is not allowed by Access-Control-Allow-Headers.");
            }
        }

        private static HashSet<string> HeaderList(List<KeyValuePair<string, string>> headers, string name, bool upper)
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            foreach (var header in headers.Where(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                foreach (string part in header.Value.Split(','))
                {
                    string item = part.Trim();
                    if (item.Length > 0) result.Add(upper ? item.ToUpperInvariant() : item.ToLowerInvariant());
                }
            }
            return result;
        }

        private static void CheckCorsResponse(List<KeyValuePair<string, string>> headers, string origin, bool credentials, Uri url, string what)
        {
            string prefix = $"Access to {url.AbsoluteUri} from origin '{origin}' has been blocked by CORS policy: ";
            string? allowOrigin = headers.FirstOrDefault(h => h.Key.Equals("access-control-allow-origin", StringComparison.OrdinalIgnoreCase)).Value?.Trim();
            if (string.IsNullOrEmpty(allowOrigin))
            {
                throw new ScriptNetworkException(ScriptNetworkErrorKind.Cors, prefix + $"No 'Access-Control-Allow-Origin' header is present on the {what}response.");
            }
            if (allowOrigin == "*")
            {
                if (credentials) throw new ScriptNetworkException(ScriptNetworkErrorKind.Cors, prefix + "The value of the 'Access-Control-Allow-Origin' header must not be '*' when the request's credentials mode is 'include'.");
                return;
            }
            if (!string.Equals(allowOrigin, origin, StringComparison.Ordinal))
            {
                throw new ScriptNetworkException(ScriptNetworkErrorKind.Cors, prefix + $"The 'Access-Control-Allow-Origin' header has a value '{allowOrigin}' that is not equal to the supplied origin.");
            }
            if (credentials)
            {
                string? allowCredentials = headers.FirstOrDefault(h => h.Key.Equals("access-control-allow-credentials", StringComparison.OrdinalIgnoreCase)).Value?.Trim();
                if (allowCredentials != "true")
                {
                    throw new ScriptNetworkException(ScriptNetworkErrorKind.Cors, prefix + "The value of the 'Access-Control-Allow-Credentials' header must be 'true' when the request's credentials mode is 'include'.");
                }
            }
        }

        // A cross-origin response only shows the safelisted headers and the ones the server exposes
        private static List<KeyValuePair<string, string>> ExposedHeaders(List<KeyValuePair<string, string>> headers)
        {
            HashSet<string> exposed = HeaderList(headers, "access-control-expose-headers", upper: false);
            bool all = exposed.Contains("*");
            return headers.Where(h => SafelistedResponseHeaders.Contains(h.Key) || all || exposed.Contains(h.Key.ToLowerInvariant())).ToList();
        }

        private static HttpRequestMessage BuildMessage(string method, Uri url, List<KeyValuePair<string, string>> headers, byte[]? body, Uri pageUri, bool sameOrigin, string origin)
        {
            var message = new HttpRequestMessage(new HttpMethod(method.ToUpperInvariant()), url);
            bool hasAccept = false;
            string? contentType = null;
            var contentHeaders = new List<KeyValuePair<string, string>>();
            foreach (var header in headers)
            {
                if (header.Key.Equals("content-type", StringComparison.OrdinalIgnoreCase)) { contentType = header.Value; continue; }
                if (header.Key.StartsWith("content-", StringComparison.OrdinalIgnoreCase)) { contentHeaders.Add(header); continue; }
                if (header.Key.Equals("accept", StringComparison.OrdinalIgnoreCase)) hasAccept = true;
                message.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            if (!hasAccept) message.Headers.TryAddWithoutValidation("Accept", "*/*");
            message.Headers.UserAgent.ParseAdd(SharedHttp.UserAgent);
            message.Headers.TryAddWithoutValidation("Accept-Language", SharedHttp.AcceptLanguage);
            if (!pageUri.IsFile) message.Headers.Referrer = pageUri;
            if (!sameOrigin || !(method.Equals("GET", StringComparison.OrdinalIgnoreCase) || method.Equals("HEAD", StringComparison.OrdinalIgnoreCase)))
            {
                message.Headers.TryAddWithoutValidation("Origin", origin);
            }

            bool bodyAllowed = !(method.Equals("GET", StringComparison.OrdinalIgnoreCase) || method.Equals("HEAD", StringComparison.OrdinalIgnoreCase));
            if (body != null && bodyAllowed)
            {
                var content = new ByteArrayContent(body);
                if (contentType != null) content.Headers.TryAddWithoutValidation("Content-Type", contentType);
                foreach (var header in contentHeaders) content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                message.Content = content;
            }
            return message;
        }

        private static List<KeyValuePair<string, string>> AllHeaders(HttpResponseMessage response)
        {
            var result = new List<KeyValuePair<string, string>>();
            foreach (var header in response.Headers)
            {
                foreach (string value in header.Value) result.Add(new KeyValuePair<string, string>(header.Key.ToLowerInvariant(), value));
            }
            foreach (var header in response.Content.Headers)
            {
                foreach (string value in header.Value) result.Add(new KeyValuePair<string, string>(header.Key.ToLowerInvariant(), value));
            }
            return result;
        }

        private static async Task<ScriptHttpResponse> ReadFileAsync(ScriptHttpRequest request, CancellationToken token)
        {
            if (!request.PageUri.IsFile)
            {
                throw new ScriptNetworkException(ScriptNetworkErrorKind.Network, $"Not allowed to load local resource: {request.Url.AbsoluteUri}");
            }
            string path = request.Url.LocalPath;
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) throw new ScriptNetworkException(ScriptNetworkErrorKind.Network, $"{request.Url.AbsoluteUri}: the file doesn't exist.");
                if (info.Length > MaxResponseBytes) throw TooLarge(request.Url);
                byte[] body = await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
                return new ScriptHttpResponse
                {
                    Status = 200,
                    StatusText = "OK",
                    Url = request.Url,
                    Body = body,
                    Headers = new List<KeyValuePair<string, string>>
                    {
                        new KeyValuePair<string, string>("content-type", ContentTypeForFile(path)),
                        new KeyValuePair<string, string>("content-length", body.Length.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    }
                };
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                throw new ScriptNetworkException(ScriptNetworkErrorKind.Network, $"{request.Url.AbsoluteUri}: {ex.Message}");
            }
        }

        private static string ContentTypeForFile(string path) => Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".json" => "application/json",
            ".html" or ".htm" => "text/html",
            ".js" or ".mjs" => "text/javascript",
            ".css" => "text/css",
            ".txt" => "text/plain",
            ".xml" => "application/xml",
            ".svg" => "image/svg+xml",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            _ => "application/octet-stream"
        };

        // data:[<media type>][;base64],<data>
        public static ScriptHttpResponse DataUrl(string text)
        {
            int comma = text.IndexOf(',');
            if (!text.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || comma < 0)
            {
                throw new ScriptNetworkException(ScriptNetworkErrorKind.Network, "Invalid data: URL.");
            }
            string meta = text.Substring(5, comma - 5);
            string data = text.Substring(comma + 1);
            bool base64 = meta.EndsWith(";base64", StringComparison.OrdinalIgnoreCase);
            if (base64) meta = meta.Substring(0, meta.Length - 7);
            string type = meta.Length == 0 ? "text/plain;charset=US-ASCII" : meta;
            byte[] body;
            try
            {
                body = base64
                    ? Convert.FromBase64String(Uri.UnescapeDataString(data).Replace(" ", string.Empty))
                    : PercentDecode(data);
            }
            catch (FormatException)
            {
                throw new ScriptNetworkException(ScriptNetworkErrorKind.Network, "Invalid base64 in data: URL.");
            }
            return new ScriptHttpResponse
            {
                Status = 200,
                StatusText = "OK",
                Url = new Uri("data:,"),
                Body = body,
                Headers = new List<KeyValuePair<string, string>> { new KeyValuePair<string, string>("content-type", type) }
            };
        }

        private static byte[] PercentDecode(string data)
        {
            var bytes = new List<byte>(data.Length);
            for (int i = 0; i < data.Length; i++)
            {
                if (data[i] == '%' && i + 2 < data.Length && Uri.IsHexDigit(data[i + 1]) && Uri.IsHexDigit(data[i + 2]))
                {
                    bytes.Add((byte)Convert.ToInt32(data.Substring(i + 1, 2), 16));
                    i += 2;
                }
                else if (data[i] < 0x80)
                {
                    bytes.Add((byte)data[i]);
                }
                else
                {
                    bytes.AddRange(Encoding.UTF8.GetBytes(data[i].ToString()));
                }
            }
            return bytes.ToArray();
        }
    }
}
