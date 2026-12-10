using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;

namespace HomeNet.Scripting
{
    public enum ConsoleEntryKind
    {
        Log,
        Info,
        Warn,
        Error,
        Debug,
        Input,   // code typed into the console
        Result,  // the value it produced
        System   // messages from HomeNet itself ("Navigated to ...")
    }

    public sealed class ConsoleEntry
    {
        public ConsoleEntryKind Kind { get; init; }
        public string Text { get; init; } = string.Empty;
        public string Source { get; init; } = string.Empty; // script file name, or empty
        public DateTime Time { get; init; } = DateTime.Now;

        public string Glyph => Kind switch
        {
            ConsoleEntryKind.Error => "\u2716",
            ConsoleEntryKind.Warn => "\u26A0",
            ConsoleEntryKind.Info => "\u2139",
            ConsoleEntryKind.Input => "\u203A",
            ConsoleEntryKind.Result => "\u2039",
            ConsoleEntryKind.System => "\u2014",
            _ => string.Empty
        };

        public override string ToString() => string.IsNullOrEmpty(Source) ? Text : $"{Text}    ({Source})";
    }

    // One tab's console. Script threads add entries from any thread; they are queued and handed to the UI in
    // batches (one dispatcher call per burst, not per console.log), so a script logging in a tight loop can't
    // flood the UI thread. Entries is only ever changed on the UI thread, so it can be bound directly.
    public sealed class ConsoleLog : INotifyPropertyChanged
    {
        public const int MaxEntries = 2000;

        private readonly object _lock = new object();
        private readonly List<ConsoleEntry> _pending = new List<ConsoleEntry>();
        private readonly Dispatcher _dispatcher;
        private bool _flushQueued;
        private bool _clearQueued;

        public ConsoleLog()
        {
            _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        }

        public ObservableCollection<ConsoleEntry> Entries { get; } = new ObservableCollection<ConsoleEntry>();

        public int ErrorCount { get; private set; }
        public int WarningCount { get; private set; }

        public event PropertyChangedEventHandler? PropertyChanged;

        // Thread-safe.
        public void Add(ConsoleEntryKind kind, string text, string source = "")
        {
            var entry = new ConsoleEntry { Kind = kind, Text = text ?? string.Empty, Source = source ?? string.Empty };
            lock (_lock)
            {
                // A runaway logger only ever keeps the newest MaxEntries waiting
                if (_pending.Count >= MaxEntries) _pending.RemoveAt(0);
                _pending.Add(entry);
                if (_flushQueued) return;
                _flushQueued = true;
            }
            _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(Flush));
        }

        // Thread-safe. Also drops entries that are still waiting to be shown.
        public void Clear()
        {
            lock (_lock)
            {
                _pending.Clear();
                _clearQueued = true;
                if (!_flushQueued)
                {
                    _flushQueued = true;
                    _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(Flush));
                }
            }
        }

        private void Flush()
        {
            List<ConsoleEntry> batch;
            bool clear;
            lock (_lock)
            {
                batch = new List<ConsoleEntry>(_pending);
                _pending.Clear();
                clear = _clearQueued;
                _clearQueued = false;
                _flushQueued = false;
            }

            if (clear)
            {
                Entries.Clear();
                ErrorCount = 0;
                WarningCount = 0;
            }

            int overflow = Entries.Count + batch.Count - MaxEntries;
            for (int i = 0; i < overflow && Entries.Count > 0; i++) Entries.RemoveAt(0);
            foreach (ConsoleEntry entry in batch)
            {
                Entries.Add(entry);
                if (entry.Kind == ConsoleEntryKind.Error) ErrorCount++;
                else if (entry.Kind == ConsoleEntryKind.Warn) WarningCount++;
            }

            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ErrorCount)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(WarningCount)));
        }
    }
}
