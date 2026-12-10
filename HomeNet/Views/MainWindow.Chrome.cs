using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace HomeNet.Views
{
    // Browser chrome helpers that need code: picking the colour palette and the sidebar slide animation.
    // Kept in its own partial file so MainWindow.xaml.cs only calls into it.
    public partial class MainWindow
    {
        private const double SidebarSlideMs = 180;

        private const int WM_SETTINGCHANGE = 0x001A;
        private const int WM_DISPLAYCHANGE = 0x007E;
        private const int WM_DPICHANGED = 0x02E0;
        private const int WM_EXITSIZEMOVE = 0x0232;

        private ChromePalette? _chromePalette;
        private bool _chromeThemeCheckQueued;

        // Picks the palette before the first frame, then keeps following Windows: app mode (light/dark),
        // HDR switched on or off, and the window moving to another monitor.
        private void Window_SourceInitialized(object? sender, EventArgs e)
        {
            ApplyChromeTheme();

            if (PresentationSource.FromVisual(this) is HwndSource source)
            {
                source.AddHook(ChromeThemeHook);
            }

            // Cheap safety net for changes that send no message to this window
            Activated += (s, args) => QueueChromeThemeCheck();

            StateChanged += (s, args) =>
            {
                UpdateMaximizedInset();
                UpdateScriptTabs();
            };
            UpdateMaximizedInset();
        }

        // A maximized window spills past the screen edge by the resize frame. With WindowChrome that overhang is
        // client area, so pad it out; otherwise the tab strip and window buttons get cut off at the top and right.
        private void UpdateMaximizedInset()
        {
            BorderThickness = WindowState == WindowState.Maximized
                ? SystemParameters.WindowResizeBorderThickness
                : new Thickness(0);
        }

        private IntPtr ChromeThemeHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_SETTINGCHANGE || msg == WM_DISPLAYCHANGE || msg == WM_DPICHANGED || msg == WM_EXITSIZEMOVE)
            {
                QueueChromeThemeCheck();
            }

            return IntPtr.Zero;
        }

        // Windows often sends several of these at once; check once after they settle
        private void QueueChromeThemeCheck()
        {
            if (_chromeThemeCheckQueued) return;
            _chromeThemeCheckQueued = true;

            Dispatcher.BeginInvoke(new Action(() =>
            {
                _chromeThemeCheckQueued = false;
                ApplyChromeTheme();
            }), System.Windows.Threading.DispatcherPriority.Background);
        }

        // Swaps the palette dictionary in Window.Resources when the right one changed. Every chrome colour is a
        // DynamicResource, so the whole chrome restyles in place.
        private void ApplyChromeTheme()
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            ChromePalette palette = ChromeTheme.Pick(hwnd);
            if (_chromePalette == palette) return;
            _chromePalette = palette;

            var dictionaries = Resources.MergedDictionaries;
            var replacement = new ResourceDictionary { Source = new Uri(ChromeTheme.SourceFor(palette), UriKind.Relative) };

            for (int i = 0; i < dictionaries.Count; i++)
            {
                if (ChromeTheme.IsPaletteSource(dictionaries[i].Source))
                {
                    dictionaries[i] = replacement;
                    return;
                }
            }

            dictionaries.Insert(0, replacement);
        }

        private EventHandler? _sidebarSlideHandler;
        private Action? _sidebarSlideDone;
        private double _sidebarSlideTarget;
        private double _sidebarSlideLastSet;

        // Slides SidebarColumn from its current width to toWidth (ease-out), then runs onDone.
        // GridLength can't be animated by WPF directly, so this steps the width once per rendered frame.
        // If something else changes the width mid-slide (site map toggle, splitter drag), the slide stops and keeps that width.
        private void AnimateSidebarColumn(double toWidth, Action? onDone = null)
        {
            FinishSidebarSlide();

            double from = SidebarColumn.Width.Value;
            if (!SystemParameters.ClientAreaAnimation || Math.Abs(from - toWidth) < 1)
            {
                SidebarColumn.Width = new GridLength(toWidth);
                onDone?.Invoke();
                return;
            }

            var clock = Stopwatch.StartNew();
            _sidebarSlideTarget = toWidth;
            _sidebarSlideDone = onDone;
            _sidebarSlideLastSet = from;

            _sidebarSlideHandler = (s, e) =>
            {
                if (Math.Abs(SidebarColumn.Width.Value - _sidebarSlideLastSet) > 0.5)
                {
                    FinishSidebarSlide();
                    return;
                }

                double t = Math.Min(1.0, clock.Elapsed.TotalMilliseconds / SidebarSlideMs);
                double eased = 1 - Math.Pow(1 - t, 3);
                double width = from + (toWidth - from) * eased;

                SidebarColumn.Width = new GridLength(width);
                _sidebarSlideLastSet = width;

                if (t >= 1.0)
                {
                    FinishSidebarSlide();
                }
            };

            CompositionTarget.Rendering += _sidebarSlideHandler;
        }

        // Jumps a running slide to its end, so code that reads SidebarColumn.Width afterwards sees the final width
        private void FinishSidebarSlide()
        {
            if (_sidebarSlideHandler == null) return;

            CompositionTarget.Rendering -= _sidebarSlideHandler;
            _sidebarSlideHandler = null;

            // Leave the width alone if someone else set it during the slide
            if (Math.Abs(SidebarColumn.Width.Value - _sidebarSlideLastSet) <= 0.5)
            {
                SidebarColumn.Width = new GridLength(_sidebarSlideTarget);
            }

            Action? done = _sidebarSlideDone;
            _sidebarSlideDone = null;
            done?.Invoke();
        }
    }
}
