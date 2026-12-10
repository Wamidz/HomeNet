using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using HomeNet.Parsing;
using HomeNet.Scripting;
using HomeNet.Scripting.Dom;
using HomeNet.Scripting.Web;

namespace HomeNet.Views
{
    // Page JavaScript: one PageScriptHost per page on screen, and the console panel in the sidebar.
    //
    // Live DOM (milestone 5): the page on screen keeps its own tree; the script thread gets a copy (CreateLiveCopy)
    // and sends back snapshots after its scripts change it. Each snapshot is rendered in place of the old page,
    // keeping the scroll position and the focused form control.
    public partial class MainWindow
    {
        private const double ConsoleSidebarWidth = 420;

        private bool _consoleMode;
        private double _sidebarWidthBeforeConsole = 220;

        private void InitializeScripting()
        {
            consolePanel.EvaluateRequested += RunConsoleInput;
        }

        // Starts the scripts of a page that has just been rendered into the tab, replacing the previous page's.
        private void StartPageScripts(BrowserTabState tab, ParsedPage page, string pageUrl, string pageTitle, string referrer)
        {
            StopPageScripts(tab);
            tab.ConsoleLog.Clear();
            tab.ConsoleLog.Add(ConsoleEntryKind.System, "Navigated to " + pageUrl);

            if (!PageScriptHost.ScriptsEnabled)
            {
                if (PageScriptHost.HasScripts(page.Document))
                {
                    tab.ConsoleLog.Add(ConsoleEntryKind.System, "JavaScript is turned off, so this page's scripts didn't run.");
                }
                return;
            }

            StartScriptHost(tab, page, pageUrl, pageTitle, referrer);
        }

        // runPageScripts: false for a host started only for the console (JavaScript was off when the page loaded)
        private PageScriptHost? StartScriptHost(BrowserTabState tab, ParsedPage page, string pageUrl, string? pageTitle, string? referrer, bool runPageScripts = true)
        {
            if (!Uri.TryCreate(pageUrl, UriKind.Absolute, out Uri? pageUri)) return null;

            // Every browser DOM has html/head/body; the tree on screen gets them too, so both trees stay alike
            HtmlTreeBuilder.EnsureDocumentStructure(page.Document);
            DomNode liveDocument = page.Document.CreateLiveCopy();

            Size viewport = GetViewportSize(tab);
            PageScriptHost? host = null;
            host = new PageScriptHost(new PageScriptOptions
            {
                PageUri = pageUri,
                BaseUrl = page.BaseUrl,
                Document = liveDocument,
                RunPageScripts = runPageScripts,
                Title = pageTitle ?? string.Empty,
                Referrer = referrer ?? string.Empty,
                Console = tab.ConsoleLog,
                Dispatcher = Dispatcher,
                DialogOwner = this,
                ViewportWidth = viewport.Width,
                ViewportHeight = viewport.Height,
                ScreenWidth = SystemParameters.PrimaryScreenWidth,
                ScreenHeight = SystemParameters.PrimaryScreenHeight,
                Navigate = (url, replace) =>
                {
                    // A page that has been replaced in the meantime doesn't get to navigate the tab any more
                    if (!ReferenceEquals(tab.Scripts, host)) return;
                    string? target = ResolveLinkUrl(url, pageUrl);
                    if (target == null || !MayOpenFromPage(target, pageUrl))
                    {
                        tab.ConsoleLog.Add(ConsoleEntryKind.Warn, "Blocked navigation to " + url);
                        return;
                    }
                    _ = LoadPageAsync(target, null!, "GET", null, tab, tab.CurrentNode);
                },
                SubmitForm = (url, method, fields) =>
                {
                    if (!ReferenceEquals(tab.Scripts, host)) return;
                    string? target = ResolveLinkUrl(url, pageUrl);
                    if (target == null || !MayOpenFromPage(target, pageUrl))
                    {
                        tab.ConsoleLog.Add(ConsoleEntryKind.Warn, "Blocked a form submission to " + url);
                        return;
                    }
                    _ = LoadPageAsync(target, method == "POST" ? fields : null, method, null, tab, tab.CurrentNode);
                },
                // No user gestures exist yet to tell a click-opened window from a pop-up, so all of them are blocked
                OpenWindow = url => tab.ConsoleLog.Add(ConsoleEntryKind.Warn, "Blocked a pop-up window: " + url),
                Render = update => ApplyDomUpdate(tab, host!, update),
                SessionStorage = tab.SessionStorage,
                HistoryChanged = (url, replace, stateId) => OnScriptHistoryChanged(tab, host!, url, replace, stateId),
                HistoryGo = delta =>
                {
                    if (ReferenceEquals(tab.Scripts, host)) NavigateHistory(tab, tab.HistoryIndex + delta);
                },
                HistoryLength = tab.History.Count + 1,
                Stylesheets = DownloadedStylesheets(page)
            });

            tab.Scripts = host;
            page.Events.Sink = host;
            host.Start();
            host.SetBackground(WindowState == WindowState.Minimized || !ReferenceEquals(tab, ActiveTab));
            return host;
        }

        // The stylesheets the page has downloaded so far, for getComputedStyle and document.styleSheets
        private static Dictionary<string, string> DownloadedStylesheets(ParsedPage page)
        {
            var sheets = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in page.StylesheetCache)
            {
                if (pair.Value.Status == System.Threading.Tasks.TaskStatus.RanToCompletion && pair.Value.Result != null) sheets[pair.Key] = pair.Value.Result;
            }
            return sheets;
        }

        // history.pushState / replaceState / location.hash: the page changed its address without loading anything.
        // Pushed entries go into the tab's history like any other, marked as belonging to this page.
        private void OnScriptHistoryChanged(BrowserTabState tab, PageScriptHost host, string url, bool replace, int stateId)
        {
            if (!ReferenceEquals(tab.Scripts, host) || tab.HistoryIndex < 0 || tab.HistoryIndex >= tab.History.Count) return;

            HistoryEntry current = tab.History[tab.HistoryIndex];
            // The entry the page was loaded into is its first one (state 0)
            if (current.ScriptHost == null)
            {
                current.ScriptHost = host;
                current.StateId = 0;
            }

            if (replace)
            {
                if (!string.Equals(current.Url, url, StringComparison.Ordinal))
                {
                    current.Method = "GET";
                    current.PostData = null!;
                }
                current.Url = url;
                current.StateId = stateId;
            }
            else
            {
                if (tab.HistoryIndex < tab.History.Count - 1)
                {
                    tab.History.RemoveRange(tab.HistoryIndex + 1, tab.History.Count - (tab.HistoryIndex + 1));
                }
                tab.History.Add(new HistoryEntry { Url = url, Method = "GET", Node = current.Node, ScriptHost = host, StateId = stateId });
                tab.HistoryIndex = tab.History.Count - 1;
            }

            tab.CurrentUrl = url;
            host.HistoryLength = tab.History.Count;
            if (ReferenceEquals(tab, ActiveTab))
            {
                if (!searchBar.IsKeyboardFocusWithin) searchBar.Text = url;
                UpdateNavigationButtons();
            }
        }

        // Back/Forward between entries the page on screen made itself: no load, the page gets popstate instead.
        // Returns false when the entry needs a real page load.
        private bool TryNavigateWithinPage(BrowserTabState tab, int index)
        {
            PageScriptHost? host = tab.Scripts;
            if (host == null || index == tab.HistoryIndex || tab.ShowingError || _loadingTabs.Contains(tab)) return false;
            if (tab.HistoryIndex < 0 || tab.HistoryIndex >= tab.History.Count) return false;
            HistoryEntry entry = tab.History[index];
            if (!ReferenceEquals(entry.ScriptHost, host) || !ReferenceEquals(tab.History[tab.HistoryIndex].ScriptHost, host)) return false;

            tab.HistoryIndex = index;
            tab.CurrentUrl = entry.Url;
            host.HistoryLength = tab.History.Count;
            host.PopState(entry.Url, entry.StateId);
            if (ReferenceEquals(tab, ActiveTab))
            {
                searchBar.Text = entry.Url;
                UpdateNavigationButtons();
            }
            return true;
        }

        // Stops the page's scripts (navigation, error page, home page, closing the tab).
        private static void StopPageScripts(BrowserTabState? tab)
        {
            PageScriptHost? host = tab?.Scripts;
            if (tab == null || host == null) return;
            tab.Scripts = null!;
            host.Dispose();
        }

        // Console input runs in the active page. A page without a running host (JavaScript off, or a page loaded
        // before it was turned on) gets one now, so the console always works on a real page.
        private void RunConsoleInput(string code)
        {
            BrowserTabState? tab = ActiveTab;
            if (tab == null) return;

            PageScriptHost? host = tab.Scripts;
            if (host == null && _renderedPages.TryGetValue(tab, out RenderedPage? rendered) && !tab.ShowingError && !string.IsNullOrEmpty(tab.CurrentUrl))
            {
                host = StartScriptHost(tab, rendered.Page, tab.CurrentUrl, tab.Title, string.Empty, runPageScripts: false);
            }

            if (host == null)
            {
                tab.ConsoleLog.Add(ConsoleEntryKind.Input, code);
                tab.ConsoleLog.Add(ConsoleEntryKind.System, "This tab isn't showing a web page, so there is nothing to run the code in.");
                return;
            }
            host.EvaluateFromConsole(code);
        }

        // ============================================================== live DOM rendering

        // A snapshot of the page's live DOM arrived from its script thread: show it in place of the old one
        // The host sends the next snapshot only after RenderCompleted, so this always reports back, however it ends.
        private async void ApplyDomUpdate(BrowserTabState tab, PageScriptHost host, DomRenderUpdate update)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                await ApplyDomUpdateAsync(tab, host, update);
            }
            finally
            {
                if (update.Document != null)
                {
                    host.ReportTiming("Drew the page", clock.Elapsed);
                    host.AddDrawTime(clock.Elapsed);
                }
                host.RenderCompleted();
            }
        }

        private async Task ApplyDomUpdateAsync(BrowserTabState tab, PageScriptHost host, DomRenderUpdate update)
        {
            if (!ReferenceEquals(tab.Scripts, host) || host.IsDisposed) return;
            if (!_renderedPages.TryGetValue(tab, out RenderedPage? rendered) || rendered.Token.IsCancellationRequested) return;

            if (!string.IsNullOrWhiteSpace(update.Title) && update.Title != tab.Title)
            {
                UpdateScriptTitle(tab, update.Title);
            }

            if (update.Document != null)
            {
                // Redrawing replaces every control. Mid-click that would swap the button under the mouse between
                // press and release, and WPF then raises no Click (sign-in needed two clicks: the first one's
                // blur changed the page). So a redraw waits until the button is up and its Click has run.
                await WaitForMouseReleaseAsync();
                if (!ReferenceEquals(tab.Scripts, host) || rendered.Token.IsCancellationRequested) return;

                rendered.Page.Document = update.Document;
                if (update.StylesChanged)
                {
                    try
                    {
                        await rendered.Parser.RecollectStylesAsync(rendered.Page, rendered.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    if (!ReferenceEquals(tab.Scripts, host) || rendered.Token.IsCancellationRequested) return;
                }
                RenderDomSnapshot(tab, rendered);
            }

            if (update.Focus != null)
            {
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                {
                    if (ReferenceEquals(tab.Scripts, host)) FocusRenderedControl(rendered.Page, update.Focus, null);
                }));
            }
        }

        private static readonly TimeSpan MaxRedrawDelayForMouse = TimeSpan.FromSeconds(10);

        // Completes once the left mouse button is up (at most 10 s later) and the input it caused was handled
        private async Task WaitForMouseReleaseAsync()
        {
            if (Mouse.LeftButton != MouseButtonState.Pressed) return;
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (Mouse.LeftButton == MouseButtonState.Pressed && waited.Elapsed < MaxRedrawDelayForMouse)
            {
                await Task.Delay(30);
            }
            // The release's Click runs while WPF processes that input; let it finish before swapping controls
            await Dispatcher.Yield(DispatcherPriority.Background);
        }

        private void UpdateScriptTitle(BrowserTabState tab, string title)
        {
            tab.Title = title;
            if (FindTabItem(tab) is TabItem tabItem)
            {
                tabItem.Header = title;
                tabItem.ToolTip = title;
            }
            if (tab.CurrentNode != null)
            {
                SetNodeHeader(tab.CurrentNode, title, tab.CurrentUrl);
                ScheduleSiteMapRefresh();
            }
        }

        // What had keyboard focus in the page before a re-render: its live node, text and caret
        private sealed class FocusedControl
        {
            public DomNode Live = null!;
            public int Serial;
            public string? Text;
            public int Caret;
        }

        // Renders the page's current snapshot into the tab, keeping the scroll position and the focused control
        private void RenderDomSnapshot(BrowserTabState tab, RenderedPage rendered)
        {
            FlowDocumentScrollViewer? viewer = FindTabItem(tab)?.Content as FlowDocumentScrollViewer;
            ScrollViewer? scroller = viewer != null ? GetVisualChild<ScrollViewer>(viewer) : null;
            double offset = scroller?.VerticalOffset ?? 0;

            FocusedControl? focused = null;
            if (viewer != null && viewer.IsKeyboardFocusWithin)
            {
                foreach (KeyValuePair<DomNode, Control> pair in rendered.Page.RenderedControls)
                {
                    if (!pair.Value.IsKeyboardFocusWithin || pair.Key.ScriptNode == null) continue;
                    focused = new FocusedControl { Live = pair.Key.ScriptNode, Serial = pair.Key.FormValueSerial };
                    if (pair.Value is TextBox box)
                    {
                        focused.Text = box.Text;
                        focused.Caret = box.CaretIndex;
                    }
                    break;
                }

                // The control is about to be replaced: move focus away quietly, so the page sees no blur
                FlowDocumentRenderer.SuppressEvents = true;
                try
                {
                    viewer.Focus();
                }
                finally
                {
                    FlowDocumentRenderer.SuppressEvents = false;
                }
            }

            rendered.Parser.Render(rendered.Page, tab.Document, rendered.OnNavigate, rendered.Token);
            InvalidateScrollViewerCache();

            if (viewer == null) return;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (offset > 0) GetVisualChild<ScrollViewer>(viewer)?.ScrollToVerticalOffset(offset);
                if (focused != null) FocusRenderedControl(rendered.Page, focused.Live, focused);
            }));
        }

        // Focuses the control that shows live (after a re-render, or for el.focus()). With previous, the text the
        // user had typed comes back too, unless a script set a new value in the meantime.
        private static void FocusRenderedControl(ParsedPage page, DomNode live, FocusedControl? previous)
        {
            foreach (KeyValuePair<DomNode, Control> pair in page.RenderedControls)
            {
                if (!ReferenceEquals(pair.Key.ScriptNode, live)) continue;
                Control control = pair.Value;
                FlowDocumentRenderer.SuppressEvents = true;
                try
                {
                    if (control is TextBox box && previous?.Text != null)
                    {
                        if (pair.Key.FormValueSerial == previous.Serial && box.Text != previous.Text) box.Text = previous.Text;
                        box.CaretIndex = Math.Min(previous.Caret, box.Text.Length);
                    }
                    control.Focus();
                    Keyboard.Focus(control);
                }
                finally
                {
                    FlowDocumentRenderer.SuppressEvents = false;
                }
                return;
            }
        }

        // Called when the selected tab changes: the console follows the active tab, background tabs slow down.
        private void UpdateScriptTabs()
        {
            foreach (object item in browserTabControl.Items)
            {
                if (item is TabItem tabItem && tabItem.Tag is BrowserTabState state)
                {
                    // A minimized window shows no tab: all of them slow down and stop drawing until it's restored
                    state.Scripts?.SetBackground(WindowState == WindowState.Minimized || !ReferenceEquals(tabItem, browserTabControl.SelectedItem));
                }
            }
            consolePanel.Attach(ActiveTab?.ConsoleLog);
        }

        private void ToggleConsole_Click(object sender, RoutedEventArgs e) => SetConsoleMode(!_consoleMode);

        // Shows the console in the sidebar (opening the sidebar if needed), or goes back to the tree / map.
        private void SetConsoleMode(bool on)
        {
            FinishSidebarSlide();
            if (on == _consoleMode)
            {
                if (on) consolePanel.FocusInput();
                return;
            }
            _consoleMode = on;

            if (on)
            {
                _sidebarWidthBeforeConsole = SidebarColumn.Width.Value;
                double width = Math.Max(SidebarColumn.Width.Value > 0 ? SidebarColumn.Width.Value : _sidebarWidthBeforeMap, ConsoleSidebarWidth);
                SidebarColumn.Width = new GridLength(width);
                sidebarSplitter.Visibility = Visibility.Visible;

                sidebarTreeView.Visibility = Visibility.Collapsed;
                siteMapView.Visibility = Visibility.Collapsed;
                consolePanel.Visibility = Visibility.Visible;
                sidebarTitle.Text = "Console";
                consoleToggleButton.ToolTip = "Back to the explorer (F12)";
                consolePanel.Attach(ActiveTab?.ConsoleLog);
                consolePanel.FocusInput();
            }
            else
            {
                consolePanel.Visibility = Visibility.Collapsed;
                sidebarTreeView.Visibility = _siteMapMode ? Visibility.Collapsed : Visibility.Visible;
                siteMapView.Visibility = _siteMapMode ? Visibility.Visible : Visibility.Collapsed;
                sidebarTitle.Text = "Explorer & Session";
                consoleToggleButton.ToolTip = "JavaScript console (F12)";

                // The console opened a closed sidebar: close it again; otherwise go back to the earlier width
                if (_sidebarWidthBeforeConsole <= 0)
                {
                    SetSidebarOpen(false);
                }
                else
                {
                    SidebarColumn.Width = new GridLength(_sidebarWidthBeforeConsole);
                    if (_siteMapMode && ActiveTab != null) siteMapView.Render(ActiveTab.RootNode, ActiveTab.CurrentNode);
                    else if (ActiveTab?.CurrentNode != null) FocusTreeOnNode(ActiveTab.CurrentNode);
                }
            }
        }
    }
}
