using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using HomeNet.Networking;
using HomeNet.Parsing;

namespace HomeNet.Views
{
    // Site icons on the tabs. The tab template shows BrowserTabState.Favicon, or the globe while it is null.
    public partial class MainWindow
    {
        // Called once a page is on screen. A site seen before shows its icon at once; the page's own
        // <link rel="icon"> (or /favicon.ico) is then looked up in the background with the load's token,
        // so a newer navigation or closing the tab stops it.
        private void StartFaviconLoad(BrowserTabState tab, ParsedPage page, string pageUrl, CancellationToken cancellationToken)
        {
            if (tab == null) return;

            tab.Favicon = FaviconLoader.GetCachedForOrigin(pageUrl);
            _ = LoadFaviconAsync(tab, page, pageUrl, cancellationToken);
        }

        private static async Task LoadFaviconAsync(BrowserTabState tab, ParsedPage page, string pageUrl, CancellationToken cancellationToken)
        {
            try
            {
                // Continues on the UI thread, so the tab's property is set there
                var icon = await FaviconLoader.LoadAsync(page?.Document, page?.BaseUrl, pageUrl, cancellationToken);
                if (!cancellationToken.IsCancellationRequested)
                {
                    tab.Favicon = icon;
                }
            }
            catch (OperationCanceledException)
            {
                // The tab navigated away or closed; the next page looks up its own icon
            }
            catch (Exception ex)
            {
                // An icon is never worth an error page; the tab keeps the globe
                Debug.WriteLine($"[Favicon] {pageUrl}: {ex.GetType().Name}: {ex.Message}");
                if (!cancellationToken.IsCancellationRequested)
                {
                    tab.Favicon = null;
                }
            }
        }
    }
}
