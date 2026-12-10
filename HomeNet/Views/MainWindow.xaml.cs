using HomeNet.Networking;
using HomeNet.Parsing;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace HomeNet.Views
{
    public partial class MainWindow : Window
    {
        private ScrollViewer _cachedScrollViewer = null;
        private const string HomeMenuUrl = "HomeMenu";

        // Browser settings: the search engine for omnibox searches (POST form field) and the start page's quick links
        private const string SearchEngineUrl = "https://html.duckduckgo.com/lite/";
        private const string SearchQueryField = "q";
        private static readonly (string Title, string Url)[] StartPageLinks =
        {
            ("DuckDuckGo Lite - Recommended Search Engine", SearchEngineUrl),
            ("Wikipedia — The Free Encyclopedia", "https://www.wikipedia.org/"),
            ("Svend's portfolio - Most Simple Test Case", "https://svend233.github.io/"),
            ("Browser Basics - HTML & CSS Reference", "https://wamidz.github.io/")
        };
        private const int MaxTreeHeaderLength = 34;
        private const double SiteMapSidebarWidth = 460;

        // Set while the code moves the tree selection, so it isn't mistaken for a user click
        private bool _suppressTreeSelection;
        private bool _siteMapMode;
        private bool _siteMapRefreshQueued;
        private double _sidebarWidthBeforeMap = 220;

        // Tabs with a page load in flight. The search bar / progress bar follow the ACTIVE tab's state,
        // so switching tabs mid-load can no longer leave the search bar disabled.
        private readonly HashSet<BrowserTabState> _loadingTabs = new HashSet<BrowserTabState>();

        // The parsed page each tab shows, kept so it can be laid out again (like a browser reflows) when the
        // viewer gets wider or narrower, or the zoom changes. Weak keys: a closed tab's entry disappears with it.
        private sealed class RenderedPage
        {
            public HomeNetParser Parser;
            public ParsedPage Page;
            public Action<string, Dictionary<string, string>, string> OnNavigate;
            public CancellationToken Token;
        }

        private readonly ConditionalWeakTable<BrowserTabState, RenderedPage> _renderedPages = new ConditionalWeakTable<BrowserTabState, RenderedPage>();
        private DispatcherTimer _relayoutTimer;

        public MainWindow()
        {
            InitializeComponent();
            InitializeSidebarTree();
            InitializeScripting();
            siteMapView.NodeClicked += ActivateSidebarNode;
            Loaded += MainWindow_Loaded;

            // Files dropped anywhere on the window open in new tabs. Preview events, so the omnibox and the
            // page viewer can't swallow the drop first; AllowDrop is inherited by every element in the window.
            AllowDrop = true;
            PreviewDragEnter += Window_PreviewDragOver;
            PreviewDragOver += Window_PreviewDragOver;
            PreviewDrop += Window_PreviewDrop;
            browserTabControl.SizeChanged += (sender, e) =>
            {
                if (e.WidthChanged) ScheduleRelayout();
            };
        }

        private BrowserTabState ActiveTab
        {
            get
            {
                if (browserTabControl?.SelectedItem is TabItem selectedItem)
                {
                    return selectedItem.Tag as BrowserTabState;
                }
                return null;
            }
        }

        private FlowDocumentScrollViewer ActiveViewer
        {
            get
            {
                if (browserTabControl?.SelectedItem is TabItem selectedItem)
                {
                    return selectedItem.Content as FlowDocumentScrollViewer;
                }
                return null;
            }
        }

        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            if (browserTabControl.Items.Count == 0)
            {
                CreateNewTabWithHomeMenu();
            }
        }

        private void InitializeSidebarTree()
        {
            // One tree per tab: the sidebar only ever holds the active tab's root node (see ShowTabTree)
            sidebarTreeView.Items.Clear();
        }

        // Creates the tab's own tree root. A tab opened from a link (middle-click) still gets its own tree;
        // the page it came from is only noted in the root's tooltip.
        private void RegisterTabInSidebar(BrowserTabState tabState, string initialUrl, string title, TreeViewItem openedFromNode = null)
        {
            var tabNode = new TreeViewItem
            {
                Tag = new PageNodeContext { Url = initialUrl, TabState = tabState },
                IsExpanded = true
            };
            SetNodeHeader(tabNode, title, initialUrl);

            if (openedFromNode?.Tag is PageNodeContext source)
            {
                tabNode.ToolTip = tabNode.ToolTip + "\nOpened from: " + (source.Title ?? source.Url);
            }

            tabState.RootNode = tabNode;
            SetCurrentNode(tabState, tabNode);
        }

        // Swaps the sidebar to show only the given tree root
        private void ShowTabTree(TreeViewItem root)
        {
            if (sidebarTreeView.Items.Count == 1 && sidebarTreeView.Items[0] == root) return;

            bool wasSuppressed = _suppressTreeSelection;
            _suppressTreeSelection = true;
            try
            {
                sidebarTreeView.Items.Clear();
                if (root != null)
                {
                    sidebarTreeView.Items.Add(root);
                }
            }
            finally
            {
                _suppressTreeSelection = wasSuppressed;
            }
        }

        // Returns the existing child of parentNode for this URL (same tab), or creates one. Prevents duplicate nodes.
        private TreeViewItem GetOrAddChildNode(TreeViewItem parentNode, BrowserTabState tabState, string childUrl, string childTitle, bool allowReuse = true)
        {
            if (allowReuse)
            {
                string key = NormalizeUrlForTree(childUrl);
                foreach (var existing in parentNode.Items.OfType<TreeViewItem>())
                {
                    if (existing.Tag is PageNodeContext ctx && ctx.TabState == tabState &&
                        existing != tabState.RootNode &&
                        NormalizeUrlForTree(ctx.Url) == key)
                    {
                        SetNodeHeader(existing, childTitle, childUrl);
                        return existing;
                    }
                }
            }

            var childNode = new TreeViewItem
            {
                Tag = new PageNodeContext { Url = childUrl, TabState = tabState }
            };
            SetNodeHeader(childNode, childTitle, childUrl);

            parentNode.Items.Add(childNode);
            ScheduleSiteMapRefresh();
            return childNode;
        }

        // Short header for a compact tree; the full title and URL go in the tooltip and in PageNodeContext
        private static void SetNodeHeader(TreeViewItem node, string title, string url)
        {
            string fullTitle = string.IsNullOrWhiteSpace(title) ? (url ?? string.Empty) : title.Trim();

            node.Header = fullTitle.Length > MaxTreeHeaderLength
                ? fullTitle.Substring(0, MaxTreeHeaderLength - 1) + "…"
                : fullTitle;

            node.ToolTip = string.IsNullOrEmpty(url) || url == HomeMenuUrl || url == fullTitle
                ? fullTitle
                : fullTitle + "\n" + url;

            if (node.Tag is PageNodeContext ctx)
            {
                ctx.Title = fullTitle;
                if (!string.IsNullOrEmpty(url))
                {
                    ctx.Url = url;
                }
            }
        }

        // Records which page a tab is showing; for the active tab, the sidebar follows it
        private void SetCurrentNode(BrowserTabState tab, TreeViewItem node)
        {
            if (tab == null) return;
            tab.CurrentNode = node;

            if (tab == ActiveTab)
            {
                FocusTreeOnNode(node);
            }
            else
            {
                ScheduleSiteMapRefresh();
            }
        }

        // Expands only the branch leading to the current page (plus that page's own links) and collapses the rest
        private void FocusTreeOnNode(TreeViewItem current)
        {
            if (current == null) return;

            var path = new HashSet<TreeViewItem>();
            TreeViewItem treeRoot = current;
            for (var n = current; n != null; n = n.Parent as TreeViewItem)
            {
                path.Add(n);
                treeRoot = n;
            }

            _suppressTreeSelection = true;
            try
            {
                // Show this tab's tree only, then expand just the branch leading to the current page
                ShowTabTree(treeRoot);
                treeRoot.IsExpanded = true;
                treeRoot.FontWeight = treeRoot == current ? FontWeights.Bold : FontWeights.Normal;
                ApplyTreeFocus(treeRoot, path, current);
                current.IsSelected = true;
            }
            finally
            {
                _suppressTreeSelection = false;
            }

            Dispatcher.BeginInvoke(new Action(() => current.BringIntoView()), DispatcherPriority.Background);
            ScheduleSiteMapRefresh();
        }

        private static void ApplyTreeFocus(TreeViewItem node, HashSet<TreeViewItem> path, TreeViewItem current)
        {
            foreach (var child in node.Items.OfType<TreeViewItem>())
            {
                child.IsExpanded = path.Contains(child);
                child.FontWeight = child == current ? FontWeights.Bold : FontWeights.Normal;
                ApplyTreeFocus(child, path, current);
            }
        }

        // Coalesces many tree changes into one 2D map redraw
        private void ScheduleSiteMapRefresh()
        {
            if (!_siteMapMode || _siteMapRefreshQueued) return;

            _siteMapRefreshQueued = true;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _siteMapRefreshQueued = false;
                if (_siteMapMode)
                {
                    siteMapView.Render(ActiveTab?.RootNode, ActiveTab?.CurrentNode);
                }
            }), DispatcherPriority.Background);
        }

        private void ToggleSiteMap_Click(object sender, RoutedEventArgs e)
        {
            if (_consoleMode) SetConsoleMode(false);
            FinishSidebarSlide();
            _siteMapMode = !_siteMapMode;

            if (_siteMapMode)
            {
                if (SidebarColumn.Width.Value > 0)
                {
                    _sidebarWidthBeforeMap = SidebarColumn.Width.Value;
                }
                SidebarColumn.Width = new GridLength(Math.Max(_sidebarWidthBeforeMap, SiteMapSidebarWidth));
                sidebarSplitter.Visibility = Visibility.Visible;

                sidebarTreeView.Visibility = Visibility.Collapsed;
                siteMapView.Visibility = Visibility.Visible;
                siteMapToggleButton.Content = "☰";
                siteMapToggleButton.ToolTip = "Show tree view";
                siteMapView.Render(ActiveTab?.RootNode, ActiveTab?.CurrentNode);
            }
            else
            {
                SidebarColumn.Width = new GridLength(_sidebarWidthBeforeMap);

                siteMapView.Visibility = Visibility.Collapsed;
                sidebarTreeView.Visibility = Visibility.Visible;
                siteMapToggleButton.Content = "🗺";
                siteMapToggleButton.ToolTip = "Show 2D map";

                if (ActiveTab?.CurrentNode != null)
                {
                    FocusTreeOnNode(ActiveTab.CurrentNode);
                }
            }
        }

        private static string NormalizeUrlForTree(string url)
        {
            if (string.IsNullOrEmpty(url)) return string.Empty;
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                // Ignore #fragments and trailing slashes so "site.com/" and "site.com" share one node
                return uri.GetLeftPart(UriPartial.Query).TrimEnd('/').ToLowerInvariant();
            }
            return url.TrimEnd('/').ToLowerInvariant();
        }

        // Resolves a link href against the page it was clicked on.
        private static string ResolveLinkUrl(string href, string basePageUrl)
        {
            if (string.IsNullOrEmpty(href) ||
                href.StartsWith("#") ||
                href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (href.StartsWith("//"))
            {
                // Protocol-relative links use the scheme of the page they're on
                string scheme = Uri.TryCreate(basePageUrl, UriKind.Absolute, out Uri pageUri) ? pageUri.Scheme : Uri.UriSchemeHttps;
                href = scheme + ":" + href;
            }

            if (Uri.TryCreate(href, UriKind.Absolute, out Uri absoluteUri))
            {
                return absoluteUri.ToString();
            }

            if (Uri.TryCreate(basePageUrl, UriKind.Absolute, out Uri baseUri) &&
                Uri.TryCreate(baseUri, href, out Uri combinedUri))
            {
                return combinedUri.ToString();
            }

            return null;
        }

        private void newTabButton_Click(object sender, RoutedEventArgs e)
        {
            CreateNewTabWithHomeMenu();
        }

        private void TabCloseButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button)
            {
                DependencyObject curr = button;
                while (curr != null && !(curr is TabItem))
                {
                    curr = VisualTreeHelper.GetParent(curr);
                }

                if (curr is TabItem tabItem)
                {
                    CloseTab(tabItem);
                }
            }
        }

        private void Border_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Middle && sender is Border border && border.TemplatedParent is TabItem tabItem)
            {
                CloseTab(tabItem);
                e.Handled = true;
            }
        }

        private void CloseTab(TabItem tabItem)
        {
            int index = browserTabControl.Items.IndexOf(tabItem);
            if (index != -1)
            {
                if (tabItem.Tag is BrowserTabState tabState)
                {
                    tabState.Cts?.Cancel(); // Cancel any background HTTP requests
                    tabState.Cts?.Dispose();
                    StopPageScripts(tabState);
                    _loadingTabs.Remove(tabState);

                    if (tabState.RootNode != null)
                    {
                        (tabState.RootNode.Parent as ItemsControl)?.Items.Remove(tabState.RootNode);
                    }

                    tabState.RootNode = null;
                    tabState.CurrentNode = null;
                    tabState.History.Clear();
                    ScheduleSiteMapRefresh();
                }

                InvalidateScrollViewerCache();

                if (tabItem.Content is FlowDocumentScrollViewer viewer)
                {
                    viewer.Document = null;
                }
                tabItem.Tag = null;
                tabItem.Content = null;

                browserTabControl.Items.Remove(tabItem);

                // Closing the last tab closes the browser, like other browsers
                if (browserTabControl.Items.Count == 0)
                {
                    Close();
                }
            }
        }

        private TabItem CreateNewTab(string initialUrl, string headerTitle = "New Tab", TreeViewItem parentNode = null)
        {
            var tabState = new BrowserTabState
            {
                Title = headerTitle
            };

            var tabItem = new TabItem
            {
                Header = headerTitle,
                Tag = tabState
            };

            var viewer = new FlowDocumentScrollViewer
            {
                Document = tabState.Document
            };
            viewer.PreviewMouseWheel += documentViewer_PreviewMouseWheel;
            viewer.PreviewMouseDown += DocumentViewer_PreviewMouseDown;

            tabItem.Content = viewer;
            browserTabControl.Items.Add(tabItem);
            browserTabControl.SelectedItem = tabItem;

            RegisterTabInSidebar(tabState, initialUrl, headerTitle, parentNode);

            // Automatically focus the search bar and highlight text for typing
            searchBar.Focus();
            searchBar.SelectAll();

            _ = LoadPageAsync(initialUrl, null, "GET", null, tabState);
            return tabItem;
        }

        private void DocumentViewer_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Middle)
            {
                DependencyObject current = e.OriginalSource as DependencyObject;
                Hyperlink targetLink = null;

                while (current != null)
                {
                    if (current is Hyperlink link)
                    {
                        targetLink = link;
                        break;
                    }

                    // Safely traverse up whether it's a visual or content element
                    if (current is Visual || current is System.Windows.Media.Media3D.Visual3D)
                    {
                        current = VisualTreeHelper.GetParent(current);
                    }
                    else if (current is FrameworkContentElement fce)
                    {
                        current = fce.Parent;
                    }
                    else if (current is FrameworkElement fe)
                    {
                        current = fe.Parent;
                    }
                    else
                    {
                        break;
                    }
                }

                if (targetLink != null)
                {
                    string url = string.Empty;

                    if (targetLink.NavigateUri != null)
                    {
                        url = targetLink.NavigateUri.ToString();
                    }
                    else if (targetLink.CommandParameter is string cmdParam)
                    {
                        url = cmdParam;
                    }

                    // Capture the source tab and page BEFORE CreateNewTab switches the active tab
                    var sourceTab = ActiveTab;
                    string resolvedUrl = ResolveLinkUrl(url, sourceTab?.CurrentUrl);
                    if (resolvedUrl != null && !MayOpenFromPage(resolvedUrl, sourceTab?.CurrentUrl))
                    {
                        e.Handled = true;
                        return;
                    }

                    if (resolvedUrl != null && HomeNetEngine.IsNonWebScheme(resolvedUrl, out string scheme))
                    {
                        OpenNonWebLink(resolvedUrl, scheme);
                        e.Handled = true;
                    }
                    else if (resolvedUrl != null)
                    {
                        CreateNewTab(resolvedUrl, resolvedUrl, sourceTab?.CurrentNode);
                        e.Handled = true;
                    }
                }
            }
        }

        private string GetPageTitle(string htmlContent, string url)
        {
            string pageTitle = ExtractHtmlTitle(htmlContent);
            if (string.IsNullOrWhiteSpace(pageTitle) || pageTitle.Contains("System.Windows"))
            {
                pageTitle = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : "Webpage";
            }
            return System.Net.WebUtility.HtmlDecode(pageTitle);
        }

        private void UpdateCurrentTabContent(string pageTitle, string url, BrowserTabState tab, TreeViewItem pageNode)
        {
            if (tab == null) return;

            tab.Title = pageTitle;
            tab.CurrentUrl = url;

            // Background tabs too, so a tab opened with middle-click shows its title once it has loaded
            if (FindTabItem(tab) is TabItem tabItem)
            {
                // Full title: the tab template trims it with "…" to fit the tab width
                tabItem.Header = pageTitle;
                tabItem.ToolTip = pageTitle;
            }

            // Only the node for this page gets renamed; the tab root keeps its own page's title
            if (pageNode != null)
            {
                SetNodeHeader(pageNode, pageTitle, url);
                ScheduleSiteMapRefresh();
            }
        }

        private TabItem FindTabItem(BrowserTabState tab)
        {
            return browserTabControl.Items.OfType<TabItem>().FirstOrDefault(item => item.Tag == tab);
        }

        private string ExtractHtmlTitle(string html)
        {
            try
            {
                int startIndex = html.IndexOf("<title>", StringComparison.OrdinalIgnoreCase);
                if (startIndex != -1)
                {
                    startIndex += 7;
                    int endIndex = html.IndexOf("</title>", startIndex, StringComparison.OrdinalIgnoreCase);
                    if (endIndex != -1)
                    {
                        string title = html.Substring(startIndex, endIndex - startIndex).Trim();
                        if (!string.IsNullOrEmpty(title) && !title.Contains("System.Windows"))
                        {
                            return title;
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        private TabItem CreateNewTabWithHomeMenu()
        {
            var tabState = new BrowserTabState
            {
                Title = "Home"
            };

            var tabItem = new TabItem
            {
                Header = "Home",
                Tag = tabState
            };

            var viewer = new FlowDocumentScrollViewer
            {
                Document = tabState.Document
            };
            viewer.PreviewMouseWheel += documentViewer_PreviewMouseWheel;
            viewer.PreviewMouseDown += DocumentViewer_PreviewMouseDown;

            tabItem.Content = viewer;
            browserTabControl.Items.Add(tabItem);
            browserTabControl.SelectedItem = tabItem;

            RegisterTabInSidebar(tabState, HomeMenuUrl, "Home");
            LoadHomeMenuIntoTab(tabState);

            // Automatically focus and highlight the search bar when opening the home tab
            searchBar.Focus();
            searchBar.SelectAll();

            return tabItem;
        }

        private void SidebarTreeView_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
        {
            if (_suppressTreeSelection) return;

            if (sidebarTreeView.SelectedItem is TreeViewItem item)
            {
                ActivateSidebarNode(item);
            }
        }

        // Shared by the tree and the 2D map: switch to the node's tab and open the node's page there
        private void ActivateSidebarNode(TreeViewItem item)
        {
            if (item?.Tag is not PageNodeContext context) return;

            if (browserTabControl.Items.Cast<TabItem>().FirstOrDefault(t => t.Tag == context.TabState) is TabItem tab)
            {
                browserTabControl.SelectedItem = tab;
                var tabState = context.TabState;

                // Clicking a node for a page that isn't on screen navigates the tab back to it
                if (tabState.CurrentNode != item)
                {
                    if (context.Url == HomeMenuUrl)
                    {
                        tabState.Cts?.Cancel();
                        LoadHomeMenuIntoTab(tabState);
                        SetCurrentNode(tabState, item);
                    }
                    else if (!string.IsNullOrEmpty(context.Url))
                    {
                        _ = LoadPageAsync(context.Url, null, "GET", null, tabState, null, item);
                    }
                }
                else
                {
                    FocusTreeOnNode(item);
                }
            }
            else
            {
                CreateNewTab(context.Url, context.Title ?? item.Header?.ToString() ?? context.Url);
            }
        }

        private void ToggleSidebar_Click(object sender, RoutedEventArgs e)
        {
            FinishSidebarSlide();
            bool isOpen = SidebarColumn.Width.Value > 0;
            SetSidebarOpen(!isOpen);
        }

        // Opens or fully closes the sidebar. Closed means zero width and a collapsed splitter, so it takes no space.
        private void SetSidebarOpen(bool open)
        {
            FinishSidebarSlide();

            if (open)
            {
                double width = _siteMapMode ? Math.Max(_sidebarWidthBeforeMap, SiteMapSidebarWidth) : _sidebarWidthBeforeMap;
                if (_consoleMode) width = Math.Max(width, ConsoleSidebarWidth);
                AnimateSidebarColumn(width);
                sidebarSplitter.Visibility = Visibility.Visible;

                if (ActiveTab?.CurrentNode != null)
                {
                    FocusTreeOnNode(ActiveTab.CurrentNode);
                }
            }
            else
            {
                // Remember a width the user dragged to (map mode uses its own wider size)
                if (!_siteMapMode && !_consoleMode && SidebarColumn.Width.Value > 0)
                {
                    _sidebarWidthBeforeMap = SidebarColumn.Width.Value;
                }

                // Slides shut; the splitter goes once the sidebar is fully closed
                AnimateSidebarColumn(0, () => sidebarSplitter.Visibility = Visibility.Collapsed);
            }
        }

        private void TopBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed)
            {
                this.DragMove();
            }
        }

        private void MinimizeWindow_Click(object sender, RoutedEventArgs e)
        {
            this.WindowState = WindowState.Minimized;
        }

        private void MaximizeWindow_Click(object sender, RoutedEventArgs e)
        {
            this.WindowState = this.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }

        private void CloseWindow_Click(object sender, RoutedEventArgs e)
        {
            this.Close();
        }

        private void LoadHomeMenuIntoTab(BrowserTabState tabState)
        {
            _renderedPages.Remove(tabState);
            StopPageScripts(tabState);
            tabState.Document.Blocks.Clear();
            tabState.Title = "Home";
            tabState.Favicon = null;

            // Centred search box and quick link cards (MainWindow.HomePage.cs)
            BuildHomePage(tabState);
            tabState.CurrentUrl = string.Empty;
            tabState.ShowingError = false;
            tabState.RetryLoad = null;
            searchBar.Text = string.Empty;
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            bool isCtrl = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
            bool isShift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
            bool isAlt = (Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.Alt;

            if (isCtrl)
            {
                switch (e.Key)
                {
                    case Key.T:
                        CreateNewTabWithHomeMenu();
                        searchBar.Focus();
                        e.Handled = true;
                        break;

                    case Key.W:
                        if (browserTabControl.SelectedItem is TabItem currentTab)
                        {
                            CloseTab(currentTab);
                        }
                        e.Handled = true;
                        break;

                    case Key.L:
                        searchBar.Focus();
                        searchBar.SelectAll();
                        e.Handled = true;
                        break;

                    case Key.Tab:
                        if (browserTabControl.Items.Count > 1)
                        {
                            int count = browserTabControl.Items.Count;
                            int nextIndex = isShift
                                ? (browserTabControl.SelectedIndex - 1 + count) % count
                                : (browserTabControl.SelectedIndex + 1) % count;

                            browserTabControl.SelectedIndex = nextIndex;
                        }
                        e.Handled = true;
                        break;

                    case Key.R:
                        ReloadActiveTab();
                        e.Handled = true;
                        break;

                    case Key.J when isShift:
                        SetConsoleMode(true);
                        e.Handled = true;
                        break;

                    case Key.Delete when isShift:
                        ClearSiteData();
                        e.Handled = true;
                        break;

                    // Page zoom: Ctrl + '+'/'=' or numpad +, Ctrl + '-' or numpad -, Ctrl + 0 resets
                    case Key.OemPlus:
                    case Key.Add:
                        StepZoom(+1);
                        e.Handled = true;
                        break;

                    case Key.OemMinus:
                    case Key.Subtract:
                        StepZoom(-1);
                        e.Handled = true;
                        break;

                    case Key.D0:
                    case Key.NumPad0:
                        SetZoom(ActiveViewer, DefaultZoom);
                        e.Handled = true;
                        break;
                }
            }
            else if (isAlt)
            {
                switch (e.SystemKey)
                {
                    case Key.Left:
                        backButton_Click(this, new RoutedEventArgs());
                        e.Handled = true;
                        break;

                    case Key.Right:
                        forwardButton_Click(this, new RoutedEventArgs());
                        e.Handled = true;
                        break;
                }
            }
            else if (e.Key == Key.F12)
            {
                SetConsoleMode(!_consoleMode);
                e.Handled = true;
            }
            else if (e.Key == Key.F5)
            {
                ReloadActiveTab();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape && ActiveTab != null && _loadingTabs.Contains(ActiveTab))
            {
                StopLoading(ActiveTab);
                e.Handled = true;
            }
        }

        private void browserTabControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            foreach (var item in browserTabControl.Items)
            {
                if (item is TabItem tabItem && tabItem.Tag is BrowserTabState tabState)
                {
                    if (tabItem.Content is FlowDocumentScrollViewer viewer)
                    {
                        if (tabItem == browserTabControl.SelectedItem)
                        {
                            if (viewer.Document == null)
                            {
                                viewer.Document = tabState.Document;
                            }
                        }
                        else
                        {
                            viewer.Document = null;
                        }
                    }
                }
            }

            InvalidateScrollViewerCache();

            UpdateLoadingUi();
            UpdateScriptTabs();

            // A tab laid out while it was in the background, or before a resize, catches up with the viewer size
            ScheduleRelayout();

            if (ActiveTab != null)
            {
                // A tab that is still loading shows the address it is going to
                string pending = _loadingTabs.Contains(ActiveTab) ? ActiveTab.PendingUrl : null;
                searchBar.Text = pending ?? ActiveTab.CurrentUrl ?? string.Empty;
                UpdateNavigationButtons();

                if (ActiveTab.CurrentNode != null)
                {
                    FocusTreeOnNode(ActiveTab.CurrentNode);
                }
            }
        }

        private async void searchButton_Click(object sender, RoutedEventArgs e)
        {
            if (ActiveTab != null && _loadingTabs.Contains(ActiveTab))
            {
                StopLoading(ActiveTab);
                return;
            }

            await ProcessOmniboxInputAsync(searchBar.Text);
        }

        private async void searchBar_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                await ProcessOmniboxInputAsync(searchBar.Text);
            }
        }

        private async Task ProcessOmniboxInputAsync(string input)
        {
            input = input.Trim();
            if (string.IsNullOrEmpty(input)) return;

            // A path on disk (C:\..., "C:\..." from Explorer's Copy as path, \\server\share, file:///...)
            if (LocalFileLoader.TryGetFileUrl(input, out string fileUrl))
            {
                await LoadPageAsync(fileUrl, null, "GET", null, ActiveTab);
                return;
            }

            string targetUrl = string.Empty;
            string method = "GET";
            Dictionary<string, string> postData = null;

            if (input.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                input.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                targetUrl = input;
            }
            else if (LooksLikeAddress(input, out bool isLocal))
            {
                // Local machines and IP addresses usually don't have certificates, so they default to plain HTTP
                targetUrl = (isLocal ? "http://" : "https://") + input;
            }
            else
            {
                targetUrl = SearchEngineUrl;
                method = "POST";
                postData = new Dictionary<string, string>
                {
                    { SearchQueryField, input }
                };
            }

            // Typed URLs and searches have no source page, so they nest under the tab root
            await LoadPageAsync(targetUrl, postData, method, null, ActiveTab);
        }

        // "example.com/page", "localhost:8080", "192.168.1.10" are addresses; anything with spaces or without a dot is a search
        private static bool LooksLikeAddress(string input, out bool isLocal)
        {
            isLocal = false;
            if (input.Any(char.IsWhiteSpace)) return false;
            if (!Uri.TryCreate("http://" + input, UriKind.Absolute, out Uri uri)) return false;

            string host = uri.Host;
            if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                System.Net.IPAddress.TryParse(host.Trim('[', ']'), out _))
            {
                isLocal = true;
                return true;
            }

            return host.Contains('.') && !host.EndsWith(".") && !host.StartsWith(".");
        }

        // Size of the page area in CSS pixels, so pages lay out for the real window (@media rules, table widths, image sizes).
        // Zooming in makes CSS pixels bigger, so the page sees a narrower viewport, like in other browsers.
        private Size GetViewportSize(BrowserTabState tab)
        {
            FlowDocumentScrollViewer viewer = browserTabControl.Items.OfType<TabItem>().FirstOrDefault(item => item.Tag == tab)?.Content as FlowDocumentScrollViewer;
            if (viewer == null || viewer.ActualWidth <= 0) viewer = ActiveViewer;

            if (viewer != null && viewer.ActualWidth > 0)
            {
                double zoom = viewer.Zoom > 0 ? viewer.Zoom / 100.0 : 1.0;
                return new Size(viewer.ActualWidth / zoom, viewer.ActualHeight / zoom);
            }
            return new Size(ActualWidth, ActualHeight);
        }

        // Resizing fires many events; lay the page out once the size has settled
        private void ScheduleRelayout()
        {
            if (_relayoutTimer == null)
            {
                _relayoutTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
                _relayoutTimer.Tick += (sender, e) =>
                {
                    _relayoutTimer.Stop();
                    RelayoutActiveTab();
                };
            }

            _relayoutTimer.Stop();
            _relayoutTimer.Start();
        }

        // Lays the active tab's page out again for the current viewer width (tables, rows, centering, @media),
        // without downloading anything, and keeps the reader at the same place in the page.
        private void RelayoutActiveTab()
        {
            BrowserTabState tab = ActiveTab;
            FlowDocumentScrollViewer viewer = ActiveViewer;
            if (tab == null || viewer == null || viewer.ActualWidth <= 0 || _loadingTabs.Contains(tab)) return;
            if (!_renderedPages.TryGetValue(tab, out RenderedPage rendered) || rendered.Token.IsCancellationRequested) return;

            Size viewport = GetViewportSize(tab);
            if (Math.Abs(viewport.Width - rendered.Page.ViewportWidth) < 2) return;

            ScrollViewer scroller = GetVisualChild<ScrollViewer>(viewer);
            double position = scroller != null && scroller.ExtentHeight > 0 ? scroller.VerticalOffset / scroller.ExtentHeight : 0;

            rendered.Page.ViewportWidth = viewport.Width;
            rendered.Page.ViewportHeight = viewport.Height;
            tab.Scripts?.SetViewport(viewport.Width, viewport.Height);
            rendered.Parser.Render(rendered.Page, tab.Document, rendered.OnNavigate, rendered.Token);
            InvalidateScrollViewerCache();

            if (position > 0)
            {
                // The new layout has its own height; restore the same relative position once it is measured
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                {
                    ScrollViewer newScroller = GetVisualChild<ScrollViewer>(viewer);
                    newScroller?.ScrollToVerticalOffset(position * newScroller.ExtentHeight);
                }));
            }
        }

        private void backButton_Click(object sender, RoutedEventArgs e)
        {
            var tab = ActiveTab;
            if (tab != null) NavigateHistory(tab, tab.HistoryIndex - 1);
        }

        private void forwardButton_Click(object sender, RoutedEventArgs e)
        {
            var tab = ActiveTab;
            if (tab != null) NavigateHistory(tab, tab.HistoryIndex + 1);
        }

        // Loads a history entry. HistoryIndex only moves once the load has finished (see LoadPageAsync),
        // so a failed or cancelled Back no longer leaves the tab pointing at the wrong entry.
        private void NavigateHistory(BrowserTabState tab, int index)
        {
            if (tab == null || index < 0 || index >= tab.History.Count) return;

            HistoryEntry entry = tab.History[index];
            if (TryNavigateWithinPage(tab, index)) return;
            if (!ConfirmResend(entry)) return;

            _ = LoadPageAsync(entry.Url, entry.PostData, entry.Method, index, tab);
        }

        // Sending a form again can repeat what it did (an order, a post), so ask first, like other browsers.
        // Omnibox searches are our own POSTs to the search engine and are safe to repeat.
        private bool ConfirmResend(HistoryEntry entry)
        {
            if (!string.Equals(entry.Method, "POST", StringComparison.OrdinalIgnoreCase) || entry.PostData == null) return true;
            if (NormalizeUrlForTree(entry.Url) == NormalizeUrlForTree(SearchEngineUrl)) return true;

            MessageBoxResult answer = MessageBox.Show(this,
                "This page was made from information you sent in a form. Send it again?\n\nAnything the form did, such as a purchase or a post, may happen twice.",
                "Send form again?", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            return answer == MessageBoxResult.Yes;
        }

        // F5 / Ctrl+R: retry a failed load, otherwise reload the history entry on screen
        private void ReloadActiveTab()
        {
            var tab = ActiveTab;
            if (tab == null) return;

            if (tab.ShowingError && tab.RetryLoad != null)
            {
                _ = tab.RetryLoad();
                return;
            }

            if (string.IsNullOrWhiteSpace(tab.CurrentUrl)) return; // the Home menu

            if (tab.HistoryIndex >= 0 && tab.HistoryIndex < tab.History.Count &&
                NormalizeUrlForTree(tab.History[tab.HistoryIndex].Url) == NormalizeUrlForTree(tab.CurrentUrl))
            {
                NavigateHistory(tab, tab.HistoryIndex);
                return;
            }

            _ = LoadPageAsync(tab.CurrentUrl, null, "GET", null, tab);
        }

        // Esc or the Stop button: cancel the load and keep the page that is on screen
        private void StopLoading(BrowserTabState tab)
        {
            if (tab == null || !_loadingTabs.Contains(tab)) return;

            tab.Cts?.Cancel();
            _loadingTabs.Remove(tab);
            tab.PendingUrl = null;

            if (ActiveTab == tab)
            {
                UpdateLoadingUi();
                searchBar.Text = tab.CurrentUrl ?? string.Empty;
            }
        }

        /// <param name="historyIndex">Back / Forward / Reload: the history entry being loaded. Null for a new navigation.</param>
        /// <param name="parentNode">Sidebar node of the page the navigation came from. Null means the tab root.</param>
        /// <param name="targetNode">An existing sidebar node to load into (sidebar clicks), instead of creating one.</param>
        private async Task LoadPageAsync(string url, Dictionary<string, string> postData = null, string method = "GET", int? historyIndex = null, BrowserTabState targetTab = null, TreeViewItem parentNode = null, TreeViewItem targetNode = null)
        {
            var tab = targetTab ?? ActiveTab;
            if (tab == null)
            {
                var newTab = CreateNewTabWithHomeMenu();
                tab = newTab.Tag as BrowserTabState;
            }

            // "Open with default app" / "Show in File Explorer" on a local file's info page
            if (IsLocalFileAction(url))
            {
                RunLocalFileAction(url);
                return;
            }

            bool isLocalFile = LocalFileLoader.IsFileUrl(url);

            // mailto:, tel: and similar links never go over HTTP and leave the tab as it is
            if (!isLocalFile && HomeNetEngine.IsNonWebScheme(url, out string scheme))
            {
                OpenNonWebLink(url, scheme);
                return;
            }

            tab.Cts?.Cancel();
            tab.Cts?.Dispose();
            var loadCts = new CancellationTokenSource();
            tab.Cts = loadCts;
            var cancellationToken = loadCts.Token;
            var timer = Stopwatch.StartNew();

            // Tracks the URL after any redirects, so the tree and relative links use the real page address
            string finalUrl = url;

            try
            {
                InvalidateScrollViewerCache();

                _loadingTabs.Add(tab);
                tab.PendingUrl = url;
                if (ActiveTab == tab)
                {
                    UpdateLoadingUi();
                    searchBar.Text = url;
                }

                // tab.CurrentUrl stays the page on screen until this load succeeds (Stop and middle-click rely on it)
                HomeNetEngine engine = new HomeNetEngine(
                    statusMessage => renderFieldStatus(statusMessage),
                    newUrl =>
                    {
                        finalUrl = newUrl;
                        if (!ReferenceEquals(tab.Cts, loadCts)) return;
                        tab.PendingUrl = newUrl;
                        if (ActiveTab == tab)
                        {
                            searchBar.Text = newUrl;
                        }
                    }
                );

                // The token stops DNS, connect, TLS and the download itself when the tab navigates away or closes
                HomeNetResponse response = isLocalFile
                    ? await LocalFileLoader.LoadAsync(url, cancellationToken)
                    : await engine.FetchPageAsync(url, postData, method, 0, cancellationToken);
                TimeSpan fetchTime = timer.Elapsed;
                cancellationToken.ThrowIfCancellationRequested();
                finalUrl = response.Url ?? finalUrl;

                if (response.Kind == ResponseKind.Download)
                {
                    // A file, not a page: the tab keeps what it shows and the file goes to the Downloads folder
                    if (ActiveTab == tab)
                    {
                        searchBar.Text = tab.CurrentUrl ?? string.Empty;
                    }
                    StartDownload(finalUrl, response);
                    return;
                }

                string htmlBody = response.Kind switch
                {
                    ResponseKind.Image => BuildImagePage(finalUrl),
                    ResponseKind.Text => BuildPlainTextPage(finalUrl, response.Text),
                    _ => response.Text ?? string.Empty
                };

                string pageTitle = GetPageTitle(htmlBody, finalUrl);
                string referrer = tab.ShowingError ? string.Empty : tab.CurrentUrl ?? string.Empty;

                // Parse HTML and wait for stylesheets without blocking the window
                HomeNetParser parser = new HomeNetParser();
                Size viewport = GetViewportSize(tab);
                ParsedPage parsedPage = await parser.ParseAsync(htmlBody, finalUrl, cancellationToken, viewport.Width, viewport.Height);
                cancellationToken.ThrowIfCancellationRequested();

                // Resolve the sidebar node only after a successful fetch and parse, so failed or cancelled loads leave no nodes behind
                TreeViewItem pageNode = ResolvePageNode(tab, finalUrl, pageTitle, method, historyIndex, parentNode, targetNode);
                SetCurrentNode(tab, pageNode);

                Action<string, Dictionary<string, string>, string> onNavigate = async (clickedUrl, formData, httpMethod) =>
                {
                    string targetUrl = ResolveLinkUrl(clickedUrl, finalUrl);
                    if (targetUrl == null || !MayOpenFromPage(targetUrl, finalUrl)) return;

                    // pageNode is captured per rendered page, so the click nests under the page it was clicked on
                    await LoadPageAsync(targetUrl, formData, httpMethod, null, tab, pageNode);
                };

                try
                {
                    parser.Render(parsedPage, tab.Document, onNavigate, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Reported as "couldn't display", not as a network error
                    throw new PageRenderException(ex);
                }
                _renderedPages.AddOrUpdate(tab, new RenderedPage { Parser = parser, Page = parsedPage, OnNavigate = onNavigate, Token = cancellationToken });

                // The tab's site icon (MainWindow.Favicons.cs); the globe shows until it has loaded
                StartFaviconLoad(tab, parsedPage, finalUrl, cancellationToken);

                // The page is on screen; its scripts start on their own thread (images and scripts load in parallel)
                if (response.Kind == ResponseKind.Html)
                {
                    StartPageScripts(tab, parsedPage, finalUrl, pageTitle, referrer);
                }
                else
                {
                    StopPageScripts(tab);
                }

                LogPageTimings(finalUrl, htmlBody.Length, fetchTime, parsedPage, timer.Elapsed, tab);

                tab.ShowingError = false;
                tab.RetryLoad = null;
                UpdateCurrentTabContent(pageTitle, finalUrl, tab, pageNode);
                RecordHistory(tab, finalUrl, method, postData, pageNode, historyIndex);
                UpdateNavigationButtons();
            }
            catch (OperationCanceledException)
            {

            }
            catch (Exception ex)
            {
                // A load that was already replaced by a newer one (or stopped) must not overwrite the page with its error
                if (!cancellationToken.IsCancellationRequested)
                {
                    // Like other browsers, a failed navigation gets its own history entry, so Back returns to the
                    // page before it and Reload / "Try again" repeats exactly this request
                    int entryIndex = RecordHistory(tab, finalUrl, method, postData, null, historyIndex);
                    ShowErrorPage(tab, finalUrl, ex, () => LoadPageAsync(url, postData, method, entryIndex, tab, parentNode, targetNode));
                    UpdateNavigationButtons();
                }
            }
            finally
            {
                // A newer load on this tab replaced tab.Cts; only the latest load may clear the loading state
                if (ReferenceEquals(tab.Cts, loadCts))
                {
                    _loadingTabs.Remove(tab);
                    tab.PendingUrl = null;
                    if (ActiveTab == tab)
                    {
                        UpdateLoadingUi();
                    }
                }
            }
        }

        // New navigation: drop the forward entries and append. History navigation: move to that entry.
        // Returns the index of the entry now on screen.
        private static int RecordHistory(BrowserTabState tab, string url, string method, Dictionary<string, string> postData, TreeViewItem node, int? historyIndex)
        {
            if (historyIndex.HasValue && historyIndex.Value >= 0 && historyIndex.Value < tab.History.Count)
            {
                HistoryEntry entry = tab.History[historyIndex.Value];
                entry.Url = url;          // the address after redirects
                if (node != null) entry.Node = node;
                // A fresh load: the entry belongs to the new page, not to the script host that pushed it
                entry.ScriptHost = null;
                entry.StateId = 0;
                tab.HistoryIndex = historyIndex.Value;
                return tab.HistoryIndex;
            }

            if (tab.HistoryIndex < tab.History.Count - 1 && tab.HistoryIndex >= 0)
            {
                tab.History.RemoveRange(tab.HistoryIndex + 1, tab.History.Count - (tab.HistoryIndex + 1));
            }

            tab.History.Add(new HistoryEntry
            {
                Url = url,
                Method = method,
                PostData = postData,
                Node = node
            });
            tab.HistoryIndex = tab.History.Count - 1;
            return tab.HistoryIndex;
        }

        // Replaces the tab's content with a readable error page and a "Try again" link
        private void ShowErrorPage(BrowserTabState tab, string url, Exception error, Func<Task> retry)
        {
            _renderedPages.Remove(tab);
            StopPageScripts(tab);
            tab.Favicon = null;

            string host = Uri.TryCreate(url, UriKind.Absolute, out Uri uri) ? uri.Host : url;
            (string heading, string explanation) = DescribeError(error, host);

            FlowDocument doc = tab.Document;
            doc.Blocks.Clear();
            doc.Background = Brushes.White;
            doc.Foreground = Brushes.Black;

            var headingParagraph = new Paragraph(new Run(heading))
            {
                FontSize = 22,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 30, 0, 10)
            };
            doc.Blocks.Add(headingParagraph);

            doc.Blocks.Add(new Paragraph(new Run(explanation)) { FontSize = 14, Margin = new Thickness(0, 0, 0, 10) });
            doc.Blocks.Add(new Paragraph(new Run(url)) { FontSize = 12, Foreground = Brushes.Gray, Margin = new Thickness(0, 0, 0, 20) });

            var retryLink = new Hyperlink(new Run("Try again"))
            {
                Command = new Commands.NavigationCommand(url, target => { _ = retry(); })
            };
            doc.Blocks.Add(new Paragraph(retryLink) { FontSize = 14, Margin = new Thickness(0, 0, 0, 30) });

            Exception detail = error is PageRenderException ? error.InnerException ?? error : error;
            doc.Blocks.Add(new Paragraph(new Run($"{detail.GetType().Name}: {detail.Message}"))
            {
                FontSize = 11,
                Foreground = Brushes.Gray
            });

            tab.ShowingError = true;
            tab.RetryLoad = retry;
            UpdateCurrentTabContent(host, url, tab, null);

            if (ActiveTab == tab)
            {
                searchBar.Text = url;
            }
        }

        private static (string Heading, string Explanation) DescribeError(Exception error, string host)
        {
            switch (error)
            {
                case PageRenderException:
                    return ("HomeNet couldn't display this page",
                            "The page downloaded, but the renderer ran into an error while laying it out.");
                case TimeoutException:
                    return ($"{host} took too long to respond",
                            "The server didn't answer within 30 seconds. It may be down or overloaded.");
                case System.Security.Authentication.AuthenticationException:
                    return ("This connection isn't secure",
                            $"HomeNet couldn't set up a trusted connection to {host}, so it didn't load the page. The certificate may be invalid or expired, or something may be intercepting the connection.");
                case ResponseTooLargeException:
                    return ("This page is too large", error.Message);
                case NotSupportedException:
                    return ("HomeNet can't open this address", error.Message);
                case UriFormatException:
                    return ("That address isn't valid", error.Message);
            }

            if ((error as System.Net.Sockets.SocketException ?? error.InnerException as System.Net.Sockets.SocketException) is System.Net.Sockets.SocketException socketError)
            {
                switch (socketError.SocketErrorCode)
                {
                    case System.Net.Sockets.SocketError.HostNotFound:
                    case System.Net.Sockets.SocketError.NoData:
                    case System.Net.Sockets.SocketError.TryAgain:
                        return ($"Can't find {host}",
                                "The address couldn't be looked up. Check the spelling, or your internet connection.");
                    case System.Net.Sockets.SocketError.ConnectionRefused:
                        return ($"{host} refused to connect",
                                "The server is reachable but isn't accepting connections on this port.");
                    case System.Net.Sockets.SocketError.NetworkDown:
                    case System.Net.Sockets.SocketError.NetworkUnreachable:
                    case System.Net.Sockets.SocketError.HostUnreachable:
                        return ("You seem to be offline", "HomeNet couldn't reach the network. Check your connection.");
                    case System.Net.Sockets.SocketError.ConnectionReset:
                        return ($"The connection to {host} was reset", "The server closed the connection before the page arrived.");
                }
            }

            if (error is System.IO.IOException)
            {
                return ($"The connection to {host} broke", error.Message);
            }

            return ("Couldn't load this page", error.Message);
        }

        // Shown when a link points at an image rather than a page
        private static string BuildImagePage(string url)
        {
            string name = System.Net.WebUtility.HtmlEncode(GetFileNameFromUrl(url));
            string src = System.Net.WebUtility.HtmlEncode(url);
            return $"<!DOCTYPE html><html><head><title>{name}</title></head><body style=\"margin:0;text-align:center\"><img src=\"{src}\" alt=\"{name}\"></body></html>";
        }

        // text/plain, JSON, XML and non-HTML error bodies are shown as they are
        private static string BuildPlainTextPage(string url, string text)
        {
            string name = System.Net.WebUtility.HtmlEncode(GetFileNameFromUrl(url));
            string body = System.Net.WebUtility.HtmlEncode(text ?? string.Empty);
            return $"<!DOCTYPE html><html><head><title>{name}</title></head><body><pre style=\"white-space:pre-wrap\">{body}</pre></body></html>";
        }

        private static string GetFileNameFromUrl(string url)
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out Uri uri))
            {
                string last = Uri.UnescapeDataString(uri.Segments.LastOrDefault() ?? string.Empty).Trim('/');
                return last.Length > 0 ? last : uri.Host;
            }
            return url ?? string.Empty;
        }

        // Saves a non-page response to Downloads in the background and says so when it's done
        private async void StartDownload(string url, HomeNetResponse response)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri uri)) return;

            string size = response.ContentLength.HasValue ? $" ({FormatBytes(response.ContentLength.Value)})" : string.Empty;
            Debug.WriteLine($"[HomeNet download] {url}{size}");

            try
            {
                string path = await DownloadManager.DownloadAsync(uri);

                MessageBoxResult answer = MessageBox.Show(this,
                    $"Saved {System.IO.Path.GetFileName(path)}{size} to your Downloads folder.\n\nShow it in File Explorer?",
                    "Download complete", MessageBoxButton.YesNo, MessageBoxImage.Information);

                if (answer == MessageBoxResult.Yes)
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Couldn't download {uri.Host}{uri.AbsolutePath}\n\n{ex.Message}",
                    "Download failed", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes >= 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024 * 1024):0.0} GB";
            if (bytes >= 1024 * 1024) return $"{bytes / (1024.0 * 1024):0.0} MB";
            if (bytes >= 1024) return $"{bytes / 1024.0:0} KB";
            return $"{bytes} bytes";
        }

        // mailto: / tel: go to the app Windows has registered for them, after asking. Other schemes are ignored.
        private void OpenNonWebLink(string url, string scheme)
        {
            if ((scheme is "mailto" or "tel" or "sms" or "callto") && Uri.TryCreate(url, UriKind.Absolute, out Uri uri))
            {
                MessageBoxResult answer = MessageBox.Show(this, $"Open this link in another app?\n\n{uri.AbsoluteUri}",
                    "Open external link", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (answer != MessageBoxResult.Yes) return;

                try
                {
                    Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, $"No app is set up to open {scheme}: links.\n\n{ex.Message}",
                        "HomeNet", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                return;
            }

            Debug.WriteLine($"[HomeNet] Ignored {scheme}: link {url}");
        }

        private const int MaxDroppedFiles = 20;

        private void Window_PreviewDragOver(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effects = DragDropEffects.Copy;
                e.Handled = true;
            }
        }

        // Every dropped file or folder opens in its own new tab, whatever kind of file it is
        private void Window_PreviewDrop(object sender, DragEventArgs e)
        {
            if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0) return;
            e.Handled = true;
            Activate();

            foreach (string path in paths.Take(MaxDroppedFiles))
            {
                if (LocalFileLoader.TryGetFileUrl(path, out string fileUrl))
                {
                    string name = System.IO.Path.GetFileName(path.TrimEnd('\\', '/'));
                    CreateNewTab(fileUrl, string.IsNullOrEmpty(name) ? path : name);
                }
            }
        }

        private static bool IsLocalFileAction(string url)
        {
            return url != null &&
                   (url.StartsWith(LocalFileLoader.OpenActionPrefix, StringComparison.OrdinalIgnoreCase) ||
                    url.StartsWith(LocalFileLoader.RevealActionPrefix, StringComparison.OrdinalIgnoreCase));
        }

        // Web pages must not open files on the user's disk (like every browser). Only a page that was itself
        // opened from disk (a dropped HTML file, a folder listing, a file info page) may link to local files.
        private static bool MayOpenFromPage(string targetUrl, string sourcePageUrl)
        {
            bool targetIsLocal = LocalFileLoader.IsFileUrl(targetUrl) || IsLocalFileAction(targetUrl);
            return !targetIsLocal || LocalFileLoader.IsFileUrl(sourcePageUrl);
        }

        private void RunLocalFileAction(string url)
        {
            bool open = url.StartsWith(LocalFileLoader.OpenActionPrefix, StringComparison.OrdinalIgnoreCase);
            string fileUrl = url.Substring(open ? LocalFileLoader.OpenActionPrefix.Length : LocalFileLoader.RevealActionPrefix.Length);

            string path;
            try
            {
                path = LocalFileLoader.ToLocalPath(fileUrl);
            }
            catch (UriFormatException)
            {
                return;
            }

            try
            {
                if (!open)
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
                    return;
                }

                if (LocalFileLoader.IsExecutable(path))
                {
                    MessageBoxResult answer = MessageBox.Show(this,
                        $"{System.IO.Path.GetFileName(path)} can run programs on your computer. Only open it if you trust where it came from.\n\nOpen it anyway?",
                        "Open program?", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
                    if (answer != MessageBoxResult.Yes) return;
                }

                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Couldn't open {path}\n\n{ex.Message}", "HomeNet", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        // Search button doubles as Stop while the tab on screen is loading. The omnibox stays usable, so typing a
        // new address during a slow load simply replaces it.
        private void UpdateLoadingUi()
        {
            bool loading = ActiveTab != null && _loadingTabs.Contains(ActiveTab);
            searchButton.IsEnabled = true;
            searchBar.IsEnabled = true;
            searchButton.Content = loading ? "Stop" : "Search";
            searchButton.ToolTip = loading ? "Stop loading (Esc)" : null;
            loadingProgressBar.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        }

        // Writes one line per page load to the Visual Studio Output window (Debug builds), e.g.
        // [HomeNet perf] en.wikipedia.org 412 KB | fetch 640 ms | html 85 ms | css 3 files, wait 310 ms, parse 120 ms | build 450 ms | layout 900 ms | total 2505 ms
        // "layout" is WPF measuring and drawing the new document; it is only measured for the tab on screen.
        private void LogPageTimings(string url, int htmlLength, TimeSpan fetchTime, ParsedPage page, TimeSpan elapsedBeforeLayout, BrowserTabState tab)
        {
            string host = Uri.TryCreate(url, UriKind.Absolute, out Uri uri) ? uri.Host : url;
            string summary = $"[HomeNet perf] {host} {htmlLength / 1024:N0} KB | fetch {fetchTime.TotalMilliseconds:N0} ms" +
                             $" | html {page.HtmlParseTime.TotalMilliseconds:N0} ms" +
                             $" | css {page.StylesheetCount} files, wait {page.StylesheetWaitTime.TotalMilliseconds:N0} ms, parse {page.CssParseTime.TotalMilliseconds:N0} ms" +
                             $" | build {page.RenderTime.TotalMilliseconds:N0} ms";

            if (ActiveTab != tab)
            {
                Debug.WriteLine($"{summary} | total {elapsedBeforeLayout.TotalMilliseconds:N0} ms (background tab)");
                return;
            }

            var layoutTimer = Stopwatch.StartNew();
            // Loaded priority runs after the dispatcher has done layout and rendering for the new content
            Dispatcher.BeginInvoke(new Action(() =>
            {
                TimeSpan layout = layoutTimer.Elapsed;
                Debug.WriteLine($"{summary} | layout {layout.TotalMilliseconds:N0} ms | total {(elapsedBeforeLayout + layout).TotalMilliseconds:N0} ms");
            }), DispatcherPriority.Loaded);
        }

        // Decides which sidebar node a successfully loaded page belongs to.
        private TreeViewItem ResolvePageNode(BrowserTabState tab, string pageUrl, string pageTitle, string method, int? historyIndex, TreeViewItem parentNode, TreeViewItem targetNode)
        {
            // Sidebar click: reuse the clicked node
            if (targetNode != null)
            {
                return targetNode;
            }

            // Back / Forward / Reload: return to the node stored with the history entry
            if (historyIndex.HasValue &&
                historyIndex.Value >= 0 && historyIndex.Value < tab.History.Count &&
                tab.History[historyIndex.Value].Node != null)
            {
                return tab.History[historyIndex.Value].Node;
            }

            if (tab.RootNode == null)
            {
                return null;
            }

            // First page of a tab opened directly on a URL: the tab root IS that page
            bool rootIsHomeMenu = tab.RootNode.Tag is PageNodeContext rootCtx && rootCtx.Url == HomeMenuUrl;
            // (failed loads leave history entries without a node, so they don't count as a first page)
            if (parentNode == null && tab.History.All(entry => entry.Node == null) && !rootIsHomeMenu)
            {
                return tab.RootNode;
            }

            // POST results (searches, forms) are distinct pages even at the same URL, so never merge them
            bool allowReuse = !string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase);
            return GetOrAddChildNode(parentNode ?? tab.RootNode, tab, pageUrl, pageTitle, allowReuse);
        }

        private void documentViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            var viewer = ActiveViewer;

            // Ctrl + wheel zooms the page instead of scrolling it
            if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                if (viewer != null && e.Delta != 0)
                {
                    StepZoom(e.Delta > 0 ? +1 : -1);
                }
                e.Handled = true;
                return;
            }

            if (viewer != null)
            {
                if (_cachedScrollViewer == null)
                {
                    _cachedScrollViewer = GetVisualChild<ScrollViewer>(viewer);
                }

                if (_cachedScrollViewer != null)
                {
                    double scrollSpeedMultiplier = 1.5;
                    double newOffset = _cachedScrollViewer.VerticalOffset - (e.Delta * scrollSpeedMultiplier);

                    if (newOffset < 0) newOffset = 0;
                    if (newOffset > _cachedScrollViewer.ScrollableHeight) newOffset = _cachedScrollViewer.ScrollableHeight;

                    _cachedScrollViewer.ScrollToVerticalOffset(newOffset);
                    e.Handled = true;
                }
            }
        }

        // Browser-style zoom levels (percent). Zoom lives on each tab's own FlowDocumentScrollViewer,
        // so it is per-tab and survives hibernation (only viewer.Document is nulled).
        private const double DefaultZoom = 100;
        private static readonly double[] ZoomLevels = { 25, 33, 50, 67, 75, 80, 90, 100, 110, 125, 150, 175, 200, 250, 300, 400, 500 };

        private void StepZoom(int direction)
        {
            var viewer = ActiveViewer;
            if (viewer == null) return;

            double current = viewer.Zoom;
            double target = current;

            if (direction > 0)
            {
                foreach (var level in ZoomLevels)
                {
                    if (level > current + 0.5) { target = level; break; }
                }
            }
            else
            {
                for (int i = ZoomLevels.Length - 1; i >= 0; i--)
                {
                    if (ZoomLevels[i] < current - 0.5) { target = ZoomLevels[i]; break; }
                }
            }

            SetZoom(viewer, target);
        }

        private void SetZoom(FlowDocumentScrollViewer viewer, double zoom)
        {
            if (viewer == null) return;

            // The viewer's defaults (20-200%) are narrower than our steps, so widen them before setting Zoom
            viewer.MinZoom = ZoomLevels[0];
            viewer.MaxZoom = ZoomLevels[ZoomLevels.Length - 1];
            viewer.Zoom = zoom;

            // Zoom changes the size of a CSS pixel, so the page reflows for its new viewport width
            ScheduleRelayout();
        }

        private void InvalidateScrollViewerCache()
        {
            _cachedScrollViewer = null;
        }

        private static T GetVisualChild<T>(DependencyObject parent) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T typedChild)
                {
                    return typedChild;
                }
                var result = GetVisualChild<T>(child);
                if (result != null)
                {
                    return result;
                }
            }
            return null;
        }

        private void UpdateNavigationButtons()
        {
            var tab = ActiveTab;
            if (tab != null)
            {
                backButton.IsEnabled = tab.HistoryIndex > 0;
                forwardButton.IsEnabled = tab.HistoryIndex < tab.History.Count - 1;
            }
            else
            {
                backButton.IsEnabled = false;
                forwardButton.IsEnabled = false;
            }
        }

        private void renderFieldStatus(string status)
        {

        }
    }

    // A page that downloaded fine but failed to render, so the error page doesn't call it a network error
    internal sealed class PageRenderException : Exception
    {
        public PageRenderException(Exception inner) : base(inner.Message, inner) { }
    }

    public class PageNodeContext
    {
        public string Url { get; set; }
        public string Title { get; set; }
        public BrowserTabState TabState { get; set; }
    }
}