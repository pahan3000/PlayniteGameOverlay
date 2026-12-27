using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;
using Playnite.SDK;
using Playnite.SDK.Models;

namespace PlayniteGameOverlay
{
    /// <summary>
    /// The "Store" metadata source for Steam games when the Steam library add-on is not installed:
    /// public store details, store artwork and the icon from Steam's cache. No login.
    /// </summary>
    internal static class SteamStoreMetadata
    {
        private static DateTime lastRequest = DateTime.MinValue;

        /// <summary>Set when the last request on this thread could not reach the store.</summary>
        [ThreadStatic] public static bool Failed;

        public static GameMetadata Get(string appId)
        {
            uint id;
            if (!uint.TryParse(appId, out id)) return null;
            var result = new GameMetadata { Icon = File(FindIcon(id)) };
            var art = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/" + id + "/";
            if (Exists(art + "library_600x900_2x.jpg")) result.CoverImage = new MetadataFile(art + "library_600x900_2x.jpg");
            if (Exists(art + "library_hero.jpg")) result.BackgroundImage = new MetadataFile(art + "library_hero.jpg");

            try
            {
                var json = Download("https://store.steampowered.com/api/appdetails?l=english&appids=" + id);
                using (var doc = JsonDocument.Parse(json))
                {
                    JsonElement entry, data, value, inner;
                    if (!doc.RootElement.TryGetProperty(appId, out entry) || !entry.TryGetProperty("data", out data)) return result;

                    if (data.TryGetProperty("about_the_game", out value)) result.Description = value.GetString();
                    DateTime date;
                    if (data.TryGetProperty("release_date", out value) && value.TryGetProperty("date", out inner) &&
                        DateTime.TryParse(inner.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
                        result.ReleaseDate = new ReleaseDate(date);
                    if (data.TryGetProperty("metacritic", out value) && value.TryGetProperty("score", out inner))
                        result.CriticScore = inner.GetInt32();
                    result.Developers = Names(data, "developers", null);
                    result.Publishers = Names(data, "publishers", null);
                    result.Genres = Names(data, "genres", "description");
                    result.Features = Names(data, "categories", "description");
                    if (result.BackgroundImage == null && data.TryGetProperty("background_raw", out value))
                        result.BackgroundImage = File(value.GetString());
                    result.Links = new List<Link> { new Link("Steam", "https://store.steampowered.com/app/" + id + "/") };
                }
            }
            catch (Exception ex)
            {
                Failed = true;
                LogManager.GetLogger().Warn(ex, "Steam store details failed for " + id);
            }
            return result;
        }

        /// <summary>The store limits how often it can be asked, so a large library has to wait its turn.</summary>
        private static string Download(string url)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            for (int attempt = 1; ; attempt++)
            {
                var wait = lastRequest.AddMilliseconds(1600) - DateTime.UtcNow;
                if (wait > TimeSpan.Zero) Thread.Sleep(wait);
                lastRequest = DateTime.UtcNow;
                try
                {
                    using (var client = new WebClient { Encoding = Encoding.UTF8 }) return client.DownloadString(url);
                }
                catch (WebException ex)
                {
                    var response = ex.Response as HttpWebResponse;
                    if (attempt >= 6 || response == null || (int)response.StatusCode != 429) throw;
                    Thread.Sleep(60000);
                }
            }
        }

        private static MetadataFile File(string path)
        {
            return string.IsNullOrEmpty(path) ? null : new MetadataFile(path);
        }

        private static HashSet<MetadataProperty> Names(JsonElement data, string list, string key)
        {
            JsonElement items;
            if (!data.TryGetProperty(list, out items) || items.ValueKind != JsonValueKind.Array) return null;
            var names = new HashSet<MetadataProperty>();
            foreach (var item in items.EnumerateArray())
            {
                JsonElement value = item;
                if (key != null && !item.TryGetProperty(key, out value)) continue;
                var name = value.GetString();
                if (!string.IsNullOrWhiteSpace(name)) names.Add(new MetadataNameProperty(name.Trim()));
            }
            return names;
        }

        private static bool Exists(string url)
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                var request = (HttpWebRequest)WebRequest.Create(url);
                request.Method = "HEAD";
                request.Timeout = 8000;
                using (var response = (HttpWebResponse)request.GetResponse())
                    return response.StatusCode == HttpStatusCode.OK;
            }
            catch { return false; }
        }

        /// <summary>The small icon in Steam's cache is the file named by a 40 character hash.</summary>
        private static string FindIcon(uint id)
        {
            try
            {
                var steam = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string;
                if (string.IsNullOrEmpty(steam)) return null;
                var cache = Path.Combine(steam.Replace('/', '\\'), "appcache", "librarycache");
                var old = Path.Combine(cache, id + "_icon.jpg");
                if (System.IO.File.Exists(old)) return old;
                var folder = Path.Combine(cache, id.ToString());
                return Directory.Exists(folder)
                    ? Directory.GetFiles(folder, "*.jpg").FirstOrDefault(f => Regex.IsMatch(Path.GetFileName(f), "^[0-9a-f]{40}\\.jpg$"))
                    : null;
            }
            catch { return null; }
        }
    }
}
