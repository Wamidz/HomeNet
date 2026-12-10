using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HomeNet.Networking;

namespace HomeNet.Parsing
{
    // Walks a DomNode tree and builds WPF FlowDocument content from it.
    // Block-level elements become Paragraph / Section / List / Table, inline elements become Run / Span / Bold /
    // Italic / Hyperlink / LineBreak, and images and form controls are hosted in InlineUIContainers.
    public class FlowDocumentRenderer
    {
        private const double BaseFontSize = 16;

        // What 1rem means for the page being rendered: the <html> element's computed font size (CSS spec).
        // Set at the start of Render; rendering only happens on the UI thread, so a thread-static is enough.
        [ThreadStatic] private static double t_remBase;
        // What 1vw means (1% of the viewer width), set at the start of Render for the same reason
        [ThreadStatic] private static double t_viewportWidth;
        private const int MaxRenderDepth = 150;
        // Only used when the caller doesn't pass the real viewer size
        private const double FallbackViewportWidth = 1000;
        // CSS user-agent default: monospace text renders at 13px when the base size is 16px
        private const double MonospaceScale = 13.0 / 16.0;

        private static readonly SemaphoreSlim ImageDownloadGate = new SemaphoreSlim(6);
        private static readonly FontFamily MonospaceFont = new FontFamily("Consolas, Courier New");
        private static readonly Brush BorderGray = Freeze(new SolidColorBrush(Color.FromRgb(200, 200, 200)));
        private static readonly Dictionary<string, string> EmptyStyles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, Brush> ColorCache = new Dictionary<string, Brush>(StringComparer.Ordinal);
        private static readonly Regex CssLengthRegex = new Regex(@"^(-?\d*\.?\d+)\s*(px|pt|em|rem|%|vw|vh|vmin|vmax|ch|ex)?$", RegexOptions.Compiled);
        private static readonly Regex ColorTokenRegex = new Regex(@"(?:rgba?|hsla?)\([^)]*\)|#[0-9a-f]{3,8}\b|[a-z]+", RegexOptions.Compiled);

        private static readonly HashSet<string> BlockTags = new HashSet<string>
        {
            "address", "article", "aside", "blockquote", "body", "caption", "center", "dd", "details", "dialog", "dir",
            "div", "dl", "dt", "fieldset", "figcaption", "figure", "footer", "form", "h1", "h2", "h3", "h4", "h5", "h6",
            "header", "hgroup", "hr", "html", "legend", "li", "listing", "main", "menu", "nav", "ol", "p", "plaintext",
            "pre", "search", "section", "summary", "table", "tbody", "td", "tfoot", "th", "thead", "tr", "ul", "xmp"
        };

        // Never rendered: metadata, scripts, and embedded content HomeNet can't display yet
        private static readonly HashSet<string> SkippedTags = new HashSet<string>
        {
            "head", "title", "meta", "link", "script", "style", "template", "base", "svg", "math", "iframe", "frame",
            "frameset", "object", "embed", "video", "audio", "canvas", "map", "area", "param", "source", "track",
            "noembed", "datalist"
        };

        // Replaced elements that always stay inline, whatever they contain
        private static readonly HashSet<string> AtomicInlineTags = new HashSet<string>
        {
            "img", "input", "select", "textarea", "button", "br", "wbr"
        };

        private static readonly HashSet<string> BlockDisplayValues = new HashSet<string>
        {
            "block", "flex", "grid", "list-item", "table", "flow-root"
        };

        // Link and form handlers keep this renderer alive for as long as the page is shown, so the heavy state
        // (rule index, style cache = the whole DOM, image cache) is released at the end of Render via ReleaseRenderState.
        private CssRuleIndex _css;
        private readonly Action<string, Dictionary<string, string>, string> _onNavigate;
        private readonly string _basePageUrl;
        private readonly CancellationToken _cancellationToken;
        private readonly int _imageDecodeWidth;
        private readonly Dictionary<DomNode, Dictionary<string, string>> _styleCache = new Dictionary<DomNode, Dictionary<string, string>>();
        private readonly Dictionary<DomNode, bool> _blockDescendantCache = new Dictionary<DomNode, bool>();
        private Dictionary<string, Task<BitmapSource>> _imageCache = new Dictionary<string, Task<BitmapSource>>(StringComparer.Ordinal);

        // Table / row cells that must be moved down inside their row (vertical-align, valign, align-items), per row
        private readonly List<KeyValuePair<TableCell, double>[]> _verticalAlignRows = new List<KeyValuePair<TableCell, double>[]>();
        private const int MaxVerticalAlignCells = 4000;
        private int _verticalAlignCellCount;

        // Optional: images shared between layouts of the same page (see ParsedPage.ImageCache)
        public Dictionary<string, Task<BitmapSource>> ImageCache
        {
            set { if (value != null) _imageCache = value; }
        }
        private int _formCounter;
        private readonly double _viewportWidth;

        // Milestone 5: where user actions go on a page that runs scripts. With a sink, links, buttons and forms don't
        // act by themselves; the page's script sees the click first (null for pages without scripts).
        private DomEventRoute _events;
        public DomEventRoute Events { set => _events = value; }

        // The form controls built by the last Render, with their nodes, so the UI can put focus back after a re-render
        public List<KeyValuePair<DomNode, Control>> Controls { get; } = new List<KeyValuePair<DomNode, Control>>();

        // Milestone 7: the text boxes of the previous render, by live node (the node itself on pages without
        // scripts). A re-render moves them into the new document instead of building new ones, so what the
        // user typed, the caret, the selection and undo survive (a new PasswordBox used to drop the latest keys).
        private Dictionary<DomNode, Control> _previousControls;
        public IEnumerable<KeyValuePair<DomNode, Control>> PreviousControls
        {
            set
            {
                _previousControls = null;
                if (value == null) return;
                _previousControls = new Dictionary<DomNode, Control>();
                foreach (var pair in value)
                {
                    if (pair.Value is TextBox || pair.Value is PasswordBox) _previousControls[pair.Key.ScriptNode ?? pair.Key] = pair.Value;
                }
            }
        }

        // The page value each reused box showed when it was built: a script setting a new value bumps the node's
        // FormValueSerial, and only then is the box's text replaced
        private static readonly ConditionalWeakTable<Control, StrongBox<int>> RenderedSerials = new ConditionalWeakTable<Control, StrongBox<int>>();

        private T TakePreviousControl<T>(DomNode node) where T : Control
        {
            if (_previousControls == null) return null;
            DomNode key = node.ScriptNode ?? node;
            if (!_previousControls.TryGetValue(key, out Control control) || control.GetType() != typeof(T)) return null;
            _previousControls.Remove(key);
            switch (LogicalTreeHelper.GetParent(control))
            {
                case InlineUIContainer inline: inline.Child = null; break;
                case BlockUIContainer block: block.Child = null; break;
                case Panel panel: panel.Children.Remove(control); break;
                case Decorator decorator: decorator.Child = null; break;
                case ContentControl content: content.Content = null; break;
                case null: break;
                default: return null; // somewhere we can't take it out of: build a new one
            }
            return (T)control;
        }

        // The form a reused box belongs to in the latest render (Enter submits that one, with its current fields)
        private static readonly ConditionalWeakTable<Control, FormContext> CurrentForms = new ConditionalWeakTable<Control, FormContext>();

        private static FormContext FormOf(Control control, FormContext built) =>
            CurrentForms.TryGetValue(control, out FormContext current) ? current : built;

        private static bool PageChangedValue(Control control, DomNode node)
        {
            bool changed = !RenderedSerials.TryGetValue(control, out StrongBox<int> serial) || serial.Value != node.FormValueSerial;
            RenderedSerials.AddOrUpdate(control, new StrongBox<int>(node.FormValueSerial));
            return changed;
        }

        // While the UI restores a control's text or focus after a re-render, the control's handlers stay quiet
        [ThreadStatic] private static bool t_suppressEvents;
        public static bool SuppressEvents
        {
            get => t_suppressEvents;
            set => t_suppressEvents = value;
        }
        private readonly double _pixelsPerDip;

        // Only a page opened from disk may show images from disk; a web page must not read local files
        private readonly bool _allowLocalFiles;
        // Replaced in Render with the page's own font
        private Typeface _regularTypeface = new Typeface(SystemFonts.MessageFontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        private Typeface _boldTypeface = new Typeface(SystemFonts.MessageFontFamily, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

        /// <param name="cancellationToken">Cancelled when the tab leaves this page; pending image downloads stop.</param>
        /// <param name="viewportWidth">Width of the page viewer in device-independent pixels; drives table layout and image sizes.</param>
        public FlowDocumentRenderer(List<CssRule> rules, Action<string, Dictionary<string, string>, string> onNavigate, string basePageUrl, CancellationToken cancellationToken = default, double viewportWidth = 0)
        {
            _css = new CssRuleIndex(rules ?? new List<CssRule>());
            _onNavigate = onNavigate;
            _basePageUrl = basePageUrl ?? string.Empty;
            _allowLocalFiles = LocalFileLoader.IsFileUrl(_basePageUrl);
            _cancellationToken = cancellationToken;
            _viewportWidth = viewportWidth > 0 ? viewportWidth : FallbackViewportWidth;

            double dpiScale = GetDpiScale();
            _pixelsPerDip = dpiScale;
            _imageDecodeWidth = (int)Math.Ceiling(_viewportWidth * dpiScale);
        }

        // Images are never shown wider than the viewport, so decoding more pixels than that at the screen's DPI
        // only wastes memory. Must be called on the UI thread.
        private static double GetDpiScale()
        {
            try
            {
                Window window = Application.Current?.MainWindow;
                if (window != null) return Math.Max(1.0, VisualTreeHelper.GetDpi(window).DpiScaleX);
            }
            catch (InvalidOperationException)
            {
                // Not on the UI thread or no window yet: assume 100%
            }
            return 1.0;
        }

        public void Render(DomNode document, FlowDocument flowDoc)
        {
            flowDoc.Blocks.Clear();
            RenderedNode.AttachClickRoute(flowDoc, _events);
            flowDoc.Background = Brushes.White;
            flowDoc.Foreground = Brushes.Black;
            flowDoc.FontSize = BaseFontSize;

            DomNode body = document.FindFirst("body") ?? document;
            DomNode html = document.FindFirst("html");

            var rootCtx = new RenderContext { FontSize = BaseFontSize };
            var rootSection = new Section { Margin = new Thickness(0) };

            // Page background: body first, then html (many sites set it on html), then the legacy bgcolor attribute
            Dictionary<string, string> bodyStyles = GetStyles(body);
            Dictionary<string, string> htmlStyles = html != null ? GetStyles(html) : EmptyStyles;
            Brush pageBackground = ParseBackground(bodyStyles) ?? ParseBackground(htmlStyles) ?? ParseCssColor(body.GetAttribute("bgcolor"));
            if (pageBackground != null) flowDoc.Background = pageBackground;
            if (!ApplyBackgroundImage(bodyStyles, brush => flowDoc.Background = brush))
            {
                ApplyBackgroundImage(htmlStyles, brush => flowDoc.Background = brush);
            }

            Brush pageForeground = ParseCssColor(GetStyle(bodyStyles, "color")) ?? ParseCssColor(GetStyle(htmlStyles, "color")) ?? ParseCssColor(body.GetAttribute("text"));
            if (pageForeground != null) flowDoc.Foreground = pageForeground;

            // Font sizes cascade html -> body: html is relative to the 16px default, body to html, and rem to html.
            // (Sites like wikipedia.org set html to 62.5% and size everything in rem; treating rem as 16px made them 1.6x too big.)
            t_remBase = BaseFontSize;
            t_viewportWidth = _viewportWidth;
            double htmlFontSize = ParseFontSize(GetStyle(htmlStyles, "font-size"), BaseFontSize) ?? BaseFontSize;
            t_remBase = htmlFontSize;
            double bodyFontSize = ParseFontSize(GetStyle(bodyStyles, "font-size"), htmlFontSize) ?? htmlFontSize;
            rootCtx.FontSize = bodyFontSize;
            flowDoc.FontSize = bodyFontSize;

            // line-height set on body/html applies to the whole page (WPF inherits LineHeight through the blocks)
            string pageLineHeight = GetStyle(bodyStyles, "line-height") ?? GetStyle(htmlStyles, "line-height");
            if (pageLineHeight != null && !pageLineHeight.Trim().Equals("normal", StringComparison.OrdinalIgnoreCase))
            {
                double? factor = ParseNumber(pageLineHeight.Trim());
                double? lineHeight = factor.HasValue ? factor.Value * bodyFontSize : ParseCssLength(pageLineHeight, bodyFontSize, allowPercent: true);
                if (lineHeight.HasValue && lineHeight.Value >= 1) flowDoc.LineHeight = Math.Min(lineHeight.Value, 500);
            }

            FontFamily family = ParseFontFamily(GetStyle(bodyStyles, "font-family") ?? GetStyle(htmlStyles, "font-family"));
            if (family != null) flowDoc.FontFamily = family;

            // Used to measure text for table column widths
            _regularTypeface = new Typeface(flowDoc.FontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            _boldTypeface = new Typeface(flowDoc.FontFamily, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

            // The page edge is the body's margin (8px in every browser's default stylesheet) plus its padding
            Thickness bodyMargin = new Thickness(8);
            ReadSides(bodyStyles, "margin-", rootCtx.FontSize, ref bodyMargin, _viewportWidth);
            Thickness bodyPadding = new Thickness(0);
            ReadSides(bodyStyles, "padding-", rootCtx.FontSize, ref bodyPadding, _viewportWidth);
            flowDoc.PagePadding = new Thickness(
                bodyMargin.Left + bodyPadding.Left, bodyMargin.Top + bodyPadding.Top,
                bodyMargin.Right + bodyPadding.Right, bodyMargin.Bottom + bodyPadding.Bottom);

            rootCtx.AvailableWidth = Math.Max(100, _viewportWidth - Horizontal(flowDoc.PagePadding) - SystemParameters.VerticalScrollBarWidth);

            RenderBlockChildren(body, rootSection.Blocks, rootCtx);
            CollapseMargins(rootSection.Blocks);

            if (rootSection.Blocks.Count == 0)
            {
                // Nothing recognisable: show the page's text instead of a blank screen
                string text = CollapseWhitespace(body.GetTextContent()).Trim();
                if (text.Length > 0)
                {
                    rootSection.Blocks.Add(new Paragraph(new Run(text)));
                }
            }

            flowDoc.Blocks.Add(rootSection);

            // WPF table cells are always top-aligned. Once the viewer has laid the page out, cells that CSS centres or
            // bottom-aligns get extra top padding, measured from where their text actually ended up.
            if (_verticalAlignRows.Count > 0)
            {
                List<KeyValuePair<TableCell, double>[]> rows = _verticalAlignRows.ToList();
                _verticalAlignRows.Clear();
                flowDoc.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => ApplyVerticalAlignment(rows)));
            }

            ReleaseRenderState();
        }

        // Everything below is only needed while building the document. Clearing it lets the GC reclaim the DOM,
        // the computed styles and the per-page image cache even though event handlers still reference this renderer.
        private void ReleaseRenderState()
        {
            _styleCache.Clear();
            _blockDescendantCache.Clear();
            _imageCache = new Dictionary<string, Task<BitmapSource>>(StringComparer.Ordinal); // drop our reference; a shared page cache lives on in ParsedPage
            _css = null;
        }

        #region Block rendering

        // Renders the children of a block container. Consecutive inline children are gathered into anonymous paragraphs.
        // Every Block / Inline a render step adds is tagged with the node it came from (RenderedNode), unless a deeper
        // step already tagged it, so clicks can be mapped back to the deepest element under the mouse.
        private static void TagNewBlocks(BlockCollection target, Block previousLast, DomNode node)
        {
            for (Block block = target.LastBlock; block != null && !ReferenceEquals(block, previousLast); block = block.PreviousBlock)
            {
                if (RenderedNode.GetNode(block) == null) RenderedNode.SetNode(block, node);
            }
        }

        private static void TagNewInlines(InlineCollection target, Inline previousLast, DomNode node)
        {
            for (Inline inline = target.LastInline; inline != null && !ReferenceEquals(inline, previousLast); inline = inline.PreviousInline)
            {
                if (RenderedNode.GetNode(inline) == null) RenderedNode.SetNode(inline, node);
            }
        }

        private void RenderBlockChildren(DomNode parent, BlockCollection target, RenderContext ctx)
        {
            Block last = target.LastBlock;
            RenderBlockChildrenCore(parent, target, ctx);
            TagNewBlocks(target, last, parent);
        }

        private void RenderBlockChildrenCore(DomNode parent, BlockCollection target, RenderContext ctx)
        {
            Paragraph pending = null;
            InlineCollection pendingInlines = null;
            InlineState state = null;

            List<DomNode> children = parent.Children;
            for (int index = 0; index < children.Count; index++)
            {
                DomNode child = children[index];
                if (child.IsElement && ShouldSkip(child)) continue;

                if (child.IsElement && IsBlockLevel(child))
                {
                    FlushParagraph(pending, state, target);
                    pending = null;

                    // Floats and inline-block boxes next to each other share a line
                    RowLayout run = CollectSideBySideRun(children, ref index);
                    if (run != null)
                    {
                        // A lone float with content after it: the content wraps around it (infobox, thumbnail, sidebar)
                        if (run.Items.Count == 1 && HasContentAfter(children, index) && TryCreateFloater(run.Items[0], ctx, out Floater floater))
                        {
                            var host = new Paragraph(floater) { Margin = new Thickness(0), FontSize = 0.5, LineHeight = 0.5 };
                            target.Add(host);
                            continue;
                        }

                        if (run.Items.Count >= 2 || run.Items.Any(item => IsFloatEnd(GetStyles(item))))
                        {
                            RenderRow(run, target, ctx);
                            continue;
                        }
                    }

                    RenderBlockElement(child, target, ctx);
                    continue;
                }

                if (pending == null)
                {
                    // Whitespace between blocks doesn't deserve its own paragraph
                    if (child.IsText && !ctx.Preformatted && IsCollapsibleWhitespace(child.Text)) continue;

                    pending = new Paragraph { Margin = new Thickness(0) };
                    state = new InlineState();
                    pendingInlines = WrapInContextLink(pending.Inlines, ctx);
                }

                RenderInline(child, pendingInlines, ctx, state);
            }

            FlushParagraph(pending, state, target);
        }

        // From children[index]: a run of floats / inline-block boxes (whitespace between them allowed) becomes one row.
        // On success index points at the run's last element.
        private RowLayout CollectSideBySideRun(List<DomNode> children, ref int index)
        {
            if (!IsSideBySide(children[index])) return null;

            var items = new List<DomNode>();
            int last = index;
            bool anyEnd = false;
            for (int i = index; i < children.Count; i++)
            {
                DomNode child = children[i];
                if (child.IsText && IsCollapsibleWhitespace(child.Text)) continue;
                if (child.IsElement && ShouldSkip(child)) continue;
                if (!IsSideBySide(child)) break;

                items.Add(child);
                anyEnd |= IsFloatEnd(GetStyles(child));
                last = i;
            }

            if (items.Count == 0) return null;
            if (items.Count == 1 && !anyEnd && GetFloat(GetStyles(items[0])) == null) return null;

            index = last;
            DomNode parent = children[index].Parent;
            return new RowLayout
            {
                Kind = RowKind.Floats,
                Wrap = true,
                Items = items,
                Justify = parent != null ? JustifyFromTextAlign(GetStyles(parent)) : null
            };
        }

        private void RenderBlockElement(DomNode node, BlockCollection target, RenderContext ctx)
        {
            Block last = target.LastBlock;
            RenderBlockElementCore(node, target, ctx);
            TagNewBlocks(target, last, node);
        }

        private void RenderBlockElementCore(DomNode node, BlockCollection target, RenderContext ctx)
        {
            if (ShouldSkip(node)) return;

            if (ctx.Depth > MaxRenderDepth)
            {
                string text = CollapseWhitespace(node.GetTextContent()).Trim();
                if (text.Length > 0) target.Add(new Paragraph(new Run(text)) { Margin = new Thickness(0) });
                return;
            }

            Dictionary<string, string> styles = GetStyles(node);
            RenderContext childCtx = ctx.Derive();
            string tag = node.TagName;

            // A flex/grid item already got its width from the row; its own width and max-width are used up
            bool sizedByRow = ctx.RowItem;
            childCtx.RowItem = false;

            if (TryRenderAspectBox(node, target, childCtx, styles, sizedByRow)) return;

            RowLayout row = GetRowLayout(node, styles);
            bool isList = tag == "ul" || tag == "ol" || tag == "menu" || tag == "dir";

            switch (row == null ? tag : string.Empty)
            {
                case "ul":
                case "ol":
                case "menu":
                case "dir":
                    // A list whose items were all made inline (a menu) is laid out as one line of inline content below
                    if (!HasBlockDescendant(node)) break;
                    RenderList(node, target, childCtx, styles, sizedByRow);
                    return;

                case "table":
                    RenderTable(node, target, childCtx, styles);
                    return;

                case "pre":
                case "listing":
                case "xmp":
                case "plaintext":
                    RenderPre(node, target, childCtx, styles);
                    return;

                case "hr":
                    target.Add(new BlockUIContainer(new Separator()) { Margin = new Thickness(0, ctx.FontSize * 0.5, 0, ctx.FontSize * 0.5) });
                    return;
            }

            if (tag == "form")
            {
                childCtx.Form = CreateFormContext(node);
            }

            if (tag == "a" && ctx.LinkHref == null)
            {
                string href = node.GetAttribute("href");
                if (!string.IsNullOrWhiteSpace(href))
                {
                    childCtx.LinkHref = href;
                    childCtx.LinkNode = node;
                }
            }

            // <center> and align=center also centre the blocks inside them (tables, sized boxes)
            string alignAttribute = node.GetAttribute("align").Trim().ToLowerInvariant();
            if (tag == "center" || alignAttribute == "center" || alignAttribute == "middle") childCtx.CenterBlocks = true;
            else if (alignAttribute == "left" || alignAttribute == "right") childCtx.CenterBlocks = false;

            if (row != null)
            {
                // Flexbox, grid or a floated menu: the children become the columns of a row
                var container = new Section();
                ApplyBlockDefaults(node, container, childCtx);
                if (sizedByRow && tag == "li") container.Margin = new Thickness(0);
                ApplyTextStyles(container, styles, childCtx);
                ApplyBlockAlignment(container, node, styles);
                ApplyBoxStyles(container, styles, childCtx);
                if (!sizedByRow) ApplyWidthConstraint(container, styles, ctx);
                ShrinkAvailableWidth(childCtx, container);
                if (isList) childCtx.ListDepth++;

                RenderRow(row, container.Blocks, childCtx);
                if (container.Blocks.Count > 0) target.Add(container);
                return;
            }

            if (!HasBlockDescendant(node))
            {
                // Only inline content: the element becomes a single Paragraph
                var paragraph = new Paragraph();
                ApplyBlockDefaults(node, paragraph, childCtx);
                if (sizedByRow && tag == "li") paragraph.Margin = new Thickness(0);
                ApplyTextStyles(paragraph, styles, childCtx);
                ApplyBlockAlignment(paragraph, node, styles);
                ApplyBoxStyles(paragraph, styles, childCtx);
                if (!sizedByRow) ApplyWidthConstraint(paragraph, styles, ctx);
                ShrinkAvailableWidth(childCtx, paragraph);

                var state = new InlineState();
                InlineCollection inlines = WrapInContextLink(paragraph.Inlines, childCtx);
                foreach (DomNode child in node.Children)
                {
                    RenderInline(child, inlines, childCtx, state);
                }

                FlushParagraph(paragraph, state, target);
                return;
            }

            var section = new Section();
            bool styled = ApplyBlockDefaults(node, section, childCtx);
            if (sizedByRow && tag == "li") section.Margin = new Thickness(0);
            styled |= ApplyTextStyles(section, styles, childCtx)
                    | ApplyBlockAlignment(section, node, styles)
                    | ApplyBoxStyles(section, styles, childCtx);
            if (!sizedByRow) styled |= ApplyWidthConstraint(section, styles, ctx);

            if (!styled)
            {
                // Unstyled wrapper (typical <div> soup): flatten it so WPF doesn't have to lay out hundreds of nested Sections
                RenderBlockChildren(node, target, childCtx);
                return;
            }

            ShrinkAvailableWidth(childCtx, section);
            RenderBlockChildren(node, section.Blocks, childCtx);
            if (section.Blocks.Count > 0)
            {
                target.Add(section);
            }
        }

        private void RenderList(DomNode node, BlockCollection target, RenderContext ctx, Dictionary<string, string> styles, bool sizedByRow = false)
        {
            bool ordered = node.TagName == "ol";
            bool topLevel = ctx.ListDepth == 0;

            var list = new List
            {
                // Browser defaults: margin 1em 0 (none for nested lists), padding-left 40px
                Margin = new Thickness(0, topLevel ? ctx.FontSize : 0, 0, topLevel ? ctx.FontSize : 0),
                Padding = new Thickness(40, 0, 0, 0),
                MarkerOffset = ctx.FontSize * 0.5
            };

            if (ordered)
            {
                list.MarkerStyle = GetOrderedMarker(node.GetAttribute("type"));
                if (int.TryParse(node.GetAttribute("start"), out int start) && start > 0)
                {
                    list.StartIndex = start;
                }
            }
            else
            {
                int depth = ctx.ListDepth % 3;
                list.MarkerStyle = depth == 0 ? TextMarkerStyle.Disc : depth == 1 ? TextMarkerStyle.Circle : TextMarkerStyle.Square;
            }

            TextMarkerStyle? cssMarker = ParseListStyle(GetStyle(styles, "list-style-type") ?? GetStyle(styles, "list-style"));
            if (cssMarker.HasValue)
            {
                list.MarkerStyle = cssMarker.Value;
                if (cssMarker.Value == TextMarkerStyle.None) list.Padding = new Thickness(0);
            }

            ApplyTextStyles(list, styles, ctx);
            ApplyBoxStyles(list, styles, ctx);
            if (!sizedByRow) ApplyWidthConstraint(list, styles, ctx);
            ShrinkAvailableWidth(ctx, list);
            ctx.ListDepth++;

            foreach (DomNode child in node.Children)
            {
                if (child.IsText)
                {
                    if (IsCollapsibleWhitespace(child.Text)) continue;
                }
                else if (!child.IsElement || ShouldSkip(child))
                {
                    continue;
                }

                var item = new ListItem();
                RenderContext itemCtx = ctx.Derive();

                if (child.Is("li"))
                {
                    ApplyTextStyles(item, GetStyles(child), itemCtx);
                    RenderBlockChildren(child, item.Blocks, itemCtx);

                    // Keep empty items so numbering stays right
                    if (item.Blocks.Count == 0) item.Blocks.Add(new Paragraph { Margin = new Thickness(0) });
                }
                else
                {
                    // Stray content directly inside <ul>/<ol>
                    RenderSingleNode(child, item.Blocks, itemCtx);
                    if (item.Blocks.Count == 0) continue;
                }

                list.ListItems.Add(item);
            }

            if (list.ListItems.Count > 0)
            {
                target.Add(list);
            }
        }

        private sealed class PlacedCell
        {
            public DomNode Node;
            public int Column;
            public int ColumnSpan;
            public int RowSpan;
        }

        private sealed class PlacedRow
        {
            public DomNode Node;
            public readonly List<PlacedCell> Cells = new List<PlacedCell>();
        }

        // Tables follow the CSS automatic table layout: every column is measured (narrowest = longest word or image,
        // widest = all content on one line), then the available width is shared out. Narrow columns like "1." stay narrow.
        private void RenderTable(DomNode node, BlockCollection target, RenderContext ctx, Dictionary<string, string> styles)
        {
            var rows = new List<DomNode>();
            DomNode caption = null;
            CollectTableRows(node, rows, ref caption, 0);

            if (rows.Count == 0)
            {
                RenderBlockChildren(node, target, ctx);
                return;
            }

            // HTML defaults: cellpadding 1, cellspacing 2
            bool bordered = int.TryParse(node.GetAttribute("border"), out int border) && border > 0;
            double cellPadding = ParseAttributeNumber(node.GetAttribute("cellpadding"), 1, 0, 100);
            double cellSpacing = ParseAttributeNumber(node.GetAttribute("cellspacing"), 2, 0, 100);

            var table = new Table
            {
                CellSpacing = cellSpacing,
                Margin = new Thickness(0)
            };

            if (bordered)
            {
                table.BorderBrush = BorderGray;
                table.BorderThickness = new Thickness(Math.Min(border, 20));
            }

            Brush tableBg = ParseCssColor(node.GetAttribute("bgcolor"));
            if (tableBg != null) table.Background = tableBg;
            ApplyTextStyles(table, styles, ctx);
            ApplyBoxStyles(table, styles, ctx);
            TextAlignment? tableAlign = ParseTextAlign(GetStyle(styles, "text-align"));
            if (tableAlign.HasValue) table.TextAlignment = tableAlign.Value;

            // Width the table may use: its own width attribute or CSS, capped by the containing block
            double containerWidth = Math.Max(16, ctx.AvailableWidth - Horizontal(table.Margin) - Horizontal(table.Padding) - Horizontal(table.BorderThickness));
            double? requestedWidth = ParseWidthSpec(GetStyle(styles, "width") ?? node.GetAttribute("width"), containerWidth);
            double? maxWidth = ParseWidthSpec(GetStyle(styles, "max-width"), containerWidth);
            bool fillWidth = requestedWidth.HasValue;
            double tableWidth = Math.Min(requestedWidth ?? containerWidth, containerWidth);
            if (maxWidth.HasValue) tableWidth = Math.Min(tableWidth, maxWidth.Value);

            // 1. Place cells on a grid; a rowspan keeps its columns occupied in the rows below
            var placedRows = new List<PlacedRow>();
            var occupied = new List<int>();
            foreach (DomNode rowNode in rows)
            {
                if (ShouldSkip(rowNode)) continue;

                var placedRow = new PlacedRow { Node = rowNode };
                int column = 0;
                foreach (DomNode cellNode in rowNode.Children)
                {
                    if (!cellNode.Is("td", "th") || ShouldSkip(cellNode)) continue;

                    while (column < occupied.Count && occupied[column] > 0) column++;
                    int colSpan = ParseSpan(cellNode.GetAttribute("colspan"));
                    int rowSpan = ParseSpan(cellNode.GetAttribute("rowspan"));
                    while (occupied.Count < column + colSpan) occupied.Add(0);
                    for (int k = 0; k < colSpan; k++) occupied[column + k] = Math.Max(occupied[column + k], rowSpan);

                    placedRow.Cells.Add(new PlacedCell { Node = cellNode, Column = column, ColumnSpan = colSpan, RowSpan = rowSpan });
                    column += colSpan;
                }

                for (int k = 0; k < occupied.Count; k++)
                {
                    if (occupied[k] > 0) occupied[k]--;
                }

                if (placedRow.Cells.Count > 0) placedRows.Add(placedRow);
            }

            int columnCount = occupied.Count;
            if (placedRows.Count == 0 || columnCount == 0) return;

            // 2. Measure every column (single-column cells first, then spanning cells widen what they span)
            var minWidths = new double[columnCount];
            var maxWidths = new double[columnCount];
            var fixedWidths = new double?[columnCount];
            var percentWidths = new double?[columnCount];

            for (int pass = 0; pass < 2; pass++)
            {
                foreach (PlacedRow placedRow in placedRows)
                {
                    foreach (PlacedCell cell in placedRow.Cells)
                    {
                        bool single = cell.ColumnSpan == 1;
                        if ((pass == 0) != single) continue;

                        Dictionary<string, string> cellStyles = GetStyles(cell.Node);
                        double cellFont = ParseFontSize(GetStyle(cellStyles, "font-size"), ctx.FontSize) ?? ctx.FontSize;
                        MeasureContent(cell.Node, cellFont, cell.Node.TagName == "th", out double min, out double max);

                        string whiteSpace = GetStyle(cellStyles, "white-space")?.ToLowerInvariant();
                        if (cell.Node.HasAttribute("nowrap") || whiteSpace == "nowrap" || whiteSpace == "pre") min = max;

                        double extra = Horizontal(GetCellPadding(cellStyles, cellPadding, cellFont)) + (bordered ? 2 : 0);
                        min += extra;
                        max += extra;

                        string widthSpec = GetStyle(cellStyles, "width") ?? cell.Node.GetAttribute("width");

                        if (single)
                        {
                            int c = cell.Column;
                            minWidths[c] = Math.Max(minWidths[c], min);
                            maxWidths[c] = Math.Max(maxWidths[c], max);

                            if (TryParsePercent(widthSpec, out double percent))
                            {
                                percentWidths[c] = Math.Max(percentWidths[c] ?? 0, percent);
                            }
                            else
                            {
                                double? pixels = ParseCssLength(widthSpec, cellFont, allowPercent: false);
                                if (pixels.HasValue && pixels.Value > 0) fixedWidths[c] = Math.Max(fixedWidths[c] ?? 0, pixels.Value + extra);
                            }
                        }
                        else
                        {
                            int last = Math.Min(columnCount, cell.Column + cell.ColumnSpan);
                            int span = last - cell.Column;
                            double spannedMin = 0, spannedMax = 0;
                            for (int c = cell.Column; c < last; c++)
                            {
                                spannedMin += minWidths[c];
                                spannedMax += maxWidths[c];
                            }
                            // Extra width goes to the spanned columns in proportion to their content (like browsers do),
                            // not evenly: a wide search box spanning "1." and the results column must not widen "1."
                            double spacing = cellSpacing * (span - 1);
                            double minDeficit = Math.Max(0, min - spannedMin - spacing);
                            double maxDeficit = Math.Max(0, max - spannedMax - spacing);
                            for (int c = cell.Column; c < last; c++)
                            {
                                double share = spannedMax > 0 ? maxWidths[c] / spannedMax : 1.0 / span;
                                minWidths[c] += minDeficit * share;
                                maxWidths[c] += maxDeficit * share;
                            }
                        }
                    }
                }
            }

            for (int c = 0; c < columnCount; c++)
            {
                if (fixedWidths[c].HasValue)
                {
                    // A width on a cell is a request; it never squeezes content below its narrowest form
                    minWidths[c] = maxWidths[c] = Math.Max(fixedWidths[c].Value, minWidths[c]);
                }
                maxWidths[c] = Math.Max(maxWidths[c], minWidths[c]);
            }

            // 3. Share out the width: percentages first, then fixed columns, then auto columns
            double available = Math.Max(0, tableWidth - cellSpacing * (columnCount + 1));
            var widths = new double[columnCount];
            double used = 0;
            double autoMin = 0, autoMax = 0;

            for (int c = 0; c < columnCount; c++)
            {
                if (percentWidths[c].HasValue)
                {
                    widths[c] = Math.Max(minWidths[c], available * percentWidths[c].Value / 100.0);
                    used += widths[c];
                }
                else if (fixedWidths[c].HasValue)
                {
                    widths[c] = maxWidths[c];
                    used += widths[c];
                }
                else
                {
                    autoMin += minWidths[c];
                    autoMax += maxWidths[c];
                }
            }

            double remaining = Math.Max(0, available - used);
            bool squeezed = autoMax > remaining;

            for (int c = 0; c < columnCount; c++)
            {
                if (percentWidths[c].HasValue || fixedWidths[c].HasValue) continue;

                if (!squeezed)
                {
                    widths[c] = maxWidths[c];
                    if (fillWidth && autoMax > 0) widths[c] += (remaining - autoMax) * maxWidths[c] / autoMax;
                }
                else if (autoMin >= remaining || autoMax - autoMin <= 0)
                {
                    widths[c] = minWidths[c];
                }
                else
                {
                    double ratio = (remaining - autoMin) / (autoMax - autoMin);
                    widths[c] = minWidths[c] + (maxWidths[c] - minWidths[c]) * ratio;
                }
            }

            // 4. A table that fills its container uses proportional (star) widths so it follows window resizes;
            //    columns that can't wrap (or have a fixed width) keep their exact size. Otherwise the table shrinks to fit its content.
            //    WPF reads star values as percentages of the space left after absolute columns and clips their sum at 100
            //    (TableParaClient), so a raw "30*" would mean 30% of the table: scale the star columns to sum to 100.
            bool stretch = fillWidth || squeezed || percentWidths.Any(p => p.HasValue);
            var rigidColumns = new bool[columnCount];
            double starTotal = 0;
            for (int c = 0; c < columnCount; c++)
            {
                rigidColumns[c] = !stretch || fixedWidths[c].HasValue || maxWidths[c] - minWidths[c] < 1;
                if (!rigidColumns[c]) starTotal += Math.Max(1, widths[c]);
            }

            for (int c = 0; c < columnCount; c++)
            {
                double w = Math.Max(1, widths[c]);
                table.Columns.Add(new TableColumn
                {
                    Width = rigidColumns[c] ? new GridLength(w) : new GridLength(w * 100.0 / starTotal, GridUnitType.Star)
                });
            }

            // A table narrower than its container: align=center, margin: 0 auto or <center> centre it
            if (!stretch)
            {
                double naturalWidth = widths.Sum() + cellSpacing * (columnCount + 1) + Horizontal(table.Padding) + Horizontal(table.BorderThickness);
                double leftover = ctx.AvailableWidth - Horizontal(table.Margin) - naturalWidth;
                if (leftover >= 1)
                {
                    string align = node.GetAttribute("align").Trim().ToLowerInvariant();
                    bool autoLeft = IsAuto(GetStyle(styles, "margin-left"));
                    bool autoRight = IsAuto(GetStyle(styles, "margin-right"));
                    Thickness m = table.Margin;
                    if ((autoLeft && autoRight) || align == "center" || (ctx.CenterBlocks && !autoLeft && !autoRight && align != "left" && align != "right"))
                        table.Margin = new Thickness(m.Left + leftover / 2, m.Top, m.Right + leftover / 2, m.Bottom);
                    else if (autoLeft || align == "right")
                        table.Margin = new Thickness(m.Left + leftover, m.Top, m.Right, m.Bottom);
                }
            }

            // 5. Build rows and cells; each cell's content knows how wide its column is
            var group = new TableRowGroup();
            foreach (PlacedRow placedRow in placedRows)
            {
                var row = new TableRow();
                Brush rowBg = ParseCssColor(placedRow.Node.GetAttribute("bgcolor"));
                if (rowBg != null) row.Background = rowBg;
                RenderContext rowCtx = ctx.Derive();
                Dictionary<string, string> rowStyles = GetStyles(placedRow.Node);
                ApplyTextStyles(row, rowStyles, rowCtx);
                TextAlignment? rowAlign = ParseTextAlign(placedRow.Node.GetAttribute("align"));

                // HTML tables centre cell content vertically unless valign / vertical-align says otherwise
                double rowVerticalAlign = ParseVerticalAlign(GetStyle(rowStyles, "vertical-align"))
                                          ?? ParseVerticalAlign(placedRow.Node.GetAttribute("valign")) ?? 0.5;
                var rowAlignments = new List<KeyValuePair<TableCell, double>>();

                foreach (PlacedCell placed in placedRow.Cells)
                {
                    DomNode cellNode = placed.Node;
                    Dictionary<string, string> cellStyles = GetStyles(cellNode);
                    RenderContext cellCtx = rowCtx.Derive();

                    var cell = new TableCell
                    {
                        ColumnSpan = placed.ColumnSpan,
                        RowSpan = placed.RowSpan
                    };

                    if (bordered)
                    {
                        cell.BorderBrush = BorderGray;
                        cell.BorderThickness = new Thickness(1);
                    }

                    if (cellNode.TagName == "th")
                    {
                        cell.FontWeight = FontWeights.Bold;
                        cell.TextAlignment = TextAlignment.Center;
                    }

                    TextAlignment? align = ParseTextAlign(cellNode.GetAttribute("align")) ?? rowAlign;
                    if (align.HasValue) cell.TextAlignment = align.Value;

                    Brush cellBg = ParseCssColor(cellNode.GetAttribute("bgcolor"));
                    if (cellBg != null) cell.Background = cellBg;

                    ApplyTextStyles(cell, cellStyles, cellCtx);
                    TextAlignment? cssAlign = ParseTextAlign(GetStyle(cellStyles, "text-align"));
                    if (cssAlign.HasValue) cell.TextAlignment = cssAlign.Value;

                    cell.Padding = GetCellPadding(cellStyles, cellPadding, cellCtx.FontSize);
                    if (ReadBorder(cellStyles, out Thickness cellBorder, out string cellBorderColor))
                    {
                        cell.BorderThickness = cellBorder;
                        cell.BorderBrush = ParseCssColor(cellBorderColor) ?? BorderGray;
                    }

                    double cellWidth = cellSpacing * (placed.ColumnSpan - 1);
                    for (int c = placed.Column; c < Math.Min(columnCount, placed.Column + placed.ColumnSpan); c++) cellWidth += widths[c];
                    cellCtx.AvailableWidth = Math.Max(16, cellWidth - Horizontal(cell.Padding) - Horizontal(cell.BorderThickness));

                    cellCtx.NoFloaters = true;
                    RenderBlockChildren(cellNode, cell.Blocks, cellCtx);
                    row.Cells.Add(cell);

                    if (placed.RowSpan == 1 && cell.Blocks.Count > 0)
                    {
                        double verticalAlign = ParseVerticalAlign(GetStyle(cellStyles, "vertical-align"))
                                               ?? ParseVerticalAlign(cellNode.GetAttribute("valign")) ?? rowVerticalAlign;
                        rowAlignments.Add(new KeyValuePair<TableCell, double>(cell, verticalAlign));
                    }
                }

                QueueVerticalAlignment(rowAlignments);
                group.Rows.Add(row);
            }

            table.RowGroups.Add(group);

            if (caption != null)
            {
                var captionParagraph = new Paragraph { Margin = new Thickness(0), TextAlignment = TextAlignment.Center };
                var state = new InlineState();
                foreach (DomNode child in caption.Children)
                {
                    RenderInline(child, captionParagraph.Inlines, ctx, state);
                }
                FlushParagraph(captionParagraph, state, target);
            }

            target.Add(table);
        }

        private static Thickness GetCellPadding(Dictionary<string, string> cellStyles, double cellPadding, double fontSize)
        {
            Thickness padding = new Thickness(cellPadding);
            ReadSides(cellStyles, "padding-", fontSize, ref padding);
            return padding;
        }

        #region Horizontal layout (flexbox, grid, floats, inline-block)

        // WPF flow content only stacks blocks vertically, so anything CSS places side by side becomes a borderless
        // one-row Table: every item gets a column sized by CSS rules, and free space goes to spacer columns.
        private enum RowKind { Flex, Column, Grid, Floats }

        private sealed class RowLayout
        {
            public RowKind Kind;
            public bool Wrap;
            public bool Reverse;
            public string Justify;        // justify-content (or text-align for float / inline-block rows)
            public double ColumnGap;
            public double RowGap;
            public string TemplateColumns; // grid-template-columns
            public string AlignItems;      // align-items of a flex or grid container
            public List<DomNode> Items = new List<DomNode>();
        }

        private sealed class RowItem
        {
            public DomNode Node;
            public double Basis;          // hypothetical outer width, margins included
            public double MinSize;        // never shrinks below this
            public double? MaxSize;
            public double Grow;
            public double Shrink;
            public bool AlignEnd;         // float: right
            public bool AutoMarginLeft;
            public bool AutoMarginRight;
            public double Width;          // final outer width
            public bool Flexible;         // grew into free space: follows window resizes
        }

        private sealed class GridTrack
        {
            public double Fixed = -1;     // px, or -1
            public double Fr;             // flexible factor, or 0
            public double Min;            // lower bound for fr tracks
            public bool IsAuto => Fixed < 0 && Fr <= 0;
        }

        private sealed class RowColumn
        {
            public double Width;
            public bool Star;
            public RowItem Item;          // null for a spacer
        }

        // Elements whose children never become a CSS row here: tables have their own layout, the rest are replaced or raw
        private static readonly HashSet<string> NonRowTags = new HashSet<string>
        {
            "table", "tbody", "thead", "tfoot", "tr", "td", "th", "caption", "pre", "listing", "xmp", "plaintext",
            "select", "textarea", "button", "html", "body"
        };

        private static readonly HashSet<string> InlineLevelDisplays = new HashSet<string>
        {
            "inline", "inline-block", "inline-flex", "inline-grid", "inline-table"
        };

        private static string GetDisplay(Dictionary<string, string> styles) => GetStyle(styles, "display")?.Trim().ToLowerInvariant();

        private static string GetFloat(Dictionary<string, string> styles)
        {
            string value = GetStyle(styles, "float")?.Trim().ToLowerInvariant();
            return value == "left" || value == "right" || value == "inline-start" || value == "inline-end" ? value : null;
        }

        // An element that sits beside its siblings instead of below them: a float or an inline-block box
        private bool IsSideBySide(DomNode node)
        {
            if (!node.IsElement || ShouldSkip(node)) return false;
            Dictionary<string, string> styles = GetStyles(node);
            if (GetFloat(styles) != null) return true;
            string display = GetDisplay(styles);
            return display != null && display != "inline" && InlineLevelDisplays.Contains(display);
        }

        private static bool IsFloatEnd(Dictionary<string, string> styles)
        {
            string value = GetFloat(styles);
            return value == "right" || value == "inline-end";
        }

        // Decides whether an element lays out its children in a row (or a grid). Null means normal block flow.
        private RowLayout GetRowLayout(DomNode node, Dictionary<string, string> styles)
        {
            if (!node.IsElement || (NonRowTags.Contains(node.TagName) && !IsRichButton(node)) || styles == null) return null;

            string display = GetDisplay(styles);
            var layout = new RowLayout();

            if (display == "flex" || display == "inline-flex")
            {
                string flow = GetStyle(styles, "flex-flow")?.ToLowerInvariant() ?? string.Empty;
                string direction = GetStyle(styles, "flex-direction")?.Trim().ToLowerInvariant()
                                   ?? flow.Split(' ').FirstOrDefault(t => t.StartsWith("row") || t.StartsWith("column")) ?? "row";
                string wrap = GetStyle(styles, "flex-wrap")?.Trim().ToLowerInvariant()
                              ?? flow.Split(' ').FirstOrDefault(t => t.Contains("wrap")) ?? "nowrap";

                layout.Kind = direction.StartsWith("column") ? RowKind.Column : RowKind.Flex;
                layout.Reverse = direction.EndsWith("-reverse");
                layout.Wrap = wrap == "wrap" || wrap == "wrap-reverse";
                layout.Justify = GetStyle(styles, "justify-content")?.Trim().ToLowerInvariant();
                layout.AlignItems = GetStyle(styles, "align-items")?.Trim().ToLowerInvariant();
            }
            else if (display == "grid" || display == "inline-grid")
            {
                string template = GetStyle(styles, "grid-template-columns");
                if (template == null)
                {
                    // grid-template: <rows> / <columns>
                    string shorthand = GetStyle(styles, "grid-template");
                    int slash = shorthand?.IndexOf('/') ?? -1;
                    if (slash >= 0) template = shorthand.Substring(slash + 1);
                }

                if (string.IsNullOrWhiteSpace(template) || template.Trim().Equals("none", StringComparison.OrdinalIgnoreCase))
                {
                    // A grid without columns is one column: every child (text, label, input) gets its own row
                    layout.Kind = RowKind.Column;
                }
                else
                {
                    layout.Kind = RowKind.Grid;
                }
                layout.TemplateColumns = template?.Trim();
                layout.AlignItems = GetStyle(styles, "align-items")?.Trim().ToLowerInvariant();
            }
            else if (node.Is("ul", "ol", "menu", "dir"))
            {
                // Classic menus: list items floated or made inline-block
                layout.Kind = RowKind.Floats;
                layout.Wrap = true;
            }
            else
            {
                return null;
            }

            CollectRowItems(node, layout.Items, 0);
            if (layout.Items.Count == 0) return null;

            if (layout.Kind == RowKind.Floats)
            {
                bool anyEnd = false;
                foreach (DomNode item in layout.Items)
                {
                    if (!IsSideBySide(item)) return null;
                    anyEnd |= IsFloatEnd(GetStyles(item));
                }
                if (layout.Items.Count < 2 && !anyEnd) return null;
                layout.Justify = JustifyFromTextAlign(styles);
            }

            // gap: <row-gap> <column-gap>
            List<string> gap = CssParser.SplitWhitespaceTopLevel(GetStyle(styles, "gap") ?? GetStyle(styles, "grid-gap") ?? string.Empty);
            string columnGap = GetStyle(styles, "column-gap") ?? GetStyle(styles, "grid-column-gap") ?? (gap.Count > 1 ? gap[1] : gap.FirstOrDefault());
            string rowGap = GetStyle(styles, "row-gap") ?? GetStyle(styles, "grid-row-gap") ?? gap.FirstOrDefault();
            double em = ParseFontSize(GetStyle(styles, "font-size"), BaseFontSize) ?? BaseFontSize;
            layout.ColumnGap = Math.Max(0, Math.Min(ParseCssLength(columnGap, em, allowPercent: false) ?? 0, 200));
            layout.RowGap = Math.Max(0, Math.Min(ParseCssLength(rowGap, em, allowPercent: false) ?? 0, 200));
            return layout;
        }

        private static string JustifyFromTextAlign(Dictionary<string, string> styles)
        {
            switch (GetStyle(styles, "text-align")?.Trim().ToLowerInvariant())
            {
                case "center":
                case "-webkit-center":
                    return "center";
                case "right":
                case "end":
                case "-webkit-right":
                    return "flex-end";
                default:
                    return null;
            }
        }

        // Children that become items: elements (display:contents is looked through) and runs of real text
        private void CollectRowItems(DomNode container, List<DomNode> items, int depth)
        {
            foreach (DomNode child in container.Children)
            {
                if (child.IsText)
                {
                    if (!IsCollapsibleWhitespace(child.Text)) items.Add(child);
                    continue;
                }

                if (!child.IsElement || ShouldSkip(child)) continue;

                if (depth < 10 && GetDisplay(GetStyles(child)) == "contents")
                {
                    CollectRowItems(child, items, depth + 1);
                    continue;
                }

                items.Add(child);
            }
        }

        private void RenderRow(RowLayout layout, BlockCollection target, RenderContext ctx)
        {
            if (layout.Kind == RowKind.Column)
            {
                // A column flexbox is normal flow, except that every child (even an inline one) is its own block
                IEnumerable<DomNode> ordered = layout.Reverse ? Enumerable.Reverse(layout.Items) : layout.Items;
                bool first = true;
                foreach (DomNode item in ordered)
                {
                    int before = target.Count;
                    RenderRowItem(item, target, ctx, sizedByRow: false);
                    if (!first && layout.RowGap > 0 && target.Count > before)
                    {
                        Block added = target.ElementAt(before);
                        added.Margin = new Thickness(added.Margin.Left, added.Margin.Top + layout.RowGap, added.Margin.Right, added.Margin.Bottom);
                    }
                    if (target.Count > before) first = false;
                }
                return;
            }

            if (layout.Kind == RowKind.Grid)
            {
                RenderGrid(layout, target, ctx);
                return;
            }

            double width = ctx.AvailableWidth;
            bool flex = layout.Kind == RowKind.Flex;
            var items = layout.Items.Select(n => MeasureRowItem(n, ctx, width, flex)).ToList();
            if (layout.Reverse) items.Reverse();

            if (layout.Kind == RowKind.Floats)
            {
                // Right floats stack from the right edge: the first one ends up rightmost
                var left = items.Where(i => !i.AlignEnd);
                var right = items.Where(i => i.AlignEnd).Reverse();
                items = left.Concat(right).ToList();
            }

            bool firstLine = true;
            foreach (List<RowItem> line in BreakIntoLines(items, width, layout.ColumnGap, layout.Wrap))
            {
                ResolveFlexibleLengths(line, width, layout.ColumnGap);
                Table table = BuildRowTable(line, width, layout, ctx);
                if (!firstLine && layout.RowGap > 0) table.Margin = new Thickness(0, layout.RowGap, 0, 0);
                target.Add(table);
                firstLine = false;
            }
        }

        private RowItem MeasureRowItem(DomNode node, RenderContext ctx, double containerWidth, bool flex)
        {
            var item = new RowItem { Node = node, Shrink = flex ? 1 : 0 };
            Dictionary<string, string> styles = node.IsElement ? GetStyles(node) : EmptyStyles;
            double em = ParseFontSize(GetStyle(styles, "font-size"), ctx.FontSize) ?? ctx.FontSize;

            var measure = new LineMeasure();
            MeasureNode(node, ctx.FontSize, false, ctx.Preformatted, measure, 0);
            measure.EndLine();
            double contentMin = measure.Min;
            double contentMax = Math.Max(measure.Max, measure.Min);

            double box = HorizontalBox(styles, em, includeMargins: false, containerWidth);
            double margins = HorizontalBox(styles, em, includeMargins: true, containerWidth) - box;
            bool borderBox = string.Equals(GetStyle(styles, "box-sizing")?.Trim(), "border-box", StringComparison.OrdinalIgnoreCase);

            // A CSS width/min/max converted to the item's outer width (margins included)
            double? Outer(string value)
            {
                double? length = ParseBoxLength(value, em, containerWidth);
                if (!length.HasValue) return null;
                return (borderBox ? Math.Max(length.Value, box) : length.Value + box) + margins;
            }

            double? width = Outer(GetStyle(styles, "width"));
            double? minWidth = Outer(GetStyle(styles, "min-width"));
            item.MaxSize = Outer(GetStyle(styles, "max-width"));

            double? basis = width;
            if (flex)
            {
                ParseFlex(styles, out double grow, out double shrink, out string basisSpec);
                item.Grow = grow;
                item.Shrink = shrink;
                if (basisSpec != null && basisSpec != "auto" && basisSpec != "content")
                {
                    basis = Outer(basisSpec) ?? basis;
                }
            }

            double natural = contentMax + box + margins;
            item.Basis = basis ?? natural;

            // min-width:auto on a flex item = its narrowest content (capped by an explicit width)
            double automaticMin = contentMin + box + margins;
            if (width.HasValue) automaticMin = Math.Min(automaticMin, width.Value);
            string overflow = GetStyle(styles, "overflow")?.Trim().ToLowerInvariant();
            if (overflow == "hidden" || overflow == "auto" || overflow == "scroll" || overflow == "clip") automaticMin = box + margins;
            item.MinSize = minWidth ?? automaticMin;

            // Floats and inline-blocks shrink to fit: never wider than the container unless their content can't wrap
            if (!flex && !width.HasValue) item.Basis = Math.Min(item.Basis, Math.Max(containerWidth, contentMin + box + margins));

            if (item.MaxSize.HasValue) item.Basis = Math.Min(item.Basis, item.MaxSize.Value);
            item.Basis = Math.Max(item.Basis, item.MinSize);

            item.AlignEnd = IsFloatEnd(styles);
            item.AutoMarginLeft = IsAuto(GetStyle(styles, "margin-left"));
            item.AutoMarginRight = IsAuto(GetStyle(styles, "margin-right"));
            return item;
        }

        // flex: none | auto | <grow> [<shrink>] [<basis>], then the longhands
        private static void ParseFlex(Dictionary<string, string> styles, out double grow, out double shrink, out string basis)
        {
            grow = 0;
            shrink = 1;
            basis = null;

            string flex = GetStyle(styles, "flex")?.Trim().ToLowerInvariant();
            if (flex != null)
            {
                switch (flex)
                {
                    case "none": shrink = 0; break;
                    case "auto": grow = 1; break;
                    case "initial": break;
                    default:
                        var numbers = new List<double>();
                        foreach (string token in CssParser.SplitWhitespaceTopLevel(flex))
                        {
                            double? number = ParseNumber(token);
                            if (number.HasValue && numbers.Count < 2 && basis == null) numbers.Add(number.Value);
                            else basis = token;
                        }
                        if (numbers.Count > 0) grow = numbers[0];
                        if (numbers.Count > 1) shrink = numbers[1];
                        // "flex: 1" means a basis of 0: free space is shared out evenly
                        if (numbers.Count > 0 && basis == null) basis = "0";
                        // "flex: 200px" means 1 1 200px
                        if (numbers.Count == 0 && basis != null) grow = 1;
                        break;
                }
            }

            double? g = ParseNumber(GetStyle(styles, "flex-grow")?.Trim());
            if (g.HasValue) grow = g.Value;
            double? s = ParseNumber(GetStyle(styles, "flex-shrink")?.Trim());
            if (s.HasValue) shrink = s.Value;
            string b = GetStyle(styles, "flex-basis")?.Trim().ToLowerInvariant();
            if (b != null) basis = b;

            grow = Math.Max(0, grow);
            shrink = Math.Max(0, shrink);
        }

        private static List<List<RowItem>> BreakIntoLines(List<RowItem> items, double width, double gap, bool wrap)
        {
            var lines = new List<List<RowItem>>();
            if (!wrap)
            {
                lines.Add(items);
                return lines;
            }

            var line = new List<RowItem>();
            double used = 0;
            foreach (RowItem item in items)
            {
                double needed = item.Basis + (line.Count > 0 ? gap : 0);
                if (line.Count > 0 && used + needed > width + 0.5)
                {
                    lines.Add(line);
                    line = new List<RowItem>();
                    used = 0;
                    needed = item.Basis;
                }
                line.Add(item);
                used += needed;
            }

            if (line.Count > 0) lines.Add(line);
            return lines;
        }

        // CSS flex: grow into free space by flex-grow, or shrink by flex-shrink x basis, never below the min size
        private static void ResolveFlexibleLengths(List<RowItem> line, double width, double gap)
        {
            double free = width - gap * Math.Max(0, line.Count - 1) - line.Sum(i => i.Basis);
            foreach (RowItem item in line) item.Width = item.Basis;

            if (free > 0)
            {
                double totalGrow = line.Sum(i => i.Grow);
                if (totalGrow > 0)
                {
                    // A total below 1 only hands out that fraction of the free space
                    double share = free / Math.Max(1, totalGrow);
                    foreach (RowItem item in line)
                    {
                        if (item.Grow <= 0) continue;
                        item.Width = item.Basis + share * item.Grow;
                        if (item.MaxSize.HasValue) item.Width = Math.Min(item.Width, Math.Max(item.MaxSize.Value, item.Basis));
                        item.Flexible = true;
                    }
                }
            }
            else if (free < 0)
            {
                double scaled = line.Sum(i => i.Shrink * i.Basis);
                if (scaled > 0)
                {
                    foreach (RowItem item in line)
                    {
                        item.Width = Math.Max(item.MinSize, item.Basis + free * item.Shrink * item.Basis / scaled);
                    }
                }
            }

            foreach (RowItem item in line) item.Width = Math.Max(1, item.Width);
        }

        private Table BuildRowTable(List<RowItem> line, double width, RowLayout layout, RenderContext ctx)
        {
            int n = line.Count;
            double free = Math.Max(0, width - line.Sum(i => i.Width) - layout.ColumnGap * Math.Max(0, n - 1));
            double lead = 0, trail = 0;
            var before = new double[n];
            var after = new double[n];
            var between = new double[n];

            if (free > 0.5)
            {
                int autoMargins = layout.Kind == RowKind.Flex ? line.Count(i => i.AutoMarginLeft) + line.Count(i => i.AutoMarginRight) : 0;
                int firstEnd = line.FindIndex(i => i.AlignEnd);

                if (autoMargins > 0)
                {
                    // margin-left:auto pushes an item (and those after it) to the far end
                    double share = free / autoMargins;
                    for (int i = 0; i < n; i++)
                    {
                        if (line[i].AutoMarginLeft) before[i] = share;
                        if (line[i].AutoMarginRight) after[i] = share;
                    }
                }
                else if (firstEnd >= 0)
                {
                    if (firstEnd == 0) lead = free;
                    else between[firstEnd - 1] = free;
                }
                else
                {
                    string justify = layout.Justify ?? "flex-start";
                    if (layout.Reverse && layout.Kind == RowKind.Flex)
                    {
                        // row-reverse starts at the right edge
                        if (justify == "flex-start" || justify == "start" || justify == "normal") justify = "flex-end";
                        else if (justify == "flex-end" || justify == "end") justify = "flex-start";
                    }

                    switch (justify)
                    {
                        case "flex-end":
                        case "end":
                        case "right":
                            lead = free;
                            break;
                        case "center":
                            lead = trail = free / 2;
                            break;
                        case "space-between":
                            if (n == 1) trail = free;
                            else for (int i = 0; i < n - 1; i++) between[i] = free / (n - 1);
                            break;
                        case "space-around":
                            lead = trail = free / (2 * n);
                            for (int i = 0; i < n - 1; i++) between[i] = free / n;
                            break;
                        case "space-evenly":
                            lead = trail = free / (n + 1);
                            for (int i = 0; i < n - 1; i++) between[i] = free / (n + 1);
                            break;
                        default:
                            trail = free;
                            break;
                    }
                }
            }

            var columns = new List<RowColumn>();
            void Spacer(double w, bool star)
            {
                if (w >= 0.5) columns.Add(new RowColumn { Width = w, Star = star });
            }

            Spacer(lead, true);
            for (int i = 0; i < n; i++)
            {
                Spacer(before[i], true);
                columns.Add(new RowColumn { Width = line[i].Width, Star = line[i].Flexible, Item = line[i] });
                Spacer(after[i], true);
                if (i < n - 1)
                {
                    Spacer(layout.ColumnGap, false);
                    Spacer(between[i], true);
                }
            }
            Spacer(trail, true);

            var table = new Table { CellSpacing = 0, Margin = new Thickness(0) };
            AddColumns(table, columns.Select(c => (c.Width, c.Star)));

            var row = new TableRow();
            var alignments = new List<KeyValuePair<TableCell, double>>();
            foreach (RowColumn column in columns)
            {
                var cell = new TableCell();
                if (column.Item != null)
                {
                    RenderContext cellCtx = ctx.Derive();
                    cellCtx.AvailableWidth = Math.Max(16, column.Width);
                    RenderRowItem(column.Item.Node, cell.Blocks, cellCtx);
                    if (cell.Blocks.Count > 0) alignments.Add(new KeyValuePair<TableCell, double>(cell, GetItemVerticalAlign(column.Item.Node, layout)));
                }
                row.Cells.Add(cell);
            }
            QueueVerticalAlignment(alignments);

            var group = new TableRowGroup();
            group.Rows.Add(row);
            table.RowGroups.Add(group);
            return table;
        }

        // WPF reads star values as percentages (see RenderTable), so the star columns are scaled to sum to 100
        private static void AddColumns(Table table, IEnumerable<(double Width, bool Star)> columns)
        {
            var list = columns.ToList();
            double starTotal = list.Where(c => c.Star).Sum(c => Math.Max(0.5, c.Width));
            foreach (var column in list)
            {
                double w = Math.Max(0.5, column.Width);
                table.Columns.Add(new TableColumn
                {
                    Width = column.Star && starTotal > 0 ? new GridLength(w * 100.0 / starTotal, GridUnitType.Star) : new GridLength(w)
                });
            }
        }

        // One item of a row: block items render as themselves, text and inline items become a block of their own
        // sizedByRow: the row already gave the item its width, so the item's own width/max-width must not apply again
        private void RenderRowItem(DomNode node, BlockCollection target, RenderContext ctx, bool sizedByRow = true)
        {
            RenderContext itemCtx = ctx.Derive();
            itemCtx.RowItem = sizedByRow;
            if (sizedByRow) itemCtx.NoFloaters = true; // row items live in table cells, where WPF allows no floaters

            if (node.IsElement && IsBlockLevel(node))
            {
                RenderBlockElement(node, target, itemCtx);
                return;
            }

            itemCtx.RowItem = false;
            var paragraph = new Paragraph { Margin = new Thickness(0) };
            if (node.IsElement && !IsAtomicInline(node))
            {
                // The item's box goes on the paragraph, so RenderInline must not add it again as spacing
                Dictionary<string, string> styles = GetStyles(node);
                ApplyBoxStyles(paragraph, styles, itemCtx);
                ApplyBlockAlignment(paragraph, node, styles);
                if (!sizedByRow) ApplyWidthConstraint(paragraph, styles, itemCtx);
                Brush background = ParseBackground(styles);
                if (background != null) paragraph.Background = background;
                itemCtx.BlockifiedNode = node;
            }

            var state = new InlineState();
            RenderInline(node, WrapInContextLink(paragraph.Inlines, itemCtx), itemCtx, state);
            FlushParagraph(paragraph, state, target);
        }

        private void RenderGrid(RowLayout layout, BlockCollection target, RenderContext ctx)
        {
            double width = ctx.AvailableWidth;
            double gap = layout.ColumnGap;
            List<GridTrack> tracks = ParseGridTracks(layout.TemplateColumns, width, gap, ctx.FontSize);
            int n = tracks.Count;
            if (n <= 1)
            {
                // One column: plain block flow
                foreach (DomNode item in layout.Items) RenderRowItem(item, target, ctx, sizedByRow: false);
                return;
            }

            // Auto placement, row by row; an item that doesn't fit the rest of a row starts the next one
            var rows = new List<List<(DomNode Node, int Column, int Span)>>();
            int column = n;
            foreach (DomNode item in layout.Items)
            {
                int span = Math.Min(n, ParseGridSpan(item.IsElement ? GetStyles(item) : EmptyStyles, n));
                if (column + span > n)
                {
                    rows.Add(new List<(DomNode, int, int)>());
                    column = 0;
                }
                rows[rows.Count - 1].Add((item, column, span));
                column += span;
            }

            // Content sizes of single-column items size the auto tracks and keep fr tracks from crushing content
            var minWidths = new double[n];
            var maxWidths = new double[n];
            foreach (var row in rows)
            {
                foreach (var placed in row)
                {
                    if (placed.Span != 1) continue;
                    RowItem measured = MeasureRowItem(placed.Node, ctx, width, flex: false);
                    minWidths[placed.Column] = Math.Max(minWidths[placed.Column], measured.MinSize);
                    maxWidths[placed.Column] = Math.Max(maxWidths[placed.Column], measured.Basis);
                }
            }

            double available = Math.Max(0, width - gap * (n - 1));
            var widths = new double[n];
            double used = 0, frTotal = 0, autoMin = 0, autoMax = 0;
            for (int c = 0; c < n; c++)
            {
                GridTrack track = tracks[c];
                if (track.Fixed >= 0) { widths[c] = track.Fixed; used += widths[c]; }
                else if (track.Fr > 0) frTotal += track.Fr;
                else { autoMin += minWidths[c]; autoMax += maxWidths[c]; }
            }

            double remaining = available - used;
            double frSpace = Math.Max(0, remaining - autoMax);
            for (int c = 0; c < n; c++)
            {
                GridTrack track = tracks[c];
                if (!track.IsAuto) continue;
                if (frSpace > 0 || (frTotal == 0 && remaining >= autoMax)) widths[c] = maxWidths[c];
                else if (remaining <= autoMin || autoMax <= autoMin) widths[c] = minWidths[c];
                else widths[c] = minWidths[c] + (maxWidths[c] - minWidths[c]) * (remaining - autoMin) / (autoMax - autoMin);
            }

            for (int c = 0; c < n; c++)
            {
                GridTrack track = tracks[c];
                if (track.Fr <= 0) continue;
                widths[c] = Math.Max(Math.Max(track.Min, minWidths[c]), frTotal > 0 ? frSpace * track.Fr / frTotal : 0);
            }

            // Columns: track, gap, track, gap, ... ; fr tracks stretch with the window
            var columns = new List<(double Width, bool Star)>();
            for (int c = 0; c < n; c++)
            {
                columns.Add((Math.Max(1, widths[c]), tracks[c].Fr > 0));
                if (c < n - 1) columns.Add((Math.Max(0.5, gap), false));
            }

            var table = new Table { CellSpacing = 0, Margin = new Thickness(0) };
            AddColumns(table, columns);
            var group = new TableRowGroup();

            for (int r = 0; r < rows.Count; r++)
            {
                var tableRow = new TableRow();
                var alignments = new List<KeyValuePair<TableCell, double>>();
                double bottom = r < rows.Count - 1 ? layout.RowGap : 0;
                int position = 0;

                foreach (var placed in rows[r])
                {
                    while (position < placed.Column)
                    {
                        tableRow.Cells.Add(new TableCell { Padding = new Thickness(0, 0, 0, bottom) });
                        if (position < n - 1) tableRow.Cells.Add(new TableCell());
                        position++;
                    }

                    var cell = new TableCell { ColumnSpan = placed.Span * 2 - 1, Padding = new Thickness(0, 0, 0, bottom) };
                    double cellWidth = gap * (placed.Span - 1);
                    for (int c = placed.Column; c < placed.Column + placed.Span; c++) cellWidth += widths[c];

                    RenderContext cellCtx = ctx.Derive();
                    cellCtx.AvailableWidth = Math.Max(16, cellWidth);
                    RenderRowItem(placed.Node, cell.Blocks, cellCtx);
                    tableRow.Cells.Add(cell);
                    if (cell.Blocks.Count > 0) alignments.Add(new KeyValuePair<TableCell, double>(cell, GetItemVerticalAlign(placed.Node, layout)));

                    position += placed.Span;
                    if (position < n) tableRow.Cells.Add(new TableCell());
                }

                QueueVerticalAlignment(alignments);
                group.Rows.Add(tableRow);
            }

            table.RowGroups.Add(group);
            target.Add(table);
        }

        // grid-template-columns: lengths, %, fr, auto, minmax(), repeat(N | auto-fill | auto-fit, ...), [line names]
        private static List<GridTrack> ParseGridTracks(string template, double width, double gap, double em)
        {
            var tracks = new List<GridTrack>();
            string cleaned = Regex.Replace(template ?? string.Empty, @"\[[^\]]*\]", " ");

            foreach (string token in CssParser.SplitWhitespaceTopLevel(cleaned))
            {
                string lower = token.ToLowerInvariant();
                if (lower.StartsWith("repeat(") && lower.EndsWith(")"))
                {
                    List<string> args = CssParser.SplitTopLevel(lower.Substring(7, lower.Length - 8), ',');
                    if (args.Count < 2) continue;

                    List<GridTrack> pattern = CssParser.SplitWhitespaceTopLevel(args[1]).Select(t => ParseGridTrack(t, width, em)).ToList();
                    if (pattern.Count == 0) continue;

                    string count = args[0].Trim();
                    int times;
                    if (count == "auto-fill" || count == "auto-fit")
                    {
                        // As many tracks as fit at their minimum size
                        double patternMin = pattern.Sum(t => t.Fixed >= 0 ? t.Fixed : Math.Max(t.Min, 1));
                        double step = patternMin + gap * pattern.Count;
                        times = step > 1 ? Math.Max(1, (int)Math.Floor((width + gap) / step)) : 1;
                    }
                    else if (!int.TryParse(count, out times))
                    {
                        continue;
                    }

                    for (int i = 0; i < Math.Min(times, 24); i++) tracks.AddRange(pattern.Select(CloneTrack));
                }
                else
                {
                    tracks.Add(ParseGridTrack(lower, width, em));
                }

                if (tracks.Count >= 24) break;
            }

            return tracks.Take(24).ToList();
        }

        private static GridTrack CloneTrack(GridTrack t) => new GridTrack { Fixed = t.Fixed, Fr = t.Fr, Min = t.Min };

        private static GridTrack ParseGridTrack(string token, double width, double em)
        {
            token = token.Trim();
            if (token.EndsWith("fr"))
            {
                double? fr = ParseNumber(token.Substring(0, token.Length - 2));
                return new GridTrack { Fr = fr.HasValue && fr.Value > 0 ? fr.Value : 1 };
            }

            if (token.StartsWith("minmax(") && token.EndsWith(")"))
            {
                List<string> parts = CssParser.SplitTopLevel(token.Substring(7, token.Length - 8), ',');
                if (parts.Count == 2)
                {
                    GridTrack max = ParseGridTrack(parts[1], width, em);
                    double min = ParseBoxLength(parts[0].Trim(), em, width) ?? 0;
                    if (max.Fr > 0) return new GridTrack { Fr = max.Fr, Min = min };
                    if (max.Fixed >= 0) return new GridTrack { Fixed = Math.Max(min, max.Fixed) };
                    return new GridTrack { Min = min };
                }
            }

            if (token.StartsWith("fit-content(")) return new GridTrack();

            double? length = ParseBoxLength(token, em, width);
            return length.HasValue ? new GridTrack { Fixed = length.Value } : new GridTrack();
        }

        // grid-column: span N | <start> / <end> | <start> / span N
        private static int ParseGridSpan(Dictionary<string, string> styles, int trackCount)
        {
            string value = GetStyle(styles, "grid-column");
            if (value == null)
            {
                string start = GetStyle(styles, "grid-column-start");
                string end = GetStyle(styles, "grid-column-end");
                if (start == null && end == null) return 1;
                value = (start ?? "auto") + " / " + (end ?? "auto");
            }

            value = value.Trim().ToLowerInvariant();
            string[] parts = value.Split('/');

            int Span(string part)
            {
                part = part.Trim();
                return part.StartsWith("span ") && int.TryParse(part.Substring(5).Trim(), out int s) && s > 0 ? s : 0;
            }

            if (parts.Length == 1) return Math.Max(1, Span(parts[0]));

            int endSpan = Span(parts[1]);
            if (endSpan > 0) return endSpan;
            int startSpan = Span(parts[0]);
            if (startSpan > 0) return startSpan;

            if (int.TryParse(parts[0].Trim(), out int a) && int.TryParse(parts[1].Trim(), out int b))
            {
                if (a < 0) a = trackCount + 2 + a;
                if (b < 0) b = trackCount + 2 + b;
                return Math.Max(1, Math.Abs(b - a));
            }

            return 1;
        }

        // Min and max width of a row container, for table and row measurement
        private void MeasureRow(RowLayout layout, double fontSize, bool bold, bool preformatted, LineMeasure measure, int depth)
        {
            double minSum = 0, minMax = 0, maxSum = 0, widestMax = 0;
            int count = 0;

            foreach (DomNode item in layout.Items)
            {
                var itemMeasure = new LineMeasure();
                MeasureNode(item, fontSize, bold, preformatted, itemMeasure, depth + 1);
                itemMeasure.EndLine();

                double box = HorizontalBox(item.IsElement ? GetStyles(item) : EmptyStyles, fontSize, includeMargins: true);
                double min = itemMeasure.Min + box;
                double max = Math.Max(itemMeasure.Max, itemMeasure.Min) + box;

                minSum += min;
                minMax = Math.Max(minMax, min);
                maxSum += max;
                widestMax = Math.Max(widestMax, max);
                count++;
            }

            if (count == 0) return;

            double rowMin, rowMax;
            if (layout.Kind == RowKind.Column)
            {
                rowMin = minMax;
                rowMax = widestMax;
            }
            else if (layout.Kind == RowKind.Grid)
            {
                int columns = Math.Max(1, Math.Min(count, ParseGridTracks(layout.TemplateColumns, _viewportWidth, layout.ColumnGap, fontSize).Count));
                rowMin = minMax * columns + layout.ColumnGap * (columns - 1);
                rowMax = widestMax * columns + layout.ColumnGap * (columns - 1);
            }
            else
            {
                double gaps = layout.ColumnGap * (count - 1);
                rowMax = maxSum + gaps;
                rowMin = layout.Wrap ? minMax : minSum + gaps;
            }

            measure.EndLine();
            measure.Min = Math.Max(measure.Min, rowMin);
            measure.Max = Math.Max(measure.Max, rowMax);
        }

        // Horizontal padding + border (and margins if asked) of an element
        private static double HorizontalBox(Dictionary<string, string> styles, double em, bool includeMargins, double? containerWidth = null)
        {
            if (styles == null || styles.Count == 0) return 0;

            Thickness padding = new Thickness(0);
            ReadSides(styles, "padding-", em, ref padding, containerWidth);
            double total = Horizontal(padding);

            if (ReadBorder(styles, out Thickness border, out _)) total += Horizontal(border);

            if (includeMargins)
            {
                Thickness margin = new Thickness(0);
                ReadSides(styles, "margin-", em, ref margin, containerWidth);
                total += Horizontal(margin);
            }

            return total;
        }

        #endregion

        #region Background images and gradients

        private static readonly Regex CssUrlRegex = new Regex(@"url\(\s*(['""]?)(?<url>[^'"")]+)\1\s*\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // background-image: url(...). Only tiled backgrounds and cover/contain pictures are drawn: a no-repeat image
        // positioned with background-position is usually an icon or a sprite sheet, which WPF can't crop or place.
        // The image loads in the background and replaces the colour when it arrives. Returns true if a load started.
        private bool ApplyBackgroundImage(Dictionary<string, string> styles, Action<Brush> apply)
        {
            if (styles == null || styles.Count == 0) return false;

            string image = GetStyle(styles, "background-image");
            string shorthand = GetStyle(styles, "background");
            string source = image ?? shorthand;
            if (source == null || source.IndexOf("url(", StringComparison.OrdinalIgnoreCase) < 0) return false;

            Match match = CssUrlRegex.Match(source);
            if (!match.Success) return false;

            string all = ((shorthand ?? string.Empty) + " " + (GetStyle(styles, "background-repeat") ?? string.Empty) + " " +
                          (GetStyle(styles, "background-size") ?? string.Empty)).ToLowerInvariant();
            string repeat = GetStyle(styles, "background-repeat")?.Trim().ToLowerInvariant();
            if (repeat == null)
            {
                if (all.Contains("no-repeat")) repeat = "no-repeat";
                else if (all.Contains("repeat-x")) repeat = "repeat-x";
                else if (all.Contains("repeat-y")) repeat = "repeat-y";
                else repeat = "repeat";
            }

            string fit = all.Contains("cover") ? "cover" : all.Contains("contain") ? "contain" : null;
            if (fit == null && repeat.StartsWith("no-repeat")) return false;

            string url = ResolveUrl(match.Groups["url"].Value);
            if (url == null) return false;

            LoadBackgroundImage(url, fit, repeat, apply);
            return true;
        }

        private async void LoadBackgroundImage(string url, string fit, string repeat, Action<Brush> apply)
        {
            try
            {
                BitmapSource bitmap = await GetBitmapAsync(url);
                if (bitmap == null || _cancellationToken.IsCancellationRequested) return;

                var brush = new ImageBrush(bitmap);
                if (fit != null)
                {
                    brush.Stretch = fit == "cover" ? Stretch.UniformToFill : Stretch.Uniform;
                    brush.AlignmentX = AlignmentX.Center;
                    brush.AlignmentY = AlignmentY.Center;
                }
                else
                {
                    // Tiles at the image's pixel size (CSS px), from the top-left corner
                    brush.Stretch = Stretch.Fill;
                    brush.AlignmentX = AlignmentX.Left;
                    brush.AlignmentY = AlignmentY.Top;
                    brush.ViewportUnits = BrushMappingMode.Absolute;
                    brush.Viewport = new Rect(0, 0, Math.Max(1, bitmap.PixelWidth), Math.Max(1, bitmap.PixelHeight));
                    brush.TileMode = TileMode.Tile; // WPF tiles both ways; repeat-x / repeat-y also tile both
                }

                brush.Freeze();
                apply(brush);
            }
            catch (Exception)
            {
                // A background that fails to load just leaves the colour
            }
        }

        // linear-gradient(<angle> | to <side>, <color> [<pos>], ...) and radial-gradient(...) as WPF gradient brushes
        private static Brush ParseGradient(string value)
        {
            string lower = value.ToLowerInvariant();
            int start = lower.IndexOf("gradient(", StringComparison.Ordinal);
            if (start < 0) return null;

            bool radial = lower.Substring(0, start).EndsWith("radial-");
            int open = start + "gradient".Length;
            int close = FindClosingParen(lower, open);
            if (close < 0) return null;

            List<string> args = CssParser.SplitTopLevel(lower.Substring(open + 1, close - open - 1), ',');
            if (args.Count == 0) return null;

            // Optional first argument: direction (linear) or shape/position (radial)
            double angle = 180; // CSS default: to bottom
            int first = 0;
            string head = args[0].Trim();
            if (radial)
            {
                if (TryParseColor(CssParser.SplitWhitespaceTopLevel(head).FirstOrDefault() ?? string.Empty) == null) first = 1;
            }
            else if (head.StartsWith("to "))
            {
                bool top = head.Contains("top"), bottom = head.Contains("bottom"), left = head.Contains("left"), right = head.Contains("right");
                double x = right ? 1 : left ? -1 : 0;
                double y = bottom ? 1 : top ? -1 : 0;
                angle = Math.Atan2(x, -y) * 180 / Math.PI;
                first = 1;
            }
            else if (head.EndsWith("deg") || head.EndsWith("turn") || head.EndsWith("rad"))
            {
                double? number = ParseNumber(head.TrimEnd('d', 'e', 'g', 't', 'u', 'r', 'n', 'a'));
                if (number.HasValue)
                {
                    angle = head.EndsWith("deg") ? number.Value : head.EndsWith("turn") ? number.Value * 360 : number.Value * 180 / Math.PI;
                }
                first = 1;
            }

            var colors = new List<Color>();
            var offsets = new List<double?>();
            for (int i = first; i < args.Count; i++)
            {
                List<string> parts = CssParser.SplitWhitespaceTopLevel(args[i].Trim());
                if (parts.Count == 0) continue;
                Color? color = TryParseColor(parts[0]);
                if (!color.HasValue) continue;

                colors.Add(color.Value);
                offsets.Add(parts.Count > 1 && TryParsePercent(parts[1], out double percent) ? percent / 100.0 : parts.Count > 1 && parts[1] == "0" ? 0 : (double?)null);
            }

            if (colors.Count == 0) return null;
            if (colors.Count == 1) return Freeze(new SolidColorBrush(colors[0]));

            // Stops without a position are spread evenly between their neighbours
            if (!offsets[0].HasValue) offsets[0] = 0;
            if (!offsets[offsets.Count - 1].HasValue) offsets[offsets.Count - 1] = 1;
            for (int i = 1; i < offsets.Count - 1; i++)
            {
                if (offsets[i].HasValue) continue;
                int next = i + 1;
                while (!offsets[next].HasValue) next++;
                double from = offsets[i - 1].Value, to = offsets[next].Value;
                offsets[i] = from + (to - from) / (next - i + 1);
            }

            var stops = new GradientStopCollection();
            for (int i = 0; i < colors.Count; i++) stops.Add(new GradientStop(colors[i], Math.Max(0, Math.Min(1, offsets[i].Value))));

            GradientBrush brush;
            if (radial)
            {
                brush = new RadialGradientBrush(stops);
            }
            else
            {
                // CSS: 0deg points up, 90deg right
                double radians = angle * Math.PI / 180;
                double dx = Math.Sin(radians) / 2, dy = -Math.Cos(radians) / 2;
                brush = new LinearGradientBrush(stops, new Point(0.5 - dx, 0.5 - dy), new Point(0.5 + dx, 0.5 + dy));
            }

            return Freeze(brush);
        }

        private static int FindClosingParen(string text, int open)
        {
            int depth = 0;
            for (int i = open; i < text.Length; i++)
            {
                if (text[i] == '(') depth++;
                else if (text[i] == ')' && --depth == 0) return i;
            }
            return -1;
        }

        #endregion

        #region Inline-block boxes

        // WPF inline elements can only paint a background behind their text. An inline-block with a background,
        // border or vertical padding becomes a Border (padding, corner radius) holding a TextBlock with its content.
        private bool TryRenderInlineBox(DomNode node, InlineCollection target, RenderContext ctx, InlineState state)
        {
            if (!node.IsElement || IsAtomicInline(node) || ctx.Depth > MaxRenderDepth - 10) return false;

            Dictionary<string, string> styles = GetStyles(node);
            string display = GetDisplay(styles);
            if (display != "inline-block" && display != "inline-flex" && display != "inline-grid") return false;
            if (HasBlockDescendant(node)) return false;

            Brush background = ParseBackground(styles);
            bool hasBorder = ReadBorder(styles, out Thickness border, out string borderColor) && !IsZero(border);
            Thickness padding = new Thickness(0);
            ReadSides(styles, "padding-", ctx.FontSize, ref padding, ctx.AvailableWidth);
            if (background == null && !hasBorder && padding.Top + padding.Bottom < 1) return false;

            Thickness margin = new Thickness(0);
            ReadSides(styles, "margin-", ctx.FontSize, ref margin, ctx.AvailableWidth);

            var text = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = Math.Max(16, ctx.AvailableWidth - Horizontal(padding) - Horizontal(border) - Horizontal(margin))
            };

            RenderContext inner = ctx.Derive();
            inner.BlockifiedNode = node;
            var innerState = new InlineState();
            RenderInline(node, text.Inlines, inner, innerState);
            if (!innerState.HasContent) return false;
            TrimTrailingWhitespace(text.Inlines);

            var box = new Border
            {
                Child = text,
                Background = background,
                Padding = padding,
                BorderThickness = hasBorder ? border : new Thickness(0),
                BorderBrush = hasBorder ? (ParseCssColor(borderColor) ?? GetStyleColor(styles) ?? Brushes.Black) : null,
                CornerRadius = new CornerRadius(ParseBorderRadius(styles, ctx.FontSize)),
                Margin = new Thickness(margin.Left, 0, margin.Right, 0)
            };

            RenderedNode.HookEmbedded(box);
            target.Add(new InlineUIContainer(box) { BaselineAlignment = BaselineAlignment.Center });
            state.HasContent = true;
            state.LastWasSpace = false;
            return true;
        }

        // First radius of border-radius (WPF corners are circular, one value per corner)
        private static double ParseBorderRadius(Dictionary<string, string> styles, double em)
        {
            string value = GetStyle(styles, "border-radius") ?? GetStyle(styles, "border-top-left-radius");
            if (string.IsNullOrWhiteSpace(value)) return 0;

            string first = CssParser.SplitWhitespaceTopLevel(value.Split('/')[0]).FirstOrDefault();
            double? radius = first != null && !first.EndsWith("%") ? ParseCssLength(first, em, allowPercent: false) : null;
            return Math.Max(0, Math.Min(radius ?? 0, 200));
        }

        #endregion

        #region Aspect-ratio boxes

        // The intrinsic-ratio box of app UIs (cards, posters, thumbnails): an element holding an empty "padder" whose
        // padding-bottom is a percentage of the width, with the real content absolutely positioned on top of it.
        // FlowDocument has no absolute positioning, so the box becomes one AspectRatioPanel whose height follows its
        // width, and each layer (the padder's own content, then every absolute child) is stacked on it in order.
        // An element with aspect-ratio and no content in the normal flow is drawn the same way.
        private bool TryRenderAspectBox(DomNode node, BlockCollection target, RenderContext ctx, Dictionary<string, string> styles, bool sizedByRow)
        {
            if (!TryGetAspectLayers(node, styles, out double ratio, out DomNode padder, out List<DomNode> layers)) return false;

            var container = new BlockUIContainer { Margin = new Thickness(0) };
            ApplyBlockDefaults(node, container, ctx);
            ApplyTextStyles(container, styles, ctx);
            ApplyBoxStyles(container, styles, ctx);
            if (!sizedByRow) ApplyWidthConstraint(container, styles, ctx);
            RenderContext inner = ctx.Derive();
            ShrinkAvailableWidth(inner, container);

            var panel = new AspectRatioPanel
            {
                Ratio = ratio,
                FallbackWidth = inner.AvailableWidth,
                ClipToBounds = true
            };
            RenderedNode.SetNode(panel, node);
            Brush background = ParseBackground(styles);
            if (background != null) panel.Background = background;
            ApplyBackgroundImage(styles, brush => panel.Background = brush);
            if (IsInsideClickable(node) || ctx.LinkHref != null) panel.Cursor = Cursors.Hand;

            foreach (DomNode layer in layers)
            {
                panel.Children.Add(BuildAspectLayer(layer, inner, 0, ReferenceEquals(layer, padder)));
            }

            container.Child = panel;
            RenderedNode.HookEmbedded(panel);
            target.Add(container);
            return true;
        }

        // ratio = height / width. layers: the padder first (positioned content paints above the normal flow), then
        // the absolutely positioned children in document order.
        private bool TryGetAspectLayers(DomNode node, Dictionary<string, string> styles, out double ratio, out DomNode padder, out List<DomNode> layers)
        {
            ratio = 0;
            padder = null;
            layers = null;
            if (!node.IsElement || NonRowTags.Contains(node.TagName) || AtomicInlineTags.Contains(node.TagName)) return false;

            double? declared = ParseAspectRatio(GetStyle(styles, "aspect-ratio"));
            var positioned = new List<DomNode>();
            foreach (DomNode child in node.Children)
            {
                if (child.IsText)
                {
                    if (IsCollapsibleWhitespace(child.Text)) continue;
                    return false;
                }
                if (!child.IsElement || ShouldSkip(child)) continue;

                Dictionary<string, string> childStyles = GetStyles(child);
                if (GetStyle(childStyles, "position")?.Trim().ToLowerInvariant() == "absolute")
                {
                    positioned.Add(child);
                    continue;
                }

                double? percent = declared.HasValue || padder != null ? null : GetPadderPercent(childStyles);
                if (!percent.HasValue) return false; // real content in the normal flow: normal layout
                padder = child;
                ratio = percent.Value / 100.0;
            }

            if (padder == null)
            {
                if (!declared.HasValue) return false;
                ratio = declared.Value;
            }
            if (ratio < 0.02 || ratio > 10) return false;

            // Only an empty padder (its video iframe isn't drawn): leave no blank hole
            if (positioned.Count == 0 && padder != null && !padder.Children.Any(c => c.IsElement || !IsCollapsibleWhitespace(c.Text ?? string.Empty))
                && ParseBackground(styles) == null && GetStyle(styles, "background-image") == null && GetStyle(styles, "background") == null)
            {
                return false;
            }

            layers = new List<DomNode>(positioned.Count + 1);
            if (padder != null) layers.Add(padder);
            layers.AddRange(positioned);
            return true;
        }

        // padding-bottom (or padding-top) as a percentage of the width, on an element with no height of its own
        private static double? GetPadderPercent(Dictionary<string, string> styles)
        {
            string height = GetStyle(styles, "height")?.Trim();
            if (!string.IsNullOrEmpty(height) && height != "0" && height != "0px" && height != "auto") return null;

            string bottom = GetStyle(styles, "padding-bottom") ?? GetStyle(styles, "padding-top");
            if (bottom == null)
            {
                string shorthand = GetStyle(styles, "padding");
                if (shorthand != null)
                {
                    List<string> parts = CssParser.SplitWhitespaceTopLevel(shorthand).ToList();
                    if (parts.Count == 1 || parts.Count == 2) bottom = parts[0];
                    else if (parts.Count >= 3) bottom = parts[2];
                }
            }
            if (bottom == null || !TryParsePercent(bottom.Trim(), out double percent) || percent <= 0) return null;
            return percent;
        }

        // aspect-ratio: 16 / 9, 1.5 or "auto 16/9", as height / width
        private static double? ParseAspectRatio(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            string text = value.ToLowerInvariant().Replace("auto", " ").Trim();
            if (text.Length == 0) return null;

            string[] parts = text.Split('/');
            if (!double.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double width) || width <= 0) return null;
            double height = 1;
            if (parts.Length > 1 && (!double.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out height) || height <= 0)) return null;
            return height / width;
        }

        // One layer of an aspect box: its background (colour or picture), its text centred the way flexbox would,
        // and its own positioned or full-size children as further layers on top
        private FrameworkElement BuildAspectLayer(DomNode node, RenderContext ctx, int depth, bool isPadder)
        {
            Dictionary<string, string> styles = GetStyles(node);
            var layer = new Border
            {
                Background = ParseBackground(styles),
                CornerRadius = new CornerRadius(ParseBorderRadius(styles, ctx.FontSize)),
                ClipToBounds = true
            };
            ApplyBackgroundImage(styles, brush => layer.Background = brush);
            RenderedNode.SetNode(layer, node);
            if (node.TagName == "a" && node.HasAttribute("href")) layer.Cursor = Cursors.Hand;

            if (isPadder)
            {
                // Its padding is the box's height, not space around the content
                layer.HorizontalAlignment = HorizontalAlignment.Stretch;
                layer.VerticalAlignment = VerticalAlignment.Stretch;
            }
            else
            {
                PlaceAspectLayer(layer, styles, ctx);
                Thickness padding = new Thickness(0);
                if (ReadSides(styles, "padding-", ctx.FontSize, ref padding, ctx.AvailableWidth)) layer.Padding = padding;
            }

            RenderContext inner = ctx.Derive();
            inner.NoFloaters = true;
            double? fontSize = ParseFontSize(GetStyle(styles, "font-size"), ctx.FontSize);
            if (fontSize.HasValue) inner.FontSize = fontSize.Value;

            var text = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                FontSize = inner.FontSize
            };
            Brush color = ParseCssColor(GetStyle(styles, "color"));
            if (color != null) text.Foreground = color;
            string weight = GetStyle(styles, "font-weight")?.Trim().ToLowerInvariant();
            if (weight == "bold" || weight == "bolder" || (int.TryParse(weight, out int w) && w >= 600)) text.FontWeight = FontWeights.Bold;

            string display = GetDisplay(styles);
            bool flex = display == "flex" || display == "inline-flex" || display == "grid";
            string alignItems = GetStyle(styles, "align-items")?.Trim().ToLowerInvariant();
            string justify = GetStyle(styles, "justify-content")?.Trim().ToLowerInvariant();
            TextAlignment? textAlign = ParseTextAlign(GetStyle(styles, "text-align"));
            text.VerticalAlignment = flex && alignItems == "center" ? VerticalAlignment.Center
                                   : flex && alignItems == "flex-end" ? VerticalAlignment.Bottom
                                   : VerticalAlignment.Top;
            if (flex && justify == "center") text.HorizontalAlignment = HorizontalAlignment.Center;
            else if (flex && (justify == "flex-end" || justify == "end")) text.HorizontalAlignment = HorizontalAlignment.Right;
            if (textAlign.HasValue) text.TextAlignment = textAlign.Value;

            var grid = new Grid();
            var state = new InlineState();
            foreach (DomNode child in node.Children)
            {
                if (child.IsElement && !ShouldSkip(child) && depth < 6 && IsAspectSublayer(child))
                {
                    grid.Children.Add(BuildAspectLayer(child, inner, depth + 1, false));
                    continue;
                }
                if (child.IsElement && state.HasContent && !ShouldSkip(child) && IsBlockLevel(child))
                {
                    text.Inlines.Add(new LineBreak());
                    state.LastWasSpace = true;
                }
                RenderInline(child, text.Inlines, inner, state);
            }
            if (state.HasContent)
            {
                TrimTrailingWhitespace(text.Inlines);
                grid.Children.Insert(0, text);
            }

            layer.Child = grid;
            return layer;
        }

        // A child that is a layer of its own: absolutely positioned, or sized to fill its parent
        private bool IsAspectSublayer(DomNode node)
        {
            Dictionary<string, string> styles = GetStyles(node);
            if (GetStyle(styles, "position")?.Trim().ToLowerInvariant() == "absolute") return true;
            return GetStyle(styles, "width")?.Trim() == "100%" && GetStyle(styles, "height")?.Trim() == "100%";
        }

        // top / right / bottom / left (or inset) and width / height of a positioned layer, as WPF alignment and margin
        private static void PlaceAspectLayer(FrameworkElement layer, Dictionary<string, string> styles, RenderContext ctx)
        {
            string[] inset = CssParser.SplitWhitespaceTopLevel(GetStyle(styles, "inset") ?? string.Empty).ToArray();
            string Side(string name, int index)
            {
                string value = GetStyle(styles, name);
                if (value != null || inset.Length == 0) return value;
                // inset: 1 to 4 values in top, right, bottom, left order
                return inset.Length == 1 ? inset[0]
                     : inset.Length == 2 ? inset[index % 2]
                     : inset.Length == 3 ? inset[index == 3 ? 1 : index]
                     : inset[index];
            }
            double? Length(string value)
            {
                if (value == null || IsAuto(value)) return null;
                double? length = ParseBoxLength(value, ctx.FontSize, ctx.AvailableWidth);
                return length ?? (ParseCssLength(value, ctx.FontSize, allowPercent: false) is double negative ? Math.Max(0, negative) : null);
            }

            double? top = Length(Side("top", 0));
            double? right = Length(Side("right", 1));
            double? bottom = Length(Side("bottom", 2));
            double? left = Length(Side("left", 3));
            string width = GetStyle(styles, "width")?.Trim();
            string height = GetStyle(styles, "height")?.Trim();

            if (width == "100%" || (left.HasValue && right.HasValue && width == null)) layer.HorizontalAlignment = HorizontalAlignment.Stretch;
            else
            {
                layer.HorizontalAlignment = right.HasValue && !left.HasValue ? HorizontalAlignment.Right : HorizontalAlignment.Left;
                double? fixedWidth = ParseBoxLength(width, ctx.FontSize, ctx.AvailableWidth);
                if (fixedWidth.HasValue) layer.Width = fixedWidth.Value;
            }

            if (height == "100%" || (top.HasValue && bottom.HasValue && height == null)) layer.VerticalAlignment = VerticalAlignment.Stretch;
            else
            {
                layer.VerticalAlignment = bottom.HasValue && !top.HasValue ? VerticalAlignment.Bottom : VerticalAlignment.Top;
                double? fixedHeight = height != null && !height.EndsWith("%") ? ParseCssLength(height, ctx.FontSize, allowPercent: false) : null;
                if (fixedHeight.HasValue && fixedHeight.Value > 0) layer.Height = fixedHeight.Value;
            }

            layer.Margin = new Thickness(left ?? 0, top ?? 0, right ?? 0, bottom ?? 0);
        }

        // Inside a button, a link or an element apps mark as an action: the whole box takes clicks
        private static bool IsInsideClickable(DomNode node)
        {
            int steps = 0;
            for (DomNode current = node; current != null && current.IsElement && steps < 12; current = current.Parent, steps++)
            {
                if (current.TagName == "button" || (current.TagName == "a" && current.HasAttribute("href")) || current.HasAttribute("data-action")) return true;
            }
            return false;
        }

        #endregion

        #region Floats with text wrap

        // float: left/right, or the legacy align=left/right on images and tables
        private string GetFloatSide(DomNode node)
        {
            if (!node.IsElement) return null;
            string side = GetFloat(GetStyles(node));
            if (side != null) return side;

            if (node.Is("img", "table"))
            {
                string align = node.GetAttribute("align").Trim().ToLowerInvariant();
                if (align == "left" || align == "right") return align;
            }
            return null;
        }

        private bool HasContentAfter(List<DomNode> children, int index)
        {
            for (int i = index + 1; i < children.Count; i++)
            {
                DomNode child = children[i];
                if (child.IsText ? !IsCollapsibleWhitespace(child.Text) : child.IsElement && !ShouldSkip(child)) return true;
            }
            return false;
        }

        // Builds a WPF Floater (text flows around it) holding the element, sized like a CSS float (shrink to fit).
        // Returns false when the float would take (nearly) the whole width anyway, or can't be placed here.
        private bool TryCreateFloater(DomNode node, RenderContext ctx, out Floater floater)
        {
            floater = null;
            if (ctx.NoFloaters) return false;

            string side = GetFloatSide(node);
            if (side == null) return false;

            RowItem measured = MeasureRowItem(node, ctx, ctx.AvailableWidth, flex: false);
            double width = measured.Basis;
            if (width < 16)
            {
                // Size unknown until it loads (an image without width): a third of the line is a fair guess
                width = Math.Min(300, ctx.AvailableWidth / 3);
            }
            if (width > ctx.AvailableWidth * 0.8) return false;

            bool right = side == "right" || side == "inline-end";
            floater = new Floater
            {
                Width = width,
                HorizontalAlignment = right ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                Padding = new Thickness(0),
                Margin = new Thickness(0),
                FontSize = ctx.FontSize,
                LineHeight = double.NaN
            };

            RenderContext inner = ctx.Derive();
            inner.NoFloaters = true;
            inner.AvailableWidth = width;
            RenderRowItem(node, floater.Blocks, inner);

            if (floater.Blocks.Count == 0)
            {
                floater = null;
                return false;
            }
            return true;
        }

        #endregion

        #region Block widths (width, max-width, margin: auto)

        private static bool IsAuto(string value) => value != null && value.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase);

        // A length that may be a percentage of the containing block's width; auto, none and unknowns are null
        private static double? ParseBoxLength(string value, double em, double containerWidth)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            value = value.Trim();
            if (TryParsePercent(value, out double percent)) return containerWidth * percent / 100.0;

            double? length = value.IndexOf('(') >= 0 ? EvaluateCssMath(value, em, containerWidth) : ParseCssLength(value, em, allowPercent: false);
            return length.HasValue && length.Value >= 0 ? length : null;
        }

        // WPF blocks always fill their container, so a narrower CSS width becomes extra margin:
        // split between both sides for margin: 0 auto (or inside <center>), otherwise on the right.
        // Must run after ApplyBoxStyles (it builds on the margins, padding and border already set).
        private static bool ApplyWidthConstraint(Block block, Dictionary<string, string> styles, RenderContext ctx)
        {
            if (styles == null || styles.Count == 0) return false;

            double container = ctx.AvailableWidth;
            double em = ctx.FontSize;
            double? width = ParseBoxLength(GetStyle(styles, "width"), em, container);
            double? maxWidth = ParseBoxLength(GetStyle(styles, "max-width"), em, container);
            if (!width.HasValue && !maxWidth.HasValue) return false;

            double? minWidth = ParseBoxLength(GetStyle(styles, "min-width"), em, container);
            bool borderBox = string.Equals(GetStyle(styles, "box-sizing")?.Trim(), "border-box", StringComparison.OrdinalIgnoreCase);
            double box = Horizontal(block.Padding) + Horizontal(block.BorderThickness);
            double Outer(double v) => borderBox ? Math.Max(v, box) : v + box;

            double outer = width.HasValue ? Outer(width.Value) : double.MaxValue;
            if (maxWidth.HasValue) outer = Math.Min(outer, Outer(maxWidth.Value));
            if (minWidth.HasValue) outer = Math.Max(outer, Outer(minWidth.Value));

            Thickness margin = block.Margin;
            double leftover = container - Horizontal(margin) - outer;
            if (leftover < 1) return false;

            bool autoLeft = IsAuto(GetStyle(styles, "margin-left"));
            bool autoRight = IsAuto(GetStyle(styles, "margin-right"));
            if ((autoLeft && autoRight) || (!autoLeft && !autoRight && ctx.CenterBlocks))
            {
                margin = new Thickness(margin.Left + leftover / 2, margin.Top, margin.Right + leftover / 2, margin.Bottom);
            }
            else if (autoLeft)
            {
                margin = new Thickness(margin.Left + leftover, margin.Top, margin.Right, margin.Bottom);
            }
            else
            {
                margin = new Thickness(margin.Left, margin.Top, margin.Right + leftover, margin.Bottom);
            }

            block.Margin = margin;
            return true;
        }

        // Fraction of the spare row height that goes above a cell's content: 0 top, 0.5 middle, 1 bottom
        private static double? ParseVerticalAlign(string value)
        {
            switch (value?.Trim().ToLowerInvariant())
            {
                case "top":
                case "text-top":
                case "baseline":
                case "sub":
                case "super":
                case "start":
                case "flex-start":
                case "self-start":
                case "stretch":
                case "normal":
                    return 0;
                case "middle":
                case "center":
                    return 0.5;
                case "bottom":
                case "text-bottom":
                case "end":
                case "flex-end":
                case "self-end":
                    return 1;
                default:
                    return null;
            }
        }

        // align-self, then the container's align-items (flex/grid); vertical-align for floats and inline-blocks
        private double GetItemVerticalAlign(DomNode item, RowLayout layout)
        {
            Dictionary<string, string> styles = item.IsElement ? GetStyles(item) : EmptyStyles;
            if (layout.Kind == RowKind.Floats) return ParseVerticalAlign(GetStyle(styles, "vertical-align")) ?? 0;

            string self = GetStyle(styles, "align-self")?.Trim().ToLowerInvariant();
            if (self != null && self != "auto") return ParseVerticalAlign(self) ?? 0;
            return ParseVerticalAlign(layout.AlignItems) ?? 0;
        }

        private void QueueVerticalAlignment(List<KeyValuePair<TableCell, double>> cells)
        {
            if (cells.Count < 2 || !cells.Any(c => c.Value > 0)) return;
            if (_verticalAlignCellCount + cells.Count > MaxVerticalAlignCells) return;

            _verticalAlignCellCount += cells.Count;
            _verticalAlignRows.Add(cells.ToArray());
        }

        // Runs after layout: measures each cell's content from its first to its last line, then pads the shorter
        // cells of the row from the top. All rows are measured before any padding changes the layout.
        private static void ApplyVerticalAlignment(List<KeyValuePair<TableCell, double>[]> rows)
        {
            var changes = new List<KeyValuePair<TableCell, double>>();

            foreach (KeyValuePair<TableCell, double>[] row in rows)
            {
                var heights = new double[row.Length];
                double tallest = 0;

                for (int i = 0; i < row.Length; i++)
                {
                    heights[i] = -1;
                    try
                    {
                        Rect top = row[i].Key.ContentStart.GetCharacterRect(LogicalDirection.Forward);
                        Rect bottom = row[i].Key.ContentEnd.GetCharacterRect(LogicalDirection.Backward);
                        if (top.IsEmpty || bottom.IsEmpty) continue;
                        heights[i] = Math.Max(0, bottom.Bottom - top.Top);
                        tallest = Math.Max(tallest, heights[i]);
                    }
                    catch (Exception)
                    {
                        // Not laid out (tab in the background, or the page was replaced): stays top-aligned
                    }
                }

                for (int i = 0; i < row.Length; i++)
                {
                    if (heights[i] < 0 || row[i].Value <= 0) continue;
                    double extra = (tallest - heights[i]) * row[i].Value;
                    if (extra >= 1) changes.Add(new KeyValuePair<TableCell, double>(row[i].Key, extra));
                }
            }

            foreach (KeyValuePair<TableCell, double> change in changes)
            {
                Thickness padding = change.Key.Padding;
                change.Key.Padding = new Thickness(padding.Left, padding.Top + change.Value, padding.Right, padding.Bottom);
            }
        }

        #endregion

        #region Content measurement (for table column widths)

        private sealed class LineMeasure
        {
            public double Line;  // width of the line being built
            public double Max;   // widest finished line
            public double Min;   // widest thing that can't be wrapped (a word, an image, a control)

            public void EndLine()
            {
                Max = Math.Max(Max, Line);
                Line = 0;
            }

            public void AddAtomic(double width)
            {
                Line += width;
                Min = Math.Max(Min, width);
            }
        }

        private void MeasureContent(DomNode container, double fontSize, bool bold, out double min, out double max)
        {
            var measure = new LineMeasure();
            foreach (DomNode child in container.Children)
            {
                MeasureNode(child, fontSize, bold, false, measure, 0);
            }
            measure.EndLine();
            min = measure.Min;
            max = Math.Max(measure.Max, measure.Min);
        }

        private void MeasureNode(DomNode node, double fontSize, bool bold, bool preformatted, LineMeasure measure, int depth)
        {
            if (depth > 60) return;

            if (node.IsText)
            {
                if (preformatted)
                {
                    string[] lines = node.Text.Split('\n');
                    for (int i = 0; i < lines.Length; i++)
                    {
                        if (i > 0) measure.EndLine();
                        measure.Line += MeasureText(lines[i], fontSize, bold);
                        measure.Min = Math.Max(measure.Min, measure.Line);
                    }
                    return;
                }

                string text = CollapseWhitespace(node.Text);
                if (text.Trim().Length == 0)
                {
                    if (measure.Line > 0) measure.Line += MeasureText(" ", fontSize, bold);
                    return;
                }

                measure.Line += MeasureText(text, fontSize, bold);

                string longest = string.Empty;
                foreach (string word in text.Split(' '))
                {
                    if (word.Length > longest.Length) longest = word;
                }
                measure.Min = Math.Max(measure.Min, MeasureText(longest, fontSize, bold));
                return;
            }

            if (!node.IsElement || ShouldSkip(node)) return;

            string tag = node.TagName;
            Dictionary<string, string> styles = GetStyles(node);

            double size = ParseFontSize(GetStyle(styles, "font-size"), fontSize) ?? fontSize;
            if (tag.Length == 2 && tag[0] == 'h' && tag[1] >= '1' && tag[1] <= '6')
            {
                double[] sizeScale = { 2.0, 1.5, 1.17, 1.0, 0.83, 0.67 };
                size = fontSize * sizeScale[tag[1] - '1'];
            }

            string weight = GetStyle(styles, "font-weight")?.ToLowerInvariant();
            bool childBold = bold || tag == "b" || tag == "strong" || tag == "th" || (tag.Length == 2 && tag[0] == 'h' && char.IsDigit(tag[1]))
                             || weight == "bold" || weight == "bolder" || (int.TryParse(weight, out int w) && w >= 600);

            string whiteSpace = GetStyle(styles, "white-space")?.ToLowerInvariant();
            bool childPre = (preformatted || tag == "pre" || tag == "listing" || tag == "xmp" || whiteSpace == "pre" || whiteSpace == "pre-wrap")
                            && whiteSpace != "normal";

            switch (tag)
            {
                case "br":
                    measure.EndLine();
                    return;

                case "img":
                    double imageWidth = ParseCssLength(GetStyle(styles, "width"), size, allowPercent: false)
                                        ?? ParseAttributeNumber(node.GetAttribute("width"), 0, 0, 10000);
                    measure.AddAtomic(Math.Min(imageWidth, _viewportWidth));
                    return;

                case "input":
                    string type = node.GetAttribute("type").Trim().ToLowerInvariant();
                    if (type == "hidden") return;
                    if (type == "checkbox" || type == "radio") measure.AddAtomic(ControlFontSize + 8);
                    else if (type == "submit" || type == "button" || type == "reset" || type == "image")
                        measure.AddAtomic(MeasureText(FirstNonEmpty(node.GetAttribute("value"), "Submit"), ControlFontSize, false) + 28);
                    else measure.AddAtomic(GetInputWidth(node, null) + 4);
                    return;

                case "button":
                    if (IsRichButton(node)) break;
                    measure.AddAtomic(MeasureText(CollapseWhitespace(node.GetTextContent()).Trim(), ControlFontSize, false) + 28);
                    return;

                case "select":
                    double widestOption = 0;
                    foreach (DomNode option in node.Descendants())
                    {
                        if (option.Is("option")) widestOption = Math.Max(widestOption, MeasureText(CollapseWhitespace(option.GetTextContent()).Trim(), ControlFontSize, false));
                    }
                    measure.AddAtomic(widestOption + 40);
                    return;

                case "textarea":
                    int cols = (int)ParseAttributeNumber(node.GetAttribute("cols"), 20, 1, 500);
                    measure.AddAtomic(cols * MeasureText("0", ControlFontSize, false) + 20);
                    return;

                case "table":
                    // A nested table is as wide as its widest row of cells
                    measure.EndLine();
                    var nestedRows = new List<DomNode>();
                    DomNode nestedCaption = null;
                    CollectTableRows(node, nestedRows, ref nestedCaption, 0);
                    foreach (DomNode nestedRow in nestedRows)
                    {
                        double rowMin = 0, rowMax = 0;
                        foreach (DomNode nestedCell in nestedRow.Children)
                        {
                            if (!nestedCell.Is("td", "th") || ShouldSkip(nestedCell)) continue;
                            MeasureContent(nestedCell, size, childBold || nestedCell.TagName == "th", out double cellMin, out double cellMax);
                            rowMin += cellMin + 6;
                            rowMax += cellMax + 6;
                        }
                        measure.Min = Math.Max(measure.Min, rowMin);
                        measure.Max = Math.Max(measure.Max, rowMax);
                    }
                    return;
            }

            RowLayout rowLayout = GetRowLayout(node, styles);
            if (rowLayout != null)
            {
                MeasureRow(rowLayout, size, childBold, childPre, measure, depth);
                return;
            }

            string display = GetDisplay(styles);
            if (display != null && display != "inline" && InlineLevelDisplays.Contains(display) && IsBlockLevel(node))
            {
                // An inline-block holding blocks sits on the line as one box
                var boxMeasure = new LineMeasure();
                foreach (DomNode child in node.Children) MeasureNode(child, size, childBold, childPre, boxMeasure, depth + 1);
                boxMeasure.EndLine();
                double extra = HorizontalBox(styles, size, includeMargins: true);
                measure.Line += Math.Max(boxMeasure.Max, boxMeasure.Min) + extra;
                measure.Min = Math.Max(measure.Min, boxMeasure.Min + extra);
                return;
            }

            bool block = IsBlockLevel(node);
            if (block) measure.EndLine();

            // List and blockquote indentation counts towards the width
            double indent = tag == "ul" || tag == "ol" || tag == "blockquote" || tag == "dd" ? 40 : 0;
            if (indent > 0) measure.Line += indent;

            foreach (DomNode child in node.Children)
            {
                MeasureNode(child, size, childBold, childPre, measure, depth + 1);
                if (indent > 0 && measure.Line == 0) measure.Line = indent;
            }

            if (block)
            {
                measure.EndLine();
            }
        }

        private double MeasureText(string text, double fontSize, bool bold)
        {
            if (string.IsNullOrEmpty(text)) return 0;

            var formatted = new FormattedText(
                text,
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                bold ? _boldTypeface : _regularTypeface,
                Math.Max(1, fontSize),
                Brushes.Black,
                _pixelsPerDip);

            return formatted.WidthIncludingTrailingWhitespace;
        }

        // "600", "600px", "50%", "20em" -> pixels relative to the container; "auto" and unknown units -> null
        private static double? ParseWidthSpec(string value, double containerWidth)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            if (TryParsePercent(value, out double percent)) return containerWidth * percent / 100.0;

            double? pixels = ParseCssLength(value, BaseFontSize, allowPercent: false);
            return pixels.HasValue && pixels.Value > 0 ? pixels : null;
        }

        private static bool TryParsePercent(string value, out double percent)
        {
            percent = 0;
            if (string.IsNullOrWhiteSpace(value)) return false;
            value = value.Trim();
            if (!value.EndsWith("%")) return false;

            double? number = ParseNumber(value.Substring(0, value.Length - 1));
            if (!number.HasValue || number.Value <= 0) return false;
            percent = Math.Min(number.Value, 100);
            return true;
        }

        #endregion

        // Finds the rows of a table, looking through thead/tbody/tfoot and wrappers like a misplaced <form>, but not nested tables
        private static void CollectTableRows(DomNode container, List<DomNode> rows, ref DomNode caption, int depth)
        {
            bool containerAddedAsRow = false;

            foreach (DomNode child in container.Children)
            {
                if (!child.IsElement) continue;

                switch (child.TagName)
                {
                    case "tr":
                        rows.Add(child);
                        break;

                    case "td":
                    case "th":
                        // Cells without a <tr>: treat the container itself as the row
                        if (!containerAddedAsRow)
                        {
                            rows.Add(container);
                            containerAddedAsRow = true;
                        }
                        break;

                    case "caption":
                        if (caption == null) caption = child;
                        break;

                    case "table":
                    case "colgroup":
                    case "col":
                        break;

                    default:
                        if (depth < 3) CollectTableRows(child, rows, ref caption, depth + 1);
                        break;
                }
            }
        }

        private void RenderPre(DomNode node, BlockCollection target, RenderContext ctx, Dictionary<string, string> styles)
        {
            ctx.Preformatted = true;
            ctx.FontSize *= MonospaceScale;

            var paragraph = new Paragraph
            {
                FontFamily = MonospaceFont,
                FontSize = ctx.FontSize,
                Margin = new Thickness(0, BaseFontSize, 0, BaseFontSize)
            };
            ApplyTextStyles(paragraph, styles, ctx);
            ApplyBoxStyles(paragraph, styles, ctx);

            var state = new InlineState { SkipLeadingNewline = true };
            InlineCollection inlines = WrapInContextLink(paragraph.Inlines, ctx);
            foreach (DomNode child in node.Children)
            {
                RenderInline(child, inlines, ctx, state);
            }

            if (state.HasContent)
            {
                target.Add(paragraph);
            }
        }

        private void RenderSingleNode(DomNode node, BlockCollection target, RenderContext ctx)
        {
            if (node.IsElement && IsBlockLevel(node))
            {
                RenderBlockElement(node, target, ctx);
                return;
            }

            var paragraph = new Paragraph { Margin = new Thickness(0) };
            var state = new InlineState();
            RenderInline(node, WrapInContextLink(paragraph.Inlines, ctx), ctx, state);
            FlushParagraph(paragraph, state, target);
        }

        private void FlushParagraph(Paragraph paragraph, InlineState state, BlockCollection target)
        {
            if (paragraph == null || state == null) return;

            TrimTrailingWhitespace(paragraph.Inlines);
            if (state.HasContent)
            {
                target.Add(paragraph);
            }
        }

        // Inside a block-level <a> (e.g. <a href><h3>Title</h3></a>) every paragraph gets its own Hyperlink wrapper
        private InlineCollection WrapInContextLink(InlineCollection inlines, RenderContext ctx)
        {
            if (string.IsNullOrEmpty(ctx.LinkHref)) return inlines;

            Hyperlink link = CreateHyperlink(ctx.LinkHref, ctx.LinkNode);
            inlines.Add(link);
            return link.Inlines;
        }

        // Browser default styles, following the HTML spec's user-agent stylesheet (margins in em of the element's font).
        // Vertical margins are collapsed afterwards by CollapseMargins. Returns true if it changed anything visible.
        private static bool ApplyBlockDefaults(DomNode node, Block block, RenderContext ctx)
        {
            block.Margin = new Thickness(0);
            double em = ctx.FontSize;

            switch (node.TagName)
            {
                case "p":
                case "dl":
                    block.Margin = new Thickness(0, em, 0, em);
                    return true;

                case "h1":
                case "h2":
                case "h3":
                case "h4":
                case "h5":
                case "h6":
                    double[] sizeScale = { 2.0, 1.5, 1.17, 1.0, 0.83, 0.67 };
                    double[] marginScale = { 0.67, 0.83, 1.0, 1.33, 1.67, 2.33 };
                    int level = node.TagName[1] - '1';
                    double size = Math.Round(em * sizeScale[level], 1);
                    ctx.FontSize = size;
                    block.FontSize = size;
                    block.FontWeight = FontWeights.Bold;
                    block.Margin = new Thickness(0, size * marginScale[level], 0, size * marginScale[level]);
                    return true;

                case "blockquote":
                case "figure":
                    block.Margin = new Thickness(40, em, 40, em);
                    return true;

                case "fieldset":
                    block.Margin = new Thickness(2, 0, 2, 0);
                    block.Padding = new Thickness(0.75 * em, 0.35 * em, 0.75 * em, 0.625 * em);
                    block.BorderBrush = BorderGray;
                    block.BorderThickness = new Thickness(2);
                    return true;

                case "center":
                case "caption":
                    block.TextAlignment = TextAlignment.Center;
                    return true;

                case "ul":
                case "ol":
                case "menu":
                case "dir":
                    // Only reached when the list is laid out as a row or a line of inline items
                    block.Margin = new Thickness(0, ctx.ListDepth == 0 ? em : 0, 0, ctx.ListDepth == 0 ? em : 0);
                    block.Padding = new Thickness(40, 0, 0, 0);
                    return true;

                case "dd":
                case "li": // <li> outside any list
                    block.Margin = new Thickness(40, 0, 0, 0);
                    return true;

                case "address":
                    block.FontStyle = FontStyles.Italic;
                    return true;
            }

            return false;
        }

        // Children of a block can't use the space taken by its margin, border and padding
        private static void ShrinkAvailableWidth(RenderContext ctx, Block block)
        {
            double used = Horizontal(block.Margin) + Horizontal(block.Padding) + Horizontal(block.BorderThickness);
            ctx.AvailableWidth = Math.Max(16, ctx.AvailableWidth - used);
        }

        private static double Horizontal(Thickness t) => (double.IsNaN(t.Left) ? 0 : t.Left) + (double.IsNaN(t.Right) ? 0 : t.Right);

        // CSS collapses adjacent vertical margins (the larger one wins); WPF adds them. Run once after rendering.
        private static void CollapseMargins(IEnumerable<Block> blocks)
        {
            Block previous = null;
            foreach (Block block in blocks)
            {
                if (previous != null)
                {
                    double previousBottom = previous.Margin.Bottom;
                    Thickness margin = block.Margin;
                    if (previousBottom > 0 && margin.Top > 0)
                    {
                        block.Margin = new Thickness(margin.Left, Math.Max(0, margin.Top - previousBottom), margin.Right, margin.Bottom);
                    }
                }

                switch (block)
                {
                    case Section section:
                        CollapseMargins(section.Blocks);
                        break;
                    case List list:
                        foreach (ListItem item in list.ListItems) CollapseMargins(item.Blocks);
                        break;
                    case Table table:
                        foreach (TableRowGroup group in table.RowGroups)
                            foreach (TableRow row in group.Rows)
                                foreach (TableCell cell in row.Cells)
                                    CollapseMargins(cell.Blocks);
                        break;
                }

                previous = block;
            }
        }

        // CSS box model on a Block: margin, padding, border and line-height. Returns true if anything visible was set.
        // WPF doesn't collapse vertical margins like browsers do, and percentage or "auto" values are ignored.
        private static bool ApplyBoxStyles(Block block, Dictionary<string, string> styles, RenderContext ctx)
        {
            if (styles == null || styles.Count == 0) return false;
            bool applied = false;

            Thickness margin = block.Margin;
            if (ReadSides(styles, "margin-", ctx.FontSize, ref margin, ctx.AvailableWidth))
            {
                block.Margin = margin;
                applied |= !IsZero(margin);
            }

            Thickness padding = block.Padding;
            if (ReadSides(styles, "padding-", ctx.FontSize, ref padding, ctx.AvailableWidth))
            {
                block.Padding = padding;
                applied |= !IsZero(padding);
            }

            if (ReadBorder(styles, out Thickness border, out string borderColor))
            {
                block.BorderThickness = border;
                if (!IsZero(border))
                {
                    block.BorderBrush = ParseCssColor(borderColor) ?? GetStyleColor(styles) ?? Brushes.Black;
                    applied = true;
                }
            }

            string lineHeight = GetStyle(styles, "line-height");
            if (lineHeight != null && !lineHeight.Equals("normal", StringComparison.OrdinalIgnoreCase))
            {
                // Unitless values multiply the font size; lengths are absolute
                double? number = ParseNumber(lineHeight.Trim());
                double? pixels = number.HasValue ? number.Value * ctx.FontSize : ParseCssLength(lineHeight, ctx.FontSize, allowPercent: true);
                if (pixels.HasValue && pixels.Value >= 1)
                {
                    block.LineHeight = Math.Min(pixels.Value, 500);
                    applied = true;
                }
            }

            return applied;
        }

        // Reads prefix + top/right/bottom/left (shorthands are already expanded by CssParser) into an existing Thickness
        // percentBase: width of the containing block; CSS resolves % margins and paddings (all four sides) against it
        private static bool ReadSides(Dictionary<string, string> styles, string prefix, double emBase, ref Thickness thickness, double? percentBase = null)
        {
            bool any = false;
            double top = thickness.Top, right = thickness.Right, bottom = thickness.Bottom, left = thickness.Left;

            double? Read(string side)
            {
                string value = GetStyle(styles, prefix + side);
                if (value == null) return null;
                value = value.Trim();
                if (value.Equals("auto", StringComparison.OrdinalIgnoreCase)) return 0;

                double? length;
                if (TryParsePercent(value, out double percent)) length = percentBase.HasValue ? percentBase.Value * percent / 100.0 : (double?)null;
                else if (value.IndexOf('(') >= 0) length = EvaluateCssMath(value, emBase, percentBase);
                else length = ParseCssLength(value, emBase, allowPercent: false);

                return length.HasValue ? Math.Max(0, Math.Min(length.Value, 4000)) : (double?)null;
            }

            double? v;
            if ((v = Read("top")).HasValue) { top = v.Value; any = true; }
            if ((v = Read("right")).HasValue) { right = v.Value; any = true; }
            if ((v = Read("bottom")).HasValue) { bottom = v.Value; any = true; }
            if ((v = Read("left")).HasValue) { left = v.Value; any = true; }

            if (any) thickness = new Thickness(left, top, right, bottom);
            return any;
        }

        // Border widths per side; WPF has one brush per element, so the colour of the first visible side is used
        private static bool ReadBorder(Dictionary<string, string> styles, out Thickness thickness, out string color)
        {
            thickness = new Thickness(0);
            color = null;
            if (styles == null || styles.Count == 0) return false;

            bool any = false;
            var widths = new double[4];
            string[] sides = { "top", "right", "bottom", "left" };

            for (int i = 0; i < 4; i++)
            {
                string width = GetStyle(styles, $"border-{sides[i]}-width");
                string style = GetStyle(styles, $"border-{sides[i]}-style");
                if (width == null && style == null) continue;
                any = true;

                style = style?.ToLowerInvariant();
                if (style == null || style == "none" || style == "hidden") continue;

                double w;
                switch ((width ?? "medium").ToLowerInvariant())
                {
                    case "thin": w = 1; break;
                    case "medium": w = 3; break;
                    case "thick": w = 5; break;
                    default: w = ParseCssLength(width, BaseFontSize, allowPercent: false) ?? 0; break;
                }

                widths[i] = Math.Max(0, Math.Min(w, 20));
                if (widths[i] > 0 && color == null)
                {
                    string sideColor = GetStyle(styles, $"border-{sides[i]}-color");
                    if (sideColor != null && !sideColor.Equals("currentcolor", StringComparison.OrdinalIgnoreCase)) color = sideColor;
                }
            }

            if (any) thickness = new Thickness(widths[3], widths[0], widths[1], widths[2]);
            return any;
        }

        private static Brush GetStyleColor(Dictionary<string, string> styles) => ParseCssColor(GetStyle(styles, "color"));

        private static bool IsZero(Thickness t) => t.Left == 0 && t.Top == 0 && t.Right == 0 && t.Bottom == 0;

        private static string TransformCase(string text, string transform)
        {
            switch (transform)
            {
                case "uppercase": return text.ToUpperInvariant();
                case "lowercase": return text.ToLowerInvariant();
                case "capitalize":
                    var sb = new StringBuilder(text);
                    for (int i = 0; i < sb.Length; i++)
                    {
                        if ((i == 0 || char.IsWhiteSpace(sb[i - 1])) && char.IsLetter(sb[i]))
                        {
                            sb[i] = char.ToUpperInvariant(sb[i]);
                        }
                    }
                    return sb.ToString();
                default: return text;
            }
        }

        private static bool ApplyBlockAlignment(Block block, DomNode node, Dictionary<string, string> styles)
        {
            TextAlignment? align = ParseTextAlign(GetStyle(styles, "text-align")) ?? ParseTextAlign(node.GetAttribute("align"));
            if (!align.HasValue) return false;

            block.TextAlignment = align.Value;
            return true;
        }

        #endregion

        #region Inline rendering

        private void RenderInline(DomNode node, InlineCollection target, RenderContext ctx, InlineState state)
        {
            Inline last = target.LastInline;
            RenderInlineCore(node, target, ctx, state);
            TagNewInlines(target, last, node);
        }

        private void RenderInlineCore(DomNode node, InlineCollection target, RenderContext ctx, InlineState state)
        {
            if (node.IsText)
            {
                AppendText(node.Text, target, ctx, state);
                return;
            }

            if (!node.IsElement || ShouldSkip(node)) return;

            if (ctx.Depth > MaxRenderDepth)
            {
                AppendText(node.GetTextContent(), target, ctx, state);
                return;
            }

            string tag = node.TagName;
            RenderContext childCtx = ctx.Derive();

            // An inline-block with a visible box (a link styled as a button, a badge): a real box on the line
            if (!ReferenceEquals(ctx.BlockifiedNode, node) && TryRenderInlineBox(node, target, ctx, state)) return;

            // A floated image or box inside text: the text wraps around it
            if (!ctx.NoFloaters && ctx.LinkHref == null && GetFloatSide(node) != null && TryCreateFloater(node, ctx, out Floater inlineFloater))
            {
                try
                {
                    target.Add(inlineFloater);
                    return;
                }
                catch (InvalidOperationException)
                {
                    // WPF refused the floater here; render the element in the text instead
                }
            }

            switch (tag)
            {
                case "br":
                    target.Add(new LineBreak());
                    state.LastWasSpace = true;
                    state.HasContent = true;
                    return;

                case "wbr":
                    return;

                case "hr":
                    target.Add(new LineBreak());
                    state.LastWasSpace = true;
                    return;

                case "img":
                    AddImage(node, target, ctx, state);
                    return;

                case "input":
                    AddInput(node, target, ctx, state);
                    return;

                case "button":
                    if (IsRichButton(node)) break; // a card: its content is drawn, clicks on it reach the page's scripts
                    AddButtonElement(node, target, ctx, state);
                    return;

                case "select":
                    AddSelect(node, target, ctx, state);
                    return;

                case "textarea":
                    AddTextArea(node, target, ctx, state);
                    return;
            }

            Span span;
            switch (tag)
            {
                case "a":
                    string href = node.GetAttribute("href");
                    if (ctx.LinkHref == null && !string.IsNullOrWhiteSpace(href))
                    {
                        span = CreateHyperlink(href, node);
                        childCtx.LinkHref = href;
                        childCtx.LinkNode = node;
                    }
                    else
                    {
                        span = new Span();
                    }
                    break;

                case "b":
                case "strong":
                    span = new Bold();
                    break;

                case "i":
                case "em":
                case "cite":
                case "var":
                case "dfn":
                    span = new Italic();
                    break;

                case "u":
                case "ins":
                    span = new Underline();
                    break;

                case "s":
                case "strike":
                case "del":
                    span = new Span { TextDecorations = TextDecorations.Strikethrough };
                    break;

                case "code":
                case "kbd":
                case "samp":
                case "tt":
                    if (!ctx.Preformatted) childCtx.FontSize = ctx.FontSize * MonospaceScale;
                    span = new Span { FontFamily = MonospaceFont, FontSize = childCtx.FontSize };
                    break;

                case "small":
                    childCtx.FontSize = ctx.FontSize * 0.83;
                    span = new Span { FontSize = childCtx.FontSize };
                    break;

                case "big":
                    childCtx.FontSize = ctx.FontSize * 1.2;
                    span = new Span { FontSize = childCtx.FontSize };
                    break;

                case "sub":
                case "sup":
                    childCtx.FontSize = ctx.FontSize * 0.75;
                    span = new Span
                    {
                        FontSize = childCtx.FontSize,
                        BaselineAlignment = tag == "sub" ? BaselineAlignment.Subscript : BaselineAlignment.Superscript
                    };
                    break;

                case "mark":
                    span = new Span { Background = Brushes.Yellow };
                    break;

                case "font":
                    span = new Span();
                    Brush fontColor = ParseCssColor(node.GetAttribute("color"));
                    if (fontColor != null) span.Foreground = fontColor;
                    FontFamily face = ParseFontFamily(node.GetAttribute("face"));
                    if (face != null) span.FontFamily = face;
                    break;

                default:
                    span = new Span();
                    break;
            }

            Dictionary<string, string> spanStyles = GetStyles(node);
            ApplyTextStyles(span, spanStyles, childCtx);

            // Horizontal margin, border and padding of an inline box take room on the line (menu links, buttons, badges)
            double spaceBefore = 0, spaceAfter = 0;
            if (spanStyles.Count > 0 && !ReferenceEquals(ctx.BlockifiedNode, node))
            {
                Thickness margin = new Thickness(0), padding = new Thickness(0);
                ReadSides(spanStyles, "margin-", childCtx.FontSize, ref margin, ctx.AvailableWidth);
                ReadSides(spanStyles, "padding-", childCtx.FontSize, ref padding, ctx.AvailableWidth);
                ReadBorder(spanStyles, out Thickness border, out _);
                spaceBefore = margin.Left + padding.Left + border.Left;
                spaceAfter = margin.Right + padding.Right + border.Right;
            }
            childCtx.BlockifiedNode = null;
            if (spaceBefore >= 1) span.Inlines.Add(CreateInlineSpacer(spaceBefore));

            string title = node.GetAttribute("title");
            if (!string.IsNullOrWhiteSpace(title))
            {
                span.ToolTip = title;
            }

            bool isQuote = tag == "q";
            if (isQuote)
            {
                span.Inlines.Add(new Run("“"));
                state.HasContent = true;
                state.LastWasSpace = false;
            }

            foreach (DomNode child in node.Children)
            {
                RenderInline(child, span.Inlines, childCtx, state);
            }

            if (isQuote)
            {
                span.Inlines.Add(new Run("”"));
            }

            if (spaceAfter >= 1 && span.Inlines.Count > (spaceBefore >= 1 ? 1 : 0)) span.Inlines.Add(CreateInlineSpacer(spaceAfter));
            if (spaceBefore >= 1 && span.Inlines.Count == 1) span.Inlines.Clear(); // nothing but the spacer

            if (span.Inlines.Count > 0)
            {
                target.Add(span);
            }
        }

        // Fixed horizontal room on a line (an inline box's margin + border + padding)
        private static InlineUIContainer CreateInlineSpacer(double width)
        {
            return new InlineUIContainer(new Border { Width = Math.Min(width, 200), Height = 1 })
            {
                BaselineAlignment = BaselineAlignment.Bottom
            };
        }

        // Collapses whitespace like a browser: runs of spaces/newlines become one space, and a space is dropped
        // when the previous text already ended in one. &nbsp; (U+00A0) is kept.
        private static void AppendText(string text, InlineCollection target, RenderContext ctx, InlineState state)
        {
            if (string.IsNullOrEmpty(text)) return;

            if (ctx.Preformatted)
            {
                if (state.SkipLeadingNewline)
                {
                    state.SkipLeadingNewline = false;
                    if (text.StartsWith("\n")) text = text.Substring(1);
                }

                string[] lines = text.Split('\n');
                for (int i = 0; i < lines.Length; i++)
                {
                    if (i > 0) target.Add(new LineBreak());
                    if (lines[i].Length > 0) target.Add(new Run(TransformCase(lines[i].Replace("\t", "    "), ctx.TextTransform)));
                }

                if (text.Length > 0) state.HasContent = true;
                state.LastWasSpace = false;
                return;
            }

            state.SkipLeadingNewline = false;
            var sb = new StringBuilder(text.Length);

            foreach (char ch in text)
            {
                if (IsCollapsible(ch))
                {
                    if (!state.LastWasSpace)
                    {
                        sb.Append(' ');
                        state.LastWasSpace = true;
                    }
                }
                else
                {
                    char output = ch;
                    if (ctx.TextTransform == "uppercase") output = char.ToUpperInvariant(ch);
                    else if (ctx.TextTransform == "lowercase") output = char.ToLowerInvariant(ch);
                    else if (ctx.TextTransform == "capitalize" && state.LastWasSpace) output = char.ToUpperInvariant(ch);

                    sb.Append(output);
                    state.LastWasSpace = false;
                    state.HasContent = true;
                }
            }

            if (sb.Length > 0)
            {
                target.Add(new Run(sb.ToString()));
            }
        }

        private static void TrimTrailingWhitespace(InlineCollection inlines)
        {
            while (true)
            {
                Inline last = inlines.LastInline;
                if (last == null) return;

                if (last is Run run)
                {
                    string trimmed = run.Text.TrimEnd(' ');
                    if (trimmed.Length == run.Text.Length) return;
                    if (trimmed.Length == 0)
                    {
                        inlines.Remove(run);
                        continue;
                    }
                    run.Text = trimmed;
                    return;
                }

                if (last is Span span)
                {
                    TrimTrailingWhitespace(span.Inlines);
                    if (span.Inlines.Count == 0)
                    {
                        inlines.Remove(span);
                        continue;
                    }
                }

                return;
            }
        }

        // linkNode: the <a> element. On a page with scripts the click goes to the page first (the link is followed
        // by the page's default action unless a listener cancels it); otherwise the link is followed directly.
        private Hyperlink CreateHyperlink(string href, DomNode linkNode)
        {
            string target = ResolveLinkTarget(href);
            var link = new Hyperlink();
            var onNavigate = _onNavigate; // local copy, so the handler doesn't keep the whole renderer alive
            DomEventRoute route = _events;

            void Follow()
            {
                IDomEventSink sink = route?.Sink;
                if (sink != null && linkNode != null)
                {
                    sink.Click(RenderedNode.UnderMouse(linkNode));
                    return;
                }
                onNavigate?.Invoke(target, null, "GET");
            }

            // NavigateUri is also read by MainWindow's middle-click "open in new tab" handler
            if (Uri.TryCreate(target, UriKind.RelativeOrAbsolute, out Uri uri))
            {
                link.NavigateUri = uri;
                link.RequestNavigate += (sender, args) =>
                {
                    args.Handled = true;
                    Follow();
                };
            }
            else
            {
                link.Click += (sender, args) => Follow();
            }

            return link;
        }

        #endregion

        #region Images

        private void AddImage(DomNode node, InlineCollection target, RenderContext ctx, InlineState state)
        {
            string src = PickImageSource(node);
            string alt = node.GetAttribute("alt");
            string resolved = string.IsNullOrWhiteSpace(src) ? null : ResolveUrl(src);

            if (resolved == null)
            {
                if (!string.IsNullOrWhiteSpace(alt))
                {
                    target.Add(new Run(alt) { Foreground = Brushes.Gray, FontStyle = FontStyles.Italic });
                    state.HasContent = true;
                    state.LastWasSpace = false;
                }
                return;
            }

            Dictionary<string, string> styles = GetStyles(node);
            double width = ParseCssLength(GetStyle(styles, "width"), BaseFontSize, allowPercent: false) ?? ParseAttributeNumber(node.GetAttribute("width"), 0, 0, 4000);
            double height = ParseCssLength(GetStyle(styles, "height"), BaseFontSize, allowPercent: false) ?? ParseAttributeNumber(node.GetAttribute("height"), 0, 0, 4000);

            var image = new System.Windows.Controls.Image
            {
                Stretch = Stretch.Uniform,
                MaxWidth = Math.Max(16, ctx.AvailableWidth) // never wider than the block it sits in
            };

            if (width > 0) image.Width = width;
            if (height > 0) image.Height = height;
            if (!string.IsNullOrWhiteSpace(alt)) image.ToolTip = alt;

            RenderedNode.HookEmbedded(image);
            var container = new InlineUIContainer(image) { BaselineAlignment = BaselineAlignment.Bottom };
            target.Add(container);
            state.HasContent = true;
            state.LastWasSpace = false;

            _ = LoadImageAsync(image, container, resolved, alt, width > 0 || height > 0);
        }

        // Runs on the UI thread; the download and decode happen in the background, then the result is assigned here.
        private async Task LoadImageAsync(System.Windows.Controls.Image image, InlineUIContainer container, string url, string alt, bool hasExplicitSize)
        {
            try
            {
                BitmapSource bitmap = await GetBitmapAsync(url);
                if (bitmap == null) throw new NotSupportedException("Unsupported image format");

                image.Source = bitmap;
                if (!hasExplicitSize)
                {
                    image.Width = Math.Min(bitmap.PixelWidth, image.MaxWidth);
                }
            }
            catch (OperationCanceledException) when (_cancellationToken.IsCancellationRequested)
            {
                // The tab left this page; nothing to show
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Image Error] '{url}': {ex.Message}");
                if (!string.IsNullOrWhiteSpace(alt))
                {
                    container.Child = new TextBlock { Text = alt, Foreground = Brushes.Gray, FontStyle = FontStyles.Italic };
                }
            }
        }

        private Task<BitmapSource> GetBitmapAsync(string url)
        {
            if (!_imageCache.TryGetValue(url, out Task<BitmapSource> task))
            {
                task = DownloadAndDecodeAsync(url, _imageDecodeWidth, _allowLocalFiles, _cancellationToken);
                _imageCache[url] = task;
            }
            return task;
        }

        private static async Task<BitmapSource> DownloadAndDecodeAsync(string url, int maxDecodeWidth, bool allowLocalFiles, CancellationToken cancellationToken)
        {
            byte[] bytes;

            if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                bytes = DecodeDataUri(url);
            }
            else if (LocalFileLoader.IsFileUrl(url))
            {
                if (!allowLocalFiles) return null;
                bytes = await File.ReadAllBytesAsync(new Uri(url).LocalPath, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                // Throws OperationCanceledException once the tab has moved on, which frees the slot for the new page
                await ImageDownloadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    bytes = await SharedHttp.Client.GetByteArrayAsync(url, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    ImageDownloadGate.Release();
                }
            }

            if (bytes == null || bytes.Length == 0 || LooksLikeSvg(bytes)) return null;

            cancellationToken.ThrowIfCancellationRequested();
            return await Task.Run(() => DecodeBitmap(bytes, maxDecodeWidth), cancellationToken).ConfigureAwait(false);
        }

        private static BitmapSource DecodeBitmap(byte[] bytes, int maxDecodeWidth)
        {
            // A 4000x3000 photo is ~48 MB decoded; scaled to the largest size it can be shown at, it's a fraction of that.
            // Only shrink: DecodePixelWidth larger than the source would upscale it.
            int sourceWidth = ReadPixelWidth(bytes);

            var bitmap = new BitmapImage();
            using (var stream = new MemoryStream(bytes))
            {
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                if (maxDecodeWidth > 0 && sourceWidth > maxDecodeWidth)
                {
                    bitmap.DecodePixelWidth = maxDecodeWidth; // height follows the aspect ratio
                }
                bitmap.StreamSource = stream;
                bitmap.EndInit();
            }
            bitmap.Freeze(); // frozen so the UI thread can use a bitmap decoded on a worker thread
            return bitmap;
        }

        // Reads only the image header (DelayCreation), not the pixels. Returns 0 if the format isn't recognised.
        private static int ReadPixelWidth(byte[] bytes)
        {
            try
            {
                using (var stream = new MemoryStream(bytes))
                {
                    BitmapDecoder decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
                    return decoder.Frames.Count > 0 ? decoder.Frames[0].PixelWidth : 0;
                }
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static byte[] DecodeDataUri(string uri)
        {
            int comma = uri.IndexOf(',');
            if (comma < 0) return null;

            string meta = uri.Substring(5, comma - 5);
            string payload = uri.Substring(comma + 1);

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

        private static bool LooksLikeSvg(byte[] bytes)
        {
            string head = Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 256));
            return head.IndexOf("<svg", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   head.TrimStart().StartsWith("<?xml", StringComparison.OrdinalIgnoreCase);
        }

        // Lazy-loading sites put a placeholder in src and the real image in data-src or srcset
        private static string PickImageSource(DomNode node)
        {
            string src = node.GetAttribute("src").Trim();
            string lazy = FirstNonEmpty(node.GetAttribute("data-src"), node.GetAttribute("data-lazy-src"), node.GetAttribute("data-original"));

            if (!string.IsNullOrEmpty(lazy) && (src.Length == 0 || src.StartsWith("data:", StringComparison.OrdinalIgnoreCase)))
            {
                return lazy;
            }

            if (src.Length > 0) return src;

            string srcset = FirstNonEmpty(node.GetAttribute("srcset"), node.GetAttribute("data-srcset"));
            if (!string.IsNullOrEmpty(srcset))
            {
                string first = srcset.Split(',')[0].Trim();
                int space = first.IndexOf(' ');
                return space > 0 ? first.Substring(0, space) : first;
            }

            return string.Empty;
        }

        #endregion

        #region Forms

        private sealed class FormContext
        {
            public string Action = string.Empty;
            public string Method = "get";
            public string GroupPrefix = string.Empty;
            public readonly List<(string Name, Func<string> GetValue)> Fields = new List<(string, Func<string>)>();

            public void AddField(string name, Func<string> getValue)
            {
                if (!string.IsNullOrEmpty(name)) Fields.Add((name, getValue));
            }
        }

        private FormContext CreateFormContext(DomNode formNode)
        {
            var form = new FormContext
            {
                Action = formNode.GetAttribute("action"),
                Method = formNode.GetAttribute("method").Trim().ToLowerInvariant() == "post" ? "post" : "get",
                GroupPrefix = "homenet-form-" + (++_formCounter)
            };

            // Hidden inputs are submitted even when they sit inside invisible containers, so register them up front
            foreach (DomNode input in formNode.Descendants())
            {
                if (input.Is("input") && input.GetAttribute("type").Equals("hidden", StringComparison.OrdinalIgnoreCase))
                {
                    string value = input.GetAttribute("value");
                    form.AddField(input.GetAttribute("name"), () => value);
                }
            }

            return form;
        }

        private void AddInput(DomNode node, InlineCollection target, RenderContext ctx, InlineState state)
        {
            string type = node.GetAttribute("type").Trim().ToLowerInvariant();
            if (type.Length == 0) type = "text";
            if (type == "hidden") return; // registered by CreateFormContext

            string name = node.GetAttribute("name");
            string value = node.GetAttribute("value");
            string currentValue = node.FormValue ?? value; // what the user typed or a script set, else the markup's value
            FormContext form = ctx.Form;
            FrameworkElement control;
            DomEventRoute route = _events;

            switch (type)
            {
                case "checkbox":
                case "radio":
                    ToggleButton toggle = type == "checkbox"
                        ? new CheckBox()
                        : new RadioButton { GroupName = (form?.GroupPrefix ?? "homenet-noform") + ":" + name };
                    toggle.IsChecked = node.FormChecked ?? node.HasAttribute("checked");
                    toggle.Click += (s, e) =>
                    {
                        if (!SuppressEvents) route?.Sink?.Toggle(node, toggle.IsChecked == true);
                    };
                    toggle.VerticalAlignment = VerticalAlignment.Center;
                    toggle.Margin = new Thickness(2, 0, 4, 0);
                    string submitted = string.IsNullOrEmpty(value) ? "on" : value;
                    form?.AddField(name, () => toggle.IsChecked == true ? submitted : null);
                    control = toggle;
                    break;

                case "submit":
                case "image":
                case "button":
                case "reset":
                    string label = !string.IsNullOrEmpty(value) ? value
                                 : type == "reset" ? "Reset"
                                 : type == "button" ? "Button"
                                 : FirstNonEmpty(node.GetAttribute("alt"), "Submit");
                    var button = new Button
                    {
                        Content = label,
                        Padding = new Thickness(10, 2, 10, 2),
                        Margin = new Thickness(2, 1, 2, 1)
                    };
                    bool submits = type == "submit" || type == "image";
                    button.Click += (s, e) =>
                    {
                        IDomEventSink sink = route?.Sink;
                        if (sink != null) sink.Click(node);
                        else if (submits) SubmitForm(form, name, value);
                    };
                    control = button;
                    break;

                case "password":
                    PasswordBox reusedPassword = TakePreviousControl<PasswordBox>(node);
                    var passwordBox = reusedPassword ?? new PasswordBox
                    {
                        MinHeight = 24,
                        VerticalContentAlignment = VerticalAlignment.Center,
                        Padding = new Thickness(4, 1, 4, 1),
                        Margin = new Thickness(2, 1, 2, 1)
                    };
                    passwordBox.Width = GetInputWidth(node, ctx.AvailableWidth);
                    if (PageChangedValue(passwordBox, node) && passwordBox.Password != (node.FormValue ?? string.Empty))
                    {
                        WithEventsSuppressed(() => passwordBox.Password = node.FormValue ?? string.Empty);
                    }
                    form?.AddField(name, () => passwordBox.Password);
                    if (form != null) CurrentForms.AddOrUpdate(passwordBox, form);
                    if (reusedPassword != null)
                    {
                        control = passwordBox;
                        break;
                    }
                    passwordBox.PasswordChanged += (s, e) =>
                    {
                        if (!SuppressEvents) route?.Sink?.Input(node, passwordBox.Password);
                    };
                    passwordBox.KeyDown += (s, e) =>
                    {
                        // With scripts, the page decides (Enter becomes keydown, then the form's implicit submission)
                        if (e.Key == Key.Enter && route?.Sink == null)
                        {
                            e.Handled = true;
                            SubmitForm(FormOf(passwordBox, form), null, null);
                        }
                    };
                    control = passwordBox;
                    break;

                case "file":
                    control = new Button { Content = "Choose file (not supported)", IsEnabled = false, Margin = new Thickness(2, 1, 2, 1) };
                    break;

                default:
                    // text, search, email, url, tel, number, date, ... all become a TextBox
                    TextBox reusedText = TakePreviousControl<TextBox>(node);
                    var textBox = reusedText ?? new TextBox
                    {
                        MinHeight = 24,
                        VerticalContentAlignment = VerticalAlignment.Center,
                        Padding = new Thickness(4, 1, 4, 1),
                        Margin = new Thickness(2, 1, 2, 1)
                    };
                    textBox.Width = GetInputWidth(node, ctx.AvailableWidth);
                    if (PageChangedValue(textBox, node) && textBox.Text != currentValue)
                    {
                        WithEventsSuppressed(() => textBox.Text = currentValue);
                    }
                    string placeholder = node.GetAttribute("placeholder");
                    textBox.ToolTip = string.IsNullOrEmpty(placeholder) ? null : placeholder;
                    form?.AddField(name, () => textBox.Text);
                    if (form != null) CurrentForms.AddOrUpdate(textBox, form);
                    if (reusedText != null)
                    {
                        control = textBox;
                        break;
                    }
                    textBox.KeyDown += (s, e) =>
                    {
                        if (e.Key == Key.Enter && route?.Sink == null)
                        {
                            e.Handled = true;
                            SubmitForm(FormOf(textBox, form), null, null);
                        }
                    };
                    HookTextInput(textBox, node);
                    control = textBox;
                    break;
            }

            control.IsEnabled = !node.HasAttribute("disabled");
            if (control is Control styled)
            {
                ApplyControlStyles(styled, node, ctx);
                // A reused box keeps the handlers it got when it was built
                if (RenderedHandlers.TryGetValue(styled, out _)) Controls.Add(new KeyValuePair<DomNode, Control>(node, styled));
                else HookControl(styled, node);
            }
            AddControl(control, target, state);
        }

        // Controls whose event handlers are attached (built by this renderer or an earlier one)
        private static readonly ConditionalWeakTable<Control, object> RenderedHandlers = new ConditionalWeakTable<Control, object>();
        private static readonly object HandlersAttached = new object();

        private static void WithEventsSuppressed(Action action)
        {
            bool before = SuppressEvents;
            SuppressEvents = true;
            try
            {
                action();
            }
            finally
            {
                SuppressEvents = before;
            }
        }

        private void AddButtonElement(DomNode node, InlineCollection target, RenderContext ctx, InlineState state)
        {
            string type = node.GetAttribute("type").Trim().ToLowerInvariant();
            if (type.Length == 0) type = "submit";

            string name = node.GetAttribute("name");
            string value = node.GetAttribute("value");
            string label = CollapseWhitespace(node.GetTextContent()).Trim();
            if (label.Length == 0) label = FirstNonEmpty(node.GetAttribute("aria-label"), node.GetAttribute("title"), value, "Button");

            var button = new Button
            {
                Content = label,
                Padding = new Thickness(10, 2, 10, 2),
                Margin = new Thickness(2, 1, 2, 1)
            };

            FormContext form = ctx.Form;
            DomEventRoute route = _events;
            button.Click += (s, e) =>
            {
                IDomEventSink sink = route?.Sink;
                if (sink != null) sink.Click(node);
                else if (type == "submit") SubmitForm(form, name, value);
            };

            if (node.HasAttribute("disabled")) button.IsEnabled = false;
            ApplyControlStyles(button, node, ctx);
            HookControl(button, node);
            AddControl(button, target, state);
        }

        private void AddSelect(DomNode node, InlineCollection target, RenderContext ctx, InlineState state)
        {
            var combo = new ComboBox { Margin = new Thickness(2, 1, 2, 1) };
            int selectedIndex = -1;

            foreach (DomNode option in node.Descendants())
            {
                if (!option.Is("option")) continue;

                string text = CollapseWhitespace(option.GetTextContent()).Trim();
                var item = new ComboBoxItem
                {
                    Content = text,
                    Tag = option.HasAttribute("value") ? option.GetAttribute("value") : text,
                    IsEnabled = !option.HasAttribute("disabled")
                };

                if (option.FormSelected ?? option.HasAttribute("selected")) selectedIndex = combo.Items.Count;
                combo.Items.Add(item);
            }

            combo.SelectedIndex = selectedIndex >= 0 ? selectedIndex : (combo.Items.Count > 0 ? 0 : -1);
            ctx.Form?.AddField(node.GetAttribute("name"), () => (combo.SelectedItem as ComboBoxItem)?.Tag as string);
            DomEventRoute route = _events;
            combo.SelectionChanged += (s, e) =>
            {
                if (!SuppressEvents) route?.Sink?.Change(node, (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? string.Empty);
            };

            if (node.HasAttribute("disabled")) combo.IsEnabled = false;
            double? comboWidth = GetCssControlWidth(node, ctx.AvailableWidth);
            if (comboWidth.HasValue) combo.Width = comboWidth.Value;
            ApplyControlStyles(combo, node, ctx);
            HookControl(combo, node);
            AddControl(combo, target, state);
        }

        private void AddTextArea(DomNode node, InlineCollection target, RenderContext ctx, InlineState state)
        {
            string text = node.GetTextContent();
            if (text.StartsWith("\n")) text = text.Substring(1);
            if (node.FormValue != null) text = node.FormValue;

            int cols = (int)ParseAttributeNumber(node.GetAttribute("cols"), 20, 1, 500);
            int rows = (int)ParseAttributeNumber(node.GetAttribute("rows"), 2, 1, 200);
            double charWidth = MeasureText("0", ControlFontSize, false);

            TextBox reused = TakePreviousControl<TextBox>(node);
            var box = reused ?? new TextBox
            {
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Margin = new Thickness(2, 1, 2, 1)
            };
            box.Width = Math.Min(cols * charWidth + 16, ctx.AvailableWidth);
            box.Height = rows * ControlFontSize * 1.25 + 10;
            if (PageChangedValue(box, node) && box.Text != text) WithEventsSuppressed(() => box.Text = text);

            ctx.Form?.AddField(node.GetAttribute("name"), () => box.Text);
            box.IsEnabled = !node.HasAttribute("disabled");
            double? areaWidth = GetCssControlWidth(node, ctx.AvailableWidth);
            if (areaWidth.HasValue) box.Width = areaWidth.Value;
            ApplyControlStyles(box, node, ctx);
            if (reused != null)
            {
                Controls.Add(new KeyValuePair<DomNode, Control>(node, box));
            }
            else
            {
                HookTextInput(box, node);
                HookControl(box, node);
            }
            AddControl(box, target, state);
        }

        // Focus and keys of any form control, for the page's scripts (focus, blur, keydown, keyup)
        private void HookControl(Control control, DomNode node)
        {
            Controls.Add(new KeyValuePair<DomNode, Control>(node, control));
            RenderedHandlers.AddOrUpdate(control, HandlersAttached);
            DomEventRoute route = _events;
            if (route == null) return;

            control.IsKeyboardFocusWithinChanged += (s, e) =>
            {
                if (!SuppressEvents) route.Sink?.Focus(node, (bool)e.NewValue);
            };
            if (control is TextBox || control is PasswordBox)
            {
                // Preview: a TextBox handles navigation keys (arrows, Backspace) itself, so KeyDown never sees them
                control.PreviewKeyDown += (s, e) => ForwardKey(route, node, "keydown", e);
                control.PreviewKeyUp += (s, e) => ForwardKey(route, node, "keyup", e);
            }
        }

        // Typing (input events) and the edited value when the box loses focus (change event)
        private void HookTextInput(TextBox box, DomNode node)
        {
            DomEventRoute route = _events;
            if (route == null) return;
            string valueAtFocus = box.Text;
            box.TextChanged += (s, e) =>
            {
                if (!SuppressEvents) route.Sink?.Input(node, box.Text);
            };
            box.IsKeyboardFocusWithinChanged += (s, e) =>
            {
                if ((bool)e.NewValue)
                {
                    // Focus coming back after a re-render isn't a new edit: keep the value from the real focus,
                    // so leaving the box later still fires change
                    if (!SuppressEvents) valueAtFocus = box.Text;
                }
                else if (box.Text != valueAtFocus && !SuppressEvents)
                {
                    valueAtFocus = box.Text;
                    route.Sink?.Change(node, box.Text);
                }
            };
        }

        private static void ForwardKey(DomEventRoute route, DomNode node, string type, KeyEventArgs e)
        {
            IDomEventSink sink = route.Sink;
            if (sink == null || SuppressEvents) return;
            Key key = e.Key == Key.System ? e.SystemKey : e.Key;
            ModifierKeys keyboard = Keyboard.Modifiers;
            var (name, code, keyCode) = DomKey(key, (keyboard & ModifierKeys.Shift) != 0);
            if (name == null) return;
            DomKeyModifiers modifiers = DomKeyModifiers.None;
            if ((keyboard & ModifierKeys.Shift) != 0) modifiers |= DomKeyModifiers.Shift;
            if ((keyboard & ModifierKeys.Control) != 0) modifiers |= DomKeyModifiers.Control;
            if ((keyboard & ModifierKeys.Alt) != 0) modifiers |= DomKeyModifiers.Alt;
            if ((keyboard & ModifierKeys.Windows) != 0) modifiers |= DomKeyModifiers.Meta;
            sink.Key(node, type, name, code, keyCode, modifiers);
        }

        // WPF key -> the DOM's key, code and legacy keyCode
        private static (string Key, string Code, int KeyCode) DomKey(Key key, bool shift)
        {
            if (key >= Key.A && key <= Key.Z)
            {
                char letter = (char)('a' + (key - Key.A));
                return (shift ? char.ToUpperInvariant(letter).ToString() : letter.ToString(), "Key" + char.ToUpperInvariant(letter), 'A' + (key - Key.A));
            }
            if (key >= Key.D0 && key <= Key.D9)
            {
                int digit = key - Key.D0;
                return (digit.ToString(CultureInfo.InvariantCulture), "Digit" + digit, 48 + digit);
            }
            if (key >= Key.NumPad0 && key <= Key.NumPad9)
            {
                int digit = key - Key.NumPad0;
                return (digit.ToString(CultureInfo.InvariantCulture), "Numpad" + digit, 96 + digit);
            }
            if (key >= Key.F1 && key <= Key.F12)
            {
                int number = key - Key.F1 + 1;
                return ("F" + number, "F" + number, 111 + number);
            }
            switch (key)
            {
                case Key.Enter: return ("Enter", "Enter", 13);
                case Key.Escape: return ("Escape", "Escape", 27);
                case Key.Back: return ("Backspace", "Backspace", 8);
                case Key.Tab: return ("Tab", "Tab", 9);
                case Key.Space: return (" ", "Space", 32);
                case Key.Left: return ("ArrowLeft", "ArrowLeft", 37);
                case Key.Up: return ("ArrowUp", "ArrowUp", 38);
                case Key.Right: return ("ArrowRight", "ArrowRight", 39);
                case Key.Down: return ("ArrowDown", "ArrowDown", 40);
                case Key.Delete: return ("Delete", "Delete", 46);
                case Key.Insert: return ("Insert", "Insert", 45);
                case Key.Home: return ("Home", "Home", 36);
                case Key.End: return ("End", "End", 35);
                case Key.PageUp: return ("PageUp", "PageUp", 33);
                case Key.PageDown: return ("PageDown", "PageDown", 34);
                case Key.LeftShift: return ("Shift", "ShiftLeft", 16);
                case Key.RightShift: return ("Shift", "ShiftRight", 16);
                case Key.LeftCtrl: return ("Control", "ControlLeft", 17);
                case Key.RightCtrl: return ("Control", "ControlRight", 17);
                case Key.LeftAlt: return ("Alt", "AltLeft", 18);
                case Key.RightAlt: return ("Alt", "AltRight", 18);
                case Key.OemComma: return (shift ? "<" : ",", "Comma", 188);
                case Key.OemPeriod: return (shift ? ">" : ".", "Period", 190);
                case Key.OemMinus: return (shift ? "_" : "-", "Minus", 189);
                case Key.OemPlus: return (shift ? "+" : "=", "Equal", 187);
                case Key.Oem2: return (shift ? "?" : "/", "Slash", 191);
                case Key.Multiply: return ("*", "NumpadMultiply", 106);
                case Key.Add: return ("+", "NumpadAdd", 107);
                case Key.Subtract: return ("-", "NumpadSubtract", 109);
                case Key.Divide: return ("/", "NumpadDivide", 111);
                case Key.Decimal: return (".", "NumpadDecimal", 110);
                default: return (null, null, 0);
            }
        }

        private static void AddControl(UIElement control, InlineCollection target, InlineState state)
        {
            target.Add(new InlineUIContainer(control) { BaselineAlignment = BaselineAlignment.Center });
            state.HasContent = true;
            state.LastWasSpace = false;
        }

        // Browsers size text inputs by their "size" attribute (default 20 characters) unless CSS sets a width
        private const double ControlFontSize = BaseFontSize * 13.333 / 16.0;

        // containerWidth: the line the control sits on. Null while measuring content: like browsers, a % width
        // then counts as auto, so width:100% inputs don't force their column to be as wide as the window.
        private double GetInputWidth(DomNode node, double? containerWidth)
        {
            double? width = GetCssControlWidth(node, containerWidth);
            if (width.HasValue && width.Value > 0) return width.Value;

            int size = int.TryParse(node.GetAttribute("size"), out int parsed) && parsed > 0 ? parsed : 20;
            return size * MeasureText("0", ControlFontSize, false) + 12;
        }

        // CSS width of a form control as its outer width (the 2px side margins of HomeNet's controls included)
        private double? GetCssControlWidth(DomNode node, double? containerWidth)
        {
            Dictionary<string, string> styles = GetStyles(node);
            string value = GetStyle(styles, "width");
            if (string.IsNullOrWhiteSpace(value) || value.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase)) return null;

            bool relative = value.Contains("%") || value.Contains("(");
            if (relative && !containerWidth.HasValue) return null;

            double? width = ParseBoxLength(value, ControlFontSize, containerWidth ?? _viewportWidth);
            if (!width.HasValue || width.Value <= 0) return null;

            bool borderBox = string.Equals(GetStyle(styles, "box-sizing")?.Trim(), "border-box", StringComparison.OrdinalIgnoreCase);
            if (!borderBox) width += HorizontalBox(styles, ControlFontSize, includeMargins: false, containerWidth);

            double max = containerWidth.HasValue ? containerWidth.Value - 4 : double.MaxValue;
            return Math.Max(16, Math.Min(width.Value - (relative ? 4 : 0), max));
        }

        // padding, border, background, colour and font size from CSS on a WPF control
        private void ApplyControlStyles(Control control, DomNode node, RenderContext ctx)
        {
            Dictionary<string, string> styles = GetStyles(node);
            if (styles.Count == 0) return;

            Thickness padding = control.Padding;
            if (ReadSides(styles, "padding-", ctx.FontSize, ref padding, ctx.AvailableWidth)) control.Padding = padding;

            if (ReadBorder(styles, out Thickness border, out string borderColor))
            {
                control.BorderThickness = border;
                Brush borderBrush = ParseCssColor(borderColor);
                if (borderBrush != null) control.BorderBrush = borderBrush;
            }

            Brush background = ParseBackground(styles);
            if (background != null) control.Background = background;

            Brush foreground = ParseCssColor(GetStyle(styles, "color"));
            if (foreground != null) control.Foreground = foreground;

            // font: inherit / font-size: inherit means the page's text size instead of the small control default
            string font = GetStyle(styles, "font")?.Trim().ToLowerInvariant();
            double? size = ParseFontSize(GetStyle(styles, "font-size"), ctx.FontSize);
            if (size.HasValue) control.FontSize = size.Value;
            else if (font == "inherit" || GetStyle(styles, "font-size")?.Trim().ToLowerInvariant() == "inherit") control.FontSize = ctx.FontSize;

            string weight = GetStyle(styles, "font-weight")?.Trim().ToLowerInvariant();
            if (weight == "bold" || weight == "bolder" || (int.TryParse(weight, out int w) && w >= 600)) control.FontWeight = FontWeights.Bold;

            if (control is TextBox || control is PasswordBox) control.MinHeight = Math.Max(control.MinHeight, control.FontSize * 1.4 + padding.Top + padding.Bottom);
        }

        private void SubmitForm(FormContext form, string submitterName, string submitterValue)
        {
            if (form == null) return;

            var pairs = new List<KeyValuePair<string, string>>();
            foreach (var field in form.Fields)
            {
                string value = field.GetValue();
                if (value != null) pairs.Add(new KeyValuePair<string, string>(field.Name, value));
            }

            if (!string.IsNullOrEmpty(submitterName))
            {
                pairs.Add(new KeyValuePair<string, string>(submitterName, submitterValue ?? string.Empty));
            }

            string actionUrl = string.IsNullOrWhiteSpace(form.Action) ? _basePageUrl : (ResolveUrl(form.Action) ?? _basePageUrl);
            if (string.IsNullOrEmpty(actionUrl)) return;

            if (form.Method == "post")
            {
                // HomeNetEngine takes a dictionary, so for repeated names the last value wins
                var data = new Dictionary<string, string>();
                foreach (var pair in pairs) data[pair.Key] = pair.Value;
                _onNavigate?.Invoke(actionUrl, data, "POST");
                return;
            }

            // A GET form replaces the action URL's query string (HTML spec)
            int cut = actionUrl.IndexOfAny(new[] { '?', '#' });
            string baseAction = cut >= 0 ? actionUrl.Substring(0, cut) : actionUrl;
            string query = string.Join("&", pairs.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value)));
            _onNavigate?.Invoke(query.Length > 0 ? baseAction + "?" + query : baseAction, null, "GET");
        }

        #endregion

        #region Layout helpers

        private bool ShouldSkip(DomNode node)
        {
            if (!node.IsElement) return false;
            if (SkippedTags.Contains(node.TagName)) return true;
            if (node.HasAttribute("hidden")) return true;
            if (node.TagName == "dialog" && !node.HasAttribute("open")) return true;
            if (node.TagName == "input" && node.GetAttribute("type").Equals("hidden", StringComparison.OrdinalIgnoreCase)) return true;

            Dictionary<string, string> styles = GetStyles(node);
            if (styles.Count == 0) return false;

            string display = GetStyle(styles, "display");
            if (display != null && display.Equals("none", StringComparison.OrdinalIgnoreCase)) return true;

            string visibility = GetStyle(styles, "visibility");
            if (visibility != null && visibility.Equals("hidden", StringComparison.OrdinalIgnoreCase)) return true;

            if (GetStyle(styles, "opacity") == "0") return true;

            return IsVisuallyHidden(styles);
        }

        // "Screen reader only" helpers (.sr-only, .visually-hidden, .screen-reader-text): positioned off-screen or clipped to 1px
        private static bool IsVisuallyHidden(Dictionary<string, string> styles)
        {
            string position = GetStyle(styles, "position");
            if (position != "absolute" && position != "fixed") return false;

            double? left = ParseCssLength(GetStyle(styles, "left"), BaseFontSize, allowPercent: false);
            double? top = ParseCssLength(GetStyle(styles, "top"), BaseFontSize, allowPercent: false);
            if ((left.HasValue && left.Value <= -500) || (top.HasValue && top.Value <= -500)) return true;

            double? width = ParseCssLength(GetStyle(styles, "width"), BaseFontSize, allowPercent: false);
            double? height = ParseCssLength(GetStyle(styles, "height"), BaseFontSize, allowPercent: false);
            if (width.HasValue && height.HasValue && width.Value <= 1 && height.Value <= 1) return true;

            string clip = GetStyle(styles, "clip");
            if (clip != null && (clip.StartsWith("rect(0") || clip.StartsWith("rect(1px"))) return true;

            string clipPath = GetStyle(styles, "clip-path");
            return clipPath != null && clipPath.Replace(" ", "").StartsWith("inset(50%");
        }

        // Replaced elements (images, form controls) are single boxes on a line, except a rich <button>
        private bool IsAtomicInline(DomNode node) => AtomicInlineTags.Contains(node.TagName) && !IsRichButton(node);

        // A <button> holding blocks or pictures (app UIs make whole cards buttons: Jellyfin's user and poster cards).
        // A WPF Button could only show its text, so it is laid out like a <div> instead.
        private bool IsRichButton(DomNode node)
        {
            if (!node.IsElement || node.TagName != "button") return false;
            foreach (DomNode child in node.Children)
            {
                if (!child.IsElement || ShouldSkip(child)) continue;
                if (child.TagName == "img" || IsBlockLevel(child)) return true;
            }
            return false;
        }

        private bool IsBlockLevel(DomNode node)
        {
            if (!node.IsElement || IsAtomicInline(node)) return false;

            string display = GetDisplay(GetStyles(node));

            // CSS can turn a block tag into an inline box (li { display: inline-block } menus); only blocks inside it
            // still force block layout. Table parts keep their structure.
            if (display != null && InlineLevelDisplays.Contains(display) && !NonRowTags.Contains(node.TagName) && GetFloat(GetStyles(node)) == null)
            {
                return HasBlockDescendant(node);
            }

            if (BlockTags.Contains(node.TagName)) return true;
            if (display != null && BlockDisplayValues.Contains(display)) return true;

            // An inline element wrapping blocks (e.g. <a><div>..</div></a>) has to be laid out as a block
            return HasBlockDescendant(node);
        }

        private bool HasBlockDescendant(DomNode node)
        {
            if (_blockDescendantCache.TryGetValue(node, out bool cached)) return cached;

            bool result = false;
            foreach (DomNode child in node.Children)
            {
                if (child.IsElement && !ShouldSkip(child) && IsBlockLevel(child))
                {
                    result = true;
                    break;
                }
            }

            _blockDescendantCache[node] = result;
            return result;
        }

        #endregion

        #region CSS helpers

        private Dictionary<string, string> GetStyles(DomNode node)
        {
            if (!node.IsElement) return EmptyStyles;
            if (_styleCache.TryGetValue(node, out var cached)) return cached;

            string inlineStyle = node.GetAttribute("style");
            Dictionary<string, string> inline = string.IsNullOrWhiteSpace(inlineStyle) ? null : CssParser.ParseInlineDeclarations(inlineStyle);

            if (_css == null) return inline ?? EmptyStyles; // only after ReleaseRenderState; nothing calls this then today

            Dictionary<string, string> resolved = _css.Resolve(node, inline) ?? EmptyStyles;

            // Cache before resolving var() so a self-referencing custom property can't recurse forever
            _styleCache[node] = resolved;
            if (resolved.Count > 0) ResolveCustomProperties(node, resolved);
            return resolved;
        }

        // Replaces var(--name, fallback) with the custom property's value from this element or its nearest ancestor
        private void ResolveCustomProperties(DomNode node, Dictionary<string, string> styles)
        {
            List<string> keys = null;
            foreach (var pair in styles)
            {
                if (pair.Value.IndexOf("var(", StringComparison.Ordinal) >= 0)
                {
                    (keys ??= new List<string>()).Add(pair.Key);
                }
            }
            if (keys == null) return;

            foreach (string key in keys)
            {
                styles[key] = SubstituteVariables(styles[key], node, styles, 0);
            }
        }

        private string SubstituteVariables(string value, DomNode node, Dictionary<string, string> ownStyles, int depth)
        {
            if (depth > 8) return value;

            int searchFrom = 0;
            while (true)
            {
                int start = value.IndexOf("var(", searchFrom, StringComparison.Ordinal);
                if (start < 0) return value;

                int parens = 0;
                int end = -1;
                for (int i = start + 3; i < value.Length; i++)
                {
                    if (value[i] == '(') parens++;
                    else if (value[i] == ')' && --parens == 0) { end = i; break; }
                }
                if (end < 0) return value;

                string inner = value.Substring(start + 4, end - start - 4);
                int comma = inner.IndexOf(',');
                string name = (comma < 0 ? inner : inner.Substring(0, comma)).Trim();
                string fallback = comma < 0 ? null : inner.Substring(comma + 1).Trim();

                string replacement = LookupCustomProperty(node, name, ownStyles) ?? fallback ?? string.Empty;
                if (replacement.IndexOf("var(", StringComparison.Ordinal) >= 0)
                {
                    replacement = SubstituteVariables(replacement, node, ownStyles, depth + 1);
                }

                value = value.Substring(0, start) + replacement + value.Substring(end + 1);
                searchFrom = start + replacement.Length;
            }
        }

        // Custom properties inherit, so walk up the tree
        private string LookupCustomProperty(DomNode node, string name, Dictionary<string, string> ownStyles)
        {
            if (ownStyles.TryGetValue(name, out string own)) return own;

            for (DomNode ancestor = node.Parent; ancestor != null && ancestor.IsElement; ancestor = ancestor.Parent)
            {
                if (GetStyles(ancestor).TryGetValue(name, out string inherited)) return inherited;
            }
            return null;
        }

        private static string GetStyle(Dictionary<string, string> styles, string property)
        {
            if (styles == null || !styles.TryGetValue(property, out string value) || value == null) return null;

            int important = value.IndexOf("!important", StringComparison.OrdinalIgnoreCase);
            if (important >= 0) value = value.Substring(0, important);

            value = value.Trim();
            return value.Length == 0 ? null : value;
        }

        // Applies the CSS properties HomeNet understands so far. Returns true if anything was set.
        private bool ApplyTextStyles(TextElement element, Dictionary<string, string> styles, RenderContext ctx)
        {
            if (styles == null || styles.Count == 0) return false;
            bool applied = false;

            Brush foreground = ParseCssColor(GetStyle(styles, "color"));
            if (foreground != null)
            {
                element.Foreground = foreground;
                applied = true;
            }

            Brush background = ParseBackground(styles);
            if (background != null)
            {
                element.Background = background;
                applied = true;
            }
            if (ApplyBackgroundImage(styles, brush => element.Background = brush)) applied = true;

            string weight = GetStyle(styles, "font-weight");
            if (weight != null)
            {
                weight = weight.ToLowerInvariant();
                if (weight == "bold" || weight == "bolder" || (int.TryParse(weight, out int w) && w >= 600))
                {
                    element.FontWeight = FontWeights.Bold;
                    applied = true;
                }
                else if (weight == "normal" || weight == "lighter" || (int.TryParse(weight, out int n) && n < 600))
                {
                    element.FontWeight = FontWeights.Normal;
                    applied = true;
                }
            }

            string fontStyle = GetStyle(styles, "font-style");
            if (fontStyle != null)
            {
                fontStyle = fontStyle.ToLowerInvariant();
                if (fontStyle == "italic" || fontStyle == "oblique")
                {
                    element.FontStyle = FontStyles.Italic;
                    applied = true;
                }
                else if (fontStyle == "normal")
                {
                    element.FontStyle = FontStyles.Normal;
                    applied = true;
                }
            }

            string whiteSpace = GetStyle(styles, "white-space");
            if (whiteSpace != null)
            {
                switch (whiteSpace.ToLowerInvariant())
                {
                    case "pre":
                    case "pre-wrap":
                    case "break-spaces":
                        ctx.Preformatted = true;
                        break;
                    case "normal":
                    case "nowrap":
                    case "pre-line":
                        ctx.Preformatted = false;
                        break;
                }
            }

            string textTransform = GetStyle(styles, "text-transform");
            if (textTransform != null)
            {
                textTransform = textTransform.ToLowerInvariant();
                ctx.TextTransform = textTransform == "uppercase" || textTransform == "lowercase" || textTransform == "capitalize" ? textTransform : null;
            }

            double? size = ParseFontSize(GetStyle(styles, "font-size"), ctx.FontSize);
            if (size.HasValue)
            {
                element.FontSize = size.Value;
                ctx.FontSize = size.Value;
                applied = true;
            }

            FontFamily family = ParseFontFamily(GetStyle(styles, "font-family"));
            if (family != null)
            {
                element.FontFamily = family;
                applied = true;
            }

            string decoration = GetStyle(styles, "text-decoration") ?? GetStyle(styles, "text-decoration-line");
            if (decoration != null)
            {
                TextDecorationCollection decorations = null;
                decoration = decoration.ToLowerInvariant();
                if (decoration.Contains("underline")) decorations = TextDecorations.Underline;
                else if (decoration.Contains("line-through")) decorations = TextDecorations.Strikethrough;
                else if (decoration.Contains("none")) decorations = new TextDecorationCollection();

                if (decorations != null)
                {
                    if (element is Inline inline)
                    {
                        inline.TextDecorations = decorations;
                        applied = true;
                    }
                    else if (element is Paragraph paragraph)
                    {
                        paragraph.TextDecorations = decorations;
                        applied = true;
                    }
                }
            }

            return applied;
        }

        private static Brush ParseBackground(Dictionary<string, string> styles)
        {
            // A gradient is painted over the background colour, so it wins
            string image = GetStyle(styles, "background-image") ?? GetStyle(styles, "background");
            if (image != null && image.IndexOf("gradient(", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                Brush gradient = ParseGradient(image);
                if (gradient != null) return gradient;
            }

            Brush brush = ParseCssColor(GetStyle(styles, "background-color"));
            if (brush != null) return brush;

            // The "background" shorthand: take the first token that is a colour
            string shorthand = GetStyle(styles, "background");
            if (shorthand == null) return null;

            foreach (Match token in ColorTokenRegex.Matches(shorthand.ToLowerInvariant()))
            {
                if (token.Value == "url") break;
                brush = ParseCssColor(token.Value);
                if (brush != null) return brush;
            }
            return null;
        }

        private static Brush ParseCssColor(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            value = value.Trim().ToLowerInvariant();

            switch (value)
            {
                case "transparent":
                case "inherit":
                case "initial":
                case "unset":
                case "revert":
                case "currentcolor":
                case "none":
                    return null;
            }
            if (value.StartsWith("var(")) return null;

            lock (ColorCache)
            {
                if (ColorCache.TryGetValue(value, out Brush cached)) return cached;
            }

            Brush brush = null;
            Color? color = TryParseColor(value);
            if (color.HasValue && color.Value.A > 0)
            {
                brush = Freeze(new SolidColorBrush(color.Value));
            }

            lock (ColorCache)
            {
                ColorCache[value] = brush;
            }
            return brush;
        }

        private static Color? TryParseColor(string value)
        {
            if (value.StartsWith("#"))
            {
                string hex = value.Substring(1);
                if (hex.Length == 3 || hex.Length == 4)
                {
                    var expanded = new StringBuilder();
                    foreach (char c in hex) expanded.Append(c).Append(c);
                    hex = expanded.ToString();
                }
                if (hex.Length == 6) hex += "ff";
                if (hex.Length != 8) return null;

                // CSS is #RRGGBBAA (WPF's own converter would read it as #AARRGGBB)
                if (!uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgba)) return null;
                return Color.FromArgb((byte)(rgba & 0xFF), (byte)(rgba >> 24), (byte)(rgba >> 16), (byte)(rgba >> 8));
            }

            if (value.StartsWith("rgb") || value.StartsWith("hsl"))
            {
                int open = value.IndexOf('(');
                int close = value.LastIndexOf(')');
                if (open < 0 || close < open) return null;

                string[] parts = value.Substring(open + 1, close - open - 1)
                    .Split(new[] { ',', ' ', '/' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 3) return null;

                byte alpha = parts.Length >= 4 ? ParseAlpha(parts[3]) : (byte)255;

                if (value.StartsWith("rgb"))
                {
                    return Color.FromArgb(alpha, ParseChannel(parts[0]), ParseChannel(parts[1]), ParseChannel(parts[2]));
                }

                double h = ParseNumber(parts[0].Replace("deg", "")) ?? 0;
                double s = (ParseNumber(parts[1].TrimEnd('%')) ?? 0) / 100.0;
                double l = (ParseNumber(parts[2].TrimEnd('%')) ?? 0) / 100.0;
                return HslToColor(h, s, l, alpha);
            }

            try
            {
                object converted = ColorConverter.ConvertFromString(value);
                if (converted is Color named) return named;
            }
            catch (Exception)
            {
                // Not a colour WPF knows
            }

            return null;
        }

        private static byte ParseChannel(string part)
        {
            bool percent = part.EndsWith("%");
            double v = ParseNumber(part.TrimEnd('%')) ?? 0;
            if (percent) v = v * 255 / 100;
            return (byte)Math.Max(0, Math.Min(255, Math.Round(v)));
        }

        private static byte ParseAlpha(string part)
        {
            bool percent = part.EndsWith("%");
            double v = ParseNumber(part.TrimEnd('%')) ?? 1;
            if (percent) v /= 100;
            return (byte)Math.Max(0, Math.Min(255, Math.Round(v * 255)));
        }

        private static Color HslToColor(double h, double s, double l, byte alpha)
        {
            h = ((h % 360) + 360) % 360 / 360.0;
            double r, g, b;

            if (s <= 0)
            {
                r = g = b = l;
            }
            else
            {
                double q = l < 0.5 ? l * (1 + s) : l + s - l * s;
                double p = 2 * l - q;
                r = HueToRgb(p, q, h + 1.0 / 3);
                g = HueToRgb(p, q, h);
                b = HueToRgb(p, q, h - 1.0 / 3);
            }

            return Color.FromArgb(alpha, (byte)Math.Round(r * 255), (byte)Math.Round(g * 255), (byte)Math.Round(b * 255));
        }

        private static double HueToRgb(double p, double q, double t)
        {
            if (t < 0) t += 1;
            if (t > 1) t -= 1;
            if (t < 1.0 / 6) return p + (q - p) * 6 * t;
            if (t < 1.0 / 2) return q;
            if (t < 2.0 / 3) return p + (q - p) * (2.0 / 3 - t) * 6;
            return p;
        }

        private static double? ParseFontSize(string value, double parentSize)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            value = value.Trim().ToLowerInvariant();

            double? size;
            switch (value)
            {
                case "xx-small": size = 9; break;
                case "x-small": size = 10; break;
                case "small": size = 13; break;
                case "medium": size = 16; break;
                case "large": size = 18; break;
                case "x-large": size = 24; break;
                case "xx-large": size = 32; break;
                case "xxx-large": size = 48; break;
                case "smaller": size = parentSize * 0.83; break;
                case "larger": size = parentSize * 1.2; break;
                default: size = ParseCssLength(value, parentSize, allowPercent: true); break;
            }

            if (!size.HasValue || size.Value <= 0) return null;
            return Math.Max(6, Math.Min(96, size.Value));
        }

        // px, pt, em, rem, % and unitless numbers. calc(), var(), vw etc. return null.
        private static double? ParseCssLength(string value, double emBase, bool allowPercent)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            if (value.IndexOf('(') >= 0) return EvaluateCssMath(value, emBase, allowPercent ? emBase : (double?)null);

            Match match = CssLengthRegex.Match(value.Trim().ToLowerInvariant());
            if (!match.Success) return null;

            double? number = ParseNumber(match.Groups[1].Value);
            if (!number.HasValue) return null;

            switch (match.Groups[2].Value)
            {
                case "pt": return number.Value * 96.0 / 72.0;
                case "em": return number.Value * emBase;
                case "rem": return number.Value * (t_remBase > 0 ? t_remBase : BaseFontSize);
                case "vw":
                case "vmax":
                    return number.Value * (t_viewportWidth > 0 ? t_viewportWidth : FallbackViewportWidth) / 100.0;
                case "vh":
                case "vmin":
                    // The renderer only knows the viewer's width; a 16:10 window is the usual shape
                    return number.Value * (t_viewportWidth > 0 ? t_viewportWidth : FallbackViewportWidth) * 0.625 / 100.0;
                case "ch":
                case "ex":
                    return number.Value * emBase * 0.5;
                case "%": return allowPercent ? number.Value * emBase / 100.0 : (double?)null;
                default: return number.Value;
            }
        }

        // calc(), min(), max() and clamp() (also nested, and bare arithmetic inside min/max as CSS allows).
        // Lengths become px; % is a share of percentBase (null: % isn't allowed here). Unknown input gives null.
        private static double? EvaluateCssMath(string value, double emBase, double? percentBase)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            var parser = new CssMathParser(value.Trim().ToLowerInvariant(), emBase, percentBase);
            double result = parser.ParseExpression();
            parser.SkipSpaces();
            return parser.Failed || !parser.AtEnd || double.IsNaN(result) || double.IsInfinity(result) ? (double?)null : result;
        }

        private sealed class CssMathParser
        {
            private readonly string _text;
            private readonly double _em;
            private readonly double? _percentBase;
            private int _pos;
            private int _depth;
            public bool Failed;

            public CssMathParser(string text, double em, double? percentBase)
            {
                _text = text;
                _em = em;
                _percentBase = percentBase;
            }

            public bool AtEnd => _pos >= _text.Length;

            public void SkipSpaces()
            {
                while (_pos < _text.Length && char.IsWhiteSpace(_text[_pos])) _pos++;
            }

            // sum := product (('+' | '-') product)*
            public double ParseExpression()
            {
                double value = ParseProduct();
                while (!Failed)
                {
                    SkipSpaces();
                    if (AtEnd || (_text[_pos] != '+' && _text[_pos] != '-')) break;
                    char op = _text[_pos++];
                    double right = ParseProduct();
                    value = op == '+' ? value + right : value - right;
                }
                return value;
            }

            private double ParseProduct()
            {
                double value = ParseFactor();
                while (!Failed)
                {
                    SkipSpaces();
                    if (AtEnd || (_text[_pos] != '*' && _text[_pos] != '/')) break;
                    char op = _text[_pos++];
                    double right = ParseFactor();
                    if (op == '/' && right == 0) { Failed = true; return 0; }
                    value = op == '*' ? value * right : value / right;
                }
                return value;
            }

            private double ParseFactor()
            {
                SkipSpaces();
                if (AtEnd || ++_depth > 32) { Failed = true; return 0; }

                try
                {
                    if (_text[_pos] == '(')
                    {
                        _pos++;
                        double inner = ParseExpression();
                        Expect(')');
                        return inner;
                    }

                    if (char.IsLetter(_text[_pos]) || (_text[_pos] == '-' && _pos + 1 < _text.Length && char.IsLetter(_text[_pos + 1])))
                    {
                        int nameStart = _pos;
                        while (_pos < _text.Length && (char.IsLetter(_text[_pos]) || _text[_pos] == '-')) _pos++;
                        string name = _text.Substring(nameStart, _pos - nameStart);
                        if (name.StartsWith("-webkit-")) name = name.Substring(8);
                        if (AtEnd || _text[_pos] != '(') { Failed = true; return 0; }
                        _pos++;

                        var args = new List<double> { ParseExpression() };
                        SkipSpaces();
                        while (!Failed && !AtEnd && _text[_pos] == ',')
                        {
                            _pos++;
                            args.Add(ParseExpression());
                            SkipSpaces();
                        }
                        Expect(')');

                        switch (name)
                        {
                            case "calc": return args[0];
                            case "min": return args.Min();
                            case "max": return args.Max();
                            case "clamp":
                                if (args.Count != 3) { Failed = true; return 0; }
                                return Math.Max(args[0], Math.Min(args[1], args[2]));
                            default:
                                Failed = true; // var(), env(), attr() ...
                                return 0;
                        }
                    }

                    // number with an optional unit
                    int start = _pos;
                    if (_text[_pos] == '+' || _text[_pos] == '-') _pos++;
                    while (_pos < _text.Length && (char.IsDigit(_text[_pos]) || _text[_pos] == '.')) _pos++;
                    if (_pos == start) { Failed = true; return 0; }
                    double? number = ParseNumber(_text.Substring(start, _pos - start));
                    if (!number.HasValue) { Failed = true; return 0; }

                    int unitStart = _pos;
                    while (_pos < _text.Length && (char.IsLetter(_text[_pos]) || _text[_pos] == '%')) _pos++;
                    string unit = _text.Substring(unitStart, _pos - unitStart);
                    double viewport = t_viewportWidth > 0 ? t_viewportWidth : FallbackViewportWidth;

                    switch (unit)
                    {
                        case "":
                        case "px": return number.Value;
                        case "pt": return number.Value * 96.0 / 72.0;
                        case "em": return number.Value * _em;
                        case "rem": return number.Value * (t_remBase > 0 ? t_remBase : BaseFontSize);
                        case "vw":
                        case "vmax": return number.Value * viewport / 100.0;
                        case "vh":
                        case "vmin": return number.Value * viewport * 0.625 / 100.0;
                        case "ch":
                        case "ex": return number.Value * _em * 0.5;
                        case "%":
                            if (!_percentBase.HasValue) { Failed = true; return 0; }
                            return number.Value * _percentBase.Value / 100.0;
                        default:
                            Failed = true;
                            return 0;
                    }
                }
                finally
                {
                    _depth--;
                }
            }

            private void Expect(char c)
            {
                SkipSpaces();
                if (AtEnd || _text[_pos] != c) { Failed = true; return; }
                _pos++;
            }
        }

        private static FontFamily ParseFontFamily(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.StartsWith("var(")) return null;

            var names = new List<string>();
            foreach (string raw in value.Split(','))
            {
                string name = raw.Trim().Trim('"', '\'').Trim();
                if (name.Length == 0) continue;

                switch (name.ToLowerInvariant())
                {
                    case "sans-serif":
                    case "system-ui":
                    case "-apple-system":
                    case "blinkmacsystemfont":
                    case "ui-sans-serif":
                        name = SystemFonts.MessageFontFamily.Source; // the system UI font
                        break;
                    case "serif":
                    case "ui-serif":
                        name = "Times New Roman";
                        break;
                    case "monospace":
                    case "ui-monospace":
                        name = "Consolas";
                        break;
                    case "cursive":
                        name = "Comic Sans MS";
                        break;
                    case "inherit":
                    case "initial":
                    case "unset":
                        return null;
                }

                if (!names.Contains(name)) names.Add(name);
            }

            if (names.Count == 0) return null;

            try
            {
                return new FontFamily(string.Join(", ", names));
            }
            catch (ArgumentException)
            {
                return null;
            }
        }

        private static TextAlignment? ParseTextAlign(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;

            switch (value.Trim().ToLowerInvariant())
            {
                case "center":
                case "middle":
                case "-webkit-center":
                    return TextAlignment.Center;
                case "right":
                case "end":
                    return TextAlignment.Right;
                case "left":
                case "start":
                    return TextAlignment.Left;
                case "justify":
                    return TextAlignment.Justify;
                default:
                    return null;
            }
        }

        private static TextMarkerStyle? ParseListStyle(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;

            foreach (string token in value.ToLowerInvariant().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                switch (token)
                {
                    case "none": return TextMarkerStyle.None;
                    case "disc": return TextMarkerStyle.Disc;
                    case "circle": return TextMarkerStyle.Circle;
                    case "square": return TextMarkerStyle.Square;
                    case "decimal":
                    case "decimal-leading-zero": return TextMarkerStyle.Decimal;
                    case "lower-alpha":
                    case "lower-latin": return TextMarkerStyle.LowerLatin;
                    case "upper-alpha":
                    case "upper-latin": return TextMarkerStyle.UpperLatin;
                    case "lower-roman": return TextMarkerStyle.LowerRoman;
                    case "upper-roman": return TextMarkerStyle.UpperRoman;
                }
            }
            return null;
        }

        private static TextMarkerStyle GetOrderedMarker(string type)
        {
            switch (type)
            {
                case "a": return TextMarkerStyle.LowerLatin;
                case "A": return TextMarkerStyle.UpperLatin;
                case "i": return TextMarkerStyle.LowerRoman;
                case "I": return TextMarkerStyle.UpperRoman;
                default: return TextMarkerStyle.Decimal;
            }
        }

        #endregion

        #region General helpers

        private string ResolveLinkTarget(string href)
        {
            href = href.Trim();

            // Fragments and javascript: links are passed through untouched; MainWindow ignores them
            if (href.StartsWith("#") || href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
            {
                return href;
            }

            return ResolveUrl(href) ?? href;
        }

        // Resolves a URL from the page against the page's base URL. Returns null if it can't be made absolute.
        private string ResolveUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            url = url.Trim();

            if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return url;

            Uri.TryCreate(_basePageUrl, UriKind.Absolute, out Uri baseUri);

            if (url.StartsWith("//"))
            {
                url = (baseUri?.Scheme ?? "https") + ":" + url;
            }

            if (Uri.TryCreate(url, UriKind.Absolute, out Uri absolute) && absolute.Scheme != Uri.UriSchemeFile)
            {
                return absolute.AbsoluteUri;
            }

            if (baseUri != null && Uri.TryCreate(baseUri, url, out Uri combined))
            {
                return combined.AbsoluteUri;
            }

            return null;
        }

        private static int ParseSpan(string value)
        {
            return int.TryParse(value, out int span) ? Math.Max(1, Math.Min(span, 100)) : 1;
        }

        private static double ParseAttributeNumber(string value, double fallback, double min, double max)
        {
            if (string.IsNullOrWhiteSpace(value)) return fallback;
            value = value.Trim();
            if (value.EndsWith("px", StringComparison.OrdinalIgnoreCase)) value = value.Substring(0, value.Length - 2);
            if (value.EndsWith("%")) return fallback;

            double? number = ParseNumber(value);
            return number.HasValue ? Math.Max(min, Math.Min(max, number.Value)) : fallback;
        }

        private static double? ParseNumber(string value)
        {
            return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) ? number : (double?)null;
        }

        private static string FirstNonEmpty(params string[] values)
        {
            foreach (string value in values)
            {
                if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
            }
            return string.Empty;
        }

        private static bool IsCollapsible(char c) => c == ' ' || c == '\n' || c == '\t' || c == '\r' || c == '\f';

        private static bool IsCollapsibleWhitespace(string text)
        {
            foreach (char c in text)
            {
                if (!IsCollapsible(c)) return false;
            }
            return true;
        }

        private static string CollapseWhitespace(string text)
        {
            var sb = new StringBuilder(text.Length);
            bool lastWasSpace = false;
            foreach (char c in text)
            {
                if (IsCollapsible(c))
                {
                    if (!lastWasSpace) sb.Append(' ');
                    lastWasSpace = true;
                }
                else
                {
                    sb.Append(c);
                    lastWasSpace = false;
                }
            }
            return sb.ToString();
        }

        private static Brush Freeze(Brush brush)
        {
            brush.Freeze();
            return brush;
        }

        #endregion

        private sealed class RenderContext
        {
            public double FontSize = BaseFontSize;
            public double AvailableWidth = FallbackViewportWidth; // content width of the containing block, in DIPs
            public bool Preformatted;
            public string LinkHref;
            public DomNode LinkNode;      // the <a> element LinkHref came from
            public FormContext Form;
            public int Depth;
            public int ListDepth;
            public string TextTransform; // uppercase, lowercase, capitalize or null
            public bool RowItem;          // the element being rendered is a flex/grid/float item (its width is already applied)
            public bool CenterBlocks;     // inside <center> or align=center: narrower blocks and tables are centred
            public DomNode BlockifiedNode; // inline element rendered as a row item: its box is on the paragraph already
            public bool NoFloaters;       // inside a table cell or a floater: floats can't become WPF Floaters here

            public RenderContext Derive()
            {
                var copy = (RenderContext)MemberwiseClone();
                copy.Depth++;
                return copy;
            }
        }

        private sealed class InlineState
        {
            public bool LastWasSpace = true;
            public bool HasContent;
            public bool SkipLeadingNewline;
        }
    }
}
