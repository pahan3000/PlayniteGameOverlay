using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace PlayniteGameOverlay
{
    /// <summary>
    /// Trophies of native PS4 ports, which keep their own record in {install}\user (read only):
    ///   trophies\{TITLE ID}.txt  "id TAB unix seconds"  (Shadow of the Colossus PC)
    ///   trophies.jsonl           one JSON event a line  (bbport)
    ///   trophies.log / .txt      "id unix-time [name]"  (other Bloodborne ports)
    /// Names come from the player's trophy_list.csv, the port's decrypted TROP*.XML, or bin\trophy_guide.csv.
    /// </summary>
    internal static class RecompPs4Trophies
    {
        public sealed class Trophy
        {
            public long Id;
            public string Title, Description = "", Icon;
            public bool Unlocked;
            public long At; // unix seconds, 0 = unknown
        }

        private static readonly Regex TitleFile = new Regex(@"^([A-Z]{4}\d{5}|UNKNOWN)$");
        private static readonly Regex Line = new Regex(@"^\s*(\d{1,3})(?:\s+(\d+))?(?:\s+(.*?))?\s*$");

        /// <summary>Empty when the folder is not such a port. Never throws.</summary>
        public static List<Trophy> Load(string install)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(install) || !Directory.Exists(install)) return new List<Trophy>();
                // some packages unpack into one more folder
                foreach (string root in new[] { install }.Concat(Directory.GetDirectories(install)))
                {
                    var found = Read(root);
                    if (found.Count > 0) return found;
                }
            }
            catch (Exception) { }
            return new List<Trophy>();
        }

        private static List<Trophy> Read(string root)
        {
            var list = new SortedDictionary<long, Trophy>();
            string user = Path.Combine(root, "user");
            string records = Path.Combine(user, "trophies");

            // the list: the first source that has one
            bool listed = Csv(Path.Combine(user, "trophy_list.csv"), list)
                || Xml(Path.Combine(user, "trophy"), list)
                || Csv(Path.Combine(root, "bin", "trophy_guide.csv"), list);

            if (Directory.Exists(records))
                foreach (string file in Directory.GetFiles(records, "*.txt"))
                    if (TitleFile.IsMatch(Path.GetFileNameWithoutExtension(file))) Lines(file, list);
            Lines(Path.Combine(user, "trophies.log"), list);
            Lines(Path.Combine(user, "trophies.txt"), list);
            Jsonl(Path.Combine(user, "trophies.jsonl"), list);

            if (listed || list.Count > 0) Icons(Path.Combine(records, "icons"), list);
            return list.Values.ToList();
        }

        /// <summary>
        /// Adds a web page's pictures and rarity to a schema. Entries are matched by name; a port with its own
        /// wording is matched by position instead, only when the page has exactly as many (both are in trophy id
        /// order). Null when the page does not fit this list.
        /// </summary>
        public static string AddArt(string schema, IList<string> pageNames, IList<string> icons, IList<double?> percents,
            Func<string, string> key)
        {
            using (var doc = JsonDocument.Parse(schema))
            {
                var rows = doc.RootElement.EnumerateArray().Select(e => e.EnumerateObject()
                    .ToDictionary(p => p.Name, p => (object)p.Value.Clone())).ToList();
                if (rows.Count == 0) return null;
                var byName = rows.Select(r => pageNames.IndexOf(key(r["displayName"].ToString()))).ToList();
                bool named = byName.Count(i => i >= 0) * 2 >= rows.Count;
                if (!named && pageNames.Count != rows.Count) return null;
                for (int n = 0; n < rows.Count; n++)
                {
                    int i = pageNames.Count == rows.Count && !named ? n : byName[n];
                    if (i < 0) continue;
                    object own;
                    // the port's own picture, from the player's dump, stays
                    if (icons[i] != null && (!rows[n].TryGetValue("icon", out own) || ((JsonElement)own).ValueKind != JsonValueKind.String))
                        rows[n]["icon"] = icons[i];
                    if (percents[i] != null) rows[n]["globalPercent"] = percents[i];
                }
                return JsonSerializer.Serialize(rows);
            }
        }

        private static IEnumerable<string> ReadLines(string file)
        {
            if (!File.Exists(file)) yield break;
            // shared, as the running game appends to it
            using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream))
            {
                string line;
                while ((line = reader.ReadLine()) != null) yield return line;
            }
        }

        private static void Unlock(SortedDictionary<long, Trophy> list, long id, long at, string name)
        {
            Trophy t;
            if (!list.TryGetValue(id, out t))
                list[id] = t = new Trophy { Id = id, Title = string.IsNullOrWhiteSpace(name) ? "Trophy " + id : name };
            if (!t.Unlocked || (at > 0 && (t.At == 0 || at < t.At))) t.At = at;
            t.Unlocked = true;
        }

        private static void Lines(string file, SortedDictionary<long, Trophy> list)
        {
            foreach (string line in ReadLines(file))
            {
                Match m = Line.Match(line);
                if (!m.Success) continue;
                long at;
                long.TryParse(m.Groups[2].Value, out at);
                if (at > 4102444800L) at = 0;
                Unlock(list, long.Parse(m.Groups[1].Value), at, m.Groups[3].Value);
            }
        }

        private static void Jsonl(string file, SortedDictionary<long, Trophy> list)
        {
            foreach (string line in ReadLines(file))
            {
                try
                {
                    using (var doc = JsonDocument.Parse(line))
                    {
                        JsonElement id, when;
                        long number;
                        if (!doc.RootElement.TryGetProperty("trophy_id", out id) || !id.TryGetInt64(out number) || number < 0) continue;
                        DateTimeOffset at;
                        long seconds = doc.RootElement.TryGetProperty("unlocked_at", out when) &&
                            DateTimeOffset.TryParse(when.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out at)
                            ? at.ToUnixTimeSeconds() : 0;
                        Unlock(list, number, seconds, null);
                    }
                }
                catch (Exception) { } // a half written line
            }
        }

        private static bool Xml(string folder, SortedDictionary<long, Trophy> list)
        {
            if (!Directory.Exists(folder)) return false;
            foreach (string file in Directory.GetFiles(folder, "TROP*.XML", SearchOption.AllDirectories))
            {
                try
                {
                    foreach (XElement e in XDocument.Load(file).Descendants("trophy"))
                    {
                        long id;
                        string name = (string)e.Element("name");
                        if (long.TryParse((string)e.Attribute("id"), out id) && !string.IsNullOrWhiteSpace(name) && !list.ContainsKey(id))
                            list[id] = new Trophy { Id = id, Title = name.Trim(), Description = ((string)e.Element("detail") ?? "").Trim() };
                    }
                }
                catch (Exception) { }
                if (list.Count > 0) return true;
            }
            return false;
        }

        private static bool Csv(string file, SortedDictionary<long, Trophy> list)
        {
            int id = -1, name = -1, detail = -1;
            char separator = ',';
            foreach (string line in ReadLines(file))
            {
                if (line.Trim().Length == 0 || line.StartsWith("#")) continue;
                if (id < 0)
                {
                    separator = new[] { '\t', ';', ',' }.OrderByDescending(c => line.Count(x => x == c)).First();
                    var header = Split(line, separator).Select(h => h.Trim().ToLowerInvariant()).ToList();
                    Func<string[], int> column = names => header
                        .Select((h, i) => new { h, i })
                        .Where(x => names.Any(n => x.h.StartsWith(n)) && !x.h.EndsWith("_pt"))
                        .OrderByDescending(x => x.h.EndsWith("_en")).Select(x => x.i).DefaultIfEmpty(-1).First();
                    id = column(new[] { "id" });
                    name = column(new[] { "name", "nome", "title" });
                    detail = column(new[] { "descri", "detail" });
                    if (id < 0 || name < 0) return false;
                    continue;
                }
                var cells = Split(line, separator);
                long number;
                if (cells.Count <= Math.Max(id, name) || !long.TryParse(cells[id].Trim(), out number) || number < 0) continue;
                list[number] = new Trophy
                {
                    Id = number,
                    Title = cells[name].Trim(),
                    Description = detail >= 0 && detail < cells.Count ? cells[detail].Trim() : ""
                };
            }
            return list.Count > 0;
        }

        private static List<string> Split(string line, char separator)
        {
            var cells = new List<string>();
            var cell = new System.Text.StringBuilder();
            bool quoted = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (c == '"')
                {
                    if (quoted && i + 1 < line.Length && line[i + 1] == '"') { cell.Append('"'); i++; }
                    else quoted = !quoted;
                }
                else if (c == separator && !quoted) { cells.Add(cell.ToString()); cell.Clear(); }
                else cell.Append(c);
            }
            cells.Add(cell.ToString());
            return cells;
        }

        private static void Icons(string folder, SortedDictionary<long, Trophy> list)
        {
            if (!Directory.Exists(folder)) return;
            // custom\ pictures replace the game's own, so they are read last
            foreach (string file in Directory.GetFiles(folder, "TROP*.PNG", SearchOption.AllDirectories)
                .OrderBy(f => Path.GetFileName(Path.GetDirectoryName(f)).Equals("custom", StringComparison.OrdinalIgnoreCase)))
            {
                long id;
                Trophy t;
                if (long.TryParse(Path.GetFileNameWithoutExtension(file).Substring(4), out id) && list.TryGetValue(id, out t)) t.Icon = file;
            }
        }
    }
}
