using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace HomeNet.Views
{
    // Drag a tab left or right in the tab strip to reorder it. The tab swaps places with its neighbour as the
    // mouse crosses into the neighbour's slot, and TabStripPanel slides the neighbour across.
    //
    // Only the neighbours are taken out of browserTabControl.Items and put back; the dragged tab (the selected
    // one) never leaves the collection, so the selection, the page on screen, its scroll position, its scripts
    // and tab hibernation are untouched while dragging.
    public partial class MainWindow
    {
        private TabItem _dragTab;
        private Point _dragStart;
        private bool _tabDragging;

        private void TabStrip_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            _dragTab = null;
            _tabDragging = false;

            if (e.OriginalSource is not DependencyObject source) return;

            // The close (x) and new tab (+) buttons keep their clicks
            if (FindAncestor<ButtonBase>(source) != null) return;

            TabItem tab = FindAncestor<TabItem>(source);
            if (tab == null || !browserTabControl.Items.Contains(tab)) return;

            // The press itself still selects the tab as before; a drag only starts once the mouse moves
            _dragTab = tab;
            _dragStart = e.GetPosition(browserTabControl);
        }

        private void TabStrip_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (_dragTab == null) return;

            if (e.LeftButton != MouseButtonState.Pressed)
            {
                EndTabDrag();
                return;
            }

            if (!_tabDragging)
            {
                Point position = e.GetPosition(browserTabControl);
                if (Math.Abs(position.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance) return;

                _tabDragging = true;
                if (!ReferenceEquals(browserTabControl.SelectedItem, _dragTab))
                {
                    browserTabControl.SelectedItem = _dragTab;
                }

                // Keep getting moves when the mouse leaves the strip (or the window) mid-drag
                browserTabControl.CaptureMouse();
            }

            MoveDraggedTabToMouse(e);
            e.Handled = true;
        }

        private void TabStrip_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_tabDragging) e.Handled = true; // a drag is not a click
            EndTabDrag();
        }

        private void TabStrip_LostMouseCapture(object sender, MouseEventArgs e)
        {
            // Alt+Tab or another window taking the mouse ends the drag where the tab is now.
            // (Buttons inside the strip losing their own capture bubble up here too; those don't count.)
            if (!ReferenceEquals(e.OriginalSource, browserTabControl)) return;
            _dragTab = null;
            _tabDragging = false;
        }

        private void EndTabDrag()
        {
            bool wasDragging = _tabDragging;
            _dragTab = null;
            _tabDragging = false;

            if (wasDragging && browserTabControl.IsMouseCaptured)
            {
                browserTabControl.ReleaseMouseCapture();
            }
        }

        // Every tab has the same width (TabStripPanel), so the slot under the mouse is x / width
        private void MoveDraggedTabToMouse(MouseEventArgs e)
        {
            TabStripPanel panel = GetVisualChild<TabStripPanel>(browserTabControl);
            ItemCollection items = browserTabControl.Items;
            double width = _dragTab.ActualWidth;
            if (panel == null || width <= 0 || items.Count < 2) return;

            double x = e.GetPosition(panel).X;
            int target = (int)Math.Floor(x / width);
            target = Math.Max(0, Math.Min(items.Count - 1, target));

            int current = items.IndexOf(_dragTab);
            if (current < 0) return;

            while (current != target)
            {
                int step = target > current ? 1 : -1;
                int neighbourIndex = current + step;
                object neighbour = items[neighbourIndex];

                // The neighbour (never the selected tab) moves to the dragged tab's old slot
                items.RemoveAt(neighbourIndex);
                items.Insert(current, neighbour);
                current = neighbourIndex;
            }
        }

        // Walks up the visual tree, and the logical tree for text elements (Run) that have no visual parent
        private static T FindAncestor<T>(DependencyObject node) where T : DependencyObject
        {
            while (node != null)
            {
                if (node is T match) return match;

                node = node is Visual || node is System.Windows.Media.Media3D.Visual3D
                    ? VisualTreeHelper.GetParent(node)
                    : LogicalTreeHelper.GetParent(node);
            }
            return null;
        }
    }
}
