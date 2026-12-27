using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Playnite.SDK;
using Playnite.SDK.Models;

namespace PlayniteGameOverlay
{
    /// <summary>
    /// Recomp Achievements for ports RecompNite starts itself. A port with RecompLauncher's achievements library
    /// connects to the pipe named in RL_SESSION and sends one JSON object per line; RecompLauncher is normally the
    /// other end. Here the overlay is, so unlocks are kept without it.
    ///   store  -> {extension data}\PlayniteGameOverlay_recomp\{game}.json   (RecompLauncher's files are only read)
    ///   export -> {install}\achievements\*.toml + achievements-schema.json   (what Playnite Achievements reads)
    /// Nothing is sent anywhere.
    /// </summary>
    internal static class RecompOverlayAchievements
    {
        private static readonly ILogger Logger = LogManager.GetLogger();
        private static readonly Guid RecompNiteId = new Guid("6fd4556b-d593-4b98-b932-c8c149fcb888");
        private const string Icon = "https://icons.veryicon.com/png/o/business/classic-icon/trophy-20.png";
        private const int MaxLine = 1 << 20;
        private static readonly Regex UnsafeId = new Regex("[^A-Za-z0-9._-]", RegexOptions.Compiled);
        private static readonly object Gate = new object();
        private static Session current;

        private static string RlData
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "com.recomplauncher.app", "achievements"); }
        }

        private sealed class Install
        {
            public string AppId, Folder, Tag;
            public bool Launcher;
        }

        public sealed class Name
        {
            public long Id { get; set; }
            public string Title { get; set; }
            public string Description { get; set; }
            public string Picture { get; set; }
        }

        public sealed class Store
        {
            public List<Name> Names { get; set; } = new List<Name>();
            /// <summary>Achievement id -> Unix seconds.</summary>
            public Dictionary<string, long> Unlocks { get; set; } = new Dictionary<string, long>();
            /// <summary>The schema this wrote into the install, so anyone else's is left alone.</summary>
            public string Schema { get; set; }
        }

        private sealed class Session
        {
            public Guid Game;
            public string Pipe, AppId, Tag, DataDir;
            public volatile bool Closed;
            public NamedPipeServerStream Server, Active;
        }

        // ---- Playnite events ----

        public static void GameStarting(Game game, IPlayniteAPI api)
        {
            try
            {
                Clear();
                Stop();
                if (game == null || game.PluginId != RecompNiteId) return;
                Install install = Find(game, api);
                // RecompLauncher plays its own installs and records for accounts it lets in.
                if (install.Launcher && IsTester()) return;

                var session = new Session
                {
                    Game = game.Id,
                    Pipe = "RecompLauncher-pgo-" + Guid.NewGuid().ToString("N"),
                    AppId = install.AppId,
                    Tag = install.Tag ?? "",
                    DataDir = DataDir(api)
                };
                session.Server = Open(session.Pipe);
                lock (Gate) current = session;
                Task.Factory.StartNew(() => Serve(session), TaskCreationOptions.LongRunning);
                Task.Run(() => RecompListFetch.Ensure(session.AppId));
                // Inherited by the port: RecompNite starts it as a child of Playnite.
                Environment.SetEnvironmentVariable("RL_SESSION", @"\\.\pipe\" + session.Pipe);
                Logger.Info("Achievement channel open for " + game.Name + " (" + session.AppId + ")");
            }
            catch (Exception ex) { Logger.Warn(ex, "Could not open the achievement channel"); }
        }

        /// <summary>The port has its copy of the variable; nothing started later should get it.</summary>
        public static void GameStarted()
        {
            Clear();
        }

        public static void GameStopped(Game game)
        {
            lock (Gate)
                if (current == null || game == null || current.Game != game.Id) return;
            Clear();
            Stop();
        }

        private static void Clear()
        {
            string value = Environment.GetEnvironmentVariable("RL_SESSION");
            if (value != null && value.Contains("RecompLauncher-pgo-")) Environment.SetEnvironmentVariable("RL_SESSION", null);
        }

        private static void Stop()
        {
            Session old;
            lock (Gate) { old = current; current = null; }
            if (old == null) return;
            old.Closed = true;
            // a pipe still waiting for a connection is only released by connecting to it
            try
            {
                using (var wake = new NamedPipeClientStream(".", old.Pipe, PipeDirection.InOut)) wake.Connect(200);
            }
            catch { }
            try { old.Active?.Dispose(); } catch { }
            try { old.Server?.Dispose(); } catch { }
        }

        // ---- the channel ----

        private static NamedPipeServerStream Open(string name)
        {
            return new NamedPipeServerStream(name, PipeDirection.InOut, 2, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        }

        private static void Serve(Session s)
        {
            try
            {
                while (!s.Closed)
                {
                    s.Server.WaitForConnection();
                    if (s.Closed) break;
                    s.Active = s.Server;
                    s.Server = Open(s.Pipe);          // ready before reading, so a reconnect is taken at once
                    using (s.Active)
                    {
                        try { Talk(s); }
                        catch (IOException) { }
                    }
                }
            }
            catch (Exception ex)
            {
                if (!s.Closed) Logger.Warn(ex, "Achievement channel ended");
            }
            finally { try { s.Server.Dispose(); } catch { } }
        }

        private static void Talk(Session s)
        {
            var line = new MemoryStream();
            var buffer = new byte[4096];
            bool over = false;
            int read;
            while (!s.Closed && (read = s.Active.ReadAsync(buffer, 0, buffer.Length).GetAwaiter().GetResult()) > 0)
            {
                for (int i = 0; i < read; i++)
                {
                    if (buffer[i] != (byte)'\n')
                    {
                        if (line.Length < MaxLine) line.WriteByte(buffer[i]);
                        else over = true;
                        continue;
                    }
                    string text = over ? "" : Encoding.UTF8.GetString(line.ToArray()).Trim();
                    line.SetLength(0);
                    over = false;
                    if (text.Length == 0) continue;
                    try
                    {
                        using (var doc = JsonDocument.Parse(text)) Handle(s, doc.RootElement);
                    }
                    catch (IOException) { throw; }
                    catch (Exception ex) { Logger.Warn("Bad line from the game: " + ex.Message); }
                }
            }
        }

        private static void Send(Session s, object message)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message) + "\n");
            s.Active.WriteAsync(bytes, 0, bytes.Length).GetAwaiter().GetResult();
            s.Active.Flush();
        }

        private static void Handle(Session s, JsonElement m)
        {
            string type = Text(m, "t");
            long? id = Number(m, "id");
            if (type == "hello")
            {
                // one recomp holding several games says which one it is
                string said = Text(m, "game");
                if (said != null && said.StartsWith(s.AppId + "--", StringComparison.Ordinal)) s.AppId = said;
                Logger.Info("The game connected: " + s.AppId);
                // No "quiet": the port's own popup stays on, as nothing here shows one.
                SendList(s);
            }
            else if (type == "native_list")
            {
                List<Name> names = Items(Prop(m, "achievements")).Take(1000)
                    .Where(a => Number(a, "id") != null)
                    .Select(a => new Name { Id = Number(a, "id").Value, Title = Text(a, "title"), Description = Text(a, "description") })
                    .ToList();
                if (names.Count > 0) Change(s.DataDir, s.AppId, store => store.Names = names);
            }
            else if (type == "unlock" && id != null)
                Unlock(s, id.Value);
            else if (type == "native" && id != null)
            {
                List<JsonElement> list = Listed(s.AppId);
                JsonElement mapped = list.FirstOrDefault(a => Number(a, "native") == id);
                long real = Number(mapped, "id") ?? id.Value;
                // bigger numbers are something else the game handed out, unless its list names them
                if (real <= 0xFFFF || list.Any(a => Number(a, "id") == real)) Unlock(s, real);
            }
            else if (type == "event")
            {
                string name = Text(m, "name");
                if (name == null) return;
                long? found = Number(Listed(s.AppId).FirstOrDefault(a => Text(a, "event") == name), "id");
                if (found != null) Unlock(s, found.Value);
            }
        }

        /// <summary>Memory rules, only when RecompLauncher already saved this game's list on this PC.</summary>
        private static void SendList(Session s)
        {
            using (var doc = ReadList(s.AppId))
            {
                if (doc == null) return;
                JsonElement root = doc.RootElement;
                // rules read the game's memory, so only on a version they were checked on
                if (Text(root, "console") == "dc" || !VersionOk(Text(root, "versions"), s.Tag)) return;
                var rules = Items(Prop(root, "achievements"))
                    .Where(a => Text(a, "trigger") != null && Number(a, "id") != null)
                    .Select(a => new { id = Number(a, "id").Value, trigger = Text(a, "trigger") })
                    .ToList();
                if (rules.Count == 0) return;
                Store store = Load(s.DataDir, s.AppId);
                Send(s, new
                {
                    t = "list",
                    achievements = rules,
                    unlocked = store.Unlocks.Keys.Select(k => long.Parse(k, CultureInfo.InvariantCulture)).ToList()
                });
            }
        }

        private static void Unlock(Session s, long id)
        {
            string key = id.ToString(CultureInfo.InvariantCulture);
            Change(s.DataDir, s.AppId, store =>
            {
                if (store.Unlocks.ContainsKey(key)) return;
                store.Unlocks[key] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                Logger.Info("Achievement " + key + " unlocked in " + s.AppId);
            });
        }

        // ---- what the overlay shows ----

        /// <summary>This store's achievements when it has more than what was read elsewhere.</summary>
        public static List<AchievementData> Apply(Game game, IPlayniteAPI api, List<AchievementData> other)
        {
            try
            {
                if (game == null) return other;
                // PS4 ports keep their own trophies, whichever library added them
                var ps4 = RecompPs4Trophies.Load(game.PluginId == RecompNiteId ? Find(game, api).Folder : game.InstallDirectory);
                if (ps4.Count > 0)
                {
                    var trophies = ps4.Select(t => new AchievementData
                    {
                        Name = t.Title,
                        Description = t.Description,
                        IsUnlocked = t.Unlocked,
                        UnlockDate = t.At > 0 ? (DateTime?)DateTimeOffset.FromUnixTimeSeconds(t.At).LocalDateTime : null,
                        IconUrl = t.Icon ?? RecompAchievementsSetup.IconFor(Find(game, api).Folder, t.Id) ?? Icon
                    }).ToList();
                    return other.Count == 0 || trophies.Count(a => a.IsUnlocked) > other.Count(a => a.IsUnlocked) ? trophies : other;
                }
                if (game.PluginId != RecompNiteId) return other;
                Dictionary<long, long> unlocks;
                List<Name> rows = Rows(Find(game, api).AppId, DataDir(api), out unlocks, out _);
                if (rows.Count == 0) return other;
                var mine = rows.Select(r =>
                {
                    long at;
                    bool done = unlocks.TryGetValue(r.Id, out at);
                    return new AchievementData
                    {
                        Name = r.Title,
                        Description = r.Description,
                        IsUnlocked = done,
                        UnlockDate = done && at > 0 ? (DateTime?)DateTimeOffset.FromUnixTimeSeconds(at).LocalDateTime : null,
                        IconUrl = r.Picture ?? Icon
                    };
                }).ToList();
                return other.Count == 0 || mine.Count(a => a.IsUnlocked) > other.Count(a => a.IsUnlocked) ? mine : other;
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "Could not read the overlay's recomp achievements");
                return other;
            }
        }

        /// <summary>The list (RecompLauncher's saved one, else the names the game sent) and every known unlock.
        /// Empty when the overlay never recorded anything for the game.</summary>
        private static List<Name> Rows(string appId, string dataDir, out Dictionary<long, long> unlocks, out Store store)
        {
            unlocks = new Dictionary<long, long>();
            store = new Store();
            var rows = new List<Name>();
            // a recomp holding several games keeps one file each; only an unambiguous one is used
            string folder = Path.Combine(dataDir, "PlayniteGameOverlay_recomp");
            if (!File.Exists(StoreFile(dataDir, appId)) && !UnsafeId.IsMatch(appId) && Directory.Exists(folder))
            {
                string[] inside = Directory.GetFiles(folder, appId + "--*.json");
                if (inside.Length == 1) appId = Path.GetFileNameWithoutExtension(inside[0]);
            }
            if (!File.Exists(StoreFile(dataDir, appId)) && RecompListFetch.Saved(appId) == null) return rows;
            store = Load(dataDir, appId);

            foreach (var pair in store.Unlocks) unlocks[long.Parse(pair.Key, CultureInfo.InvariantCulture)] = pair.Value;
            foreach (JsonElement u in RlUnlocks(appId))
            {
                long? id = Number(u, "id");
                if (id != null && !unlocks.ContainsKey(id.Value)) unlocks[id.Value] = Number(u, "at") ?? 0;
            }

            foreach (JsonElement a in Listed(appId))
            {
                long? id = Number(a, "id");
                if (id == null) continue;
                long native = Number(a, "native") ?? id.Value;
                Name name = store.Names.FirstOrDefault(n => n.Id == native);
                rows.Add(new Name
                {
                    Id = id.Value,
                    Picture = RecompListFetch.IconUrl(a),
                    Title = Text(a, "title") ?? name?.Title ?? "Achievement " + id,
                    Description = Text(a, "description") ?? name?.Description ?? ""
                });
            }
            if (rows.Count == 0)
                rows.AddRange(store.Names.Select(n => new Name { Id = n.Id, Title = n.Title ?? "Achievement " + n.Id, Description = n.Description ?? "" }));
            foreach (long id in unlocks.Keys.Where(k => rows.All(r => r.Id != k)).ToList())
                rows.Add(new Name { Id = id, Title = "Achievement " + id, Description = "" });
            return rows;
        }

        // ---- for Playnite Achievements ----

        /// <summary>Writes the list and unlocks where Playnite Achievements looks. True when there was something to write.</summary>
        public static bool Export(Game game, IPlayniteAPI api)
        {
            try
            {
                if (game == null || game.PluginId != RecompNiteId || !game.IsInstalled) return false;
                Install install = Find(game, api);
                var ps4 = RecompPs4Trophies.Load(install.Folder);
                if (ps4.Count > 0)
                {
                    bool written = Write(install.Folder,
                        ps4.Where(t => t.Unlocked).ToDictionary(t => t.Id, t => t.At),
                        JsonSerializer.Serialize(ps4.Select(t => new { id = t.Id, displayName = t.Title, description = t.Description, icon = t.Icon }).ToList()),
                        DataDir(api), install.AppId);
                    // in the background; the next refresh picks it up
                    RecompAchievementsSetup.AddPs4Art(api, game.Name, Path.Combine(install.Folder, "achievements-schema.json"));
                    return written;
                }
                RecompListFetch.Ensure(install.AppId);
                bool seeded = SeedInfamous(install.Folder);
                // its own installs are read by Playnite Achievements from RecompLauncher's files
                if (install.Launcher && IsTester()) return seeded;
                return Export(install.AppId, install.Folder, DataDir(api)) | seeded;
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "Could not export achievements for " + game?.Name);
                return false;
            }
        }

        private static bool Export(string appId, string installFolder, string dataDir)
        {
            if (string.IsNullOrWhiteSpace(installFolder) || !Directory.Exists(installFolder)) return false;
            Dictionary<long, long> unlocks;
            List<Name> rows = Rows(appId, dataDir, out unlocks, out _);
            if (rows.Count == 0) return false;

            return Write(installFolder, unlocks,
                JsonSerializer.Serialize(rows.Select(r => new { id = r.Id, displayName = r.Title, description = r.Description, icon = r.Picture }).ToList()),
                dataDir, appId);
        }

        private static bool Write(string installFolder, Dictionary<long, long> unlocks, string json, string dataDir, string appId)
        {
            string folder = Path.Combine(installFolder, "achievements");
            Directory.CreateDirectory(folder);
            // keep to one unlock file: Playnite Achievements cannot choose between two
            string file = Directory.GetFiles(folder, "*.toml").FirstOrDefault() ?? Path.Combine(folder, "recomp.toml");
            string text = File.Exists(file) ? File.ReadAllText(file) : "[unlocked]\r\n";
            var add = new StringBuilder();
            foreach (var pair in unlocks)
            {
                if (Regex.IsMatch(text, @"(?m)^\s*\[unlocked\.""?" + pair.Key + @"""?\]")) continue;
                add.Append("\r\n[unlocked.").Append(pair.Key).Append("]\r\n");
                if (pair.Value > 0)
                    add.Append("filetime = ").Append(DateTimeOffset.FromUnixTimeSeconds(pair.Value).UtcDateTime.ToFileTimeUtc()).Append("\r\n");
            }
            if (add.Length > 0 || !File.Exists(file)) File.WriteAllText(file, text + add);

            string schema = Path.Combine(installFolder, "achievements-schema.json");
            Store store = Load(dataDir, appId);
            string old = File.Exists(schema) ? File.ReadAllText(schema) : null;
            if (old == null || (old == store.Schema && old != json))
            {
                File.WriteAllText(schema, json);
                Change(dataDir, appId, s => s.Schema = json);
            }
            return true;
        }

        private const string Seed = "# PlayniteGameOverlay: no trophies yet\n";

        /// <summary>
        /// inFAMOUS Second Son (issn_pc): Playnite Achievements has the trophy list built in, but shows nothing
        /// until the port has written its trophy file. An empty one (a comment only) is put there, and taken away
        /// again if the port turns out to use another of its file names.
        /// </summary>
        private static bool SeedInfamous(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder) ||
                !(File.Exists(Path.Combine(folder, "inFAMOUS Second Son.exe")) ||
                  File.Exists(Path.Combine(folder, "Play inFAMOUS Second Son.exe")))) return false;

            string user = Path.Combine(folder, "user");
            string mine = Path.Combine(user, "trophies-CUSA00004.txt");
            bool other = new[] { "00223", "00575", "00897", "01064" }
                .Any(n => File.Exists(Path.Combine(user, "trophies-CUSA" + n + ".txt")));
            if (File.Exists(mine))
            {
                if (!other || File.ReadAllText(mine) != Seed) return false;
                File.Delete(mine);
                return true;
            }
            if (other) return false;
            Directory.CreateDirectory(user);
            File.WriteAllText(mine, Seed);
            return true;
        }

        // ---- files ----

        private static string DataDir(IPlayniteAPI api)
        {
            return api.Paths.ExtensionsDataPath;
        }

        private static string StoreFile(string dataDir, string appId)
        {
            return Path.Combine(dataDir, "PlayniteGameOverlay_recomp", UnsafeId.Replace(appId ?? "", "_") + ".json");
        }

        private static Store Load(string dataDir, string appId)
        {
            lock (Gate)
            {
                try
                {
                    string file = StoreFile(dataDir, appId);
                    if (File.Exists(file)) return JsonSerializer.Deserialize<Store>(File.ReadAllText(file)) ?? new Store();
                }
                catch (Exception ex) { Logger.Warn(ex, "Could not read the achievement store of " + appId); }
                return new Store();
            }
        }

        private static void Change(string dataDir, string appId, Action<Store> change)
        {
            lock (Gate)
            {
                Store store = Load(dataDir, appId);
                change(store);
                string file = StoreFile(dataDir, appId);
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(store));
                if (File.Exists(file)) File.Replace(file + ".tmp", file, null);
                else File.Move(file + ".tmp", file);
            }
        }

        /// <summary>The port RecompNite runs for this game (chosen one, else the one in the game's folder).</summary>
        private static Install Find(Game game, IPlayniteAPI api)
        {
            var found = new Install { AppId = game.GameId, Folder = game.InstallDirectory };
            using (var doc = ReadJson(Path.Combine(api.Paths.ExtensionsDataPath, RecompNiteId.ToString(), "installs.json")))
            {
                if (doc == null) return found;
                string chosen = Text(Prop(doc.RootElement, "Selections"), game.GameId ?? "");
                List<JsonElement> all = Items(Prop(doc.RootElement, "Installs"));
                JsonElement record = all.FirstOrDefault(r => chosen != null && string.Equals(Text(r, "AppId"), chosen, StringComparison.OrdinalIgnoreCase));
                if (record.ValueKind == JsonValueKind.Undefined)
                    record = all.FirstOrDefault(r => SameFolder(Text(r, "Folder"), game.InstallDirectory));
                found.AppId = Text(record, "AppId") ?? chosen ?? found.AppId;
                found.Folder = Text(record, "Folder") ?? found.Folder;
                found.Tag = Text(record, "Tag");
                found.Launcher = Prop(record, "Launcher").ValueKind == JsonValueKind.True;
            }
            return found;
        }

        private static bool SameFolder(string a, string b)
        {
            return !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) &&
                string.Equals(a.TrimEnd('\\', '/'), b.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsTester()
        {
            using (var doc = ReadJson(Path.Combine(RlData, "status.json")))
                return doc != null && Prop(doc.RootElement, "tester").ValueKind == JsonValueKind.True;
        }

        private static JsonDocument ReadList(string appId)
        {
            if (string.IsNullOrEmpty(appId) || UnsafeId.IsMatch(appId)) return null;
            return ReadJson(Path.Combine(RlData, "dev-lists", appId + ".json")) ?? ReadJson(Path.Combine(RlData, "lists", appId + ".json"))
                ?? (RecompListFetch.Saved(appId) == null ? null : ReadJson(RecompListFetch.Saved(appId)));
        }

        private static List<JsonElement> Listed(string appId)
        {
            using (var doc = ReadList(appId))
                return doc == null ? new List<JsonElement>()
                    : Items(Prop(doc.RootElement, "achievements")).Select(e => e.Clone()).ToList();
        }

        private static List<JsonElement> RlUnlocks(string appId)
        {
            using (var doc = ReadJson(Path.Combine(RlData, "store.json")))
                return doc == null ? new List<JsonElement>()
                    : Items(Prop(doc.RootElement, "unlocks"))
                        .Where(u => Text(u, "game") == appId && Prop(u, "test").ValueKind != JsonValueKind.True)
                        .Select(e => e.Clone()).ToList();
        }

        /// <summary>RecompLauncher's "versions" spec: "" or "*", or alternatives of &gt;= &lt;= &gt; &lt; = and x wildcards.</summary>
        private static bool VersionOk(string spec, string tag)
        {
            if (string.IsNullOrWhiteSpace(spec) || spec.Trim() == "*") return true;
            int[] have = Version(tag);
            return spec.Split(new[] { ',', '|' }, StringSplitOptions.RemoveEmptyEntries).Where(a => a.Trim().Length > 0).Any(alternative =>
                alternative.Split((char[])null, StringSplitOptions.RemoveEmptyEntries).All(one =>
                {
                    string op = new[] { ">=", "<=", ">", "<", "=" }.FirstOrDefault(o => one.StartsWith(o, StringComparison.Ordinal));
                    string value = op == null ? one : one.Substring(op.Length);
                    if (value.IndexOfAny(new[] { 'x', 'X', '*' }) >= 0)
                    {
                        string[] want = value.TrimStart('v', 'V').Split('.');
                        string[] parts = (tag ?? "").Trim().TrimStart('v', 'V').Split('.', '-');
                        return want.Select((w, i) => w == "x" || w == "X" || w == "*" || (i < parts.Length && parts[i] == w)).All(ok => ok);
                    }
                    int[] wanted = Version(value);
                    int order = 0;
                    for (int i = 0; i < 4 && order == 0; i++) order = have[i].CompareTo(wanted[i]);
                    if (op == ">=") return order >= 0;
                    if (op == "<=") return order <= 0;
                    if (op == ">") return order > 0;
                    if (op == "<") return order < 0;
                    return have[0] == wanted[0] && have[1] == wanted[1] && have[2] == wanted[2];
                }));
        }

        private static int[] Version(string text)
        {
            var parts = new int[4];
            MatchCollection numbers = Regex.Matches(text ?? "", "[0-9]+");
            for (int i = 0; i < Math.Min(4, numbers.Count); i++) int.TryParse(numbers[i].Value, out parts[i]);
            return parts;
        }

        private static JsonDocument ReadJson(string file)
        {
            try
            {
                var info = new FileInfo(file);
                if (!info.Exists || info.Length > 16L * 1024 * 1024) return null;
                using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream))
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
            JsonElement v = Prop(obj, name);
            double d;
            if (v.ValueKind == JsonValueKind.Number) d = v.GetDouble();
            else if (v.ValueKind != JsonValueKind.String ||
                     !double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return null;
            return d >= 0 && d < long.MaxValue ? (long?)Math.Floor(d) : null;
        }
    }
}
