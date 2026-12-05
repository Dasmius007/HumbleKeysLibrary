using HumbleKeys.Models;
using Newtonsoft.Json.Linq;
using Playnite.SDK;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace HumbleKeys.Services
{
    /// <summary>
    /// Talks to Humble's redesigned site (2026): Ory Kratos login on auth.humblebundle.com, session check at
    /// /api/auth/session-status, and library data from the Purchased tab of /home/library. That tab loads through
    /// the Next.js server action "filterUserLibrary" (a multipart POST), which lists every content entitlement
    /// with its keys. The old JSON APIs (/api/v1/order, /api/v1/orders, /api/v1/user/order) are gone.
    /// </summary>
    public class HumbleKeysAccountClient : IDisposable
    {
        private static readonly ILogger logger = LogManager.GetLogger();
        private readonly IWebView webView;
        private const string loginUrl = @"https://auth.humblebundle.com/self-service/login/browser?return_to=https%3A%2F%2Fwww.humblebundle.com%2Fhome%2Flibrary";
        private const string siteUrl = @"https://www.humblebundle.com";
        private const string libraryUrl = @"https://www.humblebundle.com/home/library";
        private const string sessionStatusUrl = @"https://www.humblebundle.com/api/auth/session-status";
        private const string loginRedirectMarker = "self-service/login/browser";
        // Action id seen 2026-11-28. The id is looked up again in the page's scripts on every import, since a
        // site update can change it.
        private const string fallbackFilterActionId = "6079bbb226aa7e8fee3b907cb491f8919534afb7d2";
        private const int pageSize = 200;
        private const int maxPages = 200;
        private static readonly Regex ChunkRegex = new Regex(@"/_next/static/chunks/[A-Za-z0-9_\-.~]+\.js", RegexOptions.Compiled);
        private static readonly Regex FilterActionRegex = new Regex(@"createServerReference\)\(""([0-9a-f]{40,44})""[^)]{0,120}""filterUserLibrary""", RegexOptions.Compiled);
        private const string userAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36";
        private static readonly string debugPath = Path.Combine(Path.GetTempPath(), "HumbleKeysDebug");

        public HumbleKeysAccountClient(IWebView webView) { this.webView = webView; }

        // Kept for the plugin's constructor call; the old order cache does not apply to the new site.
        public HumbleKeysAccountClient(IWebView webView, IHumbleKeysAccountClientSettings clientSettings) : this(webView) { }

        public void Login()
        {
            webView.LoadingChanged += (s, e) =>
            {
                // Keep this handler synchronous: awaiting the web view from here deadlocks Playnite.
                var address = webView.GetCurrentAddress() ?? string.Empty;
                if (!e.IsLoading && address.StartsWith(libraryUrl, StringComparison.OrdinalIgnoreCase))
                {
                    webView.Close();
                }
            };

            webView.DeleteDomainCookies(".humblebundle.com");
            webView.DeleteDomainCookies("www.humblebundle.com");
            webView.DeleteDomainCookies("auth.humblebundle.com");
            webView.Navigate(loginUrl);
            webView.OpenDialog();
        }

        public bool GetIsUserLoggedIn()
        {
            webView.NavigateAndWait(sessionStatusUrl);
            var status = webView.GetPageText() ?? string.Empty;
            if (!status.Contains("\"status\""))
            {
                WriteDebug("session-status.txt", status);
                logger.Warn("Humble session check returned an unexpected response.");
                return false;
            }
            return status.Contains("\"authenticated\"");
        }

        /// <summary>
        /// Every purchase on the Purchased tab, one Order per product (bundle, Choice month, store purchase).
        /// </summary>
        internal List<Order> GetLibraryOrders(bool includeChoiceMonths, CancellationToken cancellationToken = default)
        {
            webView.NavigateAndWait(libraryUrl);
            var source = webView.GetPageSource() ?? string.Empty;
            if (source.Contains(loginRedirectMarker) || (webView.GetCurrentAddress() ?? string.Empty).Contains(loginRedirectMarker))
                throw new Exception("User is not authenticated.");

            var cookieHeader = string.Join("; ", (webView.GetCookies() ?? new List<HttpCookie>())
                .Where(c => c?.Domain != null && c.Domain.TrimStart('.').EndsWith("humblebundle.com", StringComparison.OrdinalIgnoreCase))
                .GroupBy(c => c.Name).Select(g => g.First())
                .Select(c => $"{c.Name}={c.Value}"));

            var now = DateTime.UtcNow;
            var results = new List<JObject>();
            using (var http = NewHttpClient())
            {
                var actionId = FindFilterActionId(http, source);
                var totalPages = 1;
                for (var page = 1; page <= totalPages && page <= maxPages; page++)
                {
                    if (cancellationToken.IsCancellationRequested) break;
                    var rsc = PostFilter(http, actionId, cookieHeader, page);
                    if (!HumbleLibraryParser.TryParseLibraryPage(rsc, out var pageResults, out totalPages))
                    {
                        WriteDebug($"purchased-page-{page}.txt", RedactKeys(rsc));
                        if (page == 1 && !GetIsUserLoggedIn()) throw new Exception("User is not authenticated.");
                        throw new Exception($"Humble's library list could not be read (page {page}). Response saved to {debugPath}");
                    }
                    results.AddRange(pageResults);
                    if (page < totalPages) Thread.Sleep(500);
                }
            }
            logger.Info($"Humble library lists {results.Count} items");

            var orders = HumbleLibraryParser.OrdersFromLibraryResults(results, now);
            if (!includeChoiceMonths)
            {
                orders = orders.Where(o => o.product.category != HumbleLibraryParser.SubscriptionCategory).ToList();
            }
            return orders;
        }

        static HttpClient NewHttpClient()
        {
            var handler = new HttpClientHandler { UseCookies = false, AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate };
            var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", userAgent);
            return http;
        }

        static string FindFilterActionId(HttpClient http, string pageSource)
        {
            foreach (var chunk in ChunkRegex.Matches(pageSource).Cast<Match>().Select(m => m.Value).Distinct())
            {
                try
                {
                    var js = http.GetStringAsync(siteUrl + chunk).GetAwaiter().GetResult();
                    var m = FilterActionRegex.Match(js);
                    if (m.Success) return m.Groups[1].Value;
                }
                catch (Exception e) { logger.Debug($"Humble script {chunk}: {e.Message}"); }
            }
            logger.Warn("filterUserLibrary action id not found in Humble's scripts; using the last known id");
            return fallbackFilterActionId;
        }

        /// <summary>
        /// One Purchased-tab page. The body is React's reply encoding of (previousState, formData): the form fields
        /// carry the "_1_" prefix of the FormData reference "$K1", and the root field "0" must come last, because
        /// the server resolves "$K1" as soon as it reads the root.
        /// </summary>
        static string PostFilter(HttpClient http, string actionId, string cookieHeader, int page)
        {
            var fields = new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>("_1_requestId", "1"),
                new KeyValuePair<string, string>("_1_query", ""),
                new KeyValuePair<string, string>("_1_sort", "mostRecent"),
                new KeyValuePair<string, string>("_1_cursor", (pageSize * page).ToString()),
                new KeyValuePair<string, string>("_1_page", page.ToString()),
                new KeyValuePair<string, string>("_1_limit", pageSize.ToString()),
                new KeyValuePair<string, string>("_1_hideRevealed", "false"),
                new KeyValuePair<string, string>("_1_hideExpired", "false"),
                new KeyValuePair<string, string>("_1_dateExpires", ""),
                new KeyValuePair<string, string>("0", "[{\"results\":[],\"pagination\":{\"page\":1,\"totalPages\":1,\"totalDocs\":0},\"success\":true},\"$K1\"]"),
            };
            var boundary = "----HumbleKeys" + Guid.NewGuid().ToString("N").Substring(0, 16);
            var body = new StringBuilder();
            foreach (var f in fields)
            {
                body.Append("--").Append(boundary).Append("\r\n")
                    .Append("Content-Disposition: form-data; name=\"").Append(f.Key).Append("\"\r\n\r\n")
                    .Append(f.Value).Append("\r\n");
            }
            body.Append("--").Append(boundary).Append("--\r\n");

            using (var request = new HttpRequestMessage(HttpMethod.Post, libraryUrl))
            {
                request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body.ToString()));
                request.Content.Headers.TryAddWithoutValidation("Content-Type", "multipart/form-data; boundary=" + boundary);
                request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
                request.Headers.TryAddWithoutValidation("Next-Action", actionId);
                request.Headers.TryAddWithoutValidation("Accept", "text/x-component");
                request.Headers.TryAddWithoutValidation("Origin", siteUrl);
                request.Headers.TryAddWithoutValidation("Referer", libraryUrl);
                using (var response = http.SendAsync(request).GetAwaiter().GetResult())
                {
                    var text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    if (!response.IsSuccessStatusCode) logger.Warn($"Humble library page {page}: HTTP {(int)response.StatusCode}");
                    return text;
                }
            }
        }

        static string RedactKeys(string s) =>
            s == null ? string.Empty : Regex.Replace(s, @"""keyFormatted"":""(?:[^""\\]|\\.)*""", @"""keyFormatted"":""<redacted>""");

        static void WriteDebug(string name, string content)
        {
            try
            {
                Directory.CreateDirectory(debugPath);
                File.WriteAllText(Path.Combine(debugPath, name), content ?? string.Empty);
            }
            catch (Exception e) { logger.Warn(e, "Unable to write Humble Keys debug file"); }
        }

        public void Dispose()
        {
            webView?.Dispose();
        }
    }
}
