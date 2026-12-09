using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace HomeNet.Views
{
    /// <summary>
    /// Zenmap-style radial map of the sidebar tree. The sidebar TreeViewItems stay the single source of truth;
    /// this control only draws them. Root in the centre, each depth on its own ring, and every branch gets an
    /// angular wedge proportional to how many leaf pages it holds.
    /// Mouse wheel zooms, drag pans, double-click the background re-fits, click a node to open it.
    /// </summary>
    public class SiteMapView : Border
    {
        private const double RingSpacing = 110;
        private const int MaxLabelLength = 22;

        private static readonly Brush CurrentBrush = Frozen(Color.FromRgb(0xE8, 0x59, 0x0C));
        private static readonly Brush PathBrush = Frozen(Color.FromRgb(0x1C, 0x7E, 0xD6));
        private static readonly Brush TabRootBrush = Frozen(Color.FromRgb(0x2F, 0x9E, 0x44));
        private static readonly Brush PageBrush = Frozen(Color.FromRgb(0x86, 0x8E, 0x96));
        private static readonly Brush EdgeBrush = Frozen(Color.FromRgb(0xC8, 0xCC, 0xD0));
        private static readonly Brush RingBrush = Frozen(Color.FromRgb(0xE6, 0xE8, 0xEB));
        private static readonly Brush LabelBrush = Frozen(Color.FromRgb(0x44, 0x44, 0x44));

        private readonly Canvas _canvas = new Canvas();
        private readonly ScaleTransform _scale = new ScaleTransform(1, 1);
        private readonly TranslateTransform _translate = new TranslateTransform();

        private Rect _contentBounds = Rect.Empty;
        private bool _userMovedView;
        private bool _isPanning;
        private Point _panStart;
        private Point _panOrigin;

        /// <summary>Raised when the user clicks a page node on the map.</summary>
        public event Action<TreeViewItem> NodeClicked;

        public SiteMapView()
        {
            Background = Frozen(Color.FromRgb(0xFA, 0xFA, 0xFA)); // Needed so the empty area receives mouse input
            ClipToBounds = true;
            Cursor = Cursors.SizeAll;

            var transforms = new TransformGroup();
            transforms.Children.Add(_scale);
            transforms.Children.Add(_translate);
            _canvas.RenderTransform = transforms;
            Child = _canvas;

            MouseWheel += OnMouseWheel;
            MouseLeftButtonDown += OnMouseLeftButtonDown;
            MouseMove += OnMouseMove;
            MouseLeftButtonUp += OnMouseLeftButtonUp;
            SizeChanged += (s, e) =>
            {
                if (!_userMovedView) FitToView();
            };
        }

        public void Render(TreeViewItem root, TreeViewItem currentNode)
        {
            _canvas.Children.Clear();
            _contentBounds = Rect.Empty;
            if (root == null) return;

            // Nodes from the current page up to the root are highlighted
            var path = new HashSet<TreeViewItem>();
            for (var n = currentNode; n != null; n = n.Parent as TreeViewItem)
            {
                path.Add(n);
            }

            var leafCounts = new Dictionary<TreeViewItem, int>();
            CountLeaves(root, leafCounts);

            var positions = new Dictionary<TreeViewItem, Point>();
            var depths = new Dictionary<TreeViewItem, int>();
            var angles = new Dictionary<TreeViewItem, double>();
            positions[root] = new Point(0, 0);
            depths[root] = 0;
            angles[root] = 0;
            LayoutChildren(root, 0, 2 * Math.PI, 1, leafCounts, positions, depths, angles);

            int maxDepth = depths.Values.DefaultIfEmpty(0).Max();

            // 1. Faint concentric rings
            for (int d = 1; d <= maxDepth; d++)
            {
                double r = d * RingSpacing;
                var ring = new Ellipse
                {
                    Width = r * 2,
                    Height = r * 2,
                    Stroke = RingBrush,
                    StrokeThickness = 1,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(ring, -r);
                Canvas.SetTop(ring, -r);
                _canvas.Children.Add(ring);
            }

            // 2. Edges (drawn before nodes so nodes sit on top)
            foreach (var pair in positions)
            {
                if (pair.Key.Parent is TreeViewItem parent && positions.TryGetValue(parent, out var parentPos))
                {
                    bool onPath = path.Contains(pair.Key);
                    _canvas.Children.Add(new Line
                    {
                        X1 = parentPos.X,
                        Y1 = parentPos.Y,
                        X2 = pair.Value.X,
                        Y2 = pair.Value.Y,
                        Stroke = onPath ? PathBrush : EdgeBrush,
                        StrokeThickness = onPath ? 2.5 : 1.2,
                        IsHitTestVisible = false
                    });
                }
            }

            // 3. Nodes and labels
            foreach (var pair in positions)
            {
                DrawNode(pair.Key, pair.Value, depths[pair.Key], angles[pair.Key], pair.Key == currentNode, path.Contains(pair.Key));
            }

            double extent = Math.Max(1, maxDepth) * RingSpacing + 90; // Leave room for labels on the outer ring
            _contentBounds = new Rect(-extent, -extent, extent * 2, extent * 2);

            if (!_userMovedView)
            {
                FitToView();
            }
        }

        private static int CountLeaves(TreeViewItem node, Dictionary<TreeViewItem, int> leafCounts)
        {
            var children = node.Items.OfType<TreeViewItem>().ToList();
            int count = children.Count == 0 ? 1 : children.Sum(c => CountLeaves(c, leafCounts));
            leafCounts[node] = count;
            return count;
        }

        private static void LayoutChildren(TreeViewItem node, double startAngle, double endAngle, int depth,
            Dictionary<TreeViewItem, int> leafCounts, Dictionary<TreeViewItem, Point> positions,
            Dictionary<TreeViewItem, int> depths, Dictionary<TreeViewItem, double> angles)
        {
            var children = node.Items.OfType<TreeViewItem>().ToList();
            if (children.Count == 0) return;

            double totalLeaves = children.Sum(c => leafCounts[c]);
            double angle = startAngle;
            double radius = depth * RingSpacing;

            foreach (var child in children)
            {
                double span = (endAngle - startAngle) * leafCounts[child] / totalLeaves;
                double mid = angle + span / 2;

                positions[child] = new Point(Math.Cos(mid) * radius, Math.Sin(mid) * radius);
                depths[child] = depth;
                angles[child] = mid;

                LayoutChildren(child, angle, angle + span, depth + 1, leafCounts, positions, depths, angles);
                angle += span;
            }
        }

        private void DrawNode(TreeViewItem node, Point pos, int depth, double angle, bool isCurrent, bool isOnPath)
        {
            var context = node.Tag as PageNodeContext;
            string fullTitle = context?.Title ?? node.Header?.ToString() ?? string.Empty;
            string tooltip = context != null && !string.IsNullOrEmpty(context.Url) && context.Url != "HomeMenu"
                ? fullTitle + "\n" + context.Url
                : fullTitle;

            double size = depth == 0 ? 16 : depth == 1 ? 12 : 9;
            if (isCurrent) size += 4;

            Brush fill = isCurrent ? CurrentBrush
                : isOnPath ? PathBrush
                : depth == 1 ? TabRootBrush
                : PageBrush;

            var dot = new Ellipse
            {
                Width = size,
                Height = size,
                Fill = fill,
                Stroke = Brushes.White,
                StrokeThickness = 1.5,
                ToolTip = tooltip
            };
            Canvas.SetLeft(dot, pos.X - size / 2);
            Canvas.SetTop(dot, pos.Y - size / 2);

            string labelText = fullTitle.Length > MaxLabelLength ? fullTitle.Substring(0, MaxLabelLength - 1) + "…" : fullTitle;
            var label = new TextBlock
            {
                Text = labelText,
                FontSize = 10,
                Foreground = isOnPath ? Brushes.Black : LabelBrush,
                FontWeight = isCurrent ? FontWeights.Bold : FontWeights.Normal,
                ToolTip = tooltip
            };
            label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double labelWidth = label.DesiredSize.Width;
            double labelHeight = label.DesiredSize.Height;

            if (depth == 0)
            {
                // Centre label below the root
                Canvas.SetLeft(label, pos.X - labelWidth / 2);
                Canvas.SetTop(label, pos.Y + size / 2 + 2);
            }
            else if (Math.Cos(angle) >= 0)
            {
                // Right half of the circle: label to the right of the node
                Canvas.SetLeft(label, pos.X + size / 2 + 3);
                Canvas.SetTop(label, pos.Y - labelHeight / 2);
            }
            else
            {
                // Left half: label to the left so it points away from the centre
                Canvas.SetLeft(label, pos.X - size / 2 - 3 - labelWidth);
                Canvas.SetTop(label, pos.Y - labelHeight / 2);
            }

            if (context != null)
            {
                dot.Cursor = Cursors.Hand;
                label.Cursor = Cursors.Hand;
                MouseButtonEventHandler click = (s, e) =>
                {
                    e.Handled = true; // Don't start a pan
                    NodeClicked?.Invoke(node);
                };
                dot.MouseLeftButtonDown += click;
                label.MouseLeftButtonDown += click;
            }

            _canvas.Children.Add(dot);
            _canvas.Children.Add(label);
        }

        /// <summary>Scales and centres the whole map inside the control.</summary>
        public void FitToView()
        {
            if (_contentBounds.IsEmpty || ActualWidth <= 0 || ActualHeight <= 0) return;

            double scale = Math.Min(ActualWidth / _contentBounds.Width, ActualHeight / _contentBounds.Height);
            scale = Math.Max(0.2, Math.Min(1.5, scale));

            _scale.ScaleX = scale;
            _scale.ScaleY = scale;

            double centerX = _contentBounds.X + _contentBounds.Width / 2;
            double centerY = _contentBounds.Y + _contentBounds.Height / 2;
            _translate.X = ActualWidth / 2 - centerX * scale;
            _translate.Y = ActualHeight / 2 - centerY * scale;
        }

        private void OnMouseWheel(object sender, MouseWheelEventArgs e)
        {
            Point mouse = e.GetPosition(this);
            double oldScale = _scale.ScaleX;
            double newScale = e.Delta > 0 ? oldScale * 1.15 : oldScale / 1.15;
            newScale = Math.Max(0.1, Math.Min(4.0, newScale));

            // Keep the map point under the cursor fixed while zooming
            double worldX = (mouse.X - _translate.X) / oldScale;
            double worldY = (mouse.Y - _translate.Y) / oldScale;

            _scale.ScaleX = newScale;
            _scale.ScaleY = newScale;
            _translate.X = mouse.X - worldX * newScale;
            _translate.Y = mouse.Y - worldY * newScale;

            _userMovedView = true;
            e.Handled = true;
        }

        private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2)
            {
                _userMovedView = false;
                FitToView();
                e.Handled = true;
                return;
            }

            _isPanning = true;
            _panStart = e.GetPosition(this);
            _panOrigin = new Point(_translate.X, _translate.Y);
            CaptureMouse();
            e.Handled = true;
        }

        private void OnMouseMove(object sender, MouseEventArgs e)
        {
            if (!_isPanning) return;

            Point now = e.GetPosition(this);
            _translate.X = _panOrigin.X + (now.X - _panStart.X);
            _translate.Y = _panOrigin.Y + (now.Y - _panStart.Y);
            _userMovedView = true;
        }

        private void OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_isPanning) return;
            _isPanning = false;
            ReleaseMouseCapture();
        }

        private static Brush Frozen(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }
    }
}
