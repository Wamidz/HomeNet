using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace HomeNet.Networking
{
    // Opens files and folders from the user's own disk (dropped on the window, or typed/pasted into the omnibox).
    // Returns the same HomeNetResponse as a web load, so the tab renders it through the normal pipeline:
    // HTML is rendered, images and text are shown, folders get a listing, and anything else (PDF, Word, ZIP, ...)
    // gets an info page with "Open with default app" and "Show in File Explorer" links.
    public static class LocalFileLoader
    {
        // Internal link targets used by the info page. MainWindow only honours them on pages opened from disk.
        public const string OpenActionPrefix = "homenet-open:";
        public const string RevealActionPrefix = "homenet-reveal:";

        private const long MaxTextBytes = 25 * 1024 * 1024;
        private const int MaxListingEntries = 2000;

        private static readonly HashSet<string> HtmlExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".html", ".htm", ".xhtml", ".shtml"
        };

        private static readonly Dictionary<string, string> ImageExtensions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { ".png", "image/png" }, { ".jpg", "image/jpeg" }, { ".jpeg", "image/jpeg" }, { ".gif", "image/gif" },
            { ".bmp", "image/bmp" }, { ".ico", "image/x-icon" }, { ".tif", "image/tiff" }, { ".tiff", "image/tiff" },
            { ".webp", "image/webp" }
        };

        // Shown as text even though they would fail the binary sniff for some encodings
        private static readonly HashSet<string> TextExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".txt", ".md", ".json", ".xml", ".csv", ".log", ".css", ".js", ".ts", ".cs", ".xaml", ".csproj", ".slnx", ".sln",
            ".ps1", ".py", ".ini", ".cfg", ".config", ".yml", ".yaml", ".sql", ".svg", ".bat", ".cmd", ".sh"
        };

        // Launching these runs code, so MainWindow warns before opening them
        private static readonly HashSet<string> ExecutableExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".exe", ".msi", ".bat", ".cmd", ".com", ".scr", ".ps1", ".vbs", ".js", ".jse", ".wsf", ".hta", ".lnk", ".reg", ".cpl", ".appx", ".msix"
        };

        public static bool IsFileUrl(string url)
        {
            return url != null && url.StartsWith("file:", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsExecutable(string path) => ExecutableExtensions.Contains(Path.GetExtension(path));

        // Accepts "C:\folder\file.pdf", "\"C:\folder\file.pdf\"" (Explorer's "Copy as path"), "\\server\share\x"
        // and "file:///C:/folder/file.pdf". Returns the file:// address to load.
        public static bool TryGetFileUrl(string input, out string fileUrl)
        {
            fileUrl = null;
            if (string.IsNullOrWhiteSpace(input)) return false;

            string text = input.Trim().Trim('"').Trim();

            if (IsFileUrl(text))
            {
                if (!Uri.TryCreate(text, UriKind.Absolute, out Uri uri) || !uri.IsFile) return false;
                fileUrl = uri.AbsoluteUri;
                return true;
            }

            if (!Path.IsPathFullyQualified(text)) return false;

            try
            {
                fileUrl = new Uri(Path.GetFullPath(text)).AbsoluteUri;
                return true;
            }
            catch (Exception ex) when (ex is UriFormatException || ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
            {
                return false;
            }
        }

        public static string ToFileUrl(string path) => new Uri(Path.GetFullPath(path)).AbsoluteUri;

        public static string ToLocalPath(string fileUrl) => new Uri(fileUrl).LocalPath;

        public static async Task<HomeNetResponse> LoadAsync(string fileUrl, CancellationToken cancellationToken = default)
        {
            string path = ToLocalPath(fileUrl);

            if (Directory.Exists(path))
            {
                return Page(fileUrl, BuildDirectoryListing(path));
            }

            var info = new FileInfo(path);
            if (!info.Exists)
            {
                throw new FileNotFoundException($"There is no file at {path}.", path);
            }

            string extension = info.Extension;

            if (ImageExtensions.TryGetValue(extension, out string imageType))
            {
                return new HomeNetResponse
                {
                    Url = fileUrl,
                    StatusCode = 200,
                    StatusLine = "200 OK",
                    Headers = new Dictionary<string, string>(),
                    MediaType = imageType,
                    Kind = ResponseKind.Image,
                    ContentLength = info.Length
                };
            }

            bool isHtml = HtmlExtensions.Contains(extension);
            bool isText = !isHtml && (TextExtensions.Contains(extension) || await LooksLikeTextAsync(path, cancellationToken));

            if ((isHtml || isText) && info.Length <= MaxTextBytes)
            {
                byte[] bytes = await File.ReadAllBytesAsync(path, cancellationToken);
                return new HomeNetResponse
                {
                    Url = fileUrl,
                    StatusCode = 200,
                    StatusLine = "200 OK",
                    Headers = new Dictionary<string, string>(),
                    MediaType = isHtml ? "text/html" : "text/plain",
                    Kind = isHtml ? ResponseKind.Html : ResponseKind.Text,
                    Text = HomeNetEngine.DecodeText(bytes),
                    ContentLength = info.Length
                };
            }

            return Page(fileUrl, BuildFileInfoPage(info, fileUrl, isHtml || isText));
        }

        // No NUL bytes in the first 8 KB is how browsers and git tell text from binary
        private static async Task<bool> LooksLikeTextAsync(string path, CancellationToken cancellationToken)
        {
            try
            {
                byte[] head = new byte[8192];
                int read;
                await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, useAsync: true))
                {
                    read = await stream.ReadAsync(head.AsMemory(0, head.Length), cancellationToken);
                }

                if (read == 0) return true;
                // UTF-16 files have NULs but a byte order mark
                if (read >= 2 && ((head[0] == 0xFF && head[1] == 0xFE) || (head[0] == 0xFE && head[1] == 0xFF))) return true;
                return Array.IndexOf(head, (byte)0, 0, read) < 0;
            }
            catch (IOException)
            {
                return false;
            }
        }

        private static HomeNetResponse Page(string fileUrl, string html)
        {
            return new HomeNetResponse
            {
                Url = fileUrl,
                StatusCode = 200,
                StatusLine = "200 OK",
                Headers = new Dictionary<string, string>(),
                MediaType = "text/html",
                Kind = ResponseKind.Html,
                Text = html
            };
        }

        private static string BuildFileInfoPage(FileInfo info, string fileUrl, bool tooLargeText)
        {
            string name = Encode(info.Name);
            string kind = info.Extension.Length > 0 ? Encode(info.Extension.TrimStart('.').ToUpperInvariant()) + " files" : "this kind of file";
            string reason = tooLargeText
                ? $"This file is larger than {MaxTextBytes / (1024 * 1024)} MB, too large to show here."
                : $"HomeNet can't show {kind} yet.";

            var html = new StringBuilder();
            html.Append("<!DOCTYPE html><html><head><title>").Append(name).Append("</title></head><body style=\"font-family:Segoe UI, sans-serif\">");
            html.Append("<h1>").Append(name).Append("</h1>");
            html.Append("<p>").Append(reason).Append(" You can open it in the app Windows uses for it.</p>");
            html.Append("<p><a href=\"").Append(Encode(OpenActionPrefix + fileUrl)).Append("\">Open with default app</a>");
            html.Append(" &nbsp;·&nbsp; <a href=\"").Append(Encode(RevealActionPrefix + fileUrl)).Append("\">Show in File Explorer</a></p>");
            html.Append("<table>");
            AppendRow(html, "Size", FormatSize(info.Length));
            AppendRow(html, "Modified", info.LastWriteTime.ToString("g"));
            AppendRow(html, "Location", info.DirectoryName ?? string.Empty);
            html.Append("</table></body></html>");
            return html.ToString();
        }

        private static string BuildDirectoryListing(string path)
        {
            var directory = new DirectoryInfo(path);
            var html = new StringBuilder();
            html.Append("<!DOCTYPE html><html><head><title>").Append(Encode(directory.Name)).Append("</title></head><body style=\"font-family:Segoe UI, sans-serif\">");
            html.Append("<h1>Index of ").Append(Encode(directory.FullName)).Append("</h1>");

            if (directory.Parent != null)
            {
                html.Append("<p><a href=\"").Append(Encode(ToFileUrl(directory.Parent.FullName))).Append("\">⬑ Parent folder</a></p>");
            }

            List<FileSystemInfo> entries;
            try
            {
                entries = directory.EnumerateFileSystemInfos()
                    .Where(entry => (entry.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0)
                    .OrderBy(entry => entry is FileInfo)
                    .ThenBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase)
                    .Take(MaxListingEntries + 1)
                    .ToList();
            }
            catch (UnauthorizedAccessException)
            {
                throw new UnauthorizedAccessException($"Windows didn't allow HomeNet to list {directory.FullName}.");
            }

            html.Append("<table>");
            foreach (FileSystemInfo entry in entries.Take(MaxListingEntries))
            {
                bool isFolder = entry is DirectoryInfo;
                string size = entry is FileInfo file ? FormatSize(file.Length) : string.Empty;
                html.Append("<tr><td><a href=\"").Append(Encode(ToFileUrl(entry.FullName))).Append("\">")
                    .Append(isFolder ? "📁 " : "📄 ").Append(Encode(entry.Name)).Append(isFolder ? "\\" : string.Empty)
                    .Append("</a></td><td style=\"padding-left:24px;text-align:right\">").Append(size)
                    .Append("</td><td style=\"padding-left:24px\">").Append(entry.LastWriteTime.ToString("g")).Append("</td></tr>");
            }
            html.Append("</table>");

            if (entries.Count == 0) html.Append("<p>This folder is empty.</p>");
            if (entries.Count > MaxListingEntries) html.Append($"<p>Only the first {MaxListingEntries} entries are shown.</p>");

            html.Append("</body></html>");
            return html.ToString();
        }

        private static void AppendRow(StringBuilder html, string label, string value)
        {
            html.Append("<tr><td style=\"padding-right:24px;color:gray\">").Append(Encode(label)).Append("</td><td>").Append(Encode(value)).Append("</td></tr>");
        }

        private static string FormatSize(long bytes)
        {
            if (bytes >= 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024 * 1024):0.0} GB";
            if (bytes >= 1024 * 1024) return $"{bytes / (1024.0 * 1024):0.0} MB";
            if (bytes >= 1024) return $"{bytes / 1024.0:0} KB";
            return $"{bytes} bytes";
        }

        private static string Encode(string text) => WebUtility.HtmlEncode(text ?? string.Empty);
    }
}
