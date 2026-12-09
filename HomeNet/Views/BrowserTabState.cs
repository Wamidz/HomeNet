using System.Collections.Generic;
using System.ComponentModel;
using System.Windows.Controls;
using System.Windows.Documents;

namespace HomeNet.Views
{
    public class HistoryEntry
    {
        public string Url { get; set; }
        public string Method { get; set; } = "GET"; // "GET" or "POST"
        public Dictionary<string, string> PostData { get; set; } // Stores form data for POST history

        // The sidebar node this history entry was rendered into, so Back/Forward restore the right tree position
        public TreeViewItem Node { get; set; }
    }

    public class BrowserTabState : INotifyPropertyChanged
    {
        private string _title = "New Tab";
        public CancellationTokenSource Cts { get; set; } = new CancellationTokenSource();
        public string Title
        {
            get => _title;
            set
            {
                _title = value;
                OnPropertyChanged(nameof(Title));
            }
        }

        private string _currentUrl;
        public string CurrentUrl
        {
            get => _currentUrl;
            set
            {
                _currentUrl = value;
                OnPropertyChanged(nameof(CurrentUrl));
            }
        }

        // Renamed to 'Document' to match MainWindow.xaml.cs calls
        public FlowDocument Document { get; set; } = new FlowDocument();

        // Added history stack and index required by tab navigation
        public List<HistoryEntry> History { get; set; } = new List<HistoryEntry>();
        public int HistoryIndex { get; set; } = -1;

        // Sidebar tree: the tab's own root node, and the node of the page currently on screen.
        // Links clicked on the current page nest under CurrentNode.
        public TreeViewItem RootNode { get; set; }
        public TreeViewItem CurrentNode { get; set; }

        // The address being loaded right now (shown in the omnibox while loading); CurrentUrl stays the page on screen
        public string PendingUrl { get; set; }

        // True while the tab shows an error page instead of History[HistoryIndex]. Back then returns to that entry,
        // and Reload / "Try again" repeats the failed load through RetryLoad.
        public bool ShowingError { get; set; }
        public Func<Task> RetryLoad { get; set; }

        // PropertyChanged implementation
        public event PropertyChangedEventHandler PropertyChanged;
        protected void OnPropertyChanged(string name) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}