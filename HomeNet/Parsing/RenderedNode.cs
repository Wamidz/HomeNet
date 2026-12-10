using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace HomeNet.Parsing
{
    // Links rendered WPF content back to the DomNode it was built from, so a click in the page can be reported to
    // the page's scripts as an event on the right element.
    //
    // FlowDocumentRenderer tags every Block, Inline and form control it creates with the deepest node it stands
    // for. FlowDocument content elements are FrameworkContentElements, not Visuals, so finding the node for a
    // clicked element walks FrameworkContentElement.Parent as well as the logical and visual trees.
    public static class RenderedNode
    {
        public static readonly DependencyProperty NodeProperty = DependencyProperty.RegisterAttached(
            "Node", typeof(DomNode), typeof(RenderedNode), new PropertyMetadata(null));

        // On a FlowDocument: where its clicks go (the renderer of the current layout sets it)
        private static readonly DependencyProperty RouteProperty = DependencyProperty.RegisterAttached(
            "Route", typeof(DomEventRoute), typeof(RenderedNode), new PropertyMetadata(null));

        private static readonly DependencyProperty HookedProperty = DependencyProperty.RegisterAttached(
            "Hooked", typeof(bool), typeof(RenderedNode), new PropertyMetadata(false));

        public static DomNode GetNode(DependencyObject element) => (DomNode)element.GetValue(NodeProperty);

        public static void SetNode(DependencyObject element, DomNode node) => element.SetValue(NodeProperty, node);

        // The node of element or of its nearest tagged ancestor, up to the FlowDocument
        public static DomNode Find(DependencyObject element)
        {
            for (DependencyObject current = element; current != null; current = GetParent(current))
            {
                if (current is FlowDocument) return null;
                if (current.GetValue(NodeProperty) is DomNode node) return node;
            }
            return null;
        }

        public static DependencyObject GetParent(DependencyObject element)
        {
            switch (element)
            {
                case FrameworkContentElement contentElement:
                    return contentElement.Parent;
                case FrameworkElement frameworkElement:
                    return frameworkElement.Parent ?? VisualTreeHelper.GetParent(frameworkElement);
                case ContentElement content:
                    return ContentOperations.GetParent(content);
                case Visual visual:
                    return VisualTreeHelper.GetParent(visual);
                default:
                    return null;
            }
        }

        // Called on every render: clicks on content without behaviour of its own (text, images, plain boxes)
        // go to route's sink. The handler is attached once per FlowDocument.
        public static void AttachClickRoute(FlowDocument document, DomEventRoute route)
        {
            document.SetValue(RouteProperty, route);
            if ((bool)document.GetValue(HookedProperty)) return;
            document.SetValue(HookedProperty, true);
            document.AddHandler(ContentElement.MouseLeftButtonUpEvent, new MouseButtonEventHandler(OnMouseLeftButtonUp), handledEventsToo: true);
        }

        // WPF routes mouse events from an element inside a BlockUIContainer / InlineUIContainer (a picture card, an
        // image, a styled box) up the viewer's visual tree, past the FlowDocument, so the document never hears them.
        // Those elements get this handler of their own; the shared check below makes sure a click is reported once
        // even where the event does reach the document as well.
        public static void HookEmbedded(UIElement element)
        {
            element.AddHandler(UIElement.MouseLeftButtonUpEvent, new MouseButtonEventHandler(OnEmbeddedMouseLeftButtonUp), handledEventsToo: true);
            element.MouseLeftButtonDown += OnEmbeddedMouseLeftButtonDown;
        }

        // A press on a picture or box would start a text selection in the viewer, which captures the mouse, and the
        // release would then never reach the element. Controls inside the element keep their own handling.
        private static void OnEmbeddedMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            for (DependencyObject current = e.OriginalSource as DependencyObject; current != null && !ReferenceEquals(current, sender); current = GetParent(current))
            {
                if (current is Hyperlink || current is ButtonBase || current is TextBoxBase || current is PasswordBox || current is Selector) return;
            }
            e.Handled = true;
        }

        private static void OnEmbeddedMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (sender is not DependencyObject element) return;
            for (DependencyObject current = element; current != null; current = GetParent(current))
            {
                if (current is FlowDocument document)
                {
                    ReportClick(document, e);
                    return;
                }
            }
        }

        private static void OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (sender is FlowDocument document) ReportClick(document, e);
        }

        // The last mouse-up already reported (nested embedded elements and the document can all see the same one)
        private static System.WeakReference<MouseButtonEventArgs> s_lastReported;

        private static void ReportClick(FlowDocument document, MouseButtonEventArgs e)
        {
            if (s_lastReported != null && s_lastReported.TryGetTarget(out MouseButtonEventArgs last) && ReferenceEquals(last, e)) return;
            IDomEventSink sink = (document.GetValue(RouteProperty) as DomEventRoute)?.Sink;
            if (sink == null || e.OriginalSource is not DependencyObject source) return;
            s_lastReported = new System.WeakReference<MouseButtonEventArgs>(e);

            // Links and form controls report their own clicks
            for (DependencyObject current = source; current != null && current is not FlowDocument; current = GetParent(current))
            {
                if (current is Hyperlink || current is ButtonBase || current is TextBoxBase || current is PasswordBox || current is Selector) return;
            }

            DomNode node = Find(source);
            if (node != null) sink.Click(node);
        }

        // For a link click: the deepest rendered node under the mouse, if it is inside the link
        public static DomNode UnderMouse(DomNode within)
        {
            DomNode node = Mouse.DirectlyOver is DependencyObject over ? Find(over) : null;
            return node != null && within != null && within.IsInclusiveAncestorOf(node) ? node : within;
        }
    }
}
