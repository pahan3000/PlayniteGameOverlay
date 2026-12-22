using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Playnite.SDK.Models;

namespace PlayniteGameOverlay
{
    /// <summary>
    /// Folder-guessing fallback for recompilations and unofficial PC ports (PCSX2 / shadPS4 style recomps,
    /// "NinjaGaiden2-recomp", "Zelda64Recompiled", "ShadowOfTheColossus-PC", ...). These are not in the Ludusavi manifest
    /// and do not use the usual "saves" / "config" folder names, so the generic guess in GuessSaveAndConfig finds nothing.
    /// For games managed by the RecompNite add-on, RecompNiteLocations asks the port's own manifest first and only
    /// falls back to this file for whatever is still missing.
    /// Only folders that exist are returned. Remove this file (and the hooks in PlayniteGameOverlay.cs) to go back
    /// to the old behaviour.
    /// </summary>
    internal static class RecompLocations
    {
        // Folders that hold saves in recomp layouts. "memcards" before "mc0": it is the parent of the card folders.
        private static readonly string[] SaveDirs =
            { "memcards", "memcard", "memory_cards", "mc0", "user", "savedata", "save_data", "saves", "save", "savegames" };

        // Inside a "user" folder (shadPS4 style) the real saves are usually one level down.
        private static readonly string[] SaveSubDirs =
            { "savedata", "saves", "save", "savegames", "savegame", "save_data" };

        private static readonly string[] ConfigExts = { ".ini", ".toml", ".cfg", ".conf", ".yaml", ".yml" };

        // .json is only a settings file when it is named like one ("config.json", "graphics.json" ...); other .json files
        // in a game folder are data. Only used when the caller asks for it, so emulator lookups behave as before.
        private static readonly HashSet<string> JsonConfigStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "config", "configs", "settings", "options", "preferences", "prefs", "general", "graphics", "controls",
            "input", "inputs", "keybinds", "sound", "audio", "video", "gameplay", "recomp", "launcher"
        };

        // Config-looking files that belong to tools around the game, not to the game itself.
        private static readonly HashSet<string> NotGameConfig = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "reshade", "reshadepreset", "reshadepresets", "desktop", "dxvk", "d3d8", "d3d9", "d3d11", "dxgi",
            "steam_appid", "nvngx", "optiscaler", "fakenvapi", "unins000", "version", "autorun"
        };

        // Folders the game exe often lives in; the real game root is then the parent.
        private static readonly HashSet<string> ExeSubDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "bin", "bin64", "binaries", "win64", "x64", "release"
        };

        // Per-user folder names too generic to mean "this game's data".
        private static readonly HashSet<string> GenericFolderKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "game", "games", "common", "data", "bin", "release", "debug", "build", "app", "apps", "program", "programs",
            "steam", "microsoft", "windows", "temp", "cache", "packages", "google", "mozilla", "nvidia", "intel", "amd",
            "unity", "unreal", "playnite", "emulators", "mods", "roms", "recomp", "recompiled", "recompnite", "launcher"
        };

        // Trailing words recomp folders add to the original game name ("Zelda64Recompiled" -> "zelda64").
        private static readonly Regex RecompSuffix =
            new Regex("(recompiled|recomp|decomp|native|port|pc|remastered)$", RegexOptions.Compiled);

        /// <summary>
        /// Candidate game root folders: the install directory, the "recompdata" folder inside it (RecompLauncher's
        /// {data}), then the folder of the play action's program (and its parent when that is a "bin"-like folder),
        /// for games whose install directory is empty.
        /// </summary>
        public static List<string> Roots(Game g, string install, Func<string, string> expand)
        {
            var roots = new List<string>();
            Action<string> add = p =>
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(p)) return;
                    p = p.Trim().TrimEnd('\\', '/');
                    if (p.Length < 4 || !Directory.Exists(p)) return;   // never a drive root
                    if (!roots.Contains(p, StringComparer.OrdinalIgnoreCase)) roots.Add(p);
                }
                catch { }
            };

            add(install);
            try { if (!string.IsNullOrWhiteSpace(install)) add(Path.Combine(install, "recompdata")); } catch { }
            string exe = PlayExePath(g, install, expand);
            if (exe != null)
            {
                try
                {
                    string dir = Path.GetDirectoryName(exe);
                    add(dir);
                    if (!string.IsNullOrEmpty(dir) && ExeSubDirs.Contains(Path.GetFileName(dir.TrimEnd('\\', '/'))))
                        add(Path.GetDirectoryName(dir.TrimEnd('\\', '/')));
                }
                catch { }
            }
            return roots;
        }

        private static string PlayExePath(Game g, string install, Func<string, string> expand)
        {
            try
            {
                var action = g?.GameActions?.FirstOrDefault(a => a != null && a.IsPlayAction && a.Type == GameActionType.File);
                if (action == null || string.IsNullOrWhiteSpace(action.Path)) return null;
                string p = expand != null ? expand(action.Path) : action.Path;
                if (string.IsNullOrWhiteSpace(p)) return null;
                if (!Path.IsPathRooted(p))
                {
                    string wd = expand != null ? expand(action.WorkingDir ?? "") : (action.WorkingDir ?? "");
                    if (string.IsNullOrWhiteSpace(wd)) wd = install ?? "";
                    if (string.IsNullOrWhiteSpace(wd)) return null;
                    p = Path.Combine(wd, p);
                }
                return Path.IsPathRooted(p) ? p : null;
            }
            catch { return null; }
        }

        /// <summary>
        /// Per-user folders (AppData\Local, AppData\Roaming, Documents, Saved Games ...) named after the game: the play
        /// exe ("Zelda64Recompiled.exe" -> %LOCALAPPDATA%\Zelda64Recompiled), the install folder, its version-less parent
        /// and the game's name. Many recomps keep saves and settings there instead of next to the exe.
        /// </summary>
        public static List<string> AppDataRoots(Game g, string install, Func<string, string> expand)
        {
            var found = new List<string>();
            try
            {
                var keys = new List<string>();
                Action<string, int> add = (name, minLen) =>
                {
                    string k = NormKey(name);
                    if (k.Length >= minLen && !GenericFolderKeys.Contains(k) && !keys.Contains(k)) keys.Add(k);
                    string stripped = RecompSuffix.Replace(k, "");
                    if (stripped.Length >= Math.Max(minLen, 5) && !GenericFolderKeys.Contains(stripped) && !keys.Contains(stripped))
                        keys.Add(stripped);
                };

                string exe = PlayExePath(g, install, expand);
                if (exe != null) add(Path.GetFileNameWithoutExtension(exe), 4);
                if (!string.IsNullOrEmpty(install))
                {
                    string trimmed = install.TrimEnd('\\', '/');
                    add(Path.GetFileName(trimmed), 6);
                    try
                    {
                        // Ports are often unpacked into a versioned folder ("ng2recomp-v1.0.21\NinjaGaiden2"): the parent without the version.
                        string parent = Path.GetFileName(Path.GetDirectoryName(trimmed) ?? "");
                        parent = Regex.Replace(parent ?? "", @"[-_ .]*v?\d+(\.\d+)+.*$", "");
                        add(parent, 6);
                    }
                    catch { }
                }
                add(g?.Name, 4);
                if (keys.Count == 0) return found;

                var folders = AppDataFolders();
                foreach (string key in keys)
                {
                    foreach (var f in folders)
                    {
                        if (f.Key == key && !found.Contains(f.Value, StringComparer.OrdinalIgnoreCase))
                            found.Add(f.Value);
                    }
                }
            }
            catch { }
            return found;
        }

        /// <summary>
        /// Save and config folder for a recomp / port layout. Either result may be null. <paramref name="appDataRoots"/>
        /// (from <see cref="AppDataRoots"/>) are searched after the game folders, and an AppData folder with no recognisable
        /// save subfolder is used as the save folder itself when nothing better exists.
        /// </summary>
        public static void Guess(IEnumerable<string> roots, out string save, out string cfg, IEnumerable<string> appDataRoots = null)
        {
            save = null; cfg = null;
            var all = new List<string>();
            if (roots != null) all.AddRange(roots);
            var appData = appDataRoots != null ? appDataRoots.ToList() : new List<string>();
            all.AddRange(appData);

            foreach (var root in all)
            {
                try
                {
                    if (save == null) save = FindSave(root);
                    if (cfg == null) cfg = FindConfig(root, save);
                    if (save != null && cfg != null) return;
                }
                catch { }
            }

            // Nothing recognisable inside the per-user folder: the folder itself is the best answer for "where are my saves".
            if (save == null && appData.Count > 0) save = appData[0];
            if (cfg == null && save != null && HasGameConfigFile(save, true)) cfg = save;
        }

        private static string FindSave(string root)
        {
            foreach (var name in SaveDirs)
            {
                string d = Path.Combine(root, name);
                if (!Directory.Exists(d)) continue;
                if (string.Equals(name, "user", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var sub in SaveSubDirs)
                    {
                        string s = Path.Combine(d, sub);
                        if (Directory.Exists(s)) return s;
                    }
                }
                return d;
            }
            return null;
        }

        private static string FindConfig(string root, string save)
        {
            if (HasGameConfigFile(root, true)) return root;
            if (save != null && HasGameConfigFile(save, true)) return save;
            // A "user" folder next to the game often keeps the config one level above its savedata folder.
            try
            {
                string user = Path.Combine(root, "user");
                if (Directory.Exists(user) && HasGameConfigFile(user, true)) return user;
            }
            catch { }
            // A "config" / "settings" subfolder that actually holds files.
            foreach (var name in new[] { "config", "configs", "settings" })
            {
                try
                {
                    string d = Path.Combine(root, name);
                    if (Directory.Exists(d) && Directory.EnumerateFileSystemEntries(d).Any()) return d;
                }
                catch { }
            }
            return null;
        }

        /// <summary>True when the folder itself holds an .ini / .toml / .cfg ... that looks like the game's own settings.</summary>
        internal static bool HasGameConfigFile(string folder) => HasGameConfigFile(folder, false);

        /// <summary>As above; <paramref name="allowJson"/> also accepts "config.json", "settings.json", "graphics.json" ...</summary>
        internal static bool HasGameConfigFile(string folder, bool allowJson)
        {
            try
            {
                if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return false;
                foreach (var f in Directory.EnumerateFiles(folder))
                {
                    var ext = Path.GetExtension(f);
                    var stem = Path.GetFileNameWithoutExtension(f);
                    if (NotGameConfig.Contains(stem)) continue;
                    if (ConfigExts.Contains(ext, StringComparer.OrdinalIgnoreCase)) return true;
                    if (allowJson && string.Equals(ext, ".json", StringComparison.OrdinalIgnoreCase) && JsonConfigStems.Contains(stem))
                        return true;
                }
            }
            catch { }
            return false;
        }

        // ---- per-user folder listing (shared, refreshed every 10 minutes) ----

        private static readonly object AppDataLock = new object();
        private static List<KeyValuePair<string, string>> _appDataFolders;
        private static DateTime _appDataListedUtc;

        private static string NormKey(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.ToLowerInvariant().Replace("&", "and");
            return Regex.Replace(s, "[^a-z0-9]", "");
        }

        private static List<KeyValuePair<string, string>> AppDataFolders()
        {
            lock (AppDataLock)
            {
                if (_appDataFolders != null && (DateTime.UtcNow - _appDataListedUtc).TotalMinutes < 10)
                    return _appDataFolders;
                var list = new List<KeyValuePair<string, string>>();
                try
                {
                    string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                    var bases = new List<string>
                    {
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                        Path.Combine(docs, "My Games"),
                        docs,
                        Path.Combine(profile, "Saved Games"),
                        Path.Combine(profile, "AppData", "LocalLow")
                    };
                    foreach (var b in bases)
                    {
                        try
                        {
                            if (string.IsNullOrEmpty(b) || !Directory.Exists(b)) continue;
                            foreach (var d in Directory.EnumerateDirectories(b))
                            {
                                string key = NormKey(Path.GetFileName(d));
                                if (key.Length > 0) list.Add(new KeyValuePair<string, string>(key, d));
                                string stripped = RecompSuffix.Replace(key, "");
                                if (stripped.Length >= 5 && stripped != key)
                                    list.Add(new KeyValuePair<string, string>(stripped, d));
                            }
                        }
                        catch { }
                    }
                }
                catch { }
                _appDataFolders = list;
                _appDataListedUtc = DateTime.UtcNow;
                return list;
            }
        }
    }
}
