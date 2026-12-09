using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace HomeNet.Networking
{
    // What the tab should do with a response
    public enum ResponseKind
    {
        Html,     // parse and render
        Text,     // text/plain, JSON, XML, error bodies: show as plain text
        Image,    // show the image on its own page
        Download  // anything else: save to disk, don't touch the tab
    }

    // Thrown when a response is bigger than HomeNet is willing to hold in memory
    public class ResponseTooLargeException : Exception
    {
        public ResponseTooLargeException(string message) : base(message) { }
    }

    public sealed class HomeNetResponse
    {
        public string Url { get; init; }                 // final address, after redirects
        public int StatusCode { get; init; }
        public string StatusLine { get; init; }
        public IReadOnlyDictionary<string, string> Headers { get; init; }
        public string MediaType { get; init; }           // "text/html", lower case, without parameters ("" if missing)
        public ResponseKind Kind { get; init; }
        public string Text { get; init; }                // decoded body for Html / Text; null for Image / Download
        public long? ContentLength { get; init; }        // as announced by the server, if it did
    }

    public class HomeNetEngine
    {
        private const int MaxRedirects = 20; // same limit as Chrome and Firefox
        private const int MaxHeaderBytes = 64 * 1024;
        private const int MaxBodyBytes = 25 * 1024 * 1024;     // raw bytes on the wire for one page
        private const int MaxDecodedBytes = 50 * 1024 * 1024;  // after decompression (stops gzip bombs)
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
        private static readonly byte[] HeaderTerminator = { (byte)'\r', (byte)'\n', (byte)'\r', (byte)'\n' };
        private static readonly byte[] LineTerminator = { (byte)'\r', (byte)'\n' };
        private static readonly Regex MetaCharsetRegex = new Regex(@"<meta[^>]+charset\s*=\s*[""']?\s*([a-zA-Z0-9_\-:.]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // Links with these schemes never go over HTTP. MainWindow hands mailto/tel to the OS; the rest are refused here.
        private static readonly HashSet<string> NonWebSchemes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "mailto", "tel", "sms", "callto", "javascript", "vbscript", "data", "file", "about", "blob", "ftp", "ws", "wss"
        };

        private static readonly HashSet<string> TextMediaTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "text/plain", "text/css", "text/javascript", "text/csv", "text/xml", "text/markdown",
            "application/json", "application/xml", "application/javascript", "application/ld+json", "application/manifest+json"
        };

        // Formats WPF can decode (WebP needs the Windows codec, which current Windows versions ship)
        private static readonly HashSet<string> ImageMediaTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "image/png", "image/jpeg", "image/jpg", "image/pjpeg", "image/gif", "image/bmp", "image/x-icon",
            "image/vnd.microsoft.icon", "image/tiff", "image/webp"
        };

        private readonly Action<string> _statusCallback;
        private readonly Action<string> _urlCallback;

        static HomeNetEngine()
        {
            // Makes legacy code pages (windows-1252, iso-8859-2, shift_jis, ...) available to Encoding.GetEncoding
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }

        public HomeNetEngine(Action<string> statusCallback = null, Action<string> urlCallback = null)
        {
            _statusCallback = statusCallback ?? (_ => { });
            _urlCallback = urlCallback ?? (_ => { });
        }

        public static bool IsNonWebScheme(string url, out string scheme)
        {
            scheme = null;
            if (string.IsNullOrWhiteSpace(url)) return false;

            int colon = url.IndexOf(':');
            if (colon <= 0) return false;

            string candidate = url.Substring(0, colon).Trim();
            if (!NonWebSchemes.Contains(candidate)) return false;

            scheme = candidate.ToLowerInvariant();
            return true;
        }

        // Follows redirects, then returns the response. For Html/Text the body is de-chunked, decompressed and decoded
        // with the page's real charset. For Image/Download the body is NOT read: the caller fetches it separately
        // (to disk, or through the image pipeline), so a link to a 2 GB file never lands in memory.
        public async Task<HomeNetResponse> FetchPageAsync(string inputUrl, Dictionary<string, string> postData = null, string method = "GET", int redirectCount = 0, CancellationToken cancellationToken = default)
        {
            if (redirectCount > MaxRedirects)
            {
                throw new Exception("Too many redirects (infinite loop detected).");
            }

            Uri targetUri = NormalizeUrl(inputUrl);
            bool isPost = method.Equals("POST", StringComparison.OrdinalIgnoreCase) && postData != null;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(RequestTimeout);
            CancellationToken token = timeout.Token;

            HttpResponseParts response;
            try
            {
                response = await SendRequestAsync(targetUri, isPost ? postData : null, token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"{targetUri.Host} did not respond within {RequestTimeout.TotalSeconds:0} seconds.");
            }

            // Every response can set cookies, redirects included (login flows set the session cookie on the 302)
            StoreCookies(targetUri, response);

            if (IsRedirect(response.StatusCode) && response.Headers.TryGetValue("location", out string location))
            {
                string redirectUrl = Uri.TryCreate(targetUri, location.Trim(), out Uri absoluteRedirectUri)
                    ? absoluteRedirectUri.AbsoluteUri
                    : location.Trim();

                if (IsNonWebScheme(redirectUrl, out string scheme))
                {
                    throw new NotSupportedException($"The site tried to redirect to a {scheme}: address, which HomeNet doesn't follow.");
                }

                // 303 always becomes GET; 301/302 after a POST also become GET (what every browser does). 307/308 keep the method.
                bool keepMethod = response.StatusCode == 307 || response.StatusCode == 308;
                string nextMethod = keepMethod ? method : "GET";
                Dictionary<string, string> nextPostData = keepMethod ? postData : null;

                _statusCallback($"Redirect ({response.StatusCode}) to {redirectUrl}...");
                _urlCallback(redirectUrl);
                return await FetchPageAsync(redirectUrl, nextPostData, nextMethod, redirectCount + 1, cancellationToken);
            }

            response.Headers.TryGetValue("content-type", out string contentType);
            string mediaType = GetMediaType(contentType);
            long? contentLength = response.Headers.TryGetValue("content-length", out string lengthText) &&
                                  long.TryParse(lengthText.Trim(), out long parsedLength) && parsedLength >= 0
                ? parsedLength
                : null;

            if (response.BodySkipped)
            {
                _statusCallback($"{targetUri.Host} sent {(mediaType.Length > 0 ? mediaType : "a file")}.");
                return new HomeNetResponse
                {
                    Url = targetUri.AbsoluteUri,
                    StatusCode = response.StatusCode,
                    StatusLine = response.StatusLine,
                    Headers = response.Headers,
                    MediaType = mediaType,
                    Kind = response.Kind,
                    ContentLength = contentLength
                };
            }

            _statusCallback("Decoding response...");
            byte[] body = response.Body;

            if (response.Headers.TryGetValue("transfer-encoding", out string transferEncoding) &&
                transferEncoding.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                body = DecodeChunked(body);
            }
            else if (contentLength.HasValue && contentLength.Value < body.Length)
            {
                Array.Resize(ref body, (int)contentLength.Value);
            }

            if (response.Headers.TryGetValue("content-encoding", out string contentEncoding))
            {
                body = Decompress(body, contentEncoding);
            }

            Encoding encoding = DetectEncoding(body, contentType, out int bomLength);
            string bodyText = encoding.GetString(body, bomLength, body.Length - bomLength);

            _statusCallback($"Loaded {targetUri.Host} ({response.StatusCode}, {body.Length:N0} bytes, {encoding.WebName}).");
            return new HomeNetResponse
            {
                Url = targetUri.AbsoluteUri,
                StatusCode = response.StatusCode,
                StatusLine = response.StatusLine,
                Headers = response.Headers,
                MediaType = mediaType,
                Kind = response.Kind,
                Text = bodyText,
                ContentLength = contentLength
            };
        }

        private static Uri NormalizeUrl(string inputUrl)
        {
            inputUrl = (inputUrl ?? string.Empty).Trim();

            if (IsNonWebScheme(inputUrl, out string scheme))
            {
                throw new NotSupportedException($"HomeNet can't open {scheme}: links.");
            }

            if (inputUrl.StartsWith("//"))
            {
                inputUrl = "https:" + inputUrl;
            }
            else if (!inputUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                     !inputUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                inputUrl = "https://" + inputUrl;
            }

            return new Uri(inputUrl);
        }

        private static void StoreCookies(Uri uri, HttpResponseParts response)
        {
            foreach (var header in response.HeaderLines)
            {
                if (!header.Key.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase)) continue;

                try
                {
                    // One header line at a time: joining them with ", " would break "Expires=Wed, 21 Oct ..." dates
                    SharedHttp.Cookies.SetCookies(uri, header.Value);
                }
                catch (CookieException ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[Cookie] Ignored cookie from {uri.Host}: {ex.Message}");
                }
            }
        }

        private async Task<HttpResponseParts> SendRequestAsync(Uri targetUri, Dictionary<string, string> postData, CancellationToken token)
        {
            string hostname = targetUri.IdnHost;
            int port = targetUri.Port;
            bool useTls = targetUri.Scheme == Uri.UriSchemeHttps;

            _statusCallback($"Resolving DNS for {hostname}...");
            IPAddress[] resolvedAddresses = await Dns.GetHostAddressesAsync(hostname, token);
            if (resolvedAddresses.Length == 0)
            {
                throw new Exception($"Could not resolve {hostname}.");
            }

            using TcpClient client = new TcpClient();

            _statusCallback($"Connecting to {hostname} ({resolvedAddresses[0]}) on port {port}...");
            // Tries every resolved address in turn, so one dead IPv6/IPv4 address doesn't fail the whole load
            await client.ConnectAsync(resolvedAddresses, port, token);

            Stream networkStream = client.GetStream();

            if (useTls)
            {
                _statusCallback("Performing TLS handshake...");
                var secureStream = new SslStream(networkStream, false);
                await secureStream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = hostname }, token);
                networkStream = secureStream;
                _statusCallback($"Secure connection established ({secureStream.SslProtocol}).");
            }
            else
            {
                _statusCallback("Unencrypted HTTP connection established.");
            }

            using (networkStream)
            {
                byte[] bodyBytes = null;
                if (postData != null)
                {
                    // Build URL-encoded body payload for POST requests
                    var bodyBuilder = new StringBuilder();
                    foreach (var kvp in postData)
                    {
                        if (bodyBuilder.Length > 0) bodyBuilder.Append('&');
                        bodyBuilder.Append(Uri.EscapeDataString(kvp.Key)).Append('=').Append(Uri.EscapeDataString(kvp.Value ?? string.Empty));
                    }
                    bodyBytes = Encoding.UTF8.GetBytes(bodyBuilder.ToString());
                }

                // Host must include the port when it isn't the scheme's default
                string hostHeader = targetUri.IsDefaultPort ? hostname : $"{hostname}:{port}";

                var request = new StringBuilder();
                request.Append(postData != null ? "POST " : "GET ").Append(targetUri.PathAndQuery).Append(" HTTP/1.1\r\n");
                request.Append("Host: ").Append(hostHeader).Append("\r\n");
                request.Append("User-Agent: ").Append(SharedHttp.UserAgent).Append("\r\n");
                request.Append("Accept: text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8\r\n");
                request.Append("Accept-Language: ").Append(SharedHttp.AcceptLanguage).Append("\r\n");
                request.Append("Accept-Encoding: gzip, deflate, br\r\n");

                // Secure cookies are only returned for https addresses; CookieContainer checks that for us
                string cookieHeader = SharedHttp.Cookies.GetCookieHeader(targetUri);
                if (!string.IsNullOrEmpty(cookieHeader))
                {
                    request.Append("Cookie: ").Append(cookieHeader).Append("\r\n");
                }

                if (bodyBytes != null)
                {
                    request.Append("Content-Type: application/x-www-form-urlencoded\r\n");
                    request.Append("Content-Length: ").Append(bodyBytes.Length).Append("\r\n");
                }
                request.Append("Connection: close\r\n\r\n");

                byte[] headerBytes = Encoding.ASCII.GetBytes(request.ToString());
                await networkStream.WriteAsync(headerBytes, token);
                if (bodyBytes != null)
                {
                    await networkStream.WriteAsync(bodyBytes, token);
                }
                await networkStream.FlushAsync(token);

                _statusCallback("Request sent. Awaiting server response...");

                return await ReadResponseAsync(networkStream, token);
            }
        }

        // Reads the status line and headers first, then decides whether the body is worth reading at all.
        // Raw bytes are kept until the whole body is here, so multi-byte characters split across reads decode correctly.
        private static async Task<HttpResponseParts> ReadResponseAsync(Stream stream, CancellationToken token)
        {
            var data = new MemoryStream();
            byte[] buffer = new byte[16384];
            int blockStart = 0;
            bool endOfStream = false;

            while (true)
            {
                // 1. Read until this header block is complete
                int headerEnd = -1;
                int scanFrom = blockStart;
                while (true)
                {
                    int length = (int)data.Length;
                    if (length - blockStart >= 5 && !StartsWithHttp(data.GetBuffer(), blockStart))
                    {
                        break; // not an HTTP response header at all: treat everything as body
                    }

                    headerEnd = IndexOf(data.GetBuffer(), length, HeaderTerminator, scanFrom);
                    if (headerEnd >= 0) break;
                    scanFrom = Math.Max(blockStart, length - HeaderTerminator.Length + 1);

                    if (length - blockStart > MaxHeaderBytes)
                    {
                        throw new ResponseTooLargeException("The server sent more than 64 KB of headers.");
                    }

                    if (endOfStream || !await ReadMoreAsync(stream, data, buffer, token))
                    {
                        endOfStream = true;
                        break;
                    }
                }

                if (headerEnd < 0)
                {
                    // No recognisable header block (or the connection ended inside it): keep the old behaviour of
                    // showing whatever arrived as an HTML body
                    if (!endOfStream) endOfStream = await ReadToEndAsync(stream, data, buffer, token);
                    if (data.Length - blockStart == 0)
                    {
                        throw new IOException("The server closed the connection without sending a response.");
                    }
                    return new HttpResponseParts
                    {
                        Kind = ResponseKind.Html,
                        Body = Slice(data, blockStart, (int)data.Length - blockStart)
                    };
                }

                HttpResponseParts parts = ParseHeaders(data.GetBuffer(), blockStart, headerEnd);
                int bodyStart = headerEnd + HeaderTerminator.Length;

                // 100 Continue / 103 Early Hints come before the real response on the same connection
                if (parts.StatusCode >= 100 && parts.StatusCode < 200 && parts.StatusCode != 101)
                {
                    blockStart = bodyStart;
                    continue;
                }

                // 2. Decide whether to read the body
                if (IsRedirect(parts.StatusCode) && parts.Headers.ContainsKey("location"))
                {
                    parts.BodySkipped = true; // the redirect body is never shown
                    return parts;
                }

                parts.Kind = Classify(parts);
                if (parts.Kind == ResponseKind.Image || parts.Kind == ResponseKind.Download)
                {
                    parts.BodySkipped = true; // closing the connection stops the transfer
                    return parts;
                }

                if (parts.Headers.TryGetValue("content-length", out string lengthText) &&
                    long.TryParse(lengthText.Trim(), out long announced) && announced > MaxBodyBytes)
                {
                    throw new ResponseTooLargeException($"The page is {announced / (1024 * 1024):N0} MB, more than HomeNet will load ({MaxBodyBytes / (1024 * 1024)} MB).");
                }

                // 3. Read the body
                if (!endOfStream) await ReadToEndAsync(stream, data, buffer, token, bodyStart);
                parts.Body = Slice(data, bodyStart, (int)data.Length - bodyStart);
                return parts;
            }
        }

        // Returns false at end of stream. A reset after some data arrived counts as the end: many servers reset the
        // TLS connection instead of closing it cleanly.
        private static async Task<bool> ReadMoreAsync(Stream stream, MemoryStream data, byte[] buffer, CancellationToken token)
        {
            int bytesRead;
            try
            {
                bytesRead = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), token);
            }
            catch (IOException) when (data.Length > 0)
            {
                return false;
            }

            if (bytesRead <= 0) return false;
            data.Write(buffer, 0, bytesRead);
            return true;
        }

        private static async Task<bool> ReadToEndAsync(Stream stream, MemoryStream data, byte[] buffer, CancellationToken token, int bodyStart = 0)
        {
            while (await ReadMoreAsync(stream, data, buffer, token))
            {
                if (data.Length - bodyStart > MaxBodyBytes)
                {
                    throw new ResponseTooLargeException($"The page is larger than {MaxBodyBytes / (1024 * 1024)} MB, more than HomeNet will load.");
                }
            }
            return true;
        }

        private static ResponseKind Classify(HttpResponseParts parts)
        {
            parts.Headers.TryGetValue("content-type", out string contentType);
            string mediaType = GetMediaType(contentType);
            bool isError = parts.StatusCode >= 400;

            // Content-Disposition: attachment means "save this", whatever the type (but error pages are still shown)
            if (!isError &&
                parts.Headers.TryGetValue("content-disposition", out string disposition) &&
                disposition.TrimStart().StartsWith("attachment", StringComparison.OrdinalIgnoreCase))
            {
                return ResponseKind.Download;
            }

            // No type at all: assume HTML, like the old behaviour (and what most such servers mean)
            if (mediaType.Length == 0 || mediaType == "text/html" || mediaType == "application/xhtml+xml") return ResponseKind.Html;
            if (TextMediaTypes.Contains(mediaType)) return ResponseKind.Text;
            if (isError) return ResponseKind.Text; // a 404 sent as anything else: show it, don't save it
            if (ImageMediaTypes.Contains(mediaType)) return ResponseKind.Image;
            return ResponseKind.Download;
        }

        private static string GetMediaType(string contentType)
        {
            if (string.IsNullOrWhiteSpace(contentType)) return string.Empty;
            int semicolon = contentType.IndexOf(';');
            return (semicolon >= 0 ? contentType.Substring(0, semicolon) : contentType).Trim().ToLowerInvariant();
        }

        private sealed class HttpResponseParts
        {
            public string StatusLine = "HTTP/1.1 200 OK";
            public int StatusCode = 200;
            public readonly List<KeyValuePair<string, string>> HeaderLines = new List<KeyValuePair<string, string>>();
            public readonly Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public byte[] Body = Array.Empty<byte>();
            public ResponseKind Kind = ResponseKind.Html;
            public bool BodySkipped;
        }

        private static HttpResponseParts ParseHeaders(byte[] raw, int start, int headerEnd)
        {
            var parts = new HttpResponseParts();
            string headerText = Encoding.Latin1.GetString(raw, start, headerEnd - start);
            string[] lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);

            parts.StatusLine = lines[0];
            string[] statusPieces = lines[0].Split(' ');
            if (statusPieces.Length >= 2 && int.TryParse(statusPieces[1], out int code))
            {
                parts.StatusCode = code;
            }

            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon <= 0) continue;

                string name = lines[i].Substring(0, colon).Trim();
                string value = lines[i].Substring(colon + 1).Trim();
                parts.HeaderLines.Add(new KeyValuePair<string, string>(name, value));

                // Repeated headers are joined, like HttpClient does. Set-Cookie is read from HeaderLines instead.
                parts.Headers[name] = parts.Headers.TryGetValue(name, out string existing) ? existing + ", " + value : value;
            }

            return parts;
        }

        private static byte[] Slice(MemoryStream data, int start, int length)
        {
            if (length <= 0) return Array.Empty<byte>();
            byte[] result = new byte[length];
            Buffer.BlockCopy(data.GetBuffer(), start, result, 0, length);
            return result;
        }

        private static bool IsRedirect(int statusCode)
        {
            return statusCode == 301 || statusCode == 302 || statusCode == 303 || statusCode == 307 || statusCode == 308;
        }

        // Transfer-Encoding: chunked  ->  "<hex size>[;ext]\r\n<data>\r\n ... 0\r\n\r\n"
        private static byte[] DecodeChunked(byte[] data)
        {
            using var output = new MemoryStream(data.Length);
            int pos = 0;

            while (pos < data.Length)
            {
                int lineEnd = IndexOf(data, data.Length, LineTerminator, pos);
                if (lineEnd < 0) break;

                string sizeLine = Encoding.ASCII.GetString(data, pos, lineEnd - pos);
                int semicolon = sizeLine.IndexOf(';');
                if (semicolon >= 0) sizeLine = sizeLine.Substring(0, semicolon);

                if (!int.TryParse(sizeLine.Trim(), System.Globalization.NumberStyles.HexNumber, null, out int chunkSize) || chunkSize < 0)
                {
                    break;
                }

                pos = lineEnd + 2;
                if (chunkSize == 0) break;

                int available = Math.Min(chunkSize, data.Length - pos);
                output.Write(data, pos, available);
                pos += available + 2; // skip the chunk's trailing CRLF
            }

            return output.ToArray();
        }

        private static byte[] Decompress(byte[] body, string contentEncoding)
        {
            string encoding = contentEncoding.Trim().ToLowerInvariant();
            if (body.Length == 0 || encoding == "identity") return body;

            try
            {
                using var input = new MemoryStream(body);
                Stream decompressor = encoding switch
                {
                    "gzip" or "x-gzip" => (Stream)new GZipStream(input, CompressionMode.Decompress),
                    "br" => (Stream)new BrotliStream(input, CompressionMode.Decompress),
                    // "deflate" is supposed to be zlib-wrapped; some servers send raw deflate (0x78 is the zlib header byte)
                    "deflate" => body[0] == 0x78 ? (Stream)new ZLibStream(input, CompressionMode.Decompress) : (Stream)new DeflateStream(input, CompressionMode.Decompress),
                    _ => null
                };

                if (decompressor == null) return body;

                using (decompressor)
                using (var output = new MemoryStream())
                {
                    // Bounded copy: a few KB of gzip can expand to gigabytes
                    byte[] buffer = new byte[81920];
                    int read;
                    while ((read = decompressor.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        output.Write(buffer, 0, read);
                        if (output.Length > MaxDecodedBytes)
                        {
                            throw new ResponseTooLargeException($"The page expands to more than {MaxDecodedBytes / (1024 * 1024)} MB when decompressed, more than HomeNet will load.");
                        }
                    }
                    return output.ToArray();
                }
            }
            catch (Exception ex) when (ex is not ResponseTooLargeException)
            {
                Console.WriteLine($"[Decompress Error] {contentEncoding}: {ex.Message}");
                return body;
            }
        }

        // For bodies that didn't come over HTTP (local files): same charset rules as a downloaded page
        internal static string DecodeText(byte[] body, string contentType = null)
        {
            Encoding encoding = DetectEncoding(body, contentType, out int bomLength);
            return encoding.GetString(body, bomLength, body.Length - bomLength);
        }

        // Priority: byte order mark, then the Content-Type header, then <meta charset> in the first 2 KB, then UTF-8
        private static Encoding DetectEncoding(byte[] body, string contentType, out int bomLength)
        {
            bomLength = 0;

            if (body.Length >= 3 && body[0] == 0xEF && body[1] == 0xBB && body[2] == 0xBF)
            {
                bomLength = 3;
                return new UTF8Encoding(false);
            }
            if (body.Length >= 2 && body[0] == 0xFF && body[1] == 0xFE)
            {
                bomLength = 2;
                return Encoding.Unicode;
            }
            if (body.Length >= 2 && body[0] == 0xFE && body[1] == 0xFF)
            {
                bomLength = 2;
                return Encoding.BigEndianUnicode;
            }

            Encoding fromHeader = GetEncodingFromContentType(contentType);
            if (fromHeader != null) return fromHeader;

            string head = Encoding.ASCII.GetString(body, 0, Math.Min(body.Length, 2048));
            Match meta = MetaCharsetRegex.Match(head);
            if (meta.Success)
            {
                Encoding fromMeta = TryGetEncoding(meta.Groups[1].Value);
                // A page that is being decoded as ASCII-compatible can't really be UTF-16, whatever its meta tag says
                if (fromMeta != null && !(fromMeta is UnicodeEncoding)) return fromMeta;
            }

            return new UTF8Encoding(false);
        }

        private static Encoding GetEncodingFromContentType(string contentType)
        {
            if (string.IsNullOrEmpty(contentType)) return null;

            foreach (string part in contentType.Split(';'))
            {
                string trimmed = part.Trim();
                if (trimmed.StartsWith("charset=", StringComparison.OrdinalIgnoreCase))
                {
                    return TryGetEncoding(trimmed.Substring("charset=".Length).Trim('"', '\'', ' '));
                }
            }
            return null;
        }

        private static Encoding TryGetEncoding(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            name = name.Trim().ToLowerInvariant();

            // Browsers treat these labels as windows-1252 (WHATWG Encoding standard)
            if (name == "iso-8859-1" || name == "latin1" || name == "us-ascii" || name == "ascii")
            {
                name = "windows-1252";
            }

            try
            {
                Encoding encoding = Encoding.GetEncoding(name);
                return encoding is UTF8Encoding ? new UTF8Encoding(false) : encoding;
            }
            catch (ArgumentException)
            {
                return null;
            }
        }

        private static bool StartsWithHttp(byte[] data, int start)
        {
            return data[start] == 'H' && data[start + 1] == 'T' && data[start + 2] == 'T' && data[start + 3] == 'P' && data[start + 4] == '/';
        }

        // Searches data[start..length) only; MemoryStream.GetBuffer() is usually longer than the data in it
        private static int IndexOf(byte[] data, int length, byte[] pattern, int start)
        {
            for (int i = Math.Max(0, start); i <= length - pattern.Length; i++)
            {
                int j = 0;
                while (j < pattern.Length && data[i + j] == pattern[j]) j++;
                if (j == pattern.Length) return i;
            }
            return -1;
        }
    }
}
