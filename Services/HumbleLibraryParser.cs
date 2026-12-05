using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HumbleKeys.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace HumbleKeys.Services
{
    /// <summary>
    /// Parses Humble's redesigned (Next.js, 2026) library: the replies of the Purchased tab's
    /// "filterUserLibrary" server action, one content entitlement (game) per result with its keys inline.
    /// </summary>
    public static class HumbleLibraryParser
    {
        /// <summary>
        /// One key as a Tpk. Gifted keys are kept with is_gifted set; the import decides what to do with them.
        /// </summary>
        public static Order.TpkdDict.Tpk KeyToTpk(JObject key, string productId, DateTime nowUtc)
        {
            var gifted = string.Equals((string)key["giftStatus"], "gifted", StringComparison.OrdinalIgnoreCase);
            var revealed = !string.IsNullOrEmpty(Str(key["redeemedAt"])) ||
                           !string.IsNullOrEmpty(Str(key["redemptionData"]?["keyFormatted"]));
            var expired = (bool?)key["expired"] == true || IsPast(Str(key["unavailableAfter"]), nowUtc);
            return new Order.TpkdDict.Tpk
            {
                machine_name = (string)key["id"],
                gamekey = productId,
                key_type = (string)key["type"] ?? string.Empty,
                human_name = (string)key["title"],
                visible = true,
                instructions_html = Str(key["instructionsHtml"]),
                // Only whether a key was revealed matters to the import; never store the key itself.
                redeemed_key_val = revealed ? new JValue("revealed") : null,
                is_expired = expired && !revealed && !gifted,
                is_gifted = gifted,
            };
        }

        /// <summary>
        /// Reads one response of the filterUserLibrary server action (the Purchased tab): an RSC stream whose
        /// rows look like 1:{"results":[...],"pagination":{"page":1,"totalPages":13,"totalDocs":2424},"success":true}.
        /// </summary>
        public static bool TryParseLibraryPage(string rsc, out List<JObject> results, out int totalPages)
        {
            results = new List<JObject>();
            totalPages = 0;
            if (string.IsNullOrEmpty(rsc)) return false;
            foreach (var line in rsc.Split('\n'))
            {
                var colon = line.IndexOf(':');
                if (colon < 1 || colon + 1 >= line.Length || line[colon + 1] != '{') continue;
                if (line.IndexOf("\"results\"", colon, StringComparison.Ordinal) < 0) continue;
                JObject o;
                try { o = JObject.Parse(line.Substring(colon + 1)); }
                catch (JsonException) { continue; }
                if ((bool?)o["success"] != true || !(o["results"] is JArray arr)) continue;
                results = arr.OfType<JObject>().ToList();
                totalPages = (int?)o["pagination"]?["totalPages"] ?? 0;
                return true;
            }
            return false;
        }

        /// <summary>
        /// Builds one Order per purchase (productEntitlementId) from Purchased-tab results. Each result is one
        /// content entitlement (a game) with its keys inline; DRM-free downloads are not imported.
        /// </summary>
        public static List<Order> OrdersFromLibraryResults(IEnumerable<JObject> results, DateTime nowUtc)
        {
            var orders = new Dictionary<string, Order>();
            foreach (var r in results)
            {
                if (!string.Equals((string)r["itemType"], "content-entitlement", StringComparison.Ordinal)) continue;
                var productId = (string)r["productEntitlementId"] ?? (string)r["id"];
                if (string.IsNullOrEmpty(productId)) continue;
                if (!orders.TryGetValue(productId, out var order))
                {
                    var bundle = (string)r["subTitle"] ?? (string)r["title"] ?? string.Empty;
                    var isMonth = bundle.Contains("Humble Choice") || bundle.Contains("Humble Monthly");
                    order = new Order
                    {
                        gamekey = productId,
                        product = new Order.Product { category = isMonth ? SubscriptionCategory : "bundle", human_name = bundle, machine_name = productId },
                        tpkd_dict = new Order.TpkdDict { all_tpks = new List<Order.TpkdDict.Tpk>() },
                        subproducts = new List<Order.SubProduct>(),
                    };
                    orders[productId] = order;
                }

                foreach (var key in (r["entitlements"]?["keys"] as JArray ?? new JArray()).OfType<JObject>())
                {
                    order.tpkd_dict.all_tpks.Add(KeyToTpk(key, productId, nowUtc));
                }
            }
            return orders.Values.ToList();
        }

        public const string SubscriptionCategory = "subscriptioncontent";

        static string Str(JToken t) => t == null || t.Type == JTokenType.Null ? null : t.ToString();

        static bool IsPast(string isoDate, DateTime nowUtc)
        {
            if (string.IsNullOrEmpty(isoDate)) return false;
            return DateTime.TryParse(isoDate, CultureInfo.InvariantCulture,
                       DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) && d < nowUtc;
        }
    }
}
