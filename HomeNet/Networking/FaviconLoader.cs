using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HomeNet.Parsing;

namespace HomeNet.Networking
{
    // Site icons for the tab strip. Reads <link rel="icon">, "shortcut icon" and apple-touch-icon from the parsed
    // page, falls back to /favicon.ico, downloads with the shared HttpClient (same cookies and User-Agent as the
    // page's images) and decodes ICO, PNG, GIF, JPEG and BMP into a small frozen bitmap.
    // SVG icons are skipped (WPF has no SVG decoder); the tab then keeps its globe.
    //
    // Results are cached by icon address and by origin, so every page of a site after the first shows its icon
    // at once, and all tabs on that site share one bitmap. Failed icons are cached too, so a site without one
    // isn't asked again on every page. Network errors are not cached and are retried on the next page.
    public static class FaviconLoader
    {
        // Decoded size: 32 px so the 16 px tab icon stays sharp at 200 % display scaling
        private const int TargetSize = 32;
        private const int MaxIconBytes = 1024 * 1024;
        private const int MaxCandidates = 3;
        private const int MaxCacheEntries = 512;
        private static readonly TimeSpan IconTimeout = TimeSpan.FromSeconds(10);

        // Icon address -> decoded icon (null result = no usable icon there)
        private static readonly ConcurrentDictionary<string, Task<BitmapSource>> IconCache =
            new ConcurrentDictionary<string, Task<BitmapSource>>(StringComparer.Ordinal);

        // Origin ("https://en.wikipedia.org") -> the icon its last page ended up with
        private static readonly ConcurrentDictionary<string, BitmapSource> OriginCache =
            new ConcurrentDictionary<string, BitmapSource>(StringComparer.OrdinalIgnoreCase);

        // The icon last found for this page's site, or null. Lets a tab show the icon before the page has loaded.
        public static BitmapSource GetCachedForOrigin(string pageUrl)
        {
            string origin = GetOrigin(pageUrl);
            return origin != null && OriginCache.TryGetValue(origin, out BitmapSource icon) ? icon : null;
        }

        // Finds and loads the icon for a loaded page. Returns null when the page has no usable icon.
        // cancellationToken is the tab's load token: it stops the wait when the tab navigates away or closes.
        // A download already under way finishes in the background (at most 1 MB / 10 s) and fills the cache.
        public static async Task<BitmapSource> LoadAsync(DomNode document, string baseUrl, string pageUrl, CancellationToken cancellationToken)
        {
            if (!Uri.TryCreate(pageUrl, UriKind.Absolute, out Uri pageUri)) return null;

            bool isWeb = pageUri.Scheme == Uri.UriSchemeHttp || pageUri.Scheme == Uri.UriSchemeHttps;
            bool isFile = pageUri.IsFile;
            if (!isWeb && !isFile) return null;

            if (!Uri.TryCreate(string.IsNullOrEmpty(baseUrl) ? pageUrl : baseUrl, UriKind.Absolute, out Uri baseUri))
            {
                baseUri = pageUri;
            }

            List<string> candidates = FindCandidates(document, baseUri, allowFileIcons: isFile).Take(MaxCandidates).ToList();
            if (isWeb)
            {
                candidates.Add(new Uri(pageUri, "/favicon.ico").AbsoluteUri);
            }

            BitmapSource icon = null;
            foreach (string url in candidates.Distinct(StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                icon = await GetIconAsync(url, cancellationToken);
                if (icon != null) break;
            }

            string origin = GetOrigin(pageUrl);
            if (origin != null)
            {
                if (icon != null) OriginCache[origin] = icon;
                else OriginCache.TryRemove(origin, out _);
            }
            return icon;
        }

        // <link> icons in order of preference: rel="icon" closest to 32 px first, then apple-touch-icon
        // (180 px, scaled down). SVG and mask icons are left out.
        private static List<string> FindCandidates(DomNode document, Uri baseUri, bool allowFileIcons)
        {
            var found = new List<(string Url, int Score, int Order)>();
            if (document == null) return new List<string>();

            int order = 0;
            foreach (DomNode link in document.Descendants())
            {
                if (!link.IsElement || link.TagName != "link") continue;

                string href = link.GetAttribute("href")?.Trim();
                if (string.IsNullOrEmpty(href)) continue;

                string[] rel = (link.GetAttribute("rel") ?? string.Empty).ToLowerInvariant()
                    .Split(new[] { ' ', '\t', '\n', '\r', '\f' }, StringSplitOptions.RemoveEmptyEntries);

                bool isIcon = rel.Contains("icon");                     // "icon" and "shortcut icon"
                bool isTouch = rel.Contains("apple-touch-icon") || rel.Contains("apple-touch-icon-precomposed");
                if (!isIcon && !isTouch) continue;

                string type = (link.GetAttribute("type") ?? string.Empty).Trim().ToLowerInvariant();
                if (type.Contains("svg")) continue;

                string url = ResolveIconUrl(href, baseUri, allowFileIcons);
                if (url == null || IsSvgAddress(url)) continue;

                int score = isIcon ? SizeScore(link.GetAttribute("sizes")) : 1000;
                found.Add((url, score, order++));
            }

            return found.OrderBy(c => c.Score).ThenBy(c => c.Order).Select(c => c.Url).ToList();
        }

        // Lower is better. Unknown size ranks just behind an exact 32 or 16 px icon.
        private static int SizeScore(string sizes)
        {
            if (string.IsNullOrWhiteSpace(sizes)) return 50;

            int best = int.MaxValue;
            foreach (string size in sizes.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (size == "any") { best = Math.Min(best, 200); continue; }  // usually an SVG
                string[] parts = size.Split('x');
                if (parts.Length == 2 && int.TryParse(parts[0], out int w) && w > 0)
                {
                    // Prefer sizes that scale down cleanly to 16 px; larger is better than smaller than 16
                    int score = w >= 16 ? Math.Abs(w - TargetSize) : 100 + (16 - w);
                    best = Math.Min(best, score);
                }
            }
            return best == int.MaxValue ? 50 : best;
        }

        private static string ResolveIconUrl(string href, Uri baseUri, bool allowFileIcons)
        {
            if (href.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return href;
            if (!Uri.TryCreate(baseUri, href, out Uri uri)) return null;

            if (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) return uri.AbsoluteUri;
            if (uri.IsFile && allowFileIcons) return uri.AbsoluteUri;   // only local pages may show local files
            return null;
        }

        private static bool IsSvgAddress(string url)
        {
            if (url.StartsWith("data:image/svg", StringComparison.OrdinalIgnoreCase)) return true;
            string path = url;
            int cut = path.IndexOfAny(new[] { '?', '#' });
            if (cut >= 0) path = path.Substring(0, cut);
            return path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) ||
                   path.EndsWith(".svgz", StringComparison.OrdinalIgnoreCase);
        }

        private static async Task<BitmapSource> GetIconAsync(string url, CancellationToken cancellationToken)
        {
            if (IconCache.Count > MaxCacheEntries)
            {
                IconCache.Clear();
            }

            Task<BitmapSource> task = IconCache.GetOrAdd(url, key => DownloadAndDecodeAsync(key));

            try
            {
                return await task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // Network trouble (timeout, DNS, reset): don't remember it, try again on the next page
                IconCache.TryRemove(new KeyValuePair<string, Task<BitmapSource>>(url, task));
                return null;
            }
        }

        // Not tied to one tab: several tabs on one site wait for the same download.
        // Returns null for "no icon here" (HTTP error, not an image, SVG); throws for network errors.
        private static async Task<BitmapSource> DownloadAndDecodeAsync(string url)
        {
            byte[] bytes;

            if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                bytes = DecodeDataUri(url);
            }
            else if (LocalFileLoader.IsFileUrl(url))
            {
                string path = LocalFileLoader.ToLocalPath(url);
                if (!File.Exists(path) || new FileInfo(path).Length > MaxIconBytes) return null;
                bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
            }
            else
            {
                using var timeout = new CancellationTokenSource(IconTimeout);
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("Accept", "image/avif,image/webp,image/png,image/x-icon,image/*;q=0.8,*/*;q=0.5");

                using HttpResponseMessage response = await SharedHttp.Client
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) return null;

                long? length = response.Content.Headers.ContentLength;
                if (length > MaxIconBytes) return null;

                string mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
                if (mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) || mediaType.Contains("svg")) return null;

                bytes = await ReadLimitedAsync(response, timeout.Token).ConfigureAwait(false);
            }

            if (bytes == null || bytes.Length == 0 || LooksLikeSvgOrHtml(bytes)) return null;

            return await Task.Run(() => Decode(bytes)).ConfigureAwait(false);
        }

        private static async Task<byte[]> ReadLimitedAsync(HttpResponseMessage response, CancellationToken token)
        {
            using Stream stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            byte[] chunk = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, 0, chunk.Length, token).ConfigureAwait(false)) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > MaxIconBytes) return null;
            }
            return buffer.ToArray();
        }

        // ICO files hold several sizes: take the smallest one that is at least 32 px (deepest colour first),
        // or the largest if all are smaller. Everything is scaled to at most 32 px and frozen for the UI thread.
        private static BitmapSource Decode(byte[] bytes)
        {
            try
            {
                using var stream = new MemoryStream(bytes);
                BitmapDecoder decoder = BitmapDecoder.Create(stream,
                    BitmapCreateOptions.IgnoreColorProfile,
                    BitmapCacheOption.OnLoad);
                if (decoder.Frames.Count == 0) return null;

                BitmapFrame frame = decoder.Frames
                    .OrderBy(f => f.PixelWidth >= TargetSize ? 0 : 1)
                    .ThenBy(f => f.PixelWidth >= TargetSize ? f.PixelWidth : -f.PixelWidth)
                    .ThenByDescending(f => f.Format.BitsPerPixel)
                    .First();

                if (frame.PixelWidth <= 0 || frame.PixelHeight <= 0) return null;

                BitmapSource source = frame;
                int longest = Math.Max(frame.PixelWidth, frame.PixelHeight);
                if (longest > TargetSize)
                {
                    double scale = (double)TargetSize / longest;
                    source = new TransformedBitmap(frame, new ScaleTransform(scale, scale));
                }

                // Copy the (scaled) pixels into one plain bitmap, so the decoder and full-size frames can be released
                // and the result can be frozen for the UI thread whatever format the icon was stored in
                var result = new WriteableBitmap(new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0));
                result.Freeze();
                return result;
            }
            catch (Exception ex) when (ex is NotSupportedException || ex is FileFormatException ||
                                       ex is ArgumentException || ex is InvalidOperationException ||
                                       ex is OverflowException || ex is System.Runtime.InteropServices.COMException)
            {
                return null;
            }
        }

        private static byte[] DecodeDataUri(string uri)
        {
            int comma = uri.IndexOf(',');
            if (comma < 0) return null;

            string meta = uri.Substring(5, comma - 5);
            string payload = uri.Substring(comma + 1);
            if (meta.IndexOf("svg", StringComparison.OrdinalIgnoreCase) >= 0) return null;

            try
            {
                return meta.IndexOf(";base64", StringComparison.OrdinalIgnoreCase) >= 0
                    ? Convert.FromBase64String(Uri.UnescapeDataString(payload))
                    : Encoding.UTF8.GetBytes(Uri.UnescapeDataString(payload));
            }
            catch (FormatException)
            {
                return null;
            }
        }

        // Some servers answer /favicon.ico with an HTML "not found" page and status 200
        private static bool LooksLikeSvgOrHtml(byte[] bytes)
        {
            string head = Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 256)).TrimStart('﻿', ' ', '\t', '\r', '\n');
            return head.StartsWith("<", StringComparison.Ordinal) &&
                   (head.IndexOf("<svg", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    head.IndexOf("<html", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    head.IndexOf("<!doctype", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    head.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase));
        }

        private static string GetOrigin(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri uri)) return null;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
            return uri.GetLeftPart(UriPartial.Authority);
        }
    }
}
