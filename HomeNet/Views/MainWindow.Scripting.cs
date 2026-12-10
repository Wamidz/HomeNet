using System;
using System.Windows;
using System.Windows.Controls;
using HomeNet.Parsing;
using HomeNet.Scripting;

namespace HomeNet.Views
{
    // Page JavaScript: one PageScriptHost per page on screen, and the console panel in the sidebar.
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

        private PageScriptHost? StartScriptHost(BrowserTabState tab, ParsedPage page, string pageUrl, string? pageTitle, string? referrer)
        {
            if (!Uri.TryCreate(pageUrl, UriKind.Absolute, out Uri? pageUri)) return null;

            Size viewport = GetViewportSize(tab);
            PageScriptHost? host = null;
            host = new PageScriptHost(new PageScriptOptions
            {
                PageUri = pageUri,
                BaseUrl = page.BaseUrl,
                Document = page.Document,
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
                // No user gestures exist yet to tell a click-opened window from a pop-up, so all of them are blocked
                OpenWindow = url => tab.ConsoleLog.Add(ConsoleEntryKind.Warn, "Blocked a pop-up window: " + url)
            });

            tab.Scripts = host;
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
                host = StartScriptHost(tab, new ParsedPage { Document = DomNode.CreateDocument(), BaseUrl = rendered.Page.BaseUrl }, tab.CurrentUrl, tab.Title, string.Empty);
            }

            if (host == null)
            {
                tab.ConsoleLog.Add(ConsoleEntryKind.Input, code);
                tab.ConsoleLog.Add(ConsoleEntryKind.System, "This tab isn't showing a web page, so there is nothing to run the code in.");
                return;
            }
            host.EvaluateFromConsole(code);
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
