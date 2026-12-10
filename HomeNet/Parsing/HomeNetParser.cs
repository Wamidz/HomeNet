using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Documents;
using System.Windows.Media.Imaging;
using HomeNet.Networking;

namespace HomeNet.Parsing
{
    // Entry point used by MainWindow. Parses the HTML into a DOM tree, gathers the page's CSS,
    // and hands both to FlowDocumentRenderer, which builds the FlowDocument content.
    public class HomeNetParser
    {
        private const int MaxExternalStylesheets = 12;
        private static readonly TimeSpan StylesheetBudget = TimeSpan.FromSeconds(4);

        private readonly CssParser _cssParser = new CssParser();

        // Step 1 (no WPF objects touched): HTML -> DOM, <base>, and the page's CSS. Awaits external stylesheets
        // without blocking the UI thread; each step is timed so slow pages can be diagnosed.
        // viewportWidth/Height: the size of the page viewer, used for @media rules, table layout and image sizes.
        public async Task<ParsedPage> ParseAsync(string htmlContent, string basePageUrl, CancellationToken cancellationToken = default, double viewportWidth = 0, double viewportHeight = 0)
        {
            var page = new ParsedPage
            {
                ViewportWidth = viewportWidth > 0 ? viewportWidth : CssParser.DefaultViewportWidth,
                ViewportHeight = viewportHeight > 0 ? viewportHeight : CssParser.DefaultViewportHeight
            };
            _cssParser.ViewportWidth = page.ViewportWidth;
            _cssParser.ViewportHeight = page.ViewportHeight;
            var stopwatch = Stopwatch.StartNew();

            page.Document = HtmlTreeBuilder.Parse(htmlContent ?? string.Empty);
            page.BaseUrl = ResolveBaseUrl(page.Document, basePageUrl);
            page.HtmlParseTime = stopwatch.Elapsed;

            page.Rules = await CollectStyleRulesAsync(page.Document, page.BaseUrl, page, cancellationToken);
            return page;
        }

        // Step 2 (UI thread): builds the FlowDocument content. Image downloads stop when cancellationToken is cancelled.
        public void Render(ParsedPage page, FlowDocument flowDoc, Action<string, Dictionary<string, string>, string> onNavigate, CancellationToken cancellationToken = default)
        {
            var stopwatch = Stopwatch.StartNew();
            // @media rules are matched against the current viewer size here, so a re-render after a resize is responsive
            List<CssRule> activeRules = page.Rules.Where(rule => rule.MatchesMedia(page.ViewportWidth, page.ViewportHeight)).ToList();
            var renderer = new FlowDocumentRenderer(activeRules, onNavigate, page.BaseUrl, cancellationToken, page.ViewportWidth)
            {
                ImageCache = page.ImageCache,
                Events = page.Events,
                PreviousControls = page.RenderedControls // reuse the text boxes the user may be typing in
            };
            renderer.Render(page.Document, flowDoc);
            page.RenderedControls = renderer.Controls;
            page.RenderTime = stopwatch.Elapsed;
        }

        // A script added, removed or changed <style> / <link rel=stylesheet> elements: gathers page.Document's CSS
        // again. Stylesheets downloaded before come from the page's cache.
        public async Task RecollectStylesAsync(ParsedPage page, CancellationToken cancellationToken = default)
        {
            _cssParser.ViewportWidth = page.ViewportWidth;
            _cssParser.ViewportHeight = page.ViewportHeight;
            page.Rules = await CollectStyleRulesAsync(page.Document, page.BaseUrl, page, cancellationToken);
        }

        // Honors <base href="..."> so relative links and images resolve the way the author intended
        private static string ResolveBaseUrl(DomNode document, string basePageUrl)
        {
            DomNode baseElement = document.FindFirst("base");
            string href = baseElement?.GetAttribute("href");

            if (!string.IsNullOrWhiteSpace(href) &&
                Uri.TryCreate(basePageUrl, UriKind.Absolute, out Uri pageUri) &&
                Uri.TryCreate(pageUri, href.Trim(), out Uri resolved) &&
                (resolved.Scheme == Uri.UriSchemeHttp || resolved.Scheme == Uri.UriSchemeHttps))
            {
                return resolved.AbsoluteUri;
            }

            return basePageUrl ?? string.Empty;
        }

        // Collects <style> blocks and <link rel="stylesheet"> files in document order, so later rules win ties.
        // External sheets download in parallel with one overall time budget, awaited so the window stays responsive.
        private async Task<List<CssRule>> CollectStyleRulesAsync(DomNode document, string baseUrl, ParsedPage page, CancellationToken cancellationToken)
        {
            var sources = new List<object>(); // string (inline CSS) or Task<string> (download)
            var sourceMedia = new List<string>(); // the media="" of each source, checked again at every layout
            var sourceUrls = new List<Uri>();     // where each external sheet came from (null for <style>)
            int externalCount = 0;
            Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri baseUri);

            foreach (DomNode node in document.Descendants())
            {
                if (!node.IsElement) continue;

                if (node.TagName == "style")
                {
                    if (!CssParser.CouldMatchScreen(node.GetAttribute("media"))) continue;
                    sources.Add(node.EffectiveSheetText); // includes rules scripts added with insertRule
                    sourceMedia.Add(node.GetAttribute("media"));
                    sourceUrls.Add(null);
                }
                else if (node.TagName == "link" && externalCount < MaxExternalStylesheets && baseUri != null)
                {
                    string[] rel = node.GetAttribute("rel").ToLowerInvariant().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (!rel.Contains("stylesheet") || rel.Contains("alternate")) continue;
                    if (!CssParser.CouldMatchScreen(node.GetAttribute("media"))) continue;

                    string href = node.GetAttribute("href").Trim();
                    if (href.Length == 0) continue;
                    if (href.StartsWith("//")) href = baseUri.Scheme + ":" + href;

                    // A page opened from disk may use stylesheets from disk; a web page may not
                    if (Uri.TryCreate(baseUri, href, out Uri cssUri) &&
                        (cssUri.Scheme == Uri.UriSchemeHttp || cssUri.Scheme == Uri.UriSchemeHttps || (cssUri.IsFile && baseUri.IsFile)))
                    {
                        if (!page.StylesheetCache.TryGetValue(cssUri.AbsoluteUri, out Task<string> download) || download.IsCanceled)
                        {
                            download = DownloadStylesheetAsync(cssUri, cancellationToken);
                            page.StylesheetCache[cssUri.AbsoluteUri] = download;
                        }
                        sources.Add(download);
                        sourceMedia.Add(node.GetAttribute("media"));
                        sourceUrls.Add(cssUri);
                        externalCount++;
                    }
                }
            }

            Task<string>[] downloads = sources.OfType<Task<string>>().ToArray();
            if (downloads.Length > 0)
            {
                var waitWatch = Stopwatch.StartNew();

                // Each download catches its own errors, so WhenAll never faults. Whatever isn't done when the
                // budget runs out is skipped. Awaiting (instead of Task.WaitAll) keeps the UI thread free.
                await Task.WhenAny(Task.WhenAll(downloads), Task.Delay(StylesheetBudget, cancellationToken));
                cancellationToken.ThrowIfCancellationRequested();

                page.StylesheetWaitTime = waitWatch.Elapsed;
                page.StylesheetCount = downloads.Length;
            }

            var cssWatch = Stopwatch.StartNew();
            var rules = new List<CssRule>();
            for (int sourceIndex = 0; sourceIndex < sources.Count; sourceIndex++)
            {
                object source = sources[sourceIndex];
                string cssText = source as string;
                if (source is Task<string> task)
                {
                    cssText = task.Status == TaskStatus.RanToCompletion ? task.Result : null;
                }

                if (string.IsNullOrWhiteSpace(cssText)) continue;

                try
                {
                    List<CssRule> sheetRules = _cssParser.ParseCssString(cssText);
                    if (sourceUrls[sourceIndex] != null) MakeUrlsAbsolute(sheetRules, sourceUrls[sourceIndex]);
                    string sheetMedia = sourceMedia[sourceIndex]?.Trim();
                    if (!string.IsNullOrEmpty(sheetMedia) && !sheetMedia.Equals("all", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (CssRule rule in sheetRules)
                        {
                            var media = new List<string> { sheetMedia };
                            if (rule.MediaQueries != null) media.AddRange(rule.MediaQueries);
                            rule.MediaQueries = media;
                        }
                    }
                    rules.AddRange(sheetRules);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[CSS Parse Error] {ex.Message}");
                }
            }

            page.CssParseTime = cssWatch.Elapsed;
            return rules;
        }

        private static readonly Regex CssUrlRegex = new Regex(@"url\(\s*(['""]?)(?<url>[^'"")]+)\1\s*\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // url() in a stylesheet is relative to the stylesheet's own address, not the page's: resolve it now,
        // while that address is known (background images in /css/site.css pointing at ../img/bg.png)
        private static void MakeUrlsAbsolute(List<CssRule> rules, Uri sheetUri)
        {
            foreach (CssRule rule in rules)
            {
                foreach (string name in rule.Properties.Keys.ToList())
                {
                    string value = rule.Properties[name];
                    if (value == null || value.IndexOf("url(", StringComparison.OrdinalIgnoreCase) < 0) continue;

                    rule.Properties[name] = CssUrlRegex.Replace(value, match =>
                    {
                        string url = match.Groups["url"].Value.Trim();
                        if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || url.StartsWith("#")) return match.Value;
                        return Uri.TryCreate(sheetUri, url, out Uri absolute) ? "url(\"" + absolute.AbsoluteUri + "\")" : match.Value;
                    });
                }
            }
        }

        private static async Task<string> DownloadStylesheetAsync(Uri uri, CancellationToken cancellationToken)
        {
            try
            {
                // Stops at the time budget, or as soon as the tab navigates away / closes
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    cts.CancelAfter(StylesheetBudget);
                    if (uri.IsFile)
                    {
                        return await System.IO.File.ReadAllTextAsync(uri.LocalPath, cts.Token).ConfigureAwait(false);
                    }
                    return await SharedHttp.Client.GetStringAsync(uri, cts.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    Console.WriteLine($"[Stylesheet Error] '{uri}': {ex.Message}");
                }
                return null;
            }
        }
    }

    // The result of HomeNetParser.ParseAsync, plus timings for each step of the page load
    public sealed class ParsedPage
    {
        public DomNode Document { get; set; }
        public string BaseUrl { get; set; } = string.Empty;
        public List<CssRule> Rules { get; set; } = new List<CssRule>();
        public double ViewportWidth { get; set; }
        public double ViewportHeight { get; set; }

        // Decoded images of this page, shared by every layout of it, so a re-layout after a resize doesn't download them again
        public Dictionary<string, Task<BitmapSource>> ImageCache { get; } = new Dictionary<string, Task<BitmapSource>>(StringComparer.Ordinal);

        // External stylesheets by URL, so collecting the CSS again (after a script changed the page's styles) doesn't download them twice
        public Dictionary<string, Task<string>> StylesheetCache { get; } = new Dictionary<string, Task<string>>(StringComparer.Ordinal);

        // Where clicks and typing go once the page's scripts run (Sink stays null for pages without scripts)
        public DomEventRoute Events { get; } = new DomEventRoute();

        // The form controls of the last render with the nodes they show (to restore focus after a re-render)
        public List<KeyValuePair<DomNode, System.Windows.Controls.Control>> RenderedControls { get; set; } = new List<KeyValuePair<DomNode, System.Windows.Controls.Control>>();

        public int StylesheetCount { get; set; }
        public TimeSpan HtmlParseTime { get; set; }
        public TimeSpan StylesheetWaitTime { get; set; }
        public TimeSpan CssParseTime { get; set; }
        public TimeSpan RenderTime { get; set; }
    }
}
