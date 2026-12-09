using System;
using System.Globalization;
using System.Net;
using System.Net.Http;

namespace HomeNet.Networking
{
    // Everything that goes over the network shares these: one cookie jar (pages, images, stylesheets and downloads
    // all see the same session), one User-Agent and one HttpClient for sub-resources and downloads.
    // Creating an HttpClient per request exhausts sockets, so there is exactly one.
    internal static class SharedHttp
    {
        // Browsers keep far more than .NET's defaults (20 per domain / 300 total); sites with many trackers
        // would otherwise push out the session cookie.
        public static readonly CookieContainer Cookies = new CookieContainer
        {
            PerDomainCapacity = 60,
            Capacity = 3000
        };

        public static readonly string UserAgent = BuildUserAgent();
        public static readonly string AcceptLanguage = BuildAcceptLanguage();

        public static readonly HttpClient Client = Create();

        // Some CDNs and bot filters reject a bare "HomeNet/0.1". This says what platform we run on, like other
        // browsers do, without pretending to be Chrome (sites would then send pages built for a JS engine we lack).
        private static string BuildUserAgent()
        {
            string version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(2) ?? "0.1";
            return $"Mozilla/5.0 (Windows NT 10.0; Win64; x64) HomeNet/{version}";
        }

        // e.g. "nb-NO,nb;q=0.9,en;q=0.8" so sites pick the user's language
        private static string BuildAcceptLanguage()
        {
            CultureInfo culture = CultureInfo.CurrentUICulture;
            if (string.IsNullOrEmpty(culture.Name) || culture.TwoLetterISOLanguageName == "en")
            {
                return "en-US,en;q=0.9";
            }
            return $"{culture.Name},{culture.TwoLetterISOLanguageName};q=0.9,en;q=0.8";
        }

        private static HttpClient Create()
        {
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                UseCookies = true,
                CookieContainer = Cookies
            };
            var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", AcceptLanguage);
            return client;
        }
    }
}
