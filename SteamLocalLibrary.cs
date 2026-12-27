using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace PlayniteGameOverlay
{
    internal sealed class SteamLocalGame
    {
        public uint AppId;
        public string Name;
        public bool Installed;
        public string InstallDir;
        public ulong SizeOnDisk;
        public long LastPlayed;      // unix seconds
        public ulong PlaytimeMinutes;
        public string CoverPath;
    }

    /// <summary>
    /// Reads the Steam library from the files the Steam client keeps on this PC.
    /// Read-only and offline: no login, no API key, no network requests.
    /// </summary>
    internal static class SteamLocalLibrary
    {
        private sealed class Node : Dictionary<string, object>
        {
            public Node() : base(StringComparer.OrdinalIgnoreCase) { }
            public Node Child(string key) { object v; return TryGetValue(key, out v) ? v as Node : null; }
            public string Str(string key) { object v; return TryGetValue(key, out v) ? v as string : null; }
            public ulong Num(string key) { ulong n; return ulong.TryParse(Str(key), out n) ? n : 0; }
        }

        /// <summary>What happened to each Steam file in the last scan. Holds no account ids.</summary>
        public static readonly List<string> Report = new List<string>();

        /// <summary>Reads a file even while Steam has it open for writing.</summary>
        public static byte[] ReadShared(string path)
        {
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var memory = new MemoryStream())
            {
                file.CopyTo(memory);
                return memory.ToArray();
            }
        }

        public static void Note(string path, string what)
        {
            Report.Add(Path.GetFileName(path) + ": " + what);
        }

        /// <param name="unnamed">Apps Steam has no saved details for on this PC.</param>
        public static List<SteamLocalGame> Scan(IEnumerable<string> roots, out int unnamed)
        {
            unnamed = 0;
            Report.Clear();
            var installed = new Dictionary<uint, SteamLocalGame>();
            var known = new HashSet<uint>();
            var art = new HashSet<uint>();
            var config = new HashSet<uint>();
            var tools = new HashSet<uint> { 228980, 1070560, 1391110, 1628350 };
            var played = new Dictionary<uint, long>();
            var minutes = new Dictionary<uint, ulong>();
            var rootList = roots.ToList();

            foreach (var root in rootList)
            {
                foreach (var lib in LibraryDirs(root))
                {
                    foreach (var file in Safe(() => Directory.GetFiles(lib, "appmanifest_*.acf")))
                    {
                        var app = ReadVdf(file)?.Child("AppState");
                        uint id;
                        if (app == null || !uint.TryParse(app.Str("appid"), out id) || id == 0) continue;
                        string name = app.Str("name") ?? "";
                        if (IsTool(name)) { tools.Add(id); continue; }
                        known.Add(id);
                        if ((app.Num("StateFlags") & 4) == 0 || name.Length == 0 || installed.ContainsKey(id)) continue;
                        // No folder under "common" means a soundtrack or a broken install.
                        var dir = Path.Combine(lib, "common", app.Str("installdir") ?? "");
                        if (string.IsNullOrEmpty(app.Str("installdir")) || !Directory.Exists(dir)) continue;
                        installed[id] = new SteamLocalGame
                        {
                            AppId = id,
                            Name = CleanName(name),
                            Installed = true,
                            InstallDir = dir,
                            SizeOnDisk = app.Num("SizeOnDisk"),
                            LastPlayed = (long)app.Num("LastPlayed")
                        };
                    }
                }

                // Artwork cache: both "<id>\..." folders and the older "<id>_name.jpg" files.
                foreach (var entry in Safe(() => Directory.GetFileSystemEntries(Path.Combine(root, "appcache", "librarycache"))))
                {
                    uint id;
                    var digits = new string(Path.GetFileName(entry).TakeWhile(char.IsDigit).ToArray());
                    if (uint.TryParse(digits, out id)) { known.Add(id); art.Add(id); }
                }

                // Each Steam account that has signed in on this PC.
                foreach (var user in Safe(() => Directory.GetDirectories(Path.Combine(root, "userdata"))))
                {
                    var apps = ReadVdf(Path.Combine(user, "config", "localconfig.vdf"))?
                        .Child("UserLocalConfigStore")?.Child("Software")?.Child("Valve")?.Child("Steam")?.Child("apps");
                    if (apps == null) continue;
                    foreach (var pair in apps)
                    {
                        uint id;
                        var app = pair.Value as Node;
                        if (app == null || !uint.TryParse(pair.Key, out id)) continue;
                        known.Add(id);
                        config.Add(id);
                        long last = (long)app.Num("LastPlayed");
                        ulong mins = app.Num("Playtime");
                        if (!played.ContainsKey(id) || played[id] < last) played[id] = last;
                        if (!minutes.ContainsKey(id) || minutes[id] < mins) minutes[id] = mins;
                    }
                }
            }

            // Licences say what the accounts own, including games Steam has nothing cached for.
            var owned = OwnedApps(rootList);
            if (owned != null) known.UnionWith(owned);

            known.Remove(0);
            known.ExceptWith(tools);
            var result = new Dictionary<uint, SteamLocalGame>(installed);

            // Names of games that are not installed come from Steam's appinfo cache.
            var missing = new HashSet<uint>(known.Where(i => !installed.ContainsKey(i)));
            var described = new HashSet<uint>();
            foreach (var root in rootList)
            {
                foreach (var info in ReadSavedAppInfo(root, missing))
                {
                    described.Add(info.Key);
                    if (result.ContainsKey(info.Key) || info.Value.Item2 != "game" || IsTool(info.Value.Item1)) continue;
                    if (owned != null && !owned.Contains(info.Key)) continue;
                    result[info.Key] = new SteamLocalGame { AppId = info.Key, Name = CleanName(info.Value.Item1) };
                }
            }

            unnamed = missing.Count(i => !described.Contains(i));

            foreach (var game in result.Values)
            {
                long last; ulong mins;
                if (played.TryGetValue(game.AppId, out last) && last > game.LastPlayed) game.LastPlayed = last;
                if (minutes.TryGetValue(game.AppId, out mins)) game.PlaytimeMinutes = mins;
                game.CoverPath = rootList.Select(r => FindCover(r, game.AppId)).FirstOrDefault(c => c != null);
            }
            var games = result.Values.OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

            // Shows why each game is in the list, to track down ones the account does not own.
            Report.Add("");
            Report.Add("Games found (ID, name, where it came from):");
            foreach (var game in games)
            {
                var from = new List<string>();
                if (game.Installed) from.Add("installed");
                if (config.Contains(game.AppId)) from.Add("account config");
                if (art.Contains(game.AppId)) from.Add("artwork cache");
                Report.Add(game.AppId + "\t" + game.Name + "\t" + string.Join(", ", from));
            }
            return games;
        }

        /// <summary>Trademark signs, underscores and double spaces removed, as the Steam library add-on does.</summary>
        private static string CleanName(string name)
        {
            var text = name.Replace("\u2122", "").Replace("\u00ae", "").Replace("\u00a9", "").Replace('_', ' ');
            return string.Join(" ", text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
        }

        /// <summary>Apps in the licences of every account on this PC, or null if that cannot be read.</summary>
        private static HashSet<uint> OwnedApps(List<string> roots)
        {
            var apps = new HashSet<uint>();
            foreach (var root in roots)
            {
                var packages = new HashSet<uint>();
                foreach (var user in Safe(() => Directory.GetDirectories(Path.Combine(root, "userdata"))))
                {
                    uint account;
                    if (!uint.TryParse(Path.GetFileName(user), out account) || account == 0) continue;
                    var licences = SteamLicenses.OwnedPackages(Path.Combine(user, "config", "licensecache"), account);
                    if (licences != null) packages.UnionWith(licences);
                }
                if (packages.Count > 0) ReadPackageApps(Path.Combine(root, "appcache", "packageinfo.vdf"), packages, apps);
            }
            return apps.Count > 0 ? apps : null;
        }

        /// <summary>
        /// packageinfo.vdf: magic, universe, then per package: id, 20 byte hash, change number,
        /// a token (newer format only) and binary key values. An id of 0xFFFFFFFF ends the list.
        /// </summary>
        private static void ReadPackageApps(string path, HashSet<uint> wanted, HashSet<uint> apps)
        {
            try
            {
                if (!File.Exists(path)) { Note(path, "not found"); return; }
                var data = ReadShared(path);
                uint magic = data.Length < 8 ? 0 : BitConverter.ToUInt32(data, 0);
                if (magic != 0x06565527 && magic != 0x06565528) { Note(path, "unknown format"); return; }
                int extra = magic == 0x06565528 ? 8 : 0;
                var found = new HashSet<uint>();
                int i = 8;
                while (i + 4 <= data.Length)
                {
                    uint id = BitConverter.ToUInt32(data, i);
                    if (id == 0xFFFFFFFF) break;
                    i += 4 + 20 + 4 + extra;
                    var tree = BinaryMap(data, ref i, null, 0);   // has to be read to reach the next one
                    if (!wanted.Contains(id)) continue;
                    var list = tree.Child(id.ToString())?.Child("appids");
                    if (list == null) continue;
                    foreach (var value in list.Values)
                    {
                        uint app;
                        if (uint.TryParse(value as string, out app)) found.Add(app);
                    }
                }
                apps.UnionWith(found);   // only after the whole file was read
                Note(path, "apps owned " + found.Count);
            }
            catch (Exception ex) { Note(path, "failed: " + ex.GetType().Name); }
        }

        /// <summary>Reads only this app's manifest, cheap enough to poll. Null when it is not installed.</summary>
        public static SteamLocalGame FindInstalled(IEnumerable<string> roots, uint id)
        {
            foreach (var lib in roots.SelectMany(LibraryDirs))
            {
                var app = ReadVdf(Path.Combine(lib, "appmanifest_" + id + ".acf"))?.Child("AppState");
                if (app == null || (app.Num("StateFlags") & 4) == 0 || string.IsNullOrEmpty(app.Str("installdir"))) continue;
                var dir = Path.Combine(lib, "common", app.Str("installdir"));
                if (Directory.Exists(dir)) return new SteamLocalGame { AppId = id, Installed = true, InstallDir = dir };
            }
            return null;
        }

        private static bool IsTool(string name)
        {
            return name == "Proton" || name.StartsWith("Proton ") || name.StartsWith("Proton-") ||
                   name.StartsWith("Steam Linux Runtime") || name.StartsWith("Steamworks Common");
        }

        private static string[] Safe(Func<string[]> list)
        {
            try { return list(); } catch { return new string[0]; }
        }

        private static IEnumerable<string> LibraryDirs(string root)
        {
            var dirs = new List<string> { Path.Combine(root, "steamapps") };
            var folders = ReadVdf(Path.Combine(root, "steamapps", "libraryfolders.vdf"))?.Child("libraryfolders");
            if (folders != null)
            {
                foreach (var pair in folders)
                {
                    int n;
                    if (!int.TryParse(pair.Key, out n)) continue;
                    // New format: "0" { "path" "..." }, old format: "1" "D:\SteamLibrary"
                    var path = pair.Value is Node ? ((Node)pair.Value).Str("path") : pair.Value as string;
                    if (!string.IsNullOrEmpty(path)) dirs.Add(Path.Combine(path, "steamapps"));
                }
            }
            return dirs.Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists).ToList();
        }

        private static string FindCover(string root, uint id)
        {
            try
            {
                var cache = Path.Combine(root, "appcache", "librarycache");
                var old = Path.Combine(cache, id + "_library_600x900.jpg");
                if (File.Exists(old)) return old;
                var folder = Path.Combine(cache, id.ToString());
                if (!Directory.Exists(folder)) return null;
                var files = Directory.GetFiles(folder, "*.jpg", SearchOption.AllDirectories);
                foreach (var want in new[] { "library_600x900.jpg", "library_capsule.jpg" })
                {
                    var hit = files.FirstOrDefault(f => Path.GetFileName(f).Equals(want, StringComparison.OrdinalIgnoreCase));
                    if (hit != null) return hit;
                }
            }
            catch { }
            return null;
        }

        // ---- text VDF -------------------------------------------------------------------------

        private static Node ReadVdf(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                string text = Encoding.UTF8.GetString(ReadShared(path));
                int pos = 0;
                return ParseBlock(text, ref pos, 0);
            }
            catch (Exception ex) { Note(path, ex.GetType().Name); return null; }
        }

        private static Node ParseBlock(string s, ref int i, int depth)
        {
            var node = new Node();
            string key = null;
            bool quoted;
            string token;
            while ((token = NextToken(s, ref i, out quoted)) != null)
            {
                if (!quoted && token == "}") break;
                if (!quoted && token == "{")
                {
                    if (depth > 32) break;
                    var child = ParseBlock(s, ref i, depth + 1);
                    if (key != null) node[key] = child;
                    key = null;
                }
                else if (!quoted && token.StartsWith("[")) continue;   // platform condition
                else if (key == null) key = token;
                else { node[key] = token; key = null; }
            }
            return node;
        }

        private static string NextToken(string s, ref int i, out bool quoted)
        {
            quoted = false;
            while (i < s.Length)
            {
                if (char.IsWhiteSpace(s[i])) i++;
                else if (s[i] == '/' && i + 1 < s.Length && s[i + 1] == '/')
                    while (i < s.Length && s[i] != '\n') i++;
                else break;
            }
            if (i >= s.Length) return null;
            if (s[i] == '{' || s[i] == '}') return s[i++].ToString();
            var sb = new StringBuilder();
            if (s[i] == '"')
            {
                quoted = true;
                for (i++; i < s.Length && s[i] != '"'; i++)
                {
                    if (s[i] == '\\' && i + 1 < s.Length)
                    {
                        char c = s[++i];
                        sb.Append(c == 'n' ? '\n' : c == 't' ? '\t' : c);
                    }
                    else sb.Append(s[i]);
                }
                i++;
                return sb.ToString();
            }
            while (i < s.Length && !char.IsWhiteSpace(s[i]) && s[i] != '{' && s[i] != '}' && s[i] != '"') sb.Append(s[i++]);
            return sb.ToString();
        }

        // ---- app details: appcache\appinfo\ (newer Steam) or appcache\appinfo.vdf (older) ------

        private static Dictionary<uint, Tuple<string, string>> ReadSavedAppInfo(string root, HashSet<uint> wanted)
        {
            var found = new Dictionary<uint, Tuple<string, string>>();
            if (wanted.Count == 0) return found;
            var cache = Path.Combine(root, "appcache");
            var parts = Safe(() => Directory.GetFiles(Path.Combine(cache, "appinfo"), "appinfo_*.vdf"));
            if (parts.Length > 0)
            {
                int failed = 0;
                foreach (var part in parts) ReadAppInfoPart(part, wanted, found, ref failed);
                Report.Add("appinfo folder: " + parts.Length + " files, named " + found.Count + " of " +
                           wanted.Count + ", bad entries " + failed);
            }

            // The single file can be left over from before a Steam update, so it only fills gaps.
            var single = Path.Combine(cache, "appinfo.vdf");
            if (parts.Length == 0 || File.Exists(single))
            {
                foreach (var info in ReadAppInfo(single, new HashSet<uint>(wanted.Where(i => !found.ContainsKey(i)))))
                    found[info.Key] = info.Value;
            }
            return found;
        }

        /// <summary>
        /// One file of the split cache (format 42): a 44 byte header, an 80 byte index record per app,
        /// the file's own key names, then for each app a 20 byte hash and its binary data.
        /// </summary>
        private static void ReadAppInfoPart(string path, HashSet<uint> wanted,
            Dictionary<uint, Tuple<string, string>> found, ref int failed)
        {
            const int header = 44, record = 80, hash = 20;
            try
            {
                var data = ReadShared(path);
                if (data.Length < header || BitConverter.ToUInt32(data, 0) != 0x0756442A)
                {
                    Note(path, "unknown format");
                    return;
                }
                int count = BitConverter.ToInt32(data, 16);
                int indexSize = BitConverter.ToInt32(data, 20);
                int keys = BitConverter.ToInt32(data, 24);
                int keysSize = BitConverter.ToInt32(data, 28);
                if (count < 0 || keys < 0 || keysSize < 0 || (long)count * record > indexSize ||
                    (long)header + indexSize + keysSize > data.Length)
                {
                    Note(path, "damaged header (" + data.Length + " bytes, " + count + " apps, index " + indexSize +
                               ", " + keys + " keys, " + keysSize + ")");
                    return;
                }

                int at = header + indexSize;
                var table = new List<string>();
                for (int n = 0; n < keys; n++) table.Add(CString(data, ref at));
                int start = header + indexSize + keysSize;

                for (int n = 0; n < count; n++)
                {
                    int entry = header + n * record;
                    uint id = BitConverter.ToUInt32(data, entry);
                    if (!wanted.Contains(id) || found.ContainsKey(id)) continue;
                    long offset = (long)start + BitConverter.ToUInt32(data, entry + 4);
                    long size = BitConverter.ToUInt32(data, entry + 8);
                    try
                    {
                        if (size <= hash || offset + size > data.Length) throw new InvalidDataException();
                        int body = (int)offset + hash;
                        AddApp(found, id, BinaryMap(data, ref body, table, 0));
                    }
                    catch { failed++; }   // one damaged entry must not lose the others
                }
            }
            catch (Exception ex) { Note(path, "failed: " + ex.GetType().Name); }
        }

        private static void AddApp(Dictionary<uint, Tuple<string, string>> found, uint id, Node tree)
        {
            var common = (tree.Child("appinfo") ?? tree).Child("common");
            var name = common?.Str("name")?.Trim();
            if (!string.IsNullOrEmpty(name))
                found[id] = Tuple.Create(name, (common.Str("type") ?? "").ToLowerInvariant());
        }

        private static Dictionary<uint, Tuple<string, string>> ReadAppInfo(string path, HashSet<uint> wanted)
        {
            var found = new Dictionary<uint, Tuple<string, string>>();
            try
            {
                if (wanted.Count == 0) return found;
                if (!File.Exists(path)) { Note(path, "not found"); return found; }
                var data = ReadShared(path);
                if (data.Length < 16) return found;
                uint magic = BitConverter.ToUInt32(data, 0);
                uint version = magic & 0xff;
                Note(path, data.Length + " bytes, format 0x" + magic.ToString("X8"));
                if (magic >> 8 != 0x075644 || version < 39 || version > 41) return found;

                int pos = 8;
                List<string> table = null;
                if (version == 41)
                {
                    int off = checked((int)BitConverter.ToInt64(data, 8));
                    pos = 16;
                    int count = BitConverter.ToInt32(data, off);
                    int at = off + 4;
                    table = new List<string>();
                    for (int n = 0; n < count && at < data.Length; n++) table.Add(CString(data, ref at));
                }

                int failed = 0;
                int header = version >= 40 ? 60 : 40;
                while (pos + 8 <= data.Length)
                {
                    uint id = BitConverter.ToUInt32(data, pos);
                    if (id == 0) break;
                    int size = BitConverter.ToInt32(data, pos + 4);
                    int body = pos + 8;
                    if (size < header || size > data.Length - body) break;
                    pos = body + size;
                    if (!wanted.Contains(id)) continue;
                    try
                    {
                        int at = body + header;
                        AddApp(found, id, BinaryMap(data, ref at, table, 0));
                    }
                    catch (Exception ex)   // one damaged entry must not lose the others
                    {
                        if (failed++ == 0) Note(path, "first bad entry: " + ex.GetType().Name + " " + ex.StackTrace);
                    }
                }
                Note(path, "named " + found.Count + " of " + wanted.Count + ", bad entries " + failed);
            }
            catch (Exception ex) { Note(path, "failed: " + ex.GetType().Name + " " + ex.StackTrace); }
            return found;
        }

        private static string CString(byte[] d, ref int i)
        {
            int end = Array.IndexOf(d, (byte)0, i);
            if (end < 0) throw new InvalidDataException();
            var text = Encoding.UTF8.GetString(d, i, end - i);
            i = end + 1;
            return text;
        }

        private static Node BinaryMap(byte[] d, ref int i, List<string> table, int depth)
        {
            if (depth > 30) throw new InvalidDataException();
            var node = new Node();
            while (true)
            {
                byte type = d[i++];
                if (type == 8) return node;
                string key;
                if (table == null) key = CString(d, ref i);
                else { key = table[BitConverter.ToInt32(d, i)]; i += 4; }

                switch (type)
                {
                    case 0: node[key] = BinaryMap(d, ref i, table, depth + 1); break;
                    case 1: node[key] = CString(d, ref i); break;
                    case 2: node[key] = BitConverter.ToUInt32(d, i).ToString(); i += 4; break;
                    case 3: case 4: case 6: i += 4; break;
                    case 7: case 10: i += 8; break;
                    case 5:
                        while (d[i] != 0 || d[i + 1] != 0) i += 2;
                        i += 2;
                        break;
                    default: throw new InvalidDataException();
                }
            }
        }
    }
}
