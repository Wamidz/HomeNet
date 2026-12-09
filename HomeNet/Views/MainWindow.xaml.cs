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
        private TreeViewItem _sessionRoot;
        private const string HomeMenuUrl = "HomeMenu";

        // Browser settings: the search engine for omnibox searches (POST form field) and the start page's quick links
        private const string SearchEngineUrl = "https://html.duckduckgo.com/lite/";
        private const string SearchQueryField = "q";
        private static readonly (string Title, string Url)[] StartPageLinks =
        {
            ("DuckDuckGo Lite - Recommended Search Engine", SearchEngineUrl),
            ("Wikipedia — The Free Encyclopedia", "https://www.wikipedia.org/"),
            ("Svend's portfolio - Most Simple Test Case", "https://svend233.github.io/")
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
            siteMapView.NodeClicked += ActivateSidebarNode;
            Loaded += MainWindow_Loaded;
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
            _sessionRoot = new TreeViewItem { Header = "🌐 Active Session", IsExpanded = true };
            sidebarTreeView.Items.Add(_sessionRoot);
        }

        // Creates the tab's root node. A tab opened from a link (middle-click) nests under the page it was opened from.
        private void RegisterTabInSidebar(BrowserTabState tabState, string initialUrl, string title, TreeViewItem parentNode = null)
        {
            var tabNode = new TreeViewItem
            {
                Tag = new PageNodeContext { Url = initialUrl, TabState = tabState },
                IsExpanded = true
            };
            SetNodeHeader(tabNode, title, initialUrl);

            var container = parentNode ?? _sessionRoot;
            container.Items.Add(tabNode);

            tabState.RootNode = tabNode;
            SetCurrentNode(tabState, tabNode);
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
            for (var n = current; n != null; n = n.Parent as TreeViewItem)
            {
                path.Add(n);
            }

            _suppressTreeSelection = true;
            try
            {
                _sessionRoot.IsExpanded = true;
                ApplyTreeFocus(_sessionRoot, path, current);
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
                    siteMapView.Render(_sessionRoot, ActiveTab?.CurrentNode);
                }
            }), DispatcherPriority.Background);
        }

        private void ToggleSiteMap_Click(object sender, RoutedEventArgs e)
        {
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
                siteMapView.Render(_sessionRoot, ActiveTab?.CurrentNode);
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

        // Moves root nodes of other (still open) tabs out of a subtree that is about to be removed.
        private void RehomeForeignTabRoots(TreeViewItem node, BrowserTabState closingTab)
        {
            foreach (var child in node.Items.OfType<TreeViewItem>().ToList())
            {
                if (child.Tag is PageNodeContext ctx && ctx.TabState != closingTab && ctx.TabState?.RootNode == child)
                {
                    node.Items.Remove(child);
                    _sessionRoot.Items.Add(child);
                }
                else
                {
                    RehomeForeignTabRoots(child, closingTab);
                }
            }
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
                    _loadingTabs.Remove(tabState);

                    if (tabState.RootNode != null)
                    {
                        RehomeForeignTabRoots(tabState.RootNode, tabState);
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

                if (browserTabControl.Items.Count == 0)
                {
                    CreateNewTabWithHomeMenu();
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

            _ = LoadPageAsync(initialUrl, null, "GET", false, tabState);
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

                    if (resolvedUrl != null)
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

            if (browserTabControl.SelectedItem is TabItem selectedTabItem && selectedTabItem.Tag == tab)
            {
                selectedTabItem.Header = pageTitle.Length > 20 ? pageTitle.Substring(0, 17) + "..." : pageTitle;
            }

            // Only the node for this page gets renamed; the tab root keeps its own page's title
            if (pageNode != null)
            {
                SetNodeHeader(pageNode, pageTitle, url);
                ScheduleSiteMapRefresh();
            }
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
                        _ = LoadPageAsync(context.Url, null, "GET", false, tabState, null, item);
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
            bool isOpen = SidebarColumn.Width.Value > 0;
            SetSidebarOpen(!isOpen);
        }

        // Opens or fully closes the sidebar. Closed means zero width and a collapsed splitter, so it takes no space.
        private void SetSidebarOpen(bool open)
        {
            if (open)
            {
                double width = _siteMapMode ? Math.Max(_sidebarWidthBeforeMap, SiteMapSidebarWidth) : _sidebarWidthBeforeMap;
                SidebarColumn.Width = new GridLength(width);
                sidebarSplitter.Visibility = Visibility.Visible;

                if (ActiveTab?.CurrentNode != null)
                {
                    FocusTreeOnNode(ActiveTab.CurrentNode);
                }
            }
            else
            {
                // Remember a width the user dragged to (map mode uses its own wider size)
                if (!_siteMapMode && SidebarColumn.Width.Value > 0)
                {
                    _sidebarWidthBeforeMap = SidebarColumn.Width.Value;
                }

                SidebarColumn.Width = new GridLength(0);
                sidebarSplitter.Visibility = Visibility.Collapsed;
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
            tabState.Document.Blocks.Clear();
            tabState.Document.Background = Brushes.White;
            tabState.Document.Foreground = Brushes.Black;
            tabState.Title = "Home";

            Paragraph welcomeP = new Paragraph();
            welcomeP.FontSize = 20;
            welcomeP.FontWeight = FontWeights.Bold;
            welcomeP.Margin = new Thickness(0, 20, 0, 10);
            welcomeP.Inlines.Add(new Run("Welcome to HomeNet"));
            tabState.Document.Blocks.Add(welcomeP);

            Paragraph descP = new Paragraph();
            descP.FontSize = 14;
            descP.Margin = new Thickness(0, 0, 0, 20);
            descP.Inlines.Add(new Run("Your custom C# and WPF web browser. Quick links:"));
            tabState.Document.Blocks.Add(descP);

            Paragraph linkP = new Paragraph();
            linkP.FontSize = 14;
            linkP.Margin = new Thickness(20, 0, 0, 0);

            for (int i = 0; i < StartPageLinks.Length; i++)
            {
                if (i > 0)
                {
                    linkP.Inlines.Add(new LineBreak());
                    linkP.Inlines.Add(new LineBreak());
                }

                Hyperlink quickLink = new Hyperlink(new Run(StartPageLinks[i].Title));
                quickLink.Command = new Commands.NavigationCommand(StartPageLinks[i].Url, async target => {
                    await LoadPageAsync(target, null, "GET", false, tabState, tabState.RootNode);
                });
                linkP.Inlines.Add(quickLink);
            }

            tabState.Document.Blocks.Add(linkP);
            tabState.CurrentUrl = string.Empty;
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
                        if (ActiveTab != null && !string.IsNullOrWhiteSpace(ActiveTab.CurrentUrl))
                        {
                            _ = LoadPageAsync(ActiveTab.CurrentUrl, null, "GET", true, ActiveTab);
                        }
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
            else if (e.Key == Key.F5)
            {
                if (ActiveTab != null && !string.IsNullOrWhiteSpace(ActiveTab.CurrentUrl))
                {
                    _ = LoadPageAsync(ActiveTab.CurrentUrl, null, "GET", true, ActiveTab);
                }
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

            // A tab laid out while it was in the background, or before a resize, catches up with the viewer size
            ScheduleRelayout();

            if (ActiveTab != null)
            {
                searchBar.Text = ActiveTab.CurrentUrl ?? string.Empty;
                UpdateNavigationButtons();

                if (ActiveTab.CurrentNode != null)
                {
                    FocusTreeOnNode(ActiveTab.CurrentNode);
                }
            }
        }

        private async void searchButton_Click(object sender, RoutedEventArgs e)
        {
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
            await LoadPageAsync(targetUrl, postData, method, false, ActiveTab);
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

        private async void backButton_Click(object sender, RoutedEventArgs e)
        {
            var tab = ActiveTab;
            if (tab != null && tab.HistoryIndex > 0)
            {
                tab.HistoryIndex--;
                HistoryEntry entry = tab.History[tab.HistoryIndex];
                await LoadPageAsync(entry.Url, entry.PostData, entry.Method, true, tab);
            }
        }

        private async void forwardButton_Click(object sender, RoutedEventArgs e)
        {
            var tab = ActiveTab;
            if (tab != null && tab.HistoryIndex < tab.History.Count - 1)
            {
                tab.HistoryIndex++;
                HistoryEntry entry = tab.History[tab.HistoryIndex];
                await LoadPageAsync(entry.Url, entry.PostData, entry.Method, true, tab);
            }
        }

        /// <param name="parentNode">Sidebar node of the page the navigation came from. Null means the tab root.</param>
        /// <param name="targetNode">An existing sidebar node to load into (sidebar clicks), instead of creating one.</param>
        private async Task LoadPageAsync(string url, Dictionary<string, string> postData = null, string method = "GET", bool isHistoryNavigation = false, BrowserTabState targetTab = null, TreeViewItem parentNode = null, TreeViewItem targetNode = null)
        {
            var tab = targetTab ?? ActiveTab;
            if (tab == null)
            {
                var newTab = CreateNewTabWithHomeMenu();
                tab = newTab.Tag as BrowserTabState;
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
                if (ActiveTab == tab)
                {
                    UpdateLoadingUi();
                    searchBar.Text = url;
                }
                tab.CurrentUrl = url;

                HomeNetEngine engine = new HomeNetEngine(
                    statusMessage => renderFieldStatus(statusMessage),
                    newUrl => {
                        finalUrl = newUrl;
                        if (ActiveTab == tab)
                        {
                            searchBar.Text = newUrl;
                        }
                        tab.CurrentUrl = newUrl;
                    }
                );

                // The token stops DNS, connect, TLS and the download itself when the tab navigates away or closes
                string rawResponse = await engine.FetchPageAsync(url, postData, method, 0, cancellationToken);
                TimeSpan fetchTime = timer.Elapsed;

                cancellationToken.ThrowIfCancellationRequested();

                int headerBodySplit = rawResponse.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                string htmlBody = headerBodySplit >= 0 ? rawResponse.Substring(headerBodySplit + 4) : rawResponse;

                string pageTitle = GetPageTitle(htmlBody, finalUrl);

                // Parse HTML and wait for stylesheets without blocking the window
                HomeNetParser parser = new HomeNetParser();
                Size viewport = GetViewportSize(tab);
                ParsedPage parsedPage = await parser.ParseAsync(htmlBody, finalUrl, cancellationToken, viewport.Width, viewport.Height);
                cancellationToken.ThrowIfCancellationRequested();

                // Resolve the sidebar node only after a successful fetch and parse, so failed or cancelled loads leave no nodes behind
                TreeViewItem pageNode = ResolvePageNode(tab, finalUrl, pageTitle, method, isHistoryNavigation, parentNode, targetNode);
                SetCurrentNode(tab, pageNode);

                Action<string, Dictionary<string, string>, string> onNavigate = async (clickedUrl, formData, httpMethod) =>
                {
                    string targetUrl = ResolveLinkUrl(clickedUrl, finalUrl);
                    if (targetUrl == null) return;

                    // pageNode is captured per rendered page, so the click nests under the page it was clicked on
                    await LoadPageAsync(targetUrl, formData, httpMethod, false, tab, pageNode);
                };

                parser.Render(parsedPage, tab.Document, onNavigate, cancellationToken);
                _renderedPages.AddOrUpdate(tab, new RenderedPage { Parser = parser, Page = parsedPage, OnNavigate = onNavigate, Token = cancellationToken });

                LogPageTimings(finalUrl, htmlBody.Length, fetchTime, parsedPage, timer.Elapsed, tab);

                UpdateCurrentTabContent(pageTitle, finalUrl, tab, pageNode);

                if (!isHistoryNavigation)
                {
                    if (tab.HistoryIndex < tab.History.Count - 1 && tab.HistoryIndex >= 0)
                    {
                        tab.History.RemoveRange(tab.HistoryIndex + 1, tab.History.Count - (tab.HistoryIndex + 1));
                    }

                    tab.History.Add(new HistoryEntry
                    {
                        Url = finalUrl,
                        Method = method,
                        PostData = postData,
                        Node = pageNode
                    });
                    tab.HistoryIndex = tab.History.Count - 1;
                }

                UpdateNavigationButtons();
            }
            catch (OperationCanceledException)
            {

            }
            catch (Exception ex)
            {
                // A load that was already replaced by a newer one must not overwrite that page with its error
                if (!cancellationToken.IsCancellationRequested)
                {
                    _renderedPages.Remove(tab);
                    tab.Document.Blocks.Clear();
                    tab.Document.Blocks.Add(new Paragraph(new Run($"Network Error: {ex.Message}")));
                }
            }
            finally
            {
                // A newer load on this tab replaced tab.Cts; only the latest load may clear the loading state
                if (ReferenceEquals(tab.Cts, loadCts))
                {
                    _loadingTabs.Remove(tab);
                    if (ActiveTab == tab)
                    {
                        UpdateLoadingUi();
                    }
                }
            }
        }

        // Search bar and progress bar reflect whether the tab on screen is loading
        private void UpdateLoadingUi()
        {
            bool loading = ActiveTab != null && _loadingTabs.Contains(ActiveTab);
            searchButton.IsEnabled = !loading;
            searchBar.IsEnabled = !loading;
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
        private TreeViewItem ResolvePageNode(BrowserTabState tab, string pageUrl, string pageTitle, string method, bool isHistoryNavigation, TreeViewItem parentNode, TreeViewItem targetNode)
        {
            // Sidebar click: reuse the clicked node
            if (targetNode != null)
            {
                return targetNode;
            }

            // Back / Forward / Reload: return to the node stored with the history entry
            if (isHistoryNavigation &&
                tab.HistoryIndex >= 0 && tab.HistoryIndex < tab.History.Count &&
                tab.History[tab.HistoryIndex].Node != null)
            {
                return tab.History[tab.HistoryIndex].Node;
            }

            if (tab.RootNode == null)
            {
                return null;
            }

            // First page of a tab opened directly on a URL: the tab root IS that page
            bool rootIsHomeMenu = tab.RootNode.Tag is PageNodeContext rootCtx && rootCtx.Url == HomeMenuUrl;
            if (parentNode == null && tab.History.Count == 0 && !rootIsHomeMenu)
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

    public class PageNodeContext
    {
        public string Url { get; set; }
        public string Title { get; set; }
        public BrowserTabState TabState { get; set; }
    }
}