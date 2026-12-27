using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Playnite.SDK;

namespace PlayniteGameOverlay
{
    /// <summary>
    /// Xbox 360 recomps (ReXGlue) started without RecompLauncher:
    ///   title id -> RecompNite's cached catalog, else the game's default.xex
    ///   list     -> https://dbox.tools by title id (downloaded once, kept in the overlay's data folder)
    ///   unlocks  -> the game's own achievements\{TITLE ID}.toml
    /// </summary>
    internal static class RecompXbox360Achievements
    {
        private static readonly ILogger Logger = LogManager.GetLogger();
        private static readonly Regex TitleId = new Regex("^[0-9A-Fa-f]{8}$", RegexOptions.Compiled);
        private static readonly Regex Section =
            new Regex("^\\[\\s*unlocked\\.\"?(0[xX][0-9A-Fa-f]+|[0-9]+)\"?\\s*\\]$", RegexOptions.Compiled);
        private static readonly Dictionary<string, string> TitleCache = new Dictionary<string, string>();
        private static readonly HashSet<string> NoList = new HashSet<string>();

        public sealed class Entry
        {
            public long Id;
            public string Name;
            public string Description;
        }

        /// <summary>The game's title id, or null when this is not an Xbox 360 port (or it cannot be told).</summary>
        public static string FindTitleId(IPlayniteAPI api, string recompNiteData, string appId, string folder, string gameFile)
        {
            string cached;
            lock (TitleCache)
                if (TitleCache.TryGetValue(appId, out cached)) return cached;

            string title = FromCatalog(recompNiteData, appId);
            string source = "catalog";
            if (title == null)
            {
                source = "default.xex";
                if (!string.IsNullOrWhiteSpace(gameFile) && gameFile.EndsWith(".xex", StringComparison.OrdinalIgnoreCase))
                    title = FromXex(gameFile);
                if (title == null)
                    title = Folders(folder, 3).Concat(Folders(gameFile, 1))
                        .Select(d => FromXex(Path.Combine(d, "default.xex")))
                        .FirstOrDefault(t => t != null);
            }
            Logger.Info("Xbox 360 title id of " + appId + ": " + (title == null ? "not found" : title + " (" + source + ")"));
            lock (TitleCache) TitleCache[appId] = title;          // "not found" too: looking again means reading the whole catalog
            return title;
        }

        /// <summary>The catalog's "achievements_folder" of a port, or null.</summary>
        public static string UserFolder(string recompNiteData, string appId)
        {
            foreach (string url in new[]
            {
                "https://recomplauncher.com/pc-catalog.json",
                "https://raw.githubusercontent.com/aHuddini/RecompNite/catalog-mirror/pc-catalog.json"
            })
            {
                try
                {
                    string hash;
                    using (var sha = SHA1.Create())
                        hash = string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(url)).Select(b => b.ToString("x2")));
                    string file = Path.Combine(recompNiteData, "cache", hash + ".body");
                    if (!File.Exists(file)) continue;

                    using (var doc = JsonDocument.Parse(File.ReadAllText(file)))
                    {
                        JsonElement apps;
                        if (!doc.RootElement.TryGetProperty("apps", out apps)) continue;
                        foreach (JsonElement app in apps.EnumerateArray())
                            if (Str(app, "id") == appId) return Str(app, "achievements_folder");
                    }
                }
                catch (Exception ex) { Logger.Warn(ex, "Could not read RecompNite's catalog"); }
            }
            return null;
        }

        /// <summary>Achievement id -> unlock time, from every unlock file of this title.</summary>
        public static Dictionary<long, DateTime?> Unlocks(string title, string folder)
        {
            var found = new Dictionary<long, DateTime?>();
            var roots = Folders(folder, 3).ToList();
            foreach (var special in new[]
            {
                Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolder.ApplicationData,
                Environment.SpecialFolder.MyDocuments
            })
                roots.AddRange(Folders(Environment.GetFolderPath(special), 2));

            foreach (string root in roots)
            {
                try
                {
                    string file = Path.Combine(root, "achievements", title + ".toml");
                    if (!File.Exists(file)) continue;
                    Logger.Info("Xbox 360 unlock file: " + file);

                    long? id = null;
                    foreach (string raw in File.ReadAllLines(file))
                    {
                        string line = raw.Trim();
                        if (line.StartsWith("["))
                        {
                            Match m = Section.Match(line);
                            id = null;
                            if (!m.Success) continue;
                            string n = m.Groups[1].Value;
                            id = n.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                                ? Convert.ToInt64(n.Substring(2), 16)
                                : long.Parse(n, CultureInfo.InvariantCulture);
                            if (!found.ContainsKey(id.Value)) found[id.Value] = null;
                        }
                        else if (id != null && line.StartsWith("filetime"))
                        {
                            long ticks;
                            int eq = line.IndexOf('=');
                            // between 2001 and 2100
                            if (eq > 0 && long.TryParse(line.Substring(eq + 1).Trim(), out ticks) &&
                                ticks > 126227808000000000L && ticks < 157469184000000000L)
                                found[id.Value] = DateTime.FromFileTimeUtc(ticks).ToLocalTime();
                        }
                    }
                }
                catch (Exception ex) { Logger.Warn(ex, "Could not read an unlock file"); }
            }
            return found;
        }

        /// <summary>The title's achievement list; empty when it could not be had.</summary>
        public static List<Entry> List(IPlayniteAPI api, string title)
        {
            var list = new List<Entry>();
            try
            {
                string file = Path.Combine(api.Paths.ExtensionsDataPath, "PlayniteGameOverlay_x360", title + ".json");
                if (!File.Exists(file))
                {
                    if (NoList.Contains(title)) return list;
                    ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                    string url = "https://dbox.tools/api/achievements/v1/" + title;
                    // off the UI thread, and never waited for longer than this
                    var download = System.Threading.Tasks.Task.Run(async () =>
                    {
                        using (var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) })
                            return await client.GetStringAsync(url).ConfigureAwait(false);
                    });
                    if (!download.Wait(6000)) return list;
                    if (Parse(download.Result, title).Count == 0) { NoList.Add(title); return list; }
                    Directory.CreateDirectory(Path.GetDirectoryName(file));
                    File.WriteAllText(file, download.Result);
                }
                return Parse(File.ReadAllText(file), title);
            }
            catch (Exception ex)
            {
                NoList.Add(title);
                Logger.Warn(ex, "Could not get the achievement list of " + title + " from dbox.tools");
                return list;
            }
        }

        private static List<Entry> Parse(string json, string title)
        {
            var list = new List<Entry>();
            using (var doc = JsonDocument.Parse(json))
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
                foreach (JsonElement a in doc.RootElement.EnumerateArray())
                {
                    if (!string.Equals(Str(a, "title_id"), title, StringComparison.OrdinalIgnoreCase)) continue;
                    JsonElement id, all;
                    long number;
                    if (!a.TryGetProperty("achievement_id", out id) || id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out number)) continue;
                    if (!a.TryGetProperty("localizations", out all) || all.ValueKind != JsonValueKind.Array || all.GetArrayLength() == 0) continue;

                    JsonElement text = all.EnumerateArray().FirstOrDefault(t =>
                    {
                        JsonElement locale;
                        return t.TryGetProperty("locale", out locale) && Str(locale, "locale") == "en-US";
                    });
                    if (text.ValueKind == JsonValueKind.Undefined) text = all[0];
                    list.Add(new Entry { Id = number, Name = Str(text, "name") ?? "Achievement " + number, Description = Str(text, "description") ?? "" });
                }
            }
            return list;
        }

        private static string FromCatalog(string recompNiteData, string appId)
        {
            foreach (string url in new[]
            {
                "https://recomplauncher.com/pc-catalog.json",
                "https://raw.githubusercontent.com/aHuddini/RecompNite/catalog-mirror/pc-catalog.json"
            })
            {
                try
                {
                    string hash;
                    using (var sha = SHA1.Create())
                        hash = string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(url)).Select(b => b.ToString("x2")));
                    string file = Path.Combine(recompNiteData, "cache", hash + ".body");
                    if (!File.Exists(file)) continue;

                    using (var doc = JsonDocument.Parse(File.ReadAllText(file)))
                    {
                        JsonElement apps;
                        if (!doc.RootElement.TryGetProperty("apps", out apps)) continue;
                        foreach (JsonElement app in apps.EnumerateArray())
                        {
                            if (Str(app, "id") != appId) continue;
                            JsonElement ach;
                            string title = Str(app, "title_id") ??
                                (app.TryGetProperty("achievements", out ach) ? Str(ach, "title_id") : null);
                            return title != null && TitleId.IsMatch(title) ? title.ToUpperInvariant() : null;
                        }
                    }
                }
                catch (Exception ex) { Logger.Warn(ex, "Could not read RecompNite's catalog"); }
            }
            return null;
        }

        private static string FromXex(string file)
        {
            try
            {
                if (!File.Exists(file)) return null;
                using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    var head = new byte[0x18];
                    if (stream.Read(head, 0, head.Length) != head.Length || Encoding.ASCII.GetString(head, 0, 4) != "XEX2") return null;
                    uint size = BigEndian(head, 0x08), count = BigEndian(head, 0x14);
                    if (size < 0x18 || size > 16 * 1024 * 1024 || count > 4096 || 0x18 + count * 8 > size) return null;
                    var header = new byte[size];
                    stream.Position = 0;
                    if (stream.Read(header, 0, header.Length) != header.Length) return null;
                    for (int i = 0; i < count; i++)
                    {
                        if (BigEndian(header, 0x18 + i * 8) != 0x00040006) continue;    // execution info
                        uint at = BigEndian(header, 0x1c + i * 8);
                        return at + 0x10L <= header.Length ? BigEndian(header, (int)at + 0x0c).ToString("X8") : null;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            return null;
        }

        private static uint BigEndian(byte[] b, int at)
        {
            return (uint)((b[at] << 24) | (b[at + 1] << 16) | (b[at + 2] << 8) | b[at + 3]);
        }

        /// <summary>The folder and the folders under it, down to the depth; folders that cannot be listed are skipped.</summary>
        private static IEnumerable<string> Folders(string root, int depth)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) yield break;
            yield return root;
            if (depth <= 0) yield break;
            string[] children;
            try { children = Directory.GetDirectories(root); }
            catch { yield break; }
            foreach (string child in children.Take(500))
                foreach (string d in Folders(child, depth - 1))
                    yield return d;
        }

        private static string Str(JsonElement obj, string name)
        {
            JsonElement v;
            return obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() : null;
        }
    }
}
