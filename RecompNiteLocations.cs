using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Playnite.SDK;
using Playnite.SDK.Models;

namespace PlayniteGameOverlay
{
    /// <summary>
    /// Save / config folders for games managed by the RecompNite add-on (https://github.com/aHuddini/RecompNite).
    ///
    /// RecompNite already knows where every port keeps its data: its install records say where the game lives, and the
    /// RecompLauncher catalog it caches lists each port's "saves" patterns and its "open folder" buttons ("folders" /
    /// "actions"). This reads those files (read only) instead of guessing folder names:
    ///   1. installs.json            -> which port a Playnite game follows, where it is installed, a player-chosen save folder
    ///   2. catalog (cache / bundled) -> the port's save patterns and folder buttons, with {install} {data} {config} ... filled in
    ///   3. RecompLocations          -> the old folder-name guess, only for whatever is still missing
    ///
    /// RecompNite sets each game's platform to the original console (N64, PS2 ...), so these games must be recognised by
    /// their library plugin id before the "is it a PC game / does it use an emulator" checks. Never throws; only folders
    /// that exist are returned. Remove this file (and the hook in ResolveSaveAndConfig) to go back to the old behaviour.
    /// </summary>
    internal static class RecompNiteLocations
    {
        private static readonly Guid PluginId = new Guid("6fd4556b-d593-4b98-b932-c8c149fcb888");

        // The two addresses RecompNite fetches the catalog from; its cache file is named after the SHA-1 of the address.
        private static readonly string[] CatalogUrls =
        {
            "https://recomplauncher.com/pc-catalog.json",
            "https://raw.githubusercontent.com/aHuddini/RecompNite/catalog-mirror/pc-catalog.json"
        };

        private static readonly Regex Token =
            new Regex(@"\{(install|data|game|input:game|documents|local|config|appdata|home)\}", RegexOptions.Compiled);

        private static readonly Regex ConfigKey =
            new Regex(@"config|setting|option|pref|\bini\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex SaveKey =
            new Regex("^(saves?|save_?data|save_?games?)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static bool IsRecompNiteGame(Game g)
        {
            try { return g != null && g.PluginId == PluginId; }
            catch { return false; }
        }

        // ---- what RecompNite remembers about one game ----

        private sealed class InstallInfo
        {
            public string AppId;
            public string Folder;
            public string GameFile;
            public string SaveFolder;
        }

        private sealed class Candidate
        {
            public string Path;
            public string If;
        }

        private sealed class PortInfo
        {
            public readonly List<string> Saves = new List<string>();
            public readonly Dictionary<string, List<Candidate>> Folders =
                new Dictionary<string, List<Candidate>>(StringComparer.OrdinalIgnoreCase);
            // "Open Config Folder" style buttons: label -> key into Folders
            public readonly List<KeyValuePair<string, string>> Actions = new List<KeyValuePair<string, string>>();
        }

        private sealed class Ctx
        {
            public string Install, Data, Game, Documents, Local, Roaming, Home;
        }

        /// <summary>
        /// Save and config folder of a RecompNite game. Either result may be null. <paramref name="installDir"/> is the
        /// game's own InstallDirectory, used when RecompNite has no record of it.
        /// </summary>
        public static void Resolve(Game g, IPlayniteAPI api, string installDir, out string save, out string cfg)
        {
            save = null; cfg = null;
            try
            {
                string dataDir = Path.Combine(api.Paths.ExtensionsDataPath, PluginId.ToString());
                InstallInfo rec = ReadInstall(dataDir, g);

                string install = !string.IsNullOrWhiteSpace(rec?.Folder) ? rec.Folder : installDir;
                if (string.IsNullOrWhiteSpace(install) || !Directory.Exists(install)) install = installDir;
                var ctx = MakeCtx(install, rec?.GameFile);

                PortInfo port = null;
                var ports = LoadPorts(api, dataDir);
                if (ports != null)
                {
                    if (rec?.AppId != null) ports.TryGetValue(rec.AppId, out port);
                    if (port == null && !string.IsNullOrEmpty(g.GameId)) ports.TryGetValue(g.GameId, out port);
                }

                if (port != null)
                {
                    // 1. The port's own "open the save folder" button, then its backup patterns.
                    foreach (var kv in port.Folders)
                    {
                        if (!SaveKey.IsMatch(kv.Key)) continue;
                        save = PickCandidate(kv.Value, ctx);
                        if (save != null) break;
                    }
                    if (save == null)
                        foreach (string pattern in port.Saves)
                        {
                            save = ExistingFolder(Expand(pattern, ctx), ctx);
                            if (save != null) break;
                        }

                    // 2. The port's settings button: a folder key (or a button labelled) config / settings / options.
                    foreach (var a in port.Actions)
                    {
                        if (!ConfigKey.IsMatch(a.Key) && !ConfigKey.IsMatch(a.Value)) continue;
                        List<Candidate> cands;
                        if (!port.Folders.TryGetValue(a.Value, out cands) || SaveKey.IsMatch(a.Value)) continue;
                        cfg = PickCandidate(cands, ctx);
                        if (cfg != null) break;
                    }
                    if (cfg == null)
                        foreach (var kv in port.Folders)
                        {
                            if (SaveKey.IsMatch(kv.Key) || !ConfigKey.IsMatch(kv.Key)) continue;
                            cfg = PickCandidate(kv.Value, ctx);
                            if (cfg != null) break;
                        }
                }

                // The folder the player picked in RecompNite ("where does this game keep its saves"), used by RecompNite
                // itself only when the catalog has nothing usable.
                if (save == null && !string.IsNullOrWhiteSpace(rec?.SaveFolder))
                    save = ExistingFolder(rec.SaveFolder, ctx);

                // Same-name folder guess for whatever the catalog could not answer.
                if (save == null || cfg == null)
                {
                    var roots = new List<string>();
                    if (!string.IsNullOrWhiteSpace(ctx.Install) && Directory.Exists(ctx.Install)) roots.Add(ctx.Install);
                    if (!string.IsNullOrWhiteSpace(ctx.Data) && Directory.Exists(ctx.Data)) roots.Add(ctx.Data);
                    if (save != null) roots.Add(save);
                    string rs, rc;
                    RecompLocations.Guess(roots,
                        out rs, out rc,
                        RecompLocations.AppDataRoots(g, ctx.Install, v => SafeExpand(api, g, v)));
                    if (save == null) save = rs;
                    if (cfg == null) cfg = rc;
                }
            }
            catch { }
        }

        // ---- RecompNite's installs.json ----

        private static InstallInfo ReadInstall(string dataDir, Game g)
        {
            try
            {
                string file = Path.Combine(dataDir, "installs.json");
                if (!File.Exists(file)) return null;
                using (var doc = JsonDocument.Parse(File.ReadAllText(file)))
                {
                    JsonElement root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) return null;

                    string appId = null;
                    JsonElement sel;
                    if (!string.IsNullOrEmpty(g.GameId) && root.TryGetProperty("Selections", out sel) && sel.ValueKind == JsonValueKind.Object)
                    {
                        JsonElement chosen;
                        if (sel.TryGetProperty(g.GameId, out chosen) && chosen.ValueKind == JsonValueKind.String)
                            appId = chosen.GetString();
                    }

                    JsonElement installs;
                    if (!root.TryGetProperty("Installs", out installs) || installs.ValueKind != JsonValueKind.Array) return null;

                    InstallInfo byFolder = null;
                    foreach (JsonElement r in installs.EnumerateArray())
                    {
                        if (r.ValueKind != JsonValueKind.Object) continue;
                        var info = new InstallInfo
                        {
                            AppId = Str(r, "AppId"),
                            Folder = Str(r, "Folder"),
                            GameFile = Str(r, "GameFilePath"),
                            SaveFolder = Str(r, "SaveFolder")
                        };
                        if (appId != null && string.Equals(info.AppId, appId, StringComparison.OrdinalIgnoreCase)) return info;
                        if (byFolder == null && !string.IsNullOrEmpty(info.Folder) && !string.IsNullOrEmpty(g.InstallDirectory) &&
                            SamePath(info.Folder, g.InstallDirectory))
                            byFolder = info;
                    }
                    return byFolder;
                }
            }
            catch { return null; }
        }

        // ---- the catalog (RecompNite's cached copy, else the one shipped with the add-on) ----

        private static readonly object CatalogLock = new object();
        private static Dictionary<string, PortInfo> _ports;
        private static string _portsKey;

        private static string FindCatalogFile(IPlayniteAPI api, string dataDir)
        {
            try
            {
                // Newest cached copy wins.
                string best = null;
                DateTime bestTime = DateTime.MinValue;
                foreach (string url in CatalogUrls)
                {
                    string f = Path.Combine(dataDir, "cache", Sha1Hex(url) + ".body");
                    if (!File.Exists(f)) continue;
                    DateTime t = File.GetLastWriteTimeUtc(f);
                    if (best == null || t > bestTime) { best = f; bestTime = t; }
                }
                if (best != null) return best;

                // The snapshot packaged with the add-on: <Extensions>\<folder>\catalog\pc-catalog.json
                string extensions = Path.Combine(api.Paths.ConfigurationPath, "Extensions");
                if (Directory.Exists(extensions))
                {
                    foreach (string dir in Directory.EnumerateDirectories(extensions))
                    {
                        if (!File.Exists(Path.Combine(dir, "RecompNite.dll"))) continue;
                        string snap = Path.Combine(dir, "catalog", "pc-catalog.json");
                        if (File.Exists(snap)) return snap;
                    }
                }
            }
            catch { }
            return null;
        }

        private static Dictionary<string, PortInfo> LoadPorts(IPlayniteAPI api, string dataDir)
        {
            string file = FindCatalogFile(api, dataDir);
            if (file == null) return null;
            string key;
            try
            {
                var fi = new FileInfo(file);
                key = file + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks;
            }
            catch { return null; }

            lock (CatalogLock)
            {
                if (_ports != null && _portsKey == key) return _ports;

                var ports = new Dictionary<string, PortInfo>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    // About 11 MB of JSON, so it is read once and only the save / folder parts of each port are kept.
                    using (var doc = JsonDocument.Parse(File.ReadAllText(file)))
                    {
                        JsonElement apps;
                        if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                            doc.RootElement.TryGetProperty("apps", out apps) && apps.ValueKind == JsonValueKind.Array)
                        {
                            foreach (JsonElement app in apps.EnumerateArray())
                            {
                                try
                                {
                                    if (app.ValueKind != JsonValueKind.Object) continue;
                                    string id = Str(app, "id");
                                    JsonElement launcher;
                                    if (string.IsNullOrEmpty(id) || !app.TryGetProperty("launcher", out launcher) ||
                                        launcher.ValueKind != JsonValueKind.Object) continue;
                                    var info = ReadPort(launcher);
                                    if (info != null) ports[id] = info;
                                }
                                catch { }
                            }
                        }
                    }
                }
                catch { return _ports; }   // keep the last good copy when the file is half-written

                _ports = ports;
                _portsKey = key;
                return _ports;
            }
        }

        private static PortInfo ReadPort(JsonElement launcher)
        {
            var info = new PortInfo();
            JsonElement el;
            if (launcher.TryGetProperty("saves", out el)) info.Saves.AddRange(StringList(el));

            JsonElement folders;
            if (launcher.TryGetProperty("folders", out folders) && folders.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in folders.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.Array) continue;
                    var list = new List<Candidate>();
                    foreach (JsonElement c in prop.Value.EnumerateArray())
                    {
                        if (c.ValueKind != JsonValueKind.Object) continue;
                        string path = Str(c, "path");
                        if (string.IsNullOrWhiteSpace(path)) continue;
                        list.Add(new Candidate { Path = path, If = Str(c, "if") });
                    }
                    if (list.Count > 0) info.Folders[prop.Name] = list;
                }
            }

            JsonElement actions;
            if (launcher.TryGetProperty("actions", out actions) && actions.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement a in actions.EnumerateArray())
                {
                    if (a.ValueKind != JsonValueKind.Object) continue;
                    string label = Str(a, "label"), open = Str(a, "open");
                    if (!string.IsNullOrWhiteSpace(label) && !string.IsNullOrWhiteSpace(open))
                        info.Actions.Add(new KeyValuePair<string, string>(label, open));
                }
            }

            return info.Saves.Count == 0 && info.Folders.Count == 0 ? null : info;
        }

        // ---- placeholders and folders ----

        private static Ctx MakeCtx(string install, string gameFile)
        {
            string inst = string.IsNullOrWhiteSpace(install) ? null : install.TrimEnd('\\', '/');
            return new Ctx
            {
                Install = inst,
                Data = inst == null ? null : inst + "\\recompdata",
                Game = gameFile,
                Documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                Local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            };
        }

        /// <summary>The template with {install} {data} {game} {documents} {local} {config} {appdata} {home} filled in; null when one cannot be.</summary>
        private static string Expand(string template, Ctx c)
        {
            if (string.IsNullOrWhiteSpace(template)) return null;
            bool failed = false;
            string s = Token.Replace(template, m =>
            {
                string v;
                switch (m.Groups[1].Value)
                {
                    case "install": v = c.Install; break;
                    case "data": v = c.Data; break;
                    case "game":
                    case "input:game": v = c.Game; break;
                    case "documents": v = c.Documents; break;
                    case "local": v = c.Local; break;
                    case "config":
                    case "appdata": v = c.Roaming; break;
                    default: v = c.Home; break;
                }
                if (string.IsNullOrWhiteSpace(v)) failed = true;
                return v ?? "";
            });
            if (failed || s.IndexOf('{') >= 0 || s.IndexOf('}') >= 0) return null;
            return s.Replace('/', '\\');
        }

        /// <summary>
        /// The existing folder a resolved path stands for: the folder itself, the folder holding a file, or, for a "*",
        /// the folder above the part with the wildcard. Only local drive paths inside the install folder, Documents,
        /// AppData or the user's home qualify; a drive root or one of those bases on its own is too broad.
        /// </summary>
        private static string ExistingFolder(string path, Ctx c)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path)) return null;
                path = path.Replace('/', '\\');
                int star = path.IndexOf('*');
                if (star >= 0)
                {
                    int cut = path.LastIndexOf('\\', star);
                    if (cut <= 2) return null;
                    path = path.Substring(0, cut);
                }
                if (path.Length < 4 || !char.IsLetter(path[0]) || path[1] != ':' || path[2] != '\\') return null;   // local drive paths only, never UNC

                string full = Path.GetFullPath(path).TrimEnd('\\');
                if (full.Length <= 3) return null;
                if (!IsAllowed(full, c)) return null;

                if (Directory.Exists(full)) return full;
                if (File.Exists(full)) return Path.GetDirectoryName(full);
            }
            catch { }
            return null;
        }

        private static bool IsAllowed(string full, Ctx c)
        {
            // The install folder itself is fine ("portable" ports). The other bases are only fine as a parent.
            if (!string.IsNullOrWhiteSpace(c.Install) && Inside(c.Install, full, true)) return true;
            foreach (string b in new[] { c.Documents, c.Local, c.Roaming, c.Home })
                if (!string.IsNullOrWhiteSpace(b) && Inside(b, full, false)) return true;
            return false;
        }

        private static bool Inside(string folder, string path, bool orEqual)
        {
            string f = folder.TrimEnd('\\', '/');
            string p = path.TrimEnd('\\', '/');
            if (orEqual && string.Equals(f, p, StringComparison.OrdinalIgnoreCase)) return true;
            return p.Length > f.Length + 1 && p.StartsWith(f + "\\", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>First candidate whose "if" file / folder exists and whose folder exists.</summary>
        private static string PickCandidate(List<Candidate> cands, Ctx c)
        {
            foreach (var cand in cands)
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(cand.If))
                    {
                        string test = Expand(cand.If, c);
                        if (test == null || !(Directory.Exists(test) || File.Exists(test))) continue;
                    }
                    string folder = ExistingFolder(Expand(cand.Path, c), c);
                    if (folder != null) return folder;
                }
                catch { }
            }
            return null;
        }

        // ---- small helpers ----

        private static string Str(JsonElement obj, string name)
        {
            JsonElement v;
            return obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() : null;
        }

        // the catalog publishes either one string or a list of them
        private static IEnumerable<string> StringList(JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.String)
            {
                string s = el.GetString();
                if (!string.IsNullOrWhiteSpace(s)) yield return s;
            }
            else if (el.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement x in el.EnumerateArray())
                {
                    if (x.ValueKind != JsonValueKind.String) continue;
                    string s = x.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) yield return s;
                }
            }
        }

        private static string Sha1Hex(string s)
        {
            using (var sha = SHA1.Create())
            {
                var sb = new StringBuilder();
                foreach (byte b in sha.ComputeHash(Encoding.UTF8.GetBytes(s))) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        private static bool SamePath(string a, string b)
        {
            try
            {
                return string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private static string SafeExpand(IPlayniteAPI api, Game g, string value)
        {
            try { return api.ExpandGameVariables(g, value); }
            catch { return value; }
        }
    }
}
