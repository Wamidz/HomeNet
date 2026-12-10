using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace HomeNet.Scripting.Web
{
    // What changed in a StorageArea, for the storage event other documents of the same origin receive.
    // Key is null when the whole area was cleared.
    public sealed class StorageChange
    {
        public string? Key { get; init; }
        public string? OldValue { get; init; }
        public string? NewValue { get; init; }
        public string Url { get; init; } = string.Empty;   // the document that made the change
        public object? Source { get; init; }               // who made it, so it doesn't get its own event
    }

    public enum StorageWriteResult
    {
        Done,
        Unchanged,
        QuotaExceeded
    }

    // One origin's localStorage or one tab's sessionStorage for an origin: string keys and values in the order they
    // were added. Thread-safe, because every tab's script thread on the same site shares the localStorage area.
    public sealed class StorageArea
    {
        // Browsers allow about 5 million characters (keys plus values) per origin
        public const int QuotaChars = 5 * 1024 * 1024;

        private readonly object _lock = new object();
        private readonly Dictionary<string, string> _items = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly List<string> _order = new List<string>();
        private long _usedChars;

        public StorageArea(string origin)
        {
            Origin = origin;
        }

        public string Origin { get; }

        // Raised on the thread that made the change, outside the lock
        public event Action<StorageChange>? Changed;

        public int Count
        {
            get { lock (_lock) return _order.Count; }
        }

        public string? Key(int index)
        {
            lock (_lock) return index >= 0 && index < _order.Count ? _order[index] : null;
        }

        public string? GetItem(string key)
        {
            lock (_lock) return _items.TryGetValue(key, out string? value) ? value : null;
        }

        public bool Contains(string key)
        {
            lock (_lock) return _items.ContainsKey(key);
        }

        public List<string> Keys()
        {
            lock (_lock) return new List<string>(_order);
        }

        public List<KeyValuePair<string, string>> Items()
        {
            lock (_lock) return _order.Select(k => new KeyValuePair<string, string>(k, _items[k])).ToList();
        }

        public StorageWriteResult SetItem(string key, string value, string url = "", object? source = null)
        {
            string? old;
            lock (_lock)
            {
                bool exists = _items.TryGetValue(key, out old);
                if (exists && old == value) return StorageWriteResult.Unchanged;
                long used = _usedChars - (exists ? key.Length + old!.Length : 0) + key.Length + value.Length;
                if (used > QuotaChars) return StorageWriteResult.QuotaExceeded;
                _usedChars = used;
                if (!exists) _order.Add(key);
                _items[key] = value;
            }
            Changed?.Invoke(new StorageChange { Key = key, OldValue = old, NewValue = value, Url = url, Source = source });
            return StorageWriteResult.Done;
        }

        public bool RemoveItem(string key, string url = "", object? source = null)
        {
            string? old;
            lock (_lock)
            {
                if (!_items.TryGetValue(key, out old)) return false;
                _items.Remove(key);
                _order.Remove(key);
                _usedChars -= key.Length + old.Length;
            }
            Changed?.Invoke(new StorageChange { Key = key, OldValue = old, Url = url, Source = source });
            return true;
        }

        public bool Clear(string url = "", object? source = null)
        {
            lock (_lock)
            {
                if (_order.Count == 0) return false;
                _items.Clear();
                _order.Clear();
                _usedChars = 0;
            }
            Changed?.Invoke(new StorageChange { Url = url, Source = source });
            return true;
        }

        // Fills a new area from disk without raising Changed
        internal void Load(IEnumerable<KeyValuePair<string, string>> items)
        {
            lock (_lock)
            {
                foreach (var item in items)
                {
                    if (item.Key == null || item.Value == null || _items.ContainsKey(item.Key)) continue;
                    if (_usedChars + item.Key.Length + item.Value.Length > QuotaChars) break;
                    _items[item.Key] = item.Value;
                    _order.Add(item.Key);
                    _usedChars += item.Key.Length + item.Value.Length;
                }
            }
        }

        // "https://example.com", "http://localhost:8096"; every page opened from disk shares "file://"
        public static string OriginOf(Uri uri)
        {
            if (uri.IsFile) return "file://";
            return uri.IsDefaultPort
                ? uri.Scheme + "://" + uri.IdnHost
                : uri.Scheme + "://" + uri.IdnHost + ":" + uri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    // localStorage: one area per origin for the whole app, kept on disk under %LocalAppData%\HomeNet\Storage so
    // logins and settings survive a restart. Writes are batched (half a second after the last change) and flushed
    // when the app exits.
    public static class StorageStore
    {
        private static readonly object Lock = new object();
        private static readonly Dictionary<string, StorageArea> Areas = new Dictionary<string, StorageArea>(StringComparer.Ordinal);
        private static readonly HashSet<StorageArea> Dirty = new HashSet<StorageArea>();
        private static Timer? _saveTimer;
        private static string? _directory;

        static StorageStore()
        {
            AppDomain.CurrentDomain.ProcessExit += (s, e) => Flush();
        }

        // Where the files go (tests point it at a temporary folder, or set InMemoryOnly)
        public static string? Directory
        {
            get
            {
                lock (Lock)
                {
                    return _directory ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HomeNet", "Storage");
                }
            }
            set
            {
                lock (Lock) _directory = value;
            }
        }

        public static bool InMemoryOnly { get; set; }

        public static StorageArea Local(string origin)
        {
            lock (Lock)
            {
                if (Areas.TryGetValue(origin, out StorageArea? area)) return area;
                area = new StorageArea(origin);
                if (!InMemoryOnly) area.Load(ReadFile(origin));
                area.Changed += change => ScheduleSave(area);
                Areas[origin] = area;
                return area;
            }
        }

        // "Clear site data": empties every site's localStorage, open pages included (they get storage events),
        // and deletes the saved files of sites not opened since HomeNet started. Returns how many sites had data.
        public static int ClearAll()
        {
            List<StorageArea> open;
            lock (Lock) open = Areas.Values.ToList();
            int cleared = 0;
            foreach (StorageArea area in open)
            {
                if (area.Count > 0) cleared++;
                area.Clear();
            }
            Flush();
            if (InMemoryOnly) return cleared;
            try
            {
                string? directory = Directory;
                if (directory == null || !System.IO.Directory.Exists(directory)) return cleared;
                foreach (string file in System.IO.Directory.GetFiles(directory, "*.json"))
                {
                    File.Delete(file);
                    cleared++;
                }
                foreach (string file in System.IO.Directory.GetFiles(directory, "*.tmp")) File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine($"[HomeNet] Couldn't delete saved localStorage: {ex.Message}");
            }
            return cleared;
        }

        // Writes every changed area now
        public static void Flush()
        {
            List<StorageArea> dirty;
            lock (Lock)
            {
                dirty = Dirty.ToList();
                Dirty.Clear();
            }
            foreach (StorageArea area in dirty) WriteFile(area);
        }

        private static void ScheduleSave(StorageArea area)
        {
            if (InMemoryOnly) return;
            lock (Lock)
            {
                Dirty.Add(area);
                _saveTimer ??= new Timer(_ => Flush());
                _saveTimer.Change(500, Timeout.Infinite);
            }
        }

        private static string? FileFor(string origin)
        {
            string? directory = Directory;
            if (directory == null) return null;
            var name = new StringBuilder();
            foreach (char c in origin)
            {
                name.Append(char.IsAsciiLetterOrDigit(c) || c == '.' || c == '-' ? c : '_');
            }
            return Path.Combine(directory, name + ".json");
        }

        private static IEnumerable<KeyValuePair<string, string>> ReadFile(string origin)
        {
            try
            {
                string? path = FileFor(origin);
                if (path == null || !File.Exists(path)) return Array.Empty<KeyValuePair<string, string>>();
                using JsonDocument json = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
                if (!json.RootElement.TryGetProperty("items", out JsonElement items) || items.ValueKind != JsonValueKind.Array)
                {
                    return Array.Empty<KeyValuePair<string, string>>();
                }
                var result = new List<KeyValuePair<string, string>>();
                foreach (JsonElement pair in items.EnumerateArray())
                {
                    if (pair.ValueKind != JsonValueKind.Array || pair.GetArrayLength() != 2) continue;
                    string? key = pair[0].GetString();
                    string? value = pair[1].GetString();
                    if (key != null && value != null) result.Add(new KeyValuePair<string, string>(key, value));
                }
                return result;
            }
            catch (Exception ex) when (ex is IOException || ex is JsonException || ex is UnauthorizedAccessException || ex is InvalidOperationException)
            {
                System.Diagnostics.Debug.WriteLine($"[HomeNet] Couldn't read localStorage for {origin}: {ex.Message}");
                return Array.Empty<KeyValuePair<string, string>>();
            }
        }

        private static void WriteFile(StorageArea area)
        {
            try
            {
                string? path = FileFor(area.Origin);
                if (path == null) return;
                System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                List<KeyValuePair<string, string>> items = area.Items();
                if (items.Count == 0)
                {
                    if (File.Exists(path)) File.Delete(path);
                    return;
                }
                using var stream = new MemoryStream();
                using (var writer = new Utf8JsonWriter(stream))
                {
                    writer.WriteStartObject();
                    writer.WriteString("origin", area.Origin);
                    writer.WriteStartArray("items");
                    foreach (var item in items)
                    {
                        writer.WriteStartArray();
                        writer.WriteStringValue(item.Key);
                        writer.WriteStringValue(item.Value);
                        writer.WriteEndArray();
                    }
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }
                // Write next to the file, then swap, so a crash mid-write never leaves half a file
                string temp = path + ".tmp";
                File.WriteAllBytes(temp, stream.ToArray());
                File.Move(temp, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine($"[HomeNet] Couldn't save localStorage for {area.Origin}: {ex.Message}");
            }
        }
    }

    // sessionStorage: one set per tab, with an area per origin. Lives as long as the tab (not saved to disk).
    public sealed class SessionStorageSet
    {
        private readonly Dictionary<string, StorageArea> _areas = new Dictionary<string, StorageArea>(StringComparer.Ordinal);

        public StorageArea For(string origin)
        {
            lock (_areas)
            {
                if (!_areas.TryGetValue(origin, out StorageArea? area))
                {
                    area = new StorageArea(origin);
                    _areas[origin] = area;
                }
                return area;
            }
        }

        // Empties the tab's sessionStorage for every site
        public void ClearAll()
        {
            List<StorageArea> areas;
            lock (_areas) areas = _areas.Values.ToList();
            foreach (StorageArea area in areas) area.Clear();
        }
    }
}
