using System;
using System.Globalization;
using System.Text.RegularExpressions;
using HomeScript.Runtime;

namespace HomeNet.Scripting.Web
{
    // URL parsing for location, URL and link elements: an object with href, protocol, host, ... like a URL record.
    public static class ScriptUrls
    {
        // An absolute URL starts with a scheme. (Without this check .NET on Linux reads "/path" as a file path.)
        private static readonly Regex SchemeRegex = new Regex(@"^[a-zA-Z][a-zA-Z0-9+.\-]*:", RegexOptions.Compiled);

        public static Uri? Resolve(string url, string? baseUrl)
        {
            url = (url ?? string.Empty).Trim();
            if (SchemeRegex.IsMatch(url))
            {
                return Uri.TryCreate(url, UriKind.Absolute, out Uri? absolute) ? absolute : null;
            }
            if (baseUrl == null || !Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? baseUri)) return null;
            if (url.StartsWith("//")) url = baseUri.Scheme + ":" + url;
            return Uri.TryCreate(baseUri, url, out Uri? resolved) ? resolved : null;
        }

        // Null when the URL can't be parsed
        public static JsValue Parse(JsEngine engine, string url, string? baseUrl)
        {
            Uri? uri = Resolve(url, baseUrl);
            if (uri == null) return JsValue.Null;

            JsObject result = engine.CreateObject();
            bool special = uri.Scheme is "http" or "https" or "file" or "ws" or "wss" or "ftp";
            if (!special)
            {
                // mailto:, data:, blob:, javascript: ... have no host; everything after the scheme is the path
                string text = uri.OriginalString;
                int colon = text.IndexOf(':');
                string rest = text.Substring(colon + 1);
                int hashAt = rest.IndexOf('#');
                string hash = hashAt >= 0 ? rest.Substring(hashAt) : string.Empty;
                if (hashAt >= 0) rest = rest.Substring(0, hashAt);
                int queryAt = rest.IndexOf('?');
                string search = queryAt >= 0 ? rest.Substring(queryAt) : string.Empty;
                if (queryAt >= 0) rest = rest.Substring(0, queryAt);
                string scheme = text.Substring(0, colon).ToLowerInvariant();
                string origin = "null";
                if (scheme == "blob" && Uri.TryCreate(rest, UriKind.Absolute, out Uri? inner) && (inner.Scheme == "http" || inner.Scheme == "https"))
                {
                    origin = StorageArea.OriginOf(inner);
                }
                result.Set("href", scheme + ":" + rest + (search.Length > 1 ? search : string.Empty) + (hash.Length > 1 ? hash : string.Empty));
                result.Set("protocol", scheme + ":");
                result.Set("host", string.Empty);
                result.Set("hostname", string.Empty);
                result.Set("port", string.Empty);
                result.Set("pathname", rest);
                result.Set("search", search.Length > 1 ? search : string.Empty);
                result.Set("hash", hash.Length > 1 ? hash : string.Empty);
                result.Set("origin", origin);
                result.Set("username", string.Empty);
                result.Set("password", string.Empty);
                return result;
            }

            bool defaultPort = uri.IsDefaultPort || uri.Port < 0;
            string host = uri.IsFile ? string.Empty : (defaultPort ? uri.IdnHost : uri.IdnHost + ":" + uri.Port.ToString(CultureInfo.InvariantCulture));
            string[] userInfo = uri.UserInfo.Split(':', 2);
            result.Set("href", uri.AbsoluteUri);
            result.Set("protocol", uri.Scheme + ":");
            result.Set("host", host);
            result.Set("hostname", uri.IsFile ? string.Empty : uri.IdnHost);
            result.Set("port", defaultPort || uri.IsFile ? string.Empty : uri.Port.ToString(CultureInfo.InvariantCulture));
            result.Set("pathname", uri.AbsolutePath);
            result.Set("search", uri.Query.Length > 1 ? uri.Query : string.Empty);
            result.Set("hash", uri.Fragment.Length > 1 ? uri.Fragment : string.Empty);
            result.Set("origin", uri.IsFile ? "null" : uri.Scheme + "://" + host);
            result.Set("username", userInfo[0]);
            result.Set("password", userInfo.Length > 1 ? userInfo[1] : string.Empty);
            return result;
        }

        public static string WithPart(string href, string part, string value)
        {
            if (!Uri.TryCreate(href, UriKind.Absolute, out Uri? uri)) return href;
            try
            {
                var builder = new UriBuilder(uri);
                switch (part)
                {
                    case "protocol": builder.Scheme = value.TrimEnd(':'); break;
                    case "hostname": builder.Host = value; break;
                    case "port": builder.Port = int.TryParse(value, out int port) ? port : -1; break;
                    case "host":
                        int colon = value.LastIndexOf(':');
                        if (colon > 0 && int.TryParse(value.Substring(colon + 1), out int hostPort)) { builder.Host = value.Substring(0, colon); builder.Port = hostPort; }
                        else { builder.Host = value; builder.Port = -1; }
                        break;
                    case "username": builder.UserName = value; break;
                    case "password": builder.Password = value; break;
                    case "pathname": builder.Path = value; break;
                    case "search": builder.Query = value.StartsWith("?") ? value.Substring(1) : value; break;
                    case "hash": builder.Fragment = value.StartsWith("#") ? value.Substring(1) : value; break;
                }
                return builder.Uri.AbsoluteUri;
            }
            catch (UriFormatException)
            {
                return href;
            }
        }
    }
}
