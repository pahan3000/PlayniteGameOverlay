using System;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace PlayniteGameOverlay
{
    /// <summary>
    /// Reads a game's real title from its own files, most reliable first: Steam appmanifest,
    /// GOG goggame-*.info, then the exe's version info. Returns null when none of them has a usable
    /// name, so the folder / exe name is cleaned up instead.
    /// </summary>
    internal static class GameNameResolver
    {
        // Engine, launcher and emulator names that exes carry instead of the game's title.
        private static readonly Regex Junk = new Regex(
            @"^(gse|steam|steam client.*|goldberg.*|steamemu.*|smartsteamemu|coldclient.*|launcher|game|play|start|setup|" +
            @"application|electron|nw\.?js|nwjs|unity( ?player| playback engine)?|unreal ?engine.*|ue[45]game|bootstrappackagedgame|" +
            @"godot( engine)?|rpg ?maker.*|java.*|python.*|todo.*|product ?name|my ?project.*|project\d*)$|" +
            @"launcher|redirector|installer|crash ?(handler|reporter)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static string FromFiles(string exePath, string gameDir)
        {
            if (string.IsNullOrWhiteSpace(exePath)) return null;
            return Try(() => FromSteamManifest(exePath))
                ?? Try(() => FromGogInfo(exePath, gameDir))
                ?? Try(() => FromVersionInfo(exePath));
        }

        private static string Try(Func<string> read)
        {
            try { return read(); } catch { return null; }
        }

        /// <summary>Removes trademark signs and doubled spaces; the title is otherwise kept as written.</summary>
        public static string Tidy(string name)
        {
            string s = Regex.Replace(name ?? string.Empty, @"[™®©]|\((tm|r|c)\)", "", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"\s+", " ").Trim(' ', '-', ':');
            return s.Length == 0 ? null : s;
        }

        private static string FromSteamManifest(string exePath)
        {
            var dir = new FileInfo(exePath).Directory;
            while (dir != null && dir.Parent != null &&
                   !dir.Parent.Name.Equals("common", StringComparison.OrdinalIgnoreCase))
                dir = dir.Parent;
            var steamapps = dir?.Parent?.Parent;
            if (steamapps == null) return null;

            foreach (var manifest in steamapps.GetFiles("appmanifest_*.acf"))
            {
                string text = File.ReadAllText(manifest.FullName);
                if (string.Equals(Vdf(text, "installdir"), dir.Name, StringComparison.OrdinalIgnoreCase) &&
                    Vdf(text, "appid") != "480")
                    return Tidy(Vdf(text, "name"));
            }
            return null;
        }

        private static string Vdf(string text, string key)
        {
            var m = Regex.Match(text, "\"" + key + "\"\\s*\"([^\"]*)\"", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value : null;
        }

        private static string FromGogInfo(string exePath, string gameDir)
        {
            string stop = string.IsNullOrWhiteSpace(gameDir) ? null : Path.GetFullPath(gameDir).TrimEnd('\\', '/');
            var dir = new FileInfo(exePath).Directory;
            for (int depth = 0; dir != null && depth < 4; depth++, dir = dir.Parent)
            {
                foreach (var info in dir.GetFiles("goggame-*.info"))
                {
                    // DLC files sit next to the game's own: the game is the one whose id equals its root id.
                    string text = File.ReadAllText(info.FullName);
                    string id = Json(text, "gameId");
                    if (id != null && id != Json(text, "rootGameId")) continue;
                    string name = Tidy(Json(text, "name"));
                    if (name != null) return name;
                }
                if (stop == null || dir.FullName.TrimEnd('\\', '/').Equals(stop, StringComparison.OrdinalIgnoreCase)) break;
            }
            return null;
        }

        private static string Json(string text, string key)
        {
            var m = Regex.Match(text, "\"" + key + "\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
            return m.Success ? Regex.Unescape(m.Groups[1].Value) : null;
        }

        private static string FromVersionInfo(string exePath)
        {
            var info = FileVersionInfo.GetVersionInfo(exePath);
            string stem = Path.GetFileNameWithoutExtension(exePath);
            return Usable(info.ProductName, stem) ?? Usable(info.FileDescription, stem);
        }

        internal static string Usable(string raw, string exeStem)
        {
            string name = Tidy(raw);
            if (name == null) return null;
            name = Tidy(Regex.Replace(name, @"[\s\-]+(application|executable|exe)$", "", RegexOptions.IgnoreCase));
            if (name == null || name.Length < 2 || Junk.IsMatch(name) || GameNameCleaner.IsGenericName(name)) return null;
            // Build names ("Hk_project", "Game-Win64-Shipping") are not titles.
            if (name.IndexOf('_') >= 0 || Regex.IsMatch(name, @"win(32|64)|shipping|\.exe", RegexOptions.IgnoreCase)) return null;
            // A single word that only repeats the exe name adds nothing: let the normal cleanup split it.
            if (name.IndexOf(' ') < 0 && name.Equals(exeStem, StringComparison.OrdinalIgnoreCase)) return null;
            return name;
        }
    }
}
