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
        private Dictionary<string, int> _vramGames = new Dictionary<string, int>();
        private Dictionary<string, string> _vramFolders = new Dictionary<string, string>();

        public bool VramBudgetEnabled { get => _vramOn; set => SetValue(ref _vramOn, value); }
        public bool VramLogEnabled { get => _vramLog; set => SetValue(ref _vramLog, value); } // vram-log
        public bool VramGuardEnabled { get => _vramGuard; set => SetValue(ref _vramGuard, value); } // vram-guard
        public int VramBudgetMb { get => _vramMb; set => SetValue(ref _vramMb, Math.Max(1024, value)); }
        /// <summary>Game id -> MB; 0 = use the global value. Not listed = game left alone.</summary>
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
            VramBudgetGames = new Dictionary<string, int>(s.VramBudgetGames);
            VramBudgetFolders = new Dictionary<string, string>(s.VramBudgetFolders);
        }

        private void VramBudget_Backup() { _vramOnBackup = VramBudgetEnabled; _vramMbBackup = VramBudgetMb; _vramLogBackup = VramLogEnabled; _vramGuardBackup = VramGuardEnabled; }
        private void VramBudget_Restore() { VramBudgetEnabled = _vramOnBackup; VramBudgetMb = _vramMbBackup; VramLogEnabled = _vramLogBackup; VramGuardEnabled = _vramGuardBackup; }
    }

    public static class VramBudget
    {
        private const string Marker = "vramfix.log";          // string inside our dll
        private const string ConfTag = "# vram-budget-override";
        private static readonly string[] Names = { "dxgi.dll", "vramfix.asi", "vramfix.addon64" };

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

        private static void Put(string dir, string name, int mb)
        {
            Directory.CreateDirectory(dir);
            using (var src = typeof(VramBudget).Assembly.GetManifestResourceStream("vramfix.dll"))
            using (var dst = File.Create(Path.Combine(dir, name))) src.CopyTo(dst);
            File.WriteAllText(Path.Combine(dir, "vramfix.txt"), mb.ToString());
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
                if (mb <= 0) mb = s.VramBudgetMb;

                var root = string.IsNullOrEmpty(game.InstallDirectory) ? dir : game.InstallDirectory;
                if (new[] { root, dir }.Any(r => Directory.Exists(Path.Combine(r, "EasyAntiCheat")) || Directory.Exists(Path.Combine(r, "BattlEye"))))
                    return "Not installed: this game has anti-cheat.";

                var dxgi = Path.Combine(dir, "dxgi.dll");
                bool dxvkDxgi = IsProduct(dxgi, "DXVK");
                bool dxvk9 = IsProduct(Path.Combine(dir, "d3d9.dll"), "DXVK");
                if (dxvkDxgi || dxvk9)
                {
                    var conf = Path.Combine(dir, "dxvk.conf");
                    var lines = File.Exists(conf) ? File.ReadAllLines(conf).ToList() : new List<string>();
                    // on top, so the keys do not land inside an [app.exe] block
                    lines.InsertRange(0, new[] { ConfTag, "dxgi.maxDeviceMemory = " + mb, ConfTag, "d3d9.maxAvailableMemory = " + Math.Min(mb, 4096) });
                    File.WriteAllLines(conf, lines);
                    return "Set " + mb + " MB in dxvk.conf (DXVK).";
                }

                var ini = Path.Combine(dir, "OptiScaler.ini");
                if (File.Exists(ini))
                {
                    var text = File.ReadAllText(ini);
                    var fixedText = System.Text.RegularExpressions.Regex.Replace(text, @"(?im)^(LoadAsiPlugins\s*=\s*)false", "${1}true");
                    if (fixedText != text) File.WriteAllText(ini, fixedText);
                    var sub = Directory.Exists(Path.Combine(dir, "OptiScaler")) ? Path.Combine(dir, "OptiScaler", "plugins") : Path.Combine(dir, "plugins");
                    Put(sub, "vramfix.asi", mb);
                    return "Set " + mb + " MB, loaded by OptiScaler.";
                }

                if (IsProduct(dxgi, "ReShade"))
                {
                    Put(dir, "vramfix.addon64", mb);
                    return "Set " + mb + " MB, loaded by ReShade (needs the add-on build).";
                }

                if (File.Exists(dxgi)) return "Not installed: another tool's dxgi.dll is there.";
                Put(dir, "dxgi.dll", mb);
                return "Set " + mb + " MB as dxgi.dll.";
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
                if (panel == null || games == null || games.Count == 0 || s == null || !s.VramBudgetEnabled) return;
                window.Resources["VramIconGeometry"] = Geometry.Parse("M3,7 H21 V16 H3 Z M7,10 V13 M11,10 V13 M15,10 V13 M6,16 V19 M18,16 V19");

                int current;
                bool on = s.VramBudgetGames.TryGetValue(games[0].Id.ToString(), out current);
                var enable = new CheckBox { Content = "Override the VRAM budget", IsChecked = on };
                var global = new CheckBox { Content = "Use the global value (" + s.VramBudgetMb + " MB)", IsChecked = current <= 0, Margin = new Thickness(0, 8, 0, 0) };
                var box = new TextBox { Text = (current > 0 ? current : s.VramBudgetMb).ToString(), Width = 90, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0) };
                var status = textBlock("");
                status.TextWrapping = TextWrapping.Wrap;
                status.Margin = new Thickness(0, 8, 0, 0);
                status.SetResourceReference(TextBlock.ForegroundProperty, "ReShadeTextMuted");

                var card = GpuInfo.Dedicated;
                var cardText = textBlock(card == null ? "No dedicated graphics card found." : "Graphics card: " + card);
                cardText.TextWrapping = TextWrapping.Wrap;
                var preset = new ComboBox { Width = 130, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0), IsEnabled = on };
                foreach (var size in GpuInfo.Presets())
                    preset.Items.Add(new ComboBoxItem { Content = (size / 1024) + " GB", Tag = size, IsSelected = size == current });

                Action apply = () =>
                {
                    global.IsEnabled = preset.IsEnabled = enable.IsChecked == true;
                    box.IsEnabled = enable.IsChecked == true && global.IsChecked != true;
                    int mb = 0;
                    if (global.IsChecked != true && int.TryParse(box.Text, out mb)) mb = Math.Max(1024, mb);
                    var lines = new List<string>();
                    foreach (var g in games)
                    {
                        var id = g.Id.ToString();
                        if (enable.IsChecked == true)
                        {
                            s.VramBudgetGames[id] = mb;
                        }
                        else s.VramBudgetGames.Remove(id);
                        var dirNow = Folder(s, g);
                        var result = Sync(s, g);
                        if (games.Count == 1) lines.Add(result + (dirNow == null ? "" : "\n" + dirNow));
                    }
                    status.Text = games.Count == 1 ? lines[0] : "Applied to " + games.Count + " games.";
                    try { save(); } catch { }
                };
                preset.SelectionChanged += (a, e) =>
                {
                    var item = preset.SelectedItem as ComboBoxItem;
                    if (item == null) return;
                    box.Text = item.Tag.ToString();
                    global.IsChecked = false;
                    apply();
                };
                global.Click += (a, e) => { if (global.IsChecked == true) preset.SelectedItem = null; };
                box.LostFocus += (a, e) => preset.SelectedItem = preset.Items.Cast<ComboBoxItem>().FirstOrDefault(i => i.Tag.ToString() == box.Text);
                enable.Click += (a, e) => apply();
                global.Click += (a, e) => apply();
                box.LostFocus += (a, e) => apply();
                global.IsEnabled = on;
                box.IsEnabled = on && current > 0;

                var stack = new StackPanel();
                foreach (var el in new UIElement[] { cardText, enable, global, preset, box }) stack.Children.Add(el);
                if (games.Count == 1)
                {
                    var pick = new Button { Content = "Pick game exe...", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
                    pick.Click += (a, e) =>
                    {
                        var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "Game exe|*.exe", InitialDirectory = Folder(s, games[0]) ?? "" };
                        if (dlg.ShowDialog() != true) return;
                        var old = Folder(s, games[0]);
                        if (old != null) try { Remove(old); } catch { }
                        s.VramBudgetFolders[games[0].Id.ToString()] = Path.GetDirectoryName(dlg.FileName);
                        apply();
                    };
                    stack.Children.Add(pick);
                    var dirShown = Folder(s, games[0]);
                    if (on && dirShown != null)
                    {
                        bool loaded = new[] { dirShown, Path.Combine(dirShown, "plugins"), Path.Combine(dirShown, "OptiScaler", "plugins") }
                            .Any(d => File.Exists(Path.Combine(d, "vramfix.log")));
                        status.Text = dirShown + (loaded ? "\nvramfix.log found: the game has loaded it." : "\nNot loaded by the game yet.");
                    }
                }
                stack.Children.Add(status);
                panel.Children.Add(makeSection("VRAM budget override", "VramIconGeometry", makeRow(stack)));
            }
            catch (Exception ex) { try { Breadcrumb.Write("VRAM budget section failed: " + ex.Message); } catch { } }
        }
    }
}
