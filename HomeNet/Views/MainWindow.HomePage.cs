using System;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;

namespace HomeNet.Views
{
    // The Home page (new tab page): a big centred search box that works like the omnibox (search, address or
    // file path), and the quick links as cards. All colours are the chrome palette's DynamicResources, so the
    // page follows light, HDR and dark mode live like the rest of the chrome.
    public partial class MainWindow
    {
        // Styles that only the Home page uses. Parsed once; they reference palette keys from the window's resources.
        private static ResourceDictionary? _homePageStyles;

        private static ResourceDictionary HomePageStyles => _homePageStyles ??= (ResourceDictionary)XamlReader.Parse(@"
<ResourceDictionary xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                    xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>

    <!-- Big search pill -->
    <Style x:Key='Home.SearchBorder' TargetType='Border'>
        <Setter Property='Height' Value='52'/>
        <Setter Property='CornerRadius' Value='26'/>
        <Setter Property='BorderThickness' Value='1'/>
        <Setter Property='Padding' Value='18,0,8,0'/>
        <Setter Property='Background' Value='{DynamicResource Chrome.ToolbarBrush}'/>
        <Setter Property='BorderBrush' Value='{DynamicResource Chrome.DividerBrush}'/>
        <Setter Property='Effect'>
            <Setter.Value>
                <DropShadowEffect BlurRadius='18' ShadowDepth='2' Direction='270' Opacity='0.10' Color='Black'/>
            </Setter.Value>
        </Setter>
        <Style.Triggers>
            <Trigger Property='IsMouseOver' Value='True'>
                <Setter Property='BorderBrush' Value='{DynamicResource Chrome.TabSeparatorBrush}'/>
            </Trigger>
            <Trigger Property='IsKeyboardFocusWithin' Value='True'>
                <Setter Property='Background' Value='{DynamicResource Chrome.OmniboxFocusBrush}'/>
                <Setter Property='BorderBrush' Value='{DynamicResource Chrome.AccentBrush}'/>
                <Setter Property='BorderThickness' Value='2'/>
                <Setter Property='Padding' Value='17,0,7,0'/>
            </Trigger>
        </Style.Triggers>
    </Style>

    <!-- Quick link card: rounded tile that lightens and lifts slightly on hover -->
    <Style x:Key='Home.LinkCard' TargetType='Button'>
        <Setter Property='Cursor' Value='Hand'/>
        <Setter Property='Width' Value='196'/>
        <Setter Property='Height' Value='128'/>
        <Setter Property='Margin' Value='6'/>
        <Setter Property='HorizontalContentAlignment' Value='Stretch'/>
        <Setter Property='Template'>
            <Setter.Value>
                <ControlTemplate TargetType='Button'>
                    <Grid x:Name='Root'>
                        <Grid.RenderTransform>
                            <TranslateTransform/>
                        </Grid.RenderTransform>
                        <Border CornerRadius='12' BorderThickness='1'
                                Background='{DynamicResource Chrome.OmniboxBrush}'
                                BorderBrush='{DynamicResource Chrome.DividerBrush}'/>
                        <Border x:Name='Hover' CornerRadius='12' Opacity='0'
                                Background='{DynamicResource Chrome.OmniboxHoverBrush}'/>
                        <ContentPresenter Margin='16,14'/>
                    </Grid>
                    <ControlTemplate.Triggers>
                        <Trigger Property='IsMouseOver' Value='True'>
                            <Trigger.EnterActions>
                                <BeginStoryboard>
                                    <Storyboard>
                                        <DoubleAnimation Storyboard.TargetName='Hover' Storyboard.TargetProperty='Opacity' To='1' Duration='0:0:0.12'/>
                                        <DoubleAnimation Storyboard.TargetName='Root' Storyboard.TargetProperty='(UIElement.RenderTransform).(TranslateTransform.Y)' To='-2' Duration='0:0:0.15'/>
                                    </Storyboard>
                                </BeginStoryboard>
                            </Trigger.EnterActions>
                            <Trigger.ExitActions>
                                <BeginStoryboard>
                                    <Storyboard>
                                        <DoubleAnimation Storyboard.TargetName='Hover' Storyboard.TargetProperty='Opacity' To='0' Duration='0:0:0.2'/>
                                        <DoubleAnimation Storyboard.TargetName='Root' Storyboard.TargetProperty='(UIElement.RenderTransform).(TranslateTransform.Y)' To='0' Duration='0:0:0.2'/>
                                    </Storyboard>
                                </BeginStoryboard>
                            </Trigger.ExitActions>
                        </Trigger>
                        <Trigger Property='IsPressed' Value='True'>
                            <Setter Property='Opacity' Value='0.85'/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>
</ResourceDictionary>");

        // Replaces the tab's document content with the Home page
        private void BuildHomePage(BrowserTabState tabState)
        {
            FlowDocument doc = tabState.Document;
            doc.SetResourceReference(FlowDocument.BackgroundProperty, "Chrome.ContentBrush");
            doc.SetResourceReference(FlowDocument.ForegroundProperty, "Chrome.TextBrush");

            var content = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = 660,
                Margin = new Thickness(24, 40, 24, 110) // sits a little above the middle, like other browsers
            };

            var title = new TextBlock
            {
                Text = "HomeNet",
                FontSize = 46,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 6)
            };
            title.SetResourceReference(TextBlock.ForegroundProperty, "Chrome.TextBrush");
            content.Children.Add(title);

            var subtitle = new TextBlock
            {
                Text = "Search the web, or type an address or a file path",
                FontSize = 14,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 28)
            };
            subtitle.SetResourceReference(TextBlock.ForegroundProperty, "Chrome.TextMutedBrush");
            content.Children.Add(subtitle);

            content.Children.Add(CreateHomeSearchBox(tabState));

            var linksHeader = new TextBlock
            {
                Text = "Quick links",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 40, 0, 8)
            };
            linksHeader.SetResourceReference(TextBlock.ForegroundProperty, "Chrome.TextMutedBrush");
            content.Children.Add(linksHeader);

            var links = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center };
            foreach (var (linkTitle, linkUrl) in StartPageLinks)
            {
                links.Children.Add(CreateQuickLinkCard(tabState, linkTitle, linkUrl));
            }
            content.Children.Add(links);

            // A page shown earlier in this tab may have left its font and line height on the document; don't inherit them
            var root = new Grid();
            TextElement.SetFontFamily(root, new System.Windows.Media.FontFamily("Segoe UI"));
            root.SetValue(Block.LineHeightProperty, double.NaN);
            root.Children.Add(content);

            // Fill the visible page area so the content can be centred vertically
            if (FindTabItem(tabState)?.Content is FlowDocumentScrollViewer viewer)
            {
                root.SetBinding(FrameworkElement.MinHeightProperty, new Binding(nameof(ActualHeight))
                {
                    Source = viewer,
                    Converter = new HomeHeightConverter()
                });
            }

            doc.Blocks.Add(new BlockUIContainer(root));
        }

        private Border CreateHomeSearchBox(BrowserTabState tabState)
        {
            var box = new TextBox
            {
                Style = (Style)FindResource("Chrome.OmniboxTextBox"),
                FontSize = 16,
                VerticalAlignment = VerticalAlignment.Center
            };

            var hint = new TextBlock
            {
                Text = "Search or enter address",
                FontSize = 16,
                IsHitTestVisible = false,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 0, 0, 0)
            };
            hint.SetResourceReference(TextBlock.ForegroundProperty, "Chrome.TextMutedBrush");
            box.TextChanged += (s, e) => hint.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

            var icon = new TextBlock
            {
                Text = "",
                FontFamily = (System.Windows.Media.FontFamily)FindResource("Chrome.IconFont"),
                FontSize = 16,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 14, 0)
            };
            icon.SetResourceReference(TextBlock.ForegroundProperty, "Chrome.TextMutedBrush");

            var go = new Button
            {
                Content = "Search",
                Style = (Style)FindResource("Chrome.GoStopButton"),
                Width = 36,
                Height = 36,
                FontSize = 13,
                ToolTip = "Go"
            };
            go.SetResourceReference(Control.ForegroundProperty, "Chrome.TextBrush");

            async Task SubmitAsync()
            {
                string text = box.Text;
                if (string.IsNullOrWhiteSpace(text) || ActiveTab != tabState) return;
                await ProcessOmniboxInputAsync(text);
            }

            box.KeyDown += async (s, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    e.Handled = true;
                    await SubmitAsync();
                }
            };
            go.Click += async (s, e) => await SubmitAsync();

            // A new tab starts with the cursor here. Only the first time it appears, so switching back to a
            // Home tab later doesn't pull focus away from the omnibox.
            bool focusedOnce = false;
            box.Loaded += (s, e) =>
            {
                if (focusedOnce) return;
                focusedOnce = true;
                if (ActiveTab == tabState)
                {
                    box.Focus();
                    Keyboard.Focus(box);
                }
            };

            var field = new Grid();
            field.Children.Add(hint);
            field.Children.Add(box);

            var row = new DockPanel();
            DockPanel.SetDock(icon, Dock.Left);
            DockPanel.SetDock(go, Dock.Right);
            row.Children.Add(icon);
            row.Children.Add(go);
            row.Children.Add(field);

            return new Border
            {
                Style = (Style)HomePageStyles["Home.SearchBorder"],
                Width = 620,
                MaxWidth = 620,
                Child = row
            };
        }

        private Button CreateQuickLinkCard(BrowserTabState tabState, string title, string url)
        {
            string host = Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ? uri.Host : url;
            if (host.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) host = host.Substring(4);
            string initial = host.Length > 0 ? char.ToUpperInvariant(host[0]).ToString() : "?";

            var badgeText = new TextBlock
            {
                Text = initial,
                FontSize = 16,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            badgeText.SetResourceReference(TextBlock.ForegroundProperty, "Chrome.CloseHoverTextBrush");

            var badge = new Border
            {
                Width = 36,
                Height = 36,
                CornerRadius = new CornerRadius(18),
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 0, 0, 10),
                Child = badgeText
            };
            badge.SetResourceReference(Border.BackgroundProperty, "Chrome.AccentBrush");

            var titleText = new TextBlock
            {
                Text = title,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxHeight = 36
            };
            titleText.SetResourceReference(TextBlock.ForegroundProperty, "Chrome.TextBrush");

            var hostText = new TextBlock
            {
                Text = host,
                FontSize = 12,
                Margin = new Thickness(0, 3, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            hostText.SetResourceReference(TextBlock.ForegroundProperty, "Chrome.TextMutedBrush");

            var stack = new StackPanel();
            stack.Children.Add(badge);
            stack.Children.Add(titleText);
            stack.Children.Add(hostText);

            var card = new Button
            {
                Style = (Style)HomePageStyles["Home.LinkCard"],
                Content = stack,
                ToolTip = title + "\n" + url
            };
            card.Click += async (s, e) => await LoadPageAsync(url, null, "GET", null, tabState, tabState.RootNode);
            return card;
        }

        // Viewer height minus the page padding, so the Home page fills the view without forcing a scrollbar
        private sealed class HomeHeightConverter : IValueConverter
        {
            public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
                value is double height ? Math.Max(0, height - 48) : 0.0;

            public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
                throw new NotSupportedException();
        }
    }
}
