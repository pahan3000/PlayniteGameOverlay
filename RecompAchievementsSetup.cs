using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Playnite.SDK;
using Playnite.SDK.Models;

namespace PlayniteGameOverlay
{
    /// <summary>
    /// Lets Playnite Achievements (Santodan fork) read RecompNite's Xbox 360 ports with no per-game setup.
    /// It detects a recomp by {install}\achievements\*.toml, but many ports keep that file deeper (RecompNite's
    /// catalog says where). It does not follow folder links, so a copy is kept where it looks and brought up to
    /// date at Playnite startup and when the game stops. The game's own files are only read.
    /// </summary>
    internal static class RecompAchievementsSetup
    {
        private static readonly ILogger Logger = LogManager.GetLogger();
        private static readonly object Gate = new object();

        /// <summary>True when this is an installed Xbox 360 port that Playnite Achievements can now find.</summary>
        public static bool Prepare(Game game, IPlayniteAPI api)
        {
            if (!RecompLauncherAchievements.IsRecompNiteGame(game) || !game.IsInstalled) return false;
            try
            {
                lock (Gate)
                {
                    string appId, install, title, userFolder;
                    if (!RecompLauncherAchievements.FindXbox360(game, api, out appId, out install, out title, out userFolder))
                        return false;

                    string folder = Path.Combine(install, "achievements");
                    // An earlier version made a junction here; deleting it (not recursive) leaves its target alone.
                    if (Directory.Exists(folder) && (File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
                        Directory.Delete(folder, false);

                    // Only an unlock folder inside the install is copied from.
                    if (string.IsNullOrWhiteSpace(userFolder) ||
                        !userFolder.StartsWith("{game}\\", StringComparison.OrdinalIgnoreCase) || userFolder.Contains(".."))
                        return Directory.Exists(folder) && Directory.GetFiles(folder, "*.toml").Length > 0;

                    string source = Path.Combine(install, userFolder.Substring("{game}\\".Length), "achievements", title + ".toml");
                    string copy = Path.Combine(folder, title + ".toml");
                    Directory.CreateDirectory(folder);

                    if (File.Exists(source))
                    {
                        string text = File.ReadAllText(source);
                        string old = File.Exists(copy) ? File.ReadAllText(copy) : null;
                        // never replace a list that has unlocks with one that has none
                        if (text != old && (old == null || !old.Contains("[unlocked.") || text.Contains("[unlocked.")))
                            File.WriteAllText(copy, text);
                    }
                    else if (!File.Exists(copy))
                        File.WriteAllText(copy, "[unlocked]\r\n");   // the list is only read once there is an unlock file

                    Logger.Info("Achievements file for " + game.Name + ": " + copy);

                    // Playnite Achievements' own download of the list can come back empty without saying why, so hand
                    // it the one the overlay already has. It reads this file before trying to download.
                    string schema = Path.Combine(install, "achievements-schema.json");
                    string current = File.Exists(schema) ? File.ReadAllText(schema) : null;
                    // Also upgrade the plain list an earlier version wrote; anyone else's file is left alone.
                    if (current == null || (current.StartsWith("[{\"id\":") && !Regex.IsMatch(current, "\"globalPercent\":[0-9]")))
                    {
                        var list = RecompXbox360Achievements.List(api, title);
                        if (list.Count > 0)
                        {
                            XeniaIcons(api, title, install);
                            Write(schema, list, new Dictionary<string, Art>());
                            AddArt(api, game.Name, schema, list);
                        }
                        else Logger.Warn("No achievement list for " + game.Name + " yet");
                    }
                    return true;
                }
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "Could not set up achievements for " + game.Name);
                return false;
            }
        }

        private sealed class Art
        {
            public string Icon;
            public double? Percent;
        }

        private static readonly HashSet<string> Tried = new HashSet<string>();
        private static readonly SemaphoreSlim OnePage = new SemaphoreSlim(1, 1);

        /// <summary>The picture of an achievement from the schema file, or null.</summary>
        public static string IconFor(string install, long id)
        {
            try
            {
                using (var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(install, "achievements-schema.json"))))
                    foreach (JsonElement a in doc.RootElement.EnumerateArray())
                    {
                        JsonElement number, icon;
                        if (a.TryGetProperty("id", out number) && number.GetInt64() == id)
                            return a.TryGetProperty("icon", out icon) ? icon.GetString() : null;
                    }
            }
            catch { }
            return null;
        }

        private static void Write(string schema, List<RecompXbox360Achievements.Entry> list, Dictionary<string, Art> art)
        {
            File.WriteAllText(schema, JsonSerializer.Serialize(list.Select(a =>
            {
                Art found;
                art.TryGetValue(Key(a.Name), out found);
                // Exophase's picture; Xenia's own when the page has none
                string local = Path.Combine(Path.GetDirectoryName(schema), "achievements-icons", a.Id + ".png");
                return new { id = a.Id, displayName = a.Name, description = a.Description,
                    icon = found?.Icon ?? (File.Exists(local) ? local : null), globalPercent = found?.Percent };
            }).ToList()));
        }

        /// <summary>
        /// Copies the achievement pictures Xenia saved for this title ({TITLE ID}.gpd in a profile) to
        /// {install}\achievements-icons. Needs the game to have been run in Xenia once; DLC it never saw has none.
        /// </summary>
        private static void XeniaIcons(IPlayniteAPI api, string title, string install)
        {
            var folders = api.Database.Emulators
                .Where(e => !string.IsNullOrWhiteSpace(e.InstallDir))
                .Select(e => e.InstallDir.Replace("{PlayniteDir}", api.Paths.ApplicationPath))
                .ToList();
            folders.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Xenia"));

            string target = Path.Combine(install, "achievements-icons");
            foreach (string folder in folders.Distinct())
            {
                try
                {
                    string content = Path.Combine(folder, "content");
                    if (!Directory.Exists(content)) continue;
                    foreach (string gpd in Directory.EnumerateFiles(content, title + ".gpd", SearchOption.AllDirectories))
                    {
                        int count = ExtractIcons(File.ReadAllBytes(gpd), target);
                        Logger.Info(count + " achievement pictures from " + gpd);
                    }
                }
                catch (Exception ex) { Logger.Warn(ex, "Could not read Xenia's pictures in " + folder); }
            }
            if (!Directory.Exists(target)) Logger.Info("No Xenia pictures found for title " + title);
        }

        private static int ExtractIcons(byte[] gpd, string target)
        {
            // XDBF, all big-endian: 24 byte header, 18 byte entries, 8 byte free-space records, then the data
            if (gpd.Length < 24 || gpd[0] != 'X' || gpd[1] != 'D' || gpd[2] != 'B' || gpd[3] != 'F') return 0;
            Func<long, int, long> read = (at, size) =>
            {
                long value = 0;
                for (int i = 0; i < size; i++) value = (value << 8) | gpd[at + i];
                return value;
            };
            long slots = read(8, 4), used = read(12, 4), data = 24 + slots * 18 + read(16, 4) * 8;
            if (used > slots || data > gpd.Length) return 0;

            var images = new Dictionary<long, KeyValuePair<long, long>>();   // image id -> offset, length
            var wanted = new Dictionary<long, long>();                       // achievement id -> image id
            for (long i = 0; i < used; i++)
            {
                long entry = 24 + i * 18, space = read(entry, 2), id = read(entry + 2, 8);
                long at = data + read(entry + 10, 4), length = read(entry + 14, 4);
                if (at + length > gpd.Length) continue;
                if (space == 2) images[id] = new KeyValuePair<long, long>(at, length);
                else if (space == 1 && length >= 28 && read(at, 4) == 28) wanted[read(at + 4, 4)] = read(at + 8, 4);
            }

            int count = 0;
            foreach (var achievement in wanted)
            {
                KeyValuePair<long, long> image;
                if (!images.TryGetValue(achievement.Value, out image) || image.Value == 0) continue;
                Directory.CreateDirectory(target);
                var png = new byte[image.Value];
                Array.Copy(gpd, image.Key, png, 0, image.Value);
                File.WriteAllBytes(Path.Combine(target, achievement.Key + ".png"), png);
                count++;
            }
            return count;
        }

        private static string Key(string name)
        {
            return Regex.Replace(WebUtility.HtmlDecode(name ?? "").ToLowerInvariant(), @"[^\p{L}\p{N}]", "");
        }

        /// <summary>The same for a PS4 port's schema, from the game's PlayStation trophy page.</summary>
        public static void AddPs4Art(IPlayniteAPI api, string gameName, string schema)
        {
            if (!File.Exists(schema) || Regex.IsMatch(File.ReadAllText(schema), "\"globalPercent\":[0-9]") || !Tried.Add(schema)) return;
            api.MainView.UIDispatcher.BeginInvoke(new Action(async () =>
            {
                await OnePage.WaitAsync();
                try
                {
                    foreach (string url in new[] { "-ps4", "-psn" }.SelectMany(s => Pages(gameName, s + "/trophies/")))
                    {
                        Dictionary<string, Art> art = await ReadPage(api, url);
                        if (art.Count == 0) continue;
                        // no names are removed while parsing, so this keeps the page's order
                        var rows = art.ToList();
                        string json = RecompPs4Trophies.AddArt(File.ReadAllText(schema), rows.Select(r => r.Key).ToList(),
                            rows.Select(r => r.Value.Icon).ToList(), rows.Select(r => r.Value.Percent).ToList(), Key);
                        Logger.Info("Exophase " + url + ": " + rows.Count + " trophies, " + (json == null ? "another list" : "used"));
                        if (json == null) continue;
                        File.WriteAllText(schema, json);
                        return;
                    }
                    Logger.Warn("No trophy pictures or rarity found for " + gameName);
                }
                catch (Exception ex) { Logger.Warn(ex, "Could not get trophy pictures and rarity for " + gameName); }
                finally { OnePage.Release(); }
            }));
        }

        /// <summary>Exophase addresses to try for a game, as its name may spell the number either way.</summary>
        private static IEnumerable<string> Pages(string gameName, string page = "-xbox-360/achievements/")
        {
            string slug = Regex.Replace(gameName.ToLowerInvariant().Replace("'", "").Replace("\u2019", ""), @"[^a-z0-9]+", "-").Trim('-');
            var slugs = new List<string> { slug };
            string[] roman = { "ii", "iii", "iv" };
            for (int i = 0; i < roman.Length; i++)
            {
                slugs.Add(Regex.Replace(slug, "(?<=-)" + (i + 2) + "(?=-|$)", roman[i]));
                slugs.Add(Regex.Replace(slug, "(?<=-)" + roman[i] + "(?=-|$)", (i + 2).ToString()));
            }
            return slugs.Distinct().Select(s => "https://www.exophase.com/game/" + s + page);
        }

        /// <summary>Pictures and rarity from the game's Exophase page, added to the schema in the background.</summary>
        private static void AddArt(IPlayniteAPI api, string gameName, string schema, List<RecompXbox360Achievements.Entry> list)
        {
            if (!Tried.Add(schema)) return;                  // once a session
            api.MainView.UIDispatcher.BeginInvoke(new Action(async () =>
            {
                await OnePage.WaitAsync();
                try
                {
                    var wanted = new HashSet<string>(list.Select(a => Key(a.Name)));
                    foreach (string url in Pages(gameName))
                    {
                        Dictionary<string, Art> art = await ReadPage(api, url);
                        int matched = art.Keys.Count(wanted.Contains);
                        Logger.Info("Exophase " + url + ": " + matched + " of " + list.Count + " achievements matched");
                        if (matched * 2 < list.Count) continue;   // another game, or no such page
                        Write(schema, list, art);
                        return;
                    }
                    Logger.Warn("No pictures or rarity found for " + gameName);
                }
                catch (Exception ex) { Logger.Warn(ex, "Could not get pictures and rarity for " + gameName); }
                finally { OnePage.Release(); }
            }));
        }

        private static async Task<Dictionary<string, Art>> ReadPage(IPlayniteAPI api, string url)
        {
            // A real browser view, because Exophase turns plain requests away.
            using (var view = api.WebViews.CreateOffscreenView())
            {
                // As Playnite Achievements does: open a plain text page of the site, then fetch from inside it.
                // The list is already in the page's source, and this way its ads and scripts never run.
                view.Navigate("https://www.exophase.com/robots.txt");
                for (int i = 0; i < 40; i++)
                {
                    await Task.Delay(500);
                    string address = view.GetCurrentAddress() ?? "";
                    if (address.StartsWith("https://www.exophase.com/") && !string.IsNullOrEmpty(await view.GetPageSourceAsync())) break;
                }
                var answer = await view.EvaluateScriptAsync(
                    "(function(){var x=new XMLHttpRequest();x.open('GET','" + url + "',false);x.send();" +
                    "return x.status+'\\n'+x.responseText;})()");
                string reply = answer != null && answer.Success ? Convert.ToString(answer.Result) : "";
                var art = Parse(reply);
                if (art.Count > 0) return art;
                Logger.Info("Exophase fetch gave no list: HTTP " + reply.Split('\n')[0] + ", " + reply.Length + " characters " + answer?.Message);

                // Otherwise load the page itself, giving a browser check time to pass.
                view.Navigate(url);
                string html = "";
                for (int i = 0; i < 60; i++)
                {
                    await Task.Delay(500);
                    html = await view.GetPageSourceAsync() ?? "";
                    art = Parse(html);
                    if (art.Count > 0 && html.IndexOf("</body>", StringComparison.OrdinalIgnoreCase) >= 0) return art;
                }
                Logger.Info("Exophase page had no list: " + html.Length + " characters, title \"" +
                    Regex.Match(html, "<title>(.*?)</title>", RegexOptions.Singleline).Groups[1].Value.Trim() + "\"");
                return art;
            }
        }

        private static Dictionary<string, Art> Parse(string html)
        {
            var found = new Dictionary<string, Art>();
            // Each achievement runs to the next one, so lists nested inside it do not cut it short.
            var rows = Regex.Matches(html ?? "", @"<li\b([^>]*\bdata-average=[^>]*)>").Cast<Match>().ToList();
            for (int i = 0; i < rows.Count; i++)
            {
                Match row = rows[i];
                int start = row.Index + row.Length;
                string body = html.Substring(start, (i + 1 < rows.Count ? rows[i + 1].Index : html.Length) - start);
                // the first link with text is the name (a picture may be linked too)
                string name = Regex.Matches(body, @"<a\b[^>]*>(.*?)</a>", RegexOptions.Singleline).Cast<Match>()
                    .Select(m => Regex.Replace(m.Groups[1].Value, "<[^>]+>", "").Trim())
                    .FirstOrDefault(t => t.Length > 0);
                if (name == null) continue;

                var art = new Art();
                Match image = Regex.Match(body, @"https://[^""'\s]+/awards/[^""'\s]+\.(?:png|jpe?g|webp)");
                if (image.Success) art.Icon = image.Value;
                double percent;
                Match average = Regex.Match(row.Groups[1].Value, @"\bdata-average=[""']([0-9.]+)");
                if (average.Success && double.TryParse(average.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out percent) &&
                    percent >= 0 && percent <= 100)
                    art.Percent = percent;
                found[Key(name)] = art;
            }
            return found;
        }
    }
}
