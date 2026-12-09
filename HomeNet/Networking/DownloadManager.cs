using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace HomeNet.Networking
{
    // Saves responses that aren't pages (ZIPs, PDFs, installers, ...) to the user's Downloads folder.
    // Streams straight to disk through SharedHttp, so it shares the page's cookies and never holds the file in memory.
    public static class DownloadManager
    {
        private const int MaxFileNameLength = 150;

        private static readonly string[] ReservedNames =
        {
            "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        public static string DownloadsFolder =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

        // Returns the full path of the saved file. progress gets 0..1 when the size is known, null when it isn't.
        public static async Task<string> DownloadAsync(Uri uri, IProgress<double?> progress = null, CancellationToken cancellationToken = default)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using HttpResponseMessage response = await SharedHttp.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();

            string folder = DownloadsFolder;
            Directory.CreateDirectory(folder);

            string fileName = PickFileName(response, uri);
            string target = MakeUnique(Path.Combine(folder, fileName));
            string partial = target + ".part";
            long? total = response.Content.Headers.ContentLength;

            try
            {
                await using (Stream source = await response.Content.ReadAsStreamAsync(cancellationToken))
                await using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    byte[] buffer = new byte[81920];
                    long written = 0;
                    int read;
                    while ((read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
                    {
                        await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                        written += read;
                        progress?.Report(total > 0 ? (double?)((double)written / total.Value) : null);
                    }
                }

                File.Move(partial, target);
            }
            catch
            {
                TryDelete(partial);
                throw;
            }

            MarkAsFromInternet(target, uri);
            return target;
        }

        // Windows "Mark of the Web": SmartScreen and Office then treat the file as downloaded, like other browsers do
        private static void MarkAsFromInternet(string path, Uri source)
        {
            try
            {
                File.WriteAllText(path + ":Zone.Identifier",
                    "[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=" + source.GetLeftPart(UriPartial.Path) + "\r\n");
            }
            catch (Exception ex)
            {
                // FAT32/exFAT drives and network shares have no alternate data streams
                System.Diagnostics.Debug.WriteLine($"[Download] Could not mark {path}: {ex.Message}");
            }
        }

        private static string PickFileName(HttpResponseMessage response, Uri uri)
        {
            var disposition = response.Content.Headers.ContentDisposition;
            string name = disposition?.FileNameStar ?? disposition?.FileName;
            name = name?.Trim().Trim('"');

            if (string.IsNullOrWhiteSpace(name))
            {
                // The address of the final response, after redirects (".../download?id=3" -> ".../setup.exe")
                Uri finalUri = response.RequestMessage?.RequestUri ?? uri;
                name = Uri.UnescapeDataString(finalUri.Segments.LastOrDefault() ?? string.Empty);
            }

            return Sanitize(name);
        }

        // Never trust a server-supplied name: strip folders, invalid characters and device names
        private static string Sanitize(string name)
        {
            name = Path.GetFileName((name ?? string.Empty).Replace('\\', '/').Split('/').Last());

            char[] invalid = Path.GetInvalidFileNameChars();
            name = new string(name.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray());
            name = name.Trim().Trim('.', ' ');

            if (name.Length == 0) name = "download";

            string stem = Path.GetFileNameWithoutExtension(name);
            if (ReservedNames.Contains(stem, StringComparer.OrdinalIgnoreCase)) name = "_" + name;

            if (name.Length > MaxFileNameLength)
            {
                string extension = Path.GetExtension(name);
                if (extension.Length > 20) extension = string.Empty;
                name = name.Substring(0, MaxFileNameLength - extension.Length) + extension;
            }

            return name;
        }

        // "file.zip" -> "file (1).zip" -> "file (2).zip" ...
        private static string MakeUnique(string path)
        {
            if (!File.Exists(path) && !File.Exists(path + ".part")) return path;

            string folder = Path.GetDirectoryName(path);
            string stem = Path.GetFileNameWithoutExtension(path);
            string extension = Path.GetExtension(path);

            for (int i = 1; ; i++)
            {
                string candidate = Path.Combine(folder, $"{stem} ({i}){extension}");
                if (!File.Exists(candidate) && !File.Exists(candidate + ".part")) return candidate;
            }
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
