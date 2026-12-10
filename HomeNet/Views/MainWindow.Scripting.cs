using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using HomeNet.Parsing;
using HomeNet.Scripting;
using HomeNet.Scripting.Dom;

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
                Render = update => ApplyDomUpdate(tab, host!, update)
            });

            tab.Scripts = host;
            page.Events.Sink = host;
            host.Start();
            host.SetBackground(!ReferenceEquals(tab, ActiveTab));
            return host;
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
        private async void ApplyDomUpdate(BrowserTabState tab, PageScriptHost host, DomRenderUpdate update)
        {
            if (!ReferenceEquals(tab.Scripts, host) || host.IsDisposed) return;
            if (!_renderedPages.TryGetValue(tab, out RenderedPage? rendered) || rendered.Token.IsCancellationRequested) return;

            if (!string.IsNullOrWhiteSpace(update.Title) && update.Title != tab.Title)
            {
                UpdateScriptTitle(tab, update.Title);
            }

            if (update.Document != null)
            {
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
                    state.Scripts?.SetBackground(!ReferenceEquals(tabItem, browserTabControl.SelectedItem));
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
