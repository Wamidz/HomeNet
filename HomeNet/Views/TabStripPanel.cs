using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace HomeNet.Views
{
    // Tab strip layout: one row of equally wide tabs. Tabs keep MaxTabWidth while they fit, then shrink evenly
    // (never below MinTabWidth) as more open. ReservedWidth stays free on the right for the (+) button.
    // Opening or closing a tab animates: the new tab fades in, the widths ease to their new size and the
    // neighbours slide into place. Window resizes apply at once so the strip never lags behind the window.
    public class TabStripPanel : Panel
    {
        public static readonly DependencyProperty MaxTabWidthProperty = DependencyProperty.Register(
            nameof(MaxTabWidth), typeof(double), typeof(TabStripPanel),
            new FrameworkPropertyMetadata(220.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

        public static readonly DependencyProperty MinTabWidthProperty = DependencyProperty.Register(
            nameof(MinTabWidth), typeof(double), typeof(TabStripPanel),
            new FrameworkPropertyMetadata(56.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

        public static readonly DependencyProperty ReservedWidthProperty = DependencyProperty.Register(
            nameof(ReservedWidth), typeof(double), typeof(TabStripPanel),
            new FrameworkPropertyMetadata(40.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

        // Only ever animated; its changes feed _tabWidth
        private static readonly DependencyProperty AnimatedTabWidthProperty = DependencyProperty.Register(
            "AnimatedTabWidth", typeof(double), typeof(TabStripPanel),
            new PropertyMetadata(0.0, OnAnimatedTabWidthChanged));

        private static readonly Duration SlideDuration = new Duration(TimeSpan.FromMilliseconds(170));
        private static readonly Duration FadeDuration = new Duration(TimeSpan.FromMilliseconds(200));
        private static readonly IEasingFunction Ease = CreateEase();

        private readonly Dictionary<UIElement, double> _lastX = new Dictionary<UIElement, double>();
        private double _tabWidth = double.NaN;
        private double _targetWidth = double.NaN;
        private int _lastCount = -1;
        private bool _childrenChanged;
        private bool _suppressAnimatedWidth;

        public TabStripPanel()
        {
            ClipToBounds = true;
        }

        public double MaxTabWidth
        {
            get => (double)GetValue(MaxTabWidthProperty);
            set => SetValue(MaxTabWidthProperty, value);
        }

        public double MinTabWidth
        {
            get => (double)GetValue(MinTabWidthProperty);
            set => SetValue(MinTabWidthProperty, value);
        }

        public double ReservedWidth
        {
            get => (double)GetValue(ReservedWidthProperty);
            set => SetValue(ReservedWidthProperty, value);
        }

        private bool AnimationsEnabled =>
            !DesignerProperties.GetIsInDesignMode(this) && SystemParameters.ClientAreaAnimation;

        private static IEasingFunction CreateEase()
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            ease.Freeze();
            return ease;
        }

        private static void OnAnimatedTabWidthChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var panel = (TabStripPanel)d;
            if (panel._suppressAnimatedWidth) return;

            panel._tabWidth = (double)e.NewValue;
            panel.InvalidateMeasure();
        }

        protected override void OnVisualChildrenChanged(DependencyObject visualAdded, DependencyObject visualRemoved)
        {
            base.OnVisualChildrenChanged(visualAdded, visualRemoved);
            _childrenChanged = true;

            // A removed tab keeps its last position until the next arrange: dragging a tab to reorder it takes a
            // neighbour out and puts it back, and that neighbour should slide to its new place, not fade in again.
            // Tabs that really closed are forgotten in ArrangeOverride.

            // New tab fades in
            if (visualAdded is UIElement added && !_lastX.ContainsKey(added) && AnimationsEnabled)
            {
                added.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, FadeDuration) { EasingFunction = Ease });
            }
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            int count = InternalChildren.Count;
            double max = Math.Max(1, MaxTabWidth);
            double min = Math.Min(Math.Max(1, MinTabWidth), max);

            double target = max;
            if (count > 0 && !double.IsInfinity(availableSize.Width))
            {
                double room = Math.Max(0, availableSize.Width - ReservedWidth);
                target = Math.Max(min, Math.Min(max, Math.Floor(room / count)));
            }

            if (double.IsNaN(_targetWidth) || Math.Abs(target - _targetWidth) > 0.5)
            {
                bool countChanged = _lastCount >= 0 && count != _lastCount;
                _targetWidth = target;

                if (countChanged && !double.IsNaN(_tabWidth) && AnimationsEnabled)
                {
                    BeginAnimation(AnimatedTabWidthProperty,
                        new DoubleAnimation(_tabWidth, target, SlideDuration) { EasingFunction = Ease });
                }
                else
                {
                    // Resize or first layout: jump straight to the new width
                    _suppressAnimatedWidth = true;
                    BeginAnimation(AnimatedTabWidthProperty, null);
                    _suppressAnimatedWidth = false;
                    _tabWidth = target;
                }
            }

            _lastCount = count;

            double width = double.IsNaN(_tabWidth) ? target : _tabWidth;
            double height = 0;
            foreach (UIElement child in InternalChildren)
            {
                child.Measure(new Size(width, availableSize.Height));
                height = Math.Max(height, child.DesiredSize.Height);
            }

            return new Size(width * count, height);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            double width = double.IsNaN(_tabWidth) ? MaxTabWidth : _tabWidth;
            bool slide = _childrenChanged && AnimationsEnabled;
            _childrenChanged = false;

            double x = 0;
            foreach (UIElement child in InternalChildren)
            {
                child.Arrange(new Rect(x, 0, width, finalSize.Height));

                // A tab whose slot moved because a tab opened or closed slides from where it was
                if (slide && _lastX.TryGetValue(child, out double oldX) && Math.Abs(oldX - x) > 0.5)
                {
                    if (child.RenderTransform is not TranslateTransform shift || shift.IsFrozen)
                    {
                        shift = new TranslateTransform();
                        child.RenderTransform = shift;
                    }

                    shift.BeginAnimation(TranslateTransform.XProperty,
                        new DoubleAnimation(oldX - x, 0.0, SlideDuration) { EasingFunction = Ease });
                }

                _lastX[child] = x;
                x += width;
            }

            // Forget closed tabs
            if (_lastX.Count > InternalChildren.Count)
            {
                var gone = new List<UIElement>();
                foreach (UIElement key in _lastX.Keys)
                {
                    if (!InternalChildren.Contains(key)) gone.Add(key);
                }
                foreach (UIElement key in gone) _lastX.Remove(key);
            }

            return finalSize;
        }
    }
}
