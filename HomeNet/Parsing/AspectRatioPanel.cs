using System.Windows;
using System.Windows.Controls;

namespace HomeNet.Parsing
{
    // A box whose height is Ratio times its width: the CSS padding-bottom: 56.25% card pattern and aspect-ratio.
    // Every child is laid out over the whole box, on top of the ones before it, using its own alignment and margin,
    // which is how FlowDocumentRenderer stands in for absolutely positioned layers.
    public sealed class AspectRatioPanel : Panel
    {
        // Height divided by width
        public double Ratio { get; set; } = 1;

        // Width to use when the parent offers unlimited width (an auto-sized table column, a line of text)
        public double FallbackWidth { get; set; } = 200;

        protected override Size MeasureOverride(Size availableSize)
        {
            double width = double.IsInfinity(availableSize.Width) || double.IsNaN(availableSize.Width) ? FallbackWidth : availableSize.Width;
            var size = new Size(width, width * Ratio);
            foreach (UIElement child in InternalChildren)
            {
                child.Measure(size);
            }
            return size;
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            var size = new Size(finalSize.Width, finalSize.Width * Ratio);
            foreach (UIElement child in InternalChildren)
            {
                child.Arrange(new Rect(size));
            }
            return size;
        }
    }
}
