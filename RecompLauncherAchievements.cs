using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Playnite.SDK;
using Playnite.SDK.Models;

namespace PlayniteGameOverlay
{
    /// <summary>
    /// Achievements of RecompNite games, as RecompLauncher (https://github.com/elripalda/RecompLauncher) keeps them in
    /// %APPDATA%\com.recomplauncher.app\achievements (read only; nothing is sent anywhere):
    ///   store.json                -> "unlocks", "mine" (account unlocks), "native" (names the game sent), "alias"
    ///   dev-lists\{game}.json, lists\{game}.json -> the achievement list
    /// RecompNite uses RecompLauncher's catalog ids, so its app id is the game id here. A recomp holding several games
    /// uses "{id}--{game}". Matches RecompLauncher's ach.rs (list_for / effective). Never throws.
    /// </summary>
    internal static class RecompLauncherAchievements
    {
        // The lists carry no pictures; the same trophy the overlay uses elsewhere.
        private const string Icon = "https://icons.veryicon.com/png/o/business/classic-icon/trophy-20.png";

        private static readonly Regex UnsafeId = new Regex("[^A-Za-z0-9._-]", RegexOptions.Compiled);
        private static readonly Regex NotName = new Regex(@"[^\p{L}\p{Nd}]", RegexOptions.Compiled);

        private static readonly Guid RecompNiteId = new Guid("6fd4556b-d593-4b98-b932-c8c149fcb888");

        public static bool IsRecompNiteGame(Game game)
        {
            return game != null && game.PluginId == RecompNiteId;
        }

        public static List<AchievementData> Load(Game game, IPlayniteAPI api)
        {
            var result = new List<AchievementData>();
            try
            {
                string root = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "com.recomplauncher.app", "achievements");
                // RecompLauncher may not be there at all; Xbox 360 ports keep their own unlock files.
                string appId, folder;
                FindInstall(game, api, out appId, out folder);
                if (string.IsNullOrWhiteSpace(appId)) return result;

                using (var storeDoc = ReadJson(Path.Combine(root, "store.json")))
                {
                    JsonElement store = storeDoc?.RootElement ?? default(JsonElement);

                    string gameId = PickGame(root, store, appId, folder, game.Name);
                    if (gameId == null) return LoadXbox360(game, api, appId, folder);

                    using (var listDoc = ReadList(root, gameId))
                    {
                        List<JsonElement> own = listDoc == null
                            ? new List<JsonElement>()
                            : Items(Prop(listDoc.RootElement, "achievements"));
                        List<JsonElement> names = Items(Prop(Prop(store, "native"), gameId));
                        var unlocked = Unlocks(store, gameId);
                        string titleId = RecompXbox360Achievements.FindTitleId(api,
                            Path.Combine(api.Paths.ExtensionsDataPath, RecompNiteId.ToString()), appId, folder, null);
                        if (titleId != null)
                            foreach (var own360 in RecompXbox360Achievements.Unlocks(titleId, folder))
                                if (!unlocked.ContainsKey(own360.Key)) unlocked[own360.Key] = own360.Value;

                        var seen = new HashSet<long>();
                        foreach (JsonElement row in own.Count > 0 ? own : names)
                        {
                            long? id = Number(row, "id");
                            if (id == null || !seen.Add(id.Value)) continue;

                            // A list's empty titles come from the names the game itself sent.
                            long nativeId = Number(row, "native") ?? id.Value;
                            JsonElement name = names.FirstOrDefault(n => Number(n, "id") == nativeId);
                            string title = Text(row, "title") ?? Text(name, "title") ?? "Achievement " + id.Value;

                            DateTime? time;
                            bool isUnlocked = unlocked.TryGetValue(id.Value, out time);
                            result.Add(new AchievementData
                            {
                                Name = title,
                                Description = Text(row, "description") ?? Text(name, "description") ?? "",
                                IsUnlocked = isUnlocked,
                                UnlockDate = time,
                                IconUrl = RecompListFetch.IconUrl(row) ?? Icon
                            });
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogManager.GetLogger().Warn(ex, "Could not read RecompLauncher achievements");
            }
            return result;
        }

        private static List<AchievementData> LoadXbox360(Game game, IPlayniteAPI api, string appId, string folder)
        {
            var result = new List<AchievementData>();
            string data = Path.Combine(api.Paths.ExtensionsDataPath, RecompNiteId.ToString());
            string title = RecompXbox360Achievements.FindTitleId(api, data, appId, folder, null);
            if (title == null) return result;

            var unlocked = RecompXbox360Achievements.Unlocks(title, folder);
            foreach (var entry in RecompXbox360Achievements.List(api, title))
            {
                DateTime? time;
                bool isUnlocked = unlocked.TryGetValue(entry.Id, out time);
                result.Add(new AchievementData
                {
                    Name = entry.Name,
                    Description = entry.Description,
                    IsUnlocked = isUnlocked,
                    UnlockDate = time,
                    IconUrl = RecompAchievementsSetup.IconFor(folder, entry.Id) ?? Icon
                });
            }
            return result;
        }

        /// <summary>An installed RecompNite Xbox 360 port: its folder, title id and the catalog's unlock folder.</summary>
        internal static bool FindXbox360(Game game, IPlayniteAPI api, out string appId, out string folder,
            out string title, out string userFolder)
        {
            title = userFolder = null;
            FindInstall(game, api, out appId, out folder);
            if (string.IsNullOrWhiteSpace(appId) || string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return false;
            string data = Path.Combine(api.Paths.ExtensionsDataPath, RecompNiteId.ToString());
            title = RecompXbox360Achievements.FindTitleId(api, data, appId, folder, null);
            if (title == null) return false;
            userFolder = RecompXbox360Achievements.UserFolder(data, appId);
            return true;
        }

        /// <summary>
        /// The catalog id of the port a RecompNite game follows, and its folder, from RecompNite's installs.json
        /// (the player's chosen port, else the one installed in the game's folder, else the game's own id).
        /// </summary>
        private static void FindInstall(Game game, IPlayniteAPI api, out string appId, out string folder)
        {
            appId = game.GameId;
            folder = game.InstallDirectory;
            using (var doc = ReadJson(Path.Combine(api.Paths.ExtensionsDataPath, RecompNiteId.ToString(), "installs.json")))
            {
                if (doc == null) return;
                string chosen = string.IsNullOrEmpty(game.GameId) ? null : Text(Prop(doc.RootElement, "Selections"), game.GameId);

                JsonElement record = default(JsonElement);
                foreach (JsonElement r in Items(Prop(doc.RootElement, "Installs")))
                {
                    if (chosen != null && string.Equals(Text(r, "AppId"), chosen, StringComparison.OrdinalIgnoreCase))
                    {
                        record = r;
                        break;
                    }
                    if (record.ValueKind == JsonValueKind.Undefined && SameFolder(Text(r, "Folder"), game.InstallDirectory))
                        record = r;
                }

                appId = Text(record, "AppId") ?? chosen ?? appId;
                folder = Text(record, "Folder") ?? folder;
            }
        }

        private static bool SameFolder(string a, string b)
        {
            if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
            return string.Equals(a.TrimEnd('\\', '/'), b.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>The id this Playnite game's achievements go by; null when there are none, or it cannot be told apart.</summary>
        private static string PickGame(string root, JsonElement store, string appId, string folder, string gameName)
        {
            // Games inside a recomp that holds several, listed in its own recomplauncher.json
            var inside = new List<KeyValuePair<string, string>>();
            if (!string.IsNullOrWhiteSpace(folder))
            {
                using (var doc = ReadJson(Path.Combine(folder, "recomplauncher.json")))
                {
                    if (doc != null)
                        foreach (JsonElement g in Items(Prop(doc.RootElement, "games")))
                        {
                            string id = Text(g, "id");
                            if (id != null)
                                inside.Add(new KeyValuePair<string, string>(appId + "--" + id, Text(g, "name") ?? id));
                        }
                }
            }
            inside = inside.Where(p => HasData(root, store, p.Key)).ToList();
            var named = inside.Where(p => SameName(p.Value, gameName)).ToList();
            if (named.Count == 1) return named[0].Key;

            // A copy the player added to RecompLauncher goes by the listing it is a copy of.
            string alias = Text(Prop(store, "alias"), appId);
            if (alias != null && HasData(root, store, alias)) return alias;
            if (HasData(root, store, appId)) return appId;
            return inside.Count == 1 ? inside[0].Key : null;
        }

        private static bool HasData(string root, JsonElement store, string gameId)
        {
            if (Items(Prop(Prop(store, "native"), gameId)).Count > 0) return true;
            using (var doc = ReadList(root, gameId))
                return doc != null && Items(Prop(doc.RootElement, "achievements")).Count > 0;
        }

        /// <summary>A developer's list first, then the copy of the website's.</summary>
        private static JsonDocument ReadList(string root, string gameId)
        {
            if (string.IsNullOrEmpty(gameId) || UnsafeId.IsMatch(gameId)) return null;
            foreach (string sub in new[] { "dev-lists", "lists" })
            {
                var doc = ReadJson(Path.Combine(root, sub, gameId + ".json"));
                if (doc == null) continue;
                if (Prop(doc.RootElement, "achievements").ValueKind == JsonValueKind.Array ||
                    Text(doc.RootElement, "source") == "native")
                    return doc;
                doc.Dispose();
            }
            // else the overlay's own download
            string saved = RecompListFetch.Saved(gameId);
            return saved == null ? null : ReadJson(saved);
        }

        /// <summary>Achievement id -> local unlock time (earliest), from this PC and the account.</summary>
        private static Dictionary<long, DateTime?> Unlocks(JsonElement store, string gameId)
        {
            var found = new Dictionary<long, DateTime?>();
            var local = Items(Prop(store, "unlocks"))
                .Where(u => Text(u, "game") == gameId && Prop(u, "test").ValueKind != JsonValueKind.True);
            var account = Items(Prop(Prop(Prop(store, "mine"), gameId), "unlocks"));

            foreach (JsonElement u in local.Concat(account))
            {
                // account rows are objects or bare numbers
                long? id = u.ValueKind == JsonValueKind.Object ? Number(u, "id") : AsNumber(u);
                if (id == null) continue;
                DateTime? time = Time(Number(u, "at"));
                DateTime? known;
                if (!found.TryGetValue(id.Value, out known) || (time.HasValue && (!known.HasValue || time < known)))
                    found[id.Value] = time ?? known;
            }
            return found;
        }

        private static DateTime? Time(long? seconds)
        {
            if (seconds == null || seconds < 946684800L || seconds > 4102444800L) return null;
            return DateTimeOffset.FromUnixTimeSeconds(seconds.Value).LocalDateTime;
        }

        // ---- JSON helpers ----

        private static JsonDocument ReadJson(string file)
        {
            try
            {
                var info = new FileInfo(file);
                if (!info.Exists || info.Length > 16L * 1024 * 1024) return null;
                // Shared read, so RecompLauncher can replace the file while a game runs.
                using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(fs))
                    return JsonDocument.Parse(reader.ReadToEnd());
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException)
            {
                return null;
            }
        }

        private static JsonElement Prop(JsonElement obj, string name)
        {
            JsonElement value;
            return obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out value) ? value : default(JsonElement);
        }

        private static List<JsonElement> Items(JsonElement array)
        {
            return array.ValueKind == JsonValueKind.Array ? array.EnumerateArray().ToList() : new List<JsonElement>();
        }

        private static string Text(JsonElement obj, string name)
        {
            JsonElement v = Prop(obj, name);
            if (v.ValueKind != JsonValueKind.String) return null;
            string s = v.GetString().Trim();
            return s.Length == 0 ? null : s;
        }

        private static long? Number(JsonElement obj, string name)
        {
            return AsNumber(Prop(obj, name));
        }

        private static long? AsNumber(JsonElement v)
        {
            double d;
            if (v.ValueKind == JsonValueKind.Number) d = v.GetDouble();
            else if (v.ValueKind != JsonValueKind.String ||
                     !double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return null;
            return d >= 0 && d < long.MaxValue ? (long?)Math.Floor(d) : null;
        }

        private static bool SameName(string a, string b)
        {
            if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
            return string.Equals(NotName.Replace(a, ""), NotName.Replace(b, ""), StringComparison.OrdinalIgnoreCase);
        }
    }
}
