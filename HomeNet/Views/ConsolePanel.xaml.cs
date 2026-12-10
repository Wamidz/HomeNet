using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HomeNet.Scripting;

namespace HomeNet.Views
{
    // The sidebar's JavaScript console. MainWindow points it at the active tab's ConsoleLog with Attach() and
    // handles EvaluateRequested by sending the code to that tab's PageScriptHost.
    public partial class ConsolePanel : UserControl
    {
        private const int MaxHistory = 100;

        private readonly List<string> _history = new List<string>();
        private int _historyIndex;
        private string _draft = string.Empty;
        private ConsoleLog? _log;
        private bool _suppressToggle;

        public ConsolePanel()
        {
            InitializeComponent();
            _suppressToggle = true;
            scriptsEnabledBox.IsChecked = PageScriptHost.ScriptsEnabled;
            _suppressToggle = false;
        }

        // Code the user entered; MainWindow runs it in the active page.
        public event Action<string>? EvaluateRequested;

        public void Attach(ConsoleLog? log)
        {
            if (ReferenceEquals(_log, log)) return;
            if (_log != null)
            {
                _log.Entries.CollectionChanged -= Entries_CollectionChanged;
                _log.PropertyChanged -= Log_PropertyChanged;
            }

            _log = log;
            entryList.ItemsSource = log?.Entries;
            if (log != null)
            {
                log.Entries.CollectionChanged += Entries_CollectionChanged;
                log.PropertyChanged += Log_PropertyChanged;
            }
            UpdateCounts();
            ScrollToEnd();
        }

        public void FocusInput()
        {
            inputBox.Focus();
            Keyboard.Focus(inputBox);
        }

        private void Log_PropertyChanged(object? sender, PropertyChangedEventArgs e) => UpdateCounts();

        private void UpdateCounts()
        {
            if (_log == null || (_log.ErrorCount == 0 && _log.WarningCount == 0))
            {
                countsText.Text = string.Empty;
                return;
            }
            var parts = new List<string>();
            if (_log.ErrorCount > 0) parts.Add(_log.ErrorCount == 1 ? "1 error" : $"{_log.ErrorCount} errors");
            if (_log.WarningCount > 0) parts.Add(_log.WarningCount == 1 ? "1 warning" : $"{_log.WarningCount} warnings");
            countsText.Text = string.Join(", ", parts);
        }

        // New entries keep the view pinned to the bottom, unless the user scrolled up to read something
        private bool _wasAtEnd = true;

        private void Entries_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.Action == NotifyCollectionChangedAction.Add && _wasAtEnd) ScrollToEnd();
        }

        private void ScrollToEnd()
        {
            if (entryList.Items.Count == 0) return;
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
            {
                ScrollViewer? scroller = FindScrollViewer(entryList);
                if (scroller != null) scroller.ScrollToEnd();
                else if (entryList.Items.Count > 0) entryList.ScrollIntoView(entryList.Items[entryList.Items.Count - 1]);
            }));
        }

        protected override void OnInitialized(EventArgs e)
        {
            base.OnInitialized(e);
            entryList.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((s, args) =>
            {
                if (args.Source is ScrollViewer scroller)
                {
                    _wasAtEnd = scroller.VerticalOffset >= scroller.ScrollableHeight - 4;
                }
            }));
        }

        private static ScrollViewer? FindScrollViewer(DependencyObject root)
        {
            if (root is ScrollViewer viewer) return viewer;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                ScrollViewer? found = FindScrollViewer(VisualTreeHelper.GetChild(root, i));
                if (found != null) return found;
            }
            return null;
        }

        private void ClearButton_Click(object sender, RoutedEventArgs e) => _log?.Clear();

        private void ScriptsEnabledBox_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressToggle) return;
            PageScriptHost.ScriptsEnabled = scriptsEnabledBox.IsChecked == true;
            _log?.Add(ConsoleEntryKind.System, PageScriptHost.ScriptsEnabled
                ? "JavaScript turned on. Reload the page to run its scripts."
                : "JavaScript turned off for pages loaded from now on.");
        }

        private void InputBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;

            if (e.Key == Key.Enter && shift)
            {
                int caret = inputBox.CaretIndex;
                inputBox.Text = inputBox.Text.Insert(caret, Environment.NewLine);
                inputBox.CaretIndex = caret + Environment.NewLine.Length;
                e.Handled = true;
            }
            else if (e.Key == Key.Enter)
            {
                string code = inputBox.Text;
                e.Handled = true;
                if (string.IsNullOrWhiteSpace(code)) return;
                if (_history.Count == 0 || _history[^1] != code)
                {
                    _history.Add(code);
                    if (_history.Count > MaxHistory) _history.RemoveAt(0);
                }
                _historyIndex = _history.Count;
                _draft = string.Empty;
                inputBox.Clear();
                _wasAtEnd = true;
                EvaluateRequested?.Invoke(code);
            }
            else if (e.Key == Key.Up && !inputBox.Text.Contains('\n') && _history.Count > 0 && _historyIndex > 0)
            {
                if (_historyIndex == _history.Count) _draft = inputBox.Text;
                _historyIndex--;
                inputBox.Text = _history[_historyIndex];
                inputBox.CaretIndex = inputBox.Text.Length;
                e.Handled = true;
            }
            else if (e.Key == Key.Down && !inputBox.Text.Contains('\n') && _historyIndex < _history.Count)
            {
                _historyIndex++;
                inputBox.Text = _historyIndex == _history.Count ? _draft : _history[_historyIndex];
                inputBox.CaretIndex = inputBox.Text.Length;
                e.Handled = true;
            }
            else if (e.Key == Key.L && ctrl)
            {
                _log?.Clear();
                e.Handled = true;
            }
        }

        // The whole console as plain text with times and kinds, ready to paste into a bug report or chat
        private void CopyAllButton_Click(object sender, RoutedEventArgs e)
        {
            if (_log == null || _log.Entries.Count == 0) return;
            string text = string.Join(Environment.NewLine, _log.Entries.Select(entry =>
            {
                string kind = entry.Kind is ConsoleEntryKind.Log or ConsoleEntryKind.Result ? "" : "[" + entry.Kind.ToString().ToLowerInvariant() + "] ";
                return $"{entry.Time:HH:mm:ss.fff} {kind}{entry}";
            }));
            CopyText(text);
        }

        private static void CopyText(string text)
        {
            try
            {
                Clipboard.SetText(text);
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                // Another program holds the clipboard; nothing useful to do
            }
        }

        // Ctrl+C copies the selected entries as plain text, Ctrl+A selects them all
        private void EntryList_KeyDown(object sender, KeyEventArgs e)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
            if (e.Key == Key.C && entryList.SelectedItems.Count > 0)
            {
                IEnumerable<ConsoleEntry> selected = entryList.SelectedItems.Cast<ConsoleEntry>()
                    .OrderBy(entry => entryList.Items.IndexOf(entry));
                try
                {
                    Clipboard.SetText(string.Join(Environment.NewLine, selected.Select(entry => entry.ToString())));
                }
                catch (System.Runtime.InteropServices.ExternalException)
                {
                    // Another program holds the clipboard; nothing useful to do
                }
                e.Handled = true;
            }
            else if (e.Key == Key.A)
            {
                entryList.SelectAll();
                e.Handled = true;
            }
        }
    }
}
