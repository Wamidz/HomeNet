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
    public class HomeNetEngine
    {
        private const int MaxRedirects = 20; // same limit as Chrome and Firefox
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
        private static readonly byte[] HeaderTerminator = { (byte)'\r', (byte)'\n', (byte)'\r', (byte)'\n' };
        private static readonly Regex MetaCharsetRegex = new Regex(@"<meta[^>]+charset\s*=\s*[""']?\s*([a-zA-Z0-9_\-:.]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly Action<string> _statusCallback;
        private readonly Action<string> _urlCallback;
        private readonly Action<string> _htmlCallback;

        static HomeNetEngine()
        {
            // Makes legacy code pages (windows-1252, iso-8859-2, shift_jis, ...) available to Encoding.GetEncoding
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }

        public HomeNetEngine(Action<string> statusCallback = null, Action<string> urlCallback = null, Action<string> htmlCallback = null)
        {
            _statusCallback = statusCallback ?? (_ => { });
            _urlCallback = urlCallback ?? (_ => { });
            _htmlCallback = htmlCallback ?? (_ => { });
        }

        private string GetUserAgent()
        {
            string version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(2) ?? "0.1";
            return $"HomeNet/{version}";
        }

        public async void LoadUrl(string url)
        {
            try
            {
                string html = await FetchPageAsync(url, null, "GET");
                _htmlCallback(html);
            }
            catch (Exception ex)
            {
                _statusCallback($"Error: {ex.Message}");
            }
        }

        public async void LoadUrlWithPost(string url, Dictionary<string, string> postData)
        {
            try
            {
                string html = await FetchPageAsync(url, postData, "POST");
                _htmlCallback(html);
            }
            catch (Exception ex)
            {
                _statusCallback($"Error: {ex.Message}");
            }
        }

        // Returns the response as "status line + headers + blank line + decoded body", the same shape as before,
        // so callers can keep splitting on the first "\r\n\r\n". The body is already de-chunked, decompressed and
        // decoded with the page's real charset; Transfer-Encoding / Content-Encoding / Content-Length are removed.
        public async Task<string> FetchPageAsync(string inputUrl, Dictionary<string, string> postData = null, string method = "GET", int redirectCount = 0, CancellationToken cancellationToken = default)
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

            byte[] rawResponse;
            try
            {
                rawResponse = await SendRequestAsync(targetUri, isPost ? postData : null, token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"{targetUri.Host} did not respond within {RequestTimeout.TotalSeconds:0} seconds.");
            }

            HttpResponseParts response = ParseResponse(rawResponse);

            if (IsRedirect(response.StatusCode) && response.Headers.TryGetValue("location", out string location))
            {
                string redirectUrl = Uri.TryCreate(targetUri, location.Trim(), out Uri absoluteRedirectUri)
                    ? absoluteRedirectUri.AbsoluteUri
                    : location.Trim();

                // 303 always becomes GET; 301/302 after a POST also become GET (what every browser does). 307/308 keep the method.
                bool keepMethod = response.StatusCode == 307 || response.StatusCode == 308;
                string nextMethod = keepMethod ? method : "GET";
                Dictionary<string, string> nextPostData = keepMethod ? postData : null;

                _statusCallback($"Redirect ({response.StatusCode}) to {redirectUrl}...");
                _urlCallback(redirectUrl);
                return await FetchPageAsync(redirectUrl, nextPostData, nextMethod, redirectCount + 1, cancellationToken);
            }

            _statusCallback("Decoding response...");
            byte[] body = response.Body;

            if (response.Headers.TryGetValue("transfer-encoding", out string transferEncoding) &&
                transferEncoding.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                body = DecodeChunked(body);
            }
            else if (response.Headers.TryGetValue("content-length", out string lengthHeader) &&
                     int.TryParse(lengthHeader.Trim(), out int contentLength) &&
                     contentLength >= 0 && contentLength < body.Length)
            {
                Array.Resize(ref body, contentLength);
            }

            if (response.Headers.TryGetValue("content-encoding", out string contentEncoding))
            {
                body = Decompress(body, contentEncoding);
            }

            response.Headers.TryGetValue("content-type", out string contentType);
            Encoding encoding = DetectEncoding(body, contentType, out int bomLength);
            string bodyText = encoding.GetString(body, bomLength, body.Length - bomLength);

            _statusCallback($"Loaded {targetUri.Host} ({response.StatusCode}, {body.Length:N0} bytes, {encoding.WebName}).");
            return BuildHeaderBlock(response) + bodyText;
        }

        private static Uri NormalizeUrl(string inputUrl)
        {
            inputUrl = (inputUrl ?? string.Empty).Trim();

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

        private async Task<byte[]> SendRequestAsync(Uri targetUri, Dictionary<string, string> postData, CancellationToken token)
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
                request.Append("User-Agent: ").Append(GetUserAgent()).Append("\r\n");
                request.Append("Accept: text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8\r\n");
                request.Append("Accept-Encoding: gzip, deflate, br\r\n");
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

                // Read raw bytes; decoding to text happens only once the whole body is here,
                // so multi-byte characters split across reads are no longer corrupted
                using var responseBuffer = new MemoryStream();
                byte[] buffer = new byte[16384];
                int bytesRead;

                try
                {
                    while ((bytesRead = await networkStream.ReadAsync(buffer.AsMemory(0, buffer.Length), token)) > 0)
                    {
                        responseBuffer.Write(buffer, 0, bytesRead);
                    }
                }
                catch (IOException) when (responseBuffer.Length > 0)
                {
                    // Many servers reset the TLS connection instead of closing it cleanly; keep what we received
                }

                return responseBuffer.ToArray();
            }
        }

        private sealed class HttpResponseParts
        {
            public string StatusLine = "HTTP/1.1 200 OK";
            public int StatusCode = 200;
            public readonly List<KeyValuePair<string, string>> HeaderLines = new List<KeyValuePair<string, string>>();
            public readonly Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public byte[] Body = Array.Empty<byte>();
        }

        private static HttpResponseParts ParseResponse(byte[] raw)
        {
            var parts = new HttpResponseParts();
            int headerEnd = IndexOf(raw, HeaderTerminator, 0);

            if (headerEnd < 0 || !StartsWithHttp(raw))
            {
                // No recognisable header block: treat everything as body
                parts.Body = raw;
                return parts;
            }

            string headerText = Encoding.Latin1.GetString(raw, 0, headerEnd);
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

                // Repeated headers (e.g. Set-Cookie) are joined, like HttpClient does
                parts.Headers[name] = parts.Headers.TryGetValue(name, out string existing) ? existing + ", " + value : value;
            }

            int bodyStart = headerEnd + HeaderTerminator.Length;
            parts.Body = new byte[raw.Length - bodyStart];
            Buffer.BlockCopy(raw, bodyStart, parts.Body, 0, parts.Body.Length);
            return parts;
        }

        // Rebuilds the header block without the headers that described the raw transfer
        private static string BuildHeaderBlock(HttpResponseParts response)
        {
            var sb = new StringBuilder();
            sb.Append(response.StatusLine).Append("\r\n");
            foreach (var header in response.HeaderLines)
            {
                if (header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) ||
                    header.Key.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase) ||
                    header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                sb.Append(header.Key).Append(": ").Append(header.Value).Append("\r\n");
            }
            sb.Append("\r\n");
            return sb.ToString();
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
                int lineEnd = IndexOf(data, new[] { (byte)'\r', (byte)'\n' }, pos);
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
                    decompressor.CopyTo(output);
                    return output.ToArray();
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Decompress Error] {contentEncoding}: {ex.Message}");
                return body;
            }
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

        private static bool StartsWithHttp(byte[] data)
        {
            return data.Length >= 5 && data[0] == 'H' && data[1] == 'T' && data[2] == 'T' && data[3] == 'P' && data[4] == '/';
        }

        private static int IndexOf(byte[] data, byte[] pattern, int start)
        {
            for (int i = start; i <= data.Length - pattern.Length; i++)
            {
                int j = 0;
                while (j < pattern.Length && data[i + j] == pattern[j]) j++;
                if (j == pattern.Length) return i;
            }
            return -1;
        }
    }
}
