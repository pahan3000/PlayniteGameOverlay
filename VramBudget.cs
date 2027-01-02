using Playnite.SDK;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Playnite.SDK.Models;

namespace PlayniteGameOverlay
{
    // VRAM budget override (Settings > Advanced). Main files only carry hooks marked "// vram-budget".
    public partial class OverlaySettings
    {
        private bool _vramOn, _vramOnBackup;
        private int _vramMb = 4096, _vramMbBackup;
        private bool _vramLog, _vramLogBackup; // vram-log
        private bool _vramGuard, _vramGuardBackup; // vram-guard
        private bool _vramAutoAll, _vramAutoAllBackup; // vram-auto
        private bool _vramEac, _vramEacBackup; // vram-eac
        /// <summary>The VRAM fix also applies to Easy Anti-Cheat games. Off unless the user asks.</summary>
        public bool VramAllowEac { get => _vramEac; set => SetValue(ref _vramEac, value); }
        private Dictionary<string, bool> _eacGames = new Dictionary<string, bool>(); // vram-eac
        /// <summary>Game id -> allowed/not. Not listed = follow the global switch.</summary>
        public Dictionary<string, bool> VramEacGames { get => _eacGames; set => SetValue(ref _eacGames, value ?? new Dictionary<string, bool>()); }
        public bool VramEacFor(Guid id) { bool on; return VramEacGames.TryGetValue(id.ToString(), out on) ? on : VramAllowEac; }
        /// <summary>The global amount is Auto.</summary>
        public bool VramGlobalAuto { get => _vramAutoAll; set => SetValue(ref _vramAutoAll, value); }
        public bool VramIsAuto(Guid id) { int mb; return VramBudgetGames.TryGetValue(id.ToString(), out mb) && (mb < 0 || (mb == 0 && VramGlobalAuto)); }
        private Dictionary<string, int> _vramGames = new Dictionary<string, int>();
        private Dictionary<string, string> _vramFolders = new Dictionary<string, string>();

        private Dictionary<string, bool> _guardGames = new Dictionary<string, bool>(), _logGames = new Dictionary<string, bool>(); // vram-guard, vram-log
        /// <summary>Game id -> on/off. Not listed = follow the global switch.</summary>
        public Dictionary<string, bool> VramGuardGames { get => _guardGames; set => SetValue(ref _guardGames, value ?? new Dictionary<string, bool>()); }
        public Dictionary<string, bool> VramLogGames { get => _logGames; set => SetValue(ref _logGames, value ?? new Dictionary<string, bool>()); }
        public bool VramGuardFor(Guid id) { bool on; return VramGuardGames.TryGetValue(id.ToString(), out on) ? on : VramGuardEnabled; }
        public bool VramLogFor(Guid id) { bool on; return VramLogGames.TryGetValue(id.ToString(), out on) ? on : VramLogEnabled; }

        public bool VramBudgetEnabled { get => _vramOn; set => SetValue(ref _vramOn, value); }
        public bool VramLogEnabled { get => _vramLog; set => SetValue(ref _vramLog, value); } // vram-log
        public bool VramGuardEnabled { get => _vramGuard; set => SetValue(ref _vramGuard, value); } // vram-guard
        public int VramBudgetMb { get => _vramMb; set => SetValue(ref _vramMb, Math.Max(1024, value)); }
        private Dictionary<string, int> _vramAuto = new Dictionary<string, int>(); // vram-auto
        /// <summary>Game id -> limit learned by Auto.</summary>
        public Dictionary<string, int> VramAutoMb { get => _vramAuto; set => SetValue(ref _vramAuto, value ?? new Dictionary<string, int>()); }
        /// <summary>The limit this game starts with; 0 = no override.</summary>
        public int VramLimitFor(Guid id)
        {
            int mb, learned;
            if (!VramBudgetGames.TryGetValue(id.ToString(), out mb)) return 0;
            if (mb > 0) return mb;
            return VramIsAuto(id) && VramAutoMb.TryGetValue(id.ToString(), out learned) ? learned : VramBudgetMb;
        }
        /// <summary>Game id -> MB; 0 = use the global value, -1 = auto. Not listed = game left alone.</summary>
        public Dictionary<string, int> VramBudgetGames { get => _vramGames; set => SetValue(ref _vramGames, value ?? new Dictionary<string, int>()); }
        /// <summary>Game id -> folder of the real exe.</summary>
        public Dictionary<string, string> VramBudgetFolders { get => _vramFolders; set => SetValue(ref _vramFolders, value ?? new Dictionary<string, string>()); }

        private void VramBudget_Load(OverlaySettings s)
        {
            if (s == null) return;
            VramBudgetEnabled = s.VramBudgetEnabled;
            VramLogEnabled = s.VramLogEnabled; // vram-log
            VramGuardEnabled = s.VramGuardEnabled; // vram-guard
            VramBudgetMb = s.VramBudgetMb;
            VramGlobalAuto = s.VramGlobalAuto; // vram-auto
            VramBudgetGames = new Dictionary<string, int>(s.VramBudgetGames);
            VramBudgetFolders = new Dictionary<string, string>(s.VramBudgetFolders);
            VramGuardGames = new Dictionary<string, bool>(s.VramGuardGames);
            VramLogGames = new Dictionary<string, bool>(s.VramLogGames);
            VramAutoMb = new Dictionary<string, int>(s.VramAutoMb); // vram-auto
            VramAllowEac = s.VramAllowEac; // vram-eac
            VramEacGames = new Dictionary<string, bool>(s.VramEacGames); // vram-eac
        }

        private void VramBudget_Backup() { _vramOnBackup = VramBudgetEnabled; _vramMbBackup = VramBudgetMb; _vramLogBackup = VramLogEnabled; _vramGuardBackup = VramGuardEnabled; _vramAutoAllBackup = VramGlobalAuto; _vramEacBackup = VramAllowEac; }
        private void VramBudget_Restore() { VramBudgetEnabled = _vramOnBackup; VramBudgetMb = _vramMbBackup; VramLogEnabled = _vramLogBackup; VramGuardEnabled = _vramGuardBackup; VramGlobalAuto = _vramAutoAllBackup; VramAllowEac = _vramEacBackup; }
    }

    public static class VramBudget
    {
        private const string Marker = "vramfix.log";          // string inside our dll
        private const string ConfTag = "# vram-budget-override";
        private static readonly string[] Names = { "dxgi.dll", "version.dll", "winmm.dll", "winhttp.dll", "vramfix.asi", "vramfix.addon64" };
        private static readonly string[] ProxyNames = { "dxgi.dll", "version.dll", "winmm.dll", "winhttp.dll" };

        /// <summary>BattlEye is always left alone; Easy Anti-Cheat only when the user has not allowed it.</summary>
        public static bool AntiCheatBlocks(bool allowEac, params string[] dirs)
        {
            Func<string, bool> has = name => dirs.Any(d => !string.IsNullOrEmpty(d) && Directory.Exists(Path.Combine(d, name)));
            return has("BattlEye") || (!allowEac && (has("EasyAntiCheat") || has("EasyAntiCheat_EOS")));
        }

        private static bool Contains(string file, string text)
        {
            try { return File.Exists(file) && Encoding.ASCII.GetString(File.ReadAllBytes(file)).Contains(text); }
            catch { return false; }
        }

        private static bool IsProduct(string file, string product)
        {
            try { return File.Exists(file) && (FileVersionInfo.GetVersionInfo(file).ProductName ?? "").IndexOf(product, StringComparison.OrdinalIgnoreCase) >= 0; }
            catch { return false; }
        }

        private static IEnumerable<string> PluginDirs(string dir)
        {
            return new[] { dir, Path.Combine(dir, "plugins"), Path.Combine(dir, "OptiScaler", "plugins") };
        }

        /// <summary>DLL names imported by the files in the game folder. x64 = one of them is 64-bit.</summary>
        private static HashSet<string> Imports(string dir, string pattern, out bool x64)
        {
            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            x64 = false;
            foreach (var file in Directory.GetFiles(dir, pattern))
            {
                try
                {
                    using (var r = new BinaryReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)))
                    {
                        Func<long, uint> u32 = at => { r.BaseStream.Position = at; return r.ReadUInt32(); };
                        Func<long, ushort> u16 = at => { r.BaseStream.Position = at; return r.ReadUInt16(); };
                        if (u16(0) != 0x5A4D) continue;
                        long pe = u32(0x3C);
                        if (u32(pe) != 0x4550 || u16(pe + 4) != 0x8664) continue; // x64 only
                        x64 = true;
                        int count = u16(pe + 6);
                        long opt = pe + 24, sections = opt + u16(pe + 20);
                        Func<uint, long> offset = rva =>
                        {
                            for (int i = 0; i < count; i++)
                            {
                                long h = sections + i * 40;
                                uint size = u32(h + 8), va = u32(h + 12);
                                if (rva >= va && rva < va + size) return rva - va + u32(h + 20);
                            }
                            return -1;
                        };
                        // normal imports (directory 1) and delay imports (directory 13)
                        foreach (var table in new[] { new[] { 1, 20, 12 }, new[] { 13, 32, 4 } })
                        {
                            long at = offset(u32(opt + 112 + table[0] * 8));
                            for (int i = 0; at >= 0 && i < 512; i++, at += table[1])
                            {
                                long text = offset(u32(at + table[2]));
                                if (text <= 0) break;
                                r.BaseStream.Position = text;
                                var name = new StringBuilder();
                                for (byte c = r.ReadByte(); c != 0 && name.Length < 260; c = r.ReadByte()) name.Append((char)c);
                                found.Add(name.ToString());
                            }
                        }
                    }
                }
                catch { }
            }
            return found;
        }

        public static string Folder(OverlaySettings s, Game game)
        {
            string dir;
            if (s.VramBudgetFolders.TryGetValue(game.Id.ToString(), out dir) && Directory.Exists(dir)) return dir;
            try
            {
                var root = game.InstallDirectory;
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root) || (game.Roms != null && game.Roms.Count > 0)) return null;
                var exes = Directory.EnumerateFiles(root, "*.exe", SearchOption.AllDirectories)
                    .Where(f => !new[] { "unins", "crash", "redist", "setup", "prereq", "easyanticheat" }.Any(x => f.Substring(root.Length).ToLowerInvariant().Contains(x)))
                    .ToList();
                var exe = exes.FirstOrDefault(f => f.EndsWith("-Shipping.exe", StringComparison.OrdinalIgnoreCase))
                    ?? exes.OrderByDescending(f => new FileInfo(f).Length).FirstOrDefault();
                return exe == null ? null : Path.GetDirectoryName(exe);
            }
            catch { return null; }
        }

        private static void Remove(string dir)
        {
            foreach (var d in PluginDirs(dir))
                foreach (var n in Names)
                {
                    var f = Path.Combine(d, n);
                    // an older version let the RT layer set our dll aside; drop it, so it is not put back
                    if (Contains(f + ".gtx16_backup", Marker))
                    {
                        File.Delete(f + ".gtx16_backup");
                        File.WriteAllText(f + ".gtx16_added", "added by Playnite Overlay");
                    }
                    if (!Contains(f, Marker)) continue;
                    File.Delete(f);
                    File.Delete(Path.Combine(d, "vramfix.txt"));
                }
            var conf = Path.Combine(dir, "dxvk.conf");
            if (!File.Exists(conf)) return;
            var lines = File.ReadAllLines(conf).ToList();
            bool changed = false;
            int i;
            while ((i = lines.IndexOf(ConfTag)) >= 0) { lines.RemoveRange(i, Math.Min(2, lines.Count - i)); changed = true; }
            if (changed) File.WriteAllLines(conf, lines);
        }

        private static void Put(string dir, string name, int mb, bool dxvk)
        {
            Directory.CreateDirectory(dir);
            using (var src = typeof(VramBudget).Assembly.GetManifestResourceStream("vramfix.dll"))
            using (var dst = File.Create(Path.Combine(dir, name))) src.CopyTo(dst);
            File.WriteAllText(Path.Combine(dir, "vramfix.txt"), mb + (dxvk ? " 1" : ""));
        }

        /// <summary>Removes the last run's log, so that it cannot pass for this run's.</summary>
        public static void ClearLog(OverlaySettings s, Game game)
        {
            string dir;
            if (s == null || game == null || !s.VramBudgetFolders.TryGetValue(game.Id.ToString(), out dir)) return;
            foreach (var d in PluginDirs(dir))
                try { File.Delete(Path.Combine(d, "vramfix.log")); } catch { }
        }

        /// <summary>What vramfix.log says about the last run. Bad = the limit did not work.</summary>
        private static string Result(string dir, out bool bad)
        {
            bad = true;
            var log = PluginDirs(dir).Select(d => Path.Combine(d, "vramfix.log")).FirstOrDefault(File.Exists);
            if (log == null) return "The last game start did not load the VRAM fix.";
            string[] lines;
            try { lines = File.ReadAllLines(log); }
            catch { bad = false; return "vramfix.log cannot be read now."; }
            if (lines.Any(l => l.StartsWith("could not hook"))) return "The VRAM fix loaded, but could not hook the game.";
            if (!lines.Any(l => l.StartsWith("game asked"))) return "The VRAM fix loaded, but the game never asked for the budget, so the limit did nothing.";
            long peak = 0, limit = 0;
            foreach (var line in lines.Where(l => l.StartsWith("peak use")))
            {
                var parts = line.Split(' ');
                long p, l;
                if (parts.Length >= 2 && long.TryParse(parts[parts.Length - 2], out p) && long.TryParse(parts[parts.Length - 1], out l) && p > peak) { peak = p; limit = l; }
            }
            if (peak > limit + 256) return "The game went over the VRAM limit by about " + (peak - limit) + " MB. Lower the texture quality.";
            bad = false;
            return "The game asked for the budget and stayed near or under the limit.";
        }

        /// <summary>After a game: a warning if the limit did not work.</summary>
        public static void Report(OverlaySettings s, Game game, IPlayniteAPI api)
        {
            try
            {
                string dir;
                if (s == null || game == null || !s.VramBudgetEnabled || !s.VramBudgetGames.ContainsKey(game.Id.ToString())) return;
                if (!s.VramBudgetFolders.TryGetValue(game.Id.ToString(), out dir)) return;
                // only where our DLL was really installed
                if (!PluginDirs(dir).Any(d => File.Exists(Path.Combine(d, "vramfix.txt")))) return;
                bool bad;
                var text = Result(dir, out bad);
                if (bad) api.Notifications.Add(new NotificationMessage("vramfix-" + game.Id, game.Name + ": " + text, NotificationType.Info));
            }
            catch (Exception ex) { try { Breadcrumb.Write("VRAM report failed: " + ex.Message); } catch { } }
        }

        /// <summary>Makes the game folder match the settings. Returns a line for the user.</summary>
        public static string Sync(OverlaySettings s, Game game)
        {
            try
            {
                if (s == null || game == null) return "";
                int mb;
                bool on = s.VramBudgetGames.TryGetValue(game.Id.ToString(), out mb);
                if (!on && !s.VramBudgetFolders.ContainsKey(game.Id.ToString())) return "";
                var dir = Folder(s, game);
                if (dir == null) return "Game folder not found. Pick the game's exe.";
                Remove(dir);
                if (on) s.VramBudgetFolders[game.Id.ToString()] = dir;
                if (!on || !s.VramBudgetEnabled) return "Off: the game is not changed.";
                string auto = s.VramIsAuto(game.Id) ? " (auto)" : "";
                mb = s.VramLimitFor(game.Id);

                var root = string.IsNullOrEmpty(game.InstallDirectory) ? dir : game.InstallDirectory;
                if (AntiCheatBlocks(s.VramEacFor(game.Id), root, dir))
                    return "Not installed: this game has anti-cheat (Easy Anti-Cheat can be allowed in this VRAM section).";

                // the RT layer puts DXVK's dxgi.dll in after this, so leave that name and dxvk.conf alone
                bool rt = RtLayer.WillUse(game);

                var dxgi = Path.Combine(dir, "dxgi.dll");
                bool dxvkDxgi = rt || IsProduct(dxgi, "DXVK");
                bool dxvk9 = !rt && IsProduct(Path.Combine(dir, "d3d9.dll"), "DXVK");
                if (!rt && (dxvkDxgi || dxvk9))
                {
                    var conf = Path.Combine(dir, "dxvk.conf");
                    var lines = File.Exists(conf) ? File.ReadAllLines(conf).ToList() : new List<string>();
                    // on top, so the keys do not land inside an [app.exe] block
                    lines.InsertRange(0, new[] { ConfTag, "dxgi.maxDeviceMemory = " + mb, ConfTag, "d3d9.maxAvailableMemory = " + Math.Min(mb, 4096) });
                    File.WriteAllLines(conf, lines);
                }
                // dxvk.conf only shrinks the card size; our dll is still needed for the live budget
                string confOnly = !rt && (dxvkDxgi || dxvk9) ? "Set " + mb + " MB" + auto + " in dxvk.conf (DXVK), card size only: " : null;

                bool optiScaler = File.Exists(Path.Combine(dir, "OptiScaler.ini"));
                bool x64;
                var exeImports = Imports(dir, "*.exe", out x64);
                if (!x64) return confOnly != null ? confOnly + "no 64-bit game exe here." : "Not installed: no 64-bit game exe here. Pick the game's exe.";
                bool unused;
                var dllImports = Imports(dir, "*.dll", out unused);
                // a proxy is only loaded if something asks for that name, and must not replace another mod's file
                var free = ProxyNames.Where(n => !File.Exists(Path.Combine(dir, n)) && !((optiScaler || rt) && n == "dxgi.dll")).ToList();
                var name = free.FirstOrDefault(n => n == "dxgi.dll")
                    ?? free.FirstOrDefault(exeImports.Contains)
                    ?? free.FirstOrDefault(dllImports.Contains);
                if (name == null) return confOnly != null ? confOnly + "no free DLL name for the live budget." : "Not installed: no free DLL name that this game loads.";
                Put(dir, name, mb, dxvkDxgi);
                return "Set " + mb + " MB" + auto + " as " + name + (confOnly != null ? " and in dxvk.conf (DXVK)." : ".");
            }
            catch (Exception ex)
            {
                try { Breadcrumb.Write("VRAM budget failed for " + game?.Name + ": " + ex.Message); } catch { }
                return "Failed: " + ex.Message;
            }
        }

        /// <summary>Remembers where the running exe really is; applies from the next launch.</summary>
        public static void LearnFolder(OverlaySettings s, Game game, int pid, Func<Game, int?, Process> finder, Action save)
        {
            if (s == null || game == null || !s.VramBudgetEnabled || !s.VramBudgetGames.ContainsKey(game.Id.ToString())) return;
            Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(25000).ConfigureAwait(false);
                    var exe = finder(game, pid > 0 ? (int?)pid : null)?.MainModule?.FileName;
                    var root = game.InstallDirectory;
                    if (exe == null || string.IsNullOrEmpty(root) || !exe.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return;
                    Application.Current.Dispatcher.Invoke(() =>
                    {
                        var guess = Folder(s, game);
                        if (string.Equals(guess, Path.GetDirectoryName(exe), StringComparison.OrdinalIgnoreCase)) return;
                        // a Shipping exe is the real game; do not replace it with a launcher's folder
                        if (guess != null && Directory.GetFiles(guess, "*-Shipping.exe").Length > 0) return;
                        if (guess != null) try { Remove(guess); } catch { }
                        s.VramBudgetFolders[game.Id.ToString()] = Path.GetDirectoryName(exe);
                        save();
                    });
                }
                catch { }
            });
        }

        public static void AddPerGameSection(Panel panel, List<Game> games, OverlaySettings s, Window window,
            Func<string, string, FrameworkElement, Expander> makeSection,
            Func<FrameworkElement, Border> makeRow,
            Func<string, TextBlock> textBlock,
            Action save)
        {
            try
            {
                if (panel == null || games == null || games.Count == 0 || s == null) return;
                window.Resources["VramIconGeometry"] = Geometry.Parse("M3,7 H21 V16 H3 Z M7,10 V13 M11,10 V13 M15,10 V13 M6,16 V19 M18,16 V19");

                var first = games[0].Id.ToString();
                int current;
                bool on = s.VramBudgetEnabled && s.VramBudgetGames.TryGetValue(first, out current);
                s.VramBudgetGames.TryGetValue(first, out current);

                Func<string, TextBlock> line = text =>
                {
                    var block = textBlock(text);
                    block.TextWrapping = TextWrapping.Wrap;
                    block.Margin = new Thickness(0, 10, 0, 0);
                    return block;
                };
                Func<ComboBox> combo = () => new ComboBox { Width = 220, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0) };

                var card = GpuInfo.Dedicated;
                var cardText = line(card == null ? "No dedicated graphics card found." : "Graphics card: " + card);
                var enable = new CheckBox { Content = "Override the VRAM budget (NVIDIA)", IsChecked = on, Margin = new Thickness(0, 8, 0, 0) };

                // one list for the amount; the text box only shows for Custom
                var amount = combo();
                amount.Items.Add(new ComboBoxItem { Content = "Same as global (" + (s.VramGlobalAuto ? "Auto" : s.VramBudgetMb + " MB") + ")", Tag = 0 });
                amount.Items.Add(new ComboBoxItem { Content = "Auto (learns from each session)", Tag = -1 });
                foreach (var p in GpuInfo.Presets()) amount.Items.Add(new ComboBoxItem { Content = p.Key, Tag = p.Value });
                var custom = new ComboBoxItem { Content = "Custom (MB)" };
                amount.Items.Add(custom);
                amount.SelectedItem = amount.Items.Cast<ComboBoxItem>().FirstOrDefault(i => i.Tag is int && (int)i.Tag == current) ?? custom;
                var box = new TextBox { Text = (current > 0 ? current : s.VramBudgetMb).ToString(), Width = 90, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0) };

                Func<Dictionary<string, bool>, bool, ComboBox> choice = (map, global) =>
                {
                    var c = combo();
                    c.Items.Add("Same as global (" + (global ? "on" : "off") + ")");
                    c.Items.Add("On");
                    c.Items.Add("Off");
                    bool value;
                    c.SelectedIndex = map.TryGetValue(first, out value) ? (value ? 1 : 2) : 0;
                    c.SelectionChanged += (a, e) =>
                    {
                        foreach (var g in games)
                        {
                            if (c.SelectedIndex == 0) map.Remove(g.Id.ToString());
                            else map[g.Id.ToString()] = c.SelectedIndex == 1;
                        }
                        try { save(); } catch { }
                    };
                    return c;
                };
                var guard = choice(s.VramGuardGames, s.VramGuardEnabled);
                var log = choice(s.VramLogGames, s.VramLogEnabled);
                var eac = choice(s.VramEacGames, s.VramAllowEac); // vram-eac

                var status = line("");
                status.SetResourceReference(TextBlock.ForegroundProperty, "ReShadeTextMuted");

                Action show = () =>
                {
                    amount.IsEnabled = box.IsEnabled = enable.IsChecked == true;
                    box.Visibility = amount.SelectedItem == custom ? Visibility.Visible : Visibility.Collapsed;
                };
                Action apply = () =>
                {
                    show();
                    int mb = 0;
                    if (amount.SelectedItem == custom) { if (int.TryParse(box.Text, out mb)) mb = Math.Max(1024, mb); }
                    else mb = (int)((ComboBoxItem)amount.SelectedItem).Tag;
                    // switching a game on here also switches the feature on, so there is no second place to visit
                    if (enable.IsChecked == true) s.VramBudgetEnabled = true;
                    var lines = new List<string>();
                    foreach (var g in games)
                    {
                        var id = g.Id.ToString();
                        if (enable.IsChecked == true) s.VramBudgetGames[id] = mb;
                        else s.VramBudgetGames.Remove(id);
                        var dirNow = Folder(s, g);
                        var result = Sync(s, g);
                        if (games.Count == 1) lines.Add(result + (dirNow == null ? "" : "\n" + dirNow));
                    }
                    status.Text = games.Count == 1 ? lines[0] : "Applied to " + games.Count + " games.";
                    try { save(); } catch { }
                };
                enable.Click += (a, e) => apply();
                // only re-syncs the files, so each selected game keeps its own amount
                eac.SelectionChanged += (a, e) =>
                {
                    var results = games.Select(g => Sync(s, g)).ToList();
                    status.Text = games.Count == 1 ? results[0] : "Applied to " + games.Count + " games.";
                    try { save(); } catch { }
                };
                amount.SelectionChanged += (a, e) => apply();
                box.LostFocus += (a, e) => apply();
                show();

                var stack = new StackPanel();
                foreach (var el in new UIElement[] { cardText, enable, amount, box,
                    line("Allow in Easy Anti-Cheat (risk of account ban)"), eac,
                    line("VRAM guard (from the next launch)"), guard,
                    line("VRAM log (from the next launch)"), log })
                    stack.Children.Add(el);

                var buttons = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
                Func<string, Button> button = text =>
                {
                    var b = new Button { Content = text, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 10, 0) };
                    buttons.Children.Add(b);
                    return b;
                };
                button("Open log folder").Click += (a, e) => VramLog.OpenFolder();
                if (games.Count == 1)
                {
                    button("Pick game exe...").Click += (a, e) =>
                    {
                        var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "Game exe|*.exe", InitialDirectory = Folder(s, games[0]) ?? "" };
                        if (dlg.ShowDialog() != true) return;
                        var old = Folder(s, games[0]);
                        if (old != null) try { Remove(old); } catch { }
                        s.VramBudgetFolders[first] = Path.GetDirectoryName(dlg.FileName);
                        apply();
                    };
                    var dirShown = Folder(s, games[0]);
                    if (on && dirShown != null)
                    {
                        bool bad;
                        status.Text = dirShown + "\n" + Result(dirShown, out bad);
                    }
                }
                stack.Children.Add(buttons);
                stack.Children.Add(status);
                panel.Children.Add(makeSection("VRAM", "VramIconGeometry", makeRow(stack)));
            }
            catch (Exception ex) { try { Breadcrumb.Write("VRAM budget section failed: " + ex.Message); } catch { } }
        }
    }
}
