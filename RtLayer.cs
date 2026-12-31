// GTX 16 ray tracing: downloads gtx16-rt-layer and puts it in place for games that have it switched on.
// It never changes how a game is started and never touches anti-cheat.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Principal;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using Playnite.SDK;
using Playnite.SDK.Data;
using Playnite.SDK.Models;

namespace PlayniteGameOverlay
{
    internal static class RtLayer
    {
        private const string Releases = "https://api.github.com/repos/pahan3000/gtx16-rt-layer/releases?per_page=20";
        private const string LayerKey = @"SOFTWARE\Khronos\Vulkan\ExplicitLayers";
        private static readonly string[] Dlls = { "d3d12.dll", "d3d12core.dll", "dxgi.dll" };
        private static IPlayniteAPI api;
        private static string root;
        private static State state = new State();
        private static Guid active;
        private static readonly Dictionary<string, string> oldEnv = new Dictionary<string, string>();

        public class State
        {
            public List<Guid> Games { get; set; } = new List<Guid>();
            public bool Nightly { get; set; }
            public bool HideEacWarning { get; set; }
            public bool Logs { get; set; }
            public bool Local { get; set; }  // use the own build
            public bool CrashTracking { get; set; }
            public string GameDir { get; set; }   // where our DLLs are now
            public string RegValue { get; set; }  // registry entry to remove again
        }
        public class Asset { public string name { get; set; } public string browser_download_url { get; set; } }
        public class Release { public string tag_name { get; set; } public List<Asset> assets { get; set; } }

        public static Action<List<Game>> Changed;  // a toggle was switched: the Play button must follow
        public static bool IsOn(Guid game) => state.Games.Contains(game);
        public static bool Any => state.Games.Count > 0;

        private static string StateFile => Path.Combine(root, "state.json");
        private static void Save() => File.WriteAllText(StateFile, Serialization.ToJson(state));
        private static string Dir(bool nightly) => Path.Combine(root, nightly ? "nightly" : "stable");
        private static string LocalDir => Path.Combine(root, "local");
        private static string ChannelDir => state.Local ? LocalDir : Dir(state.Nightly);

        public static void Init(IPlayniteAPI playnite, string userData)
        {
            api = playnite;
            root = Path.Combine(userData, "rtlayer");
            try
            {
                Directory.CreateDirectory(root);
                if (File.Exists(StateFile)) state = Serialization.FromJson<State>(File.ReadAllText(StateFile)) ?? new State();
                Restore(); // left over from a crash or restart
            }
            catch (Exception ex) { LogManager.GetLogger().Error(ex, "RT layer init failed"); }
        }

        private static string LayerDir()
        {
            if (!Directory.Exists(ChannelDir)) return null;
            var json = Directory.GetFiles(ChannelDir, "gtx16_layer.json", SearchOption.AllDirectories).FirstOrDefault();
            return json == null ? null : Path.GetDirectoryName(json);
        }

        private static string Installed() => Version(ChannelDir);
        private static string Version(string dir)
        {
            var file = Path.Combine(dir, "version.txt");
            return File.Exists(file) ? File.ReadAllText(file) : null;
        }

        private static string Installed(bool nightly)
        {
            var file = Path.Combine(Dir(nightly), "version.txt");
            return File.Exists(file) ? File.ReadAllText(file) : null;
        }

        // Downloads the newest build of the chosen channel, with a progress bar and no questions.
        private static void Download()
        {
            Exception error = null;
            api.Dialogs.ActivateGlobalProgress(progress =>
            {
                try { Task.Run(() => DownloadAsync(state.Nightly)).GetAwaiter().GetResult(); }
                catch (Exception ex) { error = ex; }
            }, new GlobalProgressOptions("Downloading the GTX 16 ray tracing layer…", false) { IsIndeterminate = true });
            if (error != null) api.Dialogs.ShowErrorMessage("Download failed: " + error.Message, "GTX 16 ray tracing");
        }

        private static async Task DownloadAsync(bool nightly)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            using (var http = new HttpClient())
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd("PlayniteOverlay3000");
                var all = Serialization.FromJson<List<Release>>(await http.GetStringAsync(Releases));
                var release = all.FirstOrDefault(r => (r.tag_name == "nightly") == nightly);
                var asset = release?.assets?.FirstOrDefault(a => a.name.EndsWith(".zip"));
                if (asset == null) throw new InvalidOperationException("No " + (nightly ? "nightly" : "stable") + " release is published yet.");
                var zip = Path.Combine(root, (nightly ? "nightly" : "stable") + ".zip");
                File.WriteAllBytes(zip, await http.GetByteArrayAsync(asset.browser_download_url));
                var dir = Dir(nightly);
                var fresh = dir + ".new";
                if (Directory.Exists(fresh)) Directory.Delete(fresh, true);
                ZipFile.ExtractToDirectory(zip, fresh);
                KeepWhatGamesNeed(fresh);
                File.WriteAllText(Path.Combine(fresh, "version.txt"), asset.name);
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
                Directory.Move(fresh, dir);
                File.Delete(zip);
            }
        }

        // Own build: a zip from a release or from GitHub Actions.
        private static void InstallOwn(string zip)
        {
            var fresh = LocalDir + ".new";
            if (Directory.Exists(fresh)) Directory.Delete(fresh, true);
            ZipFile.ExtractToDirectory(zip, fresh);
            var json = Directory.GetFiles(fresh, "gtx16_layer.json", SearchOption.AllDirectories).FirstOrDefault();
            if (json == null || !Dlls.All(n => File.Exists(Path.Combine(Path.GetDirectoryName(json), "dx12", n))))
            {
                Directory.Delete(fresh, true);
                throw new InvalidOperationException("That is not a complete GTX 16 layer (gtx16_layer.json and the dx12 folder).");
            }
            KeepWhatGamesNeed(fresh);
            File.WriteAllText(Path.Combine(fresh, "version.txt"), Path.GetFileName(zip) + ", " + DateTime.Now.ToString("g"));
            if (Directory.Exists(LocalDir)) Directory.Delete(LocalDir, true);
            Directory.Move(fresh, LocalDir);
        }

        private const string SourceZip = "https://codeload.github.com/pahan3000/gtx16-rt-layer/zip/HEAD";

        // Downloads the newest source, builds it with its own build.bat and installs the result.
        private static async Task BuildFromSource()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var work = Path.Combine(Path.GetTempPath(), "gtx16src"); // short: the compiler dislikes long paths
            if (Directory.Exists(work)) Directory.Delete(work, true);
            Directory.CreateDirectory(work);
            var zip = Path.Combine(work, "source.zip");
            using (var http = new HttpClient())
                File.WriteAllBytes(zip, await http.GetByteArrayAsync(SourceZip));
            ZipFile.ExtractToDirectory(zip, work);
            var source = Directory.GetDirectories(work).First();
            // Its window shows the progress and stays open if the build fails.
            using (var build = Process.Start(new ProcessStartInfo("cmd.exe", "/c build.bat") { WorkingDirectory = source, UseShellExecute = true }))
            {
                build.WaitForExit();
                if (build.ExitCode != 0) throw new InvalidOperationException("The build failed. Its window said why.");
            }
            var built = Path.Combine(work, "built.zip");
            ZipFile.CreateFromDirectory(Path.Combine(source, "out"), built);
            InstallOwn(built);
            File.WriteAllText(Path.Combine(LocalDir, "version.txt"), "built from source, " + DateTime.Now.ToString("g"));
        }

        // The package also has test programs and scripts, which the toggle never uses.
        private static void KeepWhatGamesNeed(string dir)
        {
            foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                if (Regex.IsMatch(file, @"\.(exe|bat|ps1)$", RegexOptions.IgnoreCase)) File.Delete(file);
        }

        // Rows like the rest of Global settings; also used by the download window.
        public static FrameworkElement CreateDownloads()
        {
            var panel = new StackPanel();
            if (root == null) return panel;
            var rows = new List<Border>();
            var refresh = new List<Action>();
            Action<string, string, UIElement, UIElement> row = (title, note, right, below) =>
            {
                var dock = new DockPanel();
                if (right != null) { DockPanel.SetDock(right, Dock.Right); dock.Children.Add(right); }
                var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
                text.Children.Add(new TextBlock { Text = title });
                if (note != null) text.Children.Add(new TextBlock { Text = note, Opacity = 0.65, TextWrapping = TextWrapping.Wrap });
                if (below != null) text.Children.Add(below);
                dock.Children.Add(text);
                var border = new Border { Child = dock };
                rows.Add(border);
                panel.Children.Add(border);
            };

            var version = new ComboBox { Width = 140, VerticalAlignment = VerticalAlignment.Center };
            version.Items.Add("Stable");
            version.Items.Add("Nightly");
            version.Items.Add("My own");
            version.SelectedIndex = state.Local ? 2 : state.Nightly ? 1 : 0;
            version.SelectionChanged += (s, e) =>
            {
                state.Local = version.SelectedIndex == 2;
                if (!state.Local) state.Nightly = version.SelectedIndex == 1;
                Save();
            };
            row("Version to use", "For GTX 16xx cards. Experimental.", version, null);

            foreach (var channel in new[] { false, true })
            {
                bool nightly = channel;
                var status = new TextBlock { Opacity = 0.65, TextWrapping = TextWrapping.Wrap };
                var bar = new ProgressBar { IsIndeterminate = true, Height = 3, Margin = new Thickness(0, 6, 0, 0), Visibility = Visibility.Collapsed };
                var get = new Button { MinWidth = 90 };
                var remove = new Button { Content = "Remove", MinWidth = 90, Margin = new Thickness(6, 0, 0, 0) };
                Action show = () =>
                {
                    var installed = Installed(nightly);
                    status.Text = installed ?? (nightly ? "Newest code, untested. Not installed." : "Not installed");
                    get.Content = installed == null ? "Install" : "Update";
                    remove.Visibility = installed == null ? Visibility.Collapsed : Visibility.Visible;
                };
                refresh.Add(show);
                get.Click += async (s, e) =>
                {
                    get.IsEnabled = remove.IsEnabled = false;
                    bar.Visibility = Visibility.Visible;
                    status.Text = "Downloading…";
                    string error = null;
                    try { await Task.Run(() => DownloadAsync(nightly)); }
                    catch (Exception ex) { error = ex.Message; }
                    bar.Visibility = Visibility.Collapsed;
                    get.IsEnabled = remove.IsEnabled = true;
                    show();
                    if (error != null) status.Text = "Download failed: " + error;
                };
                remove.Click += (s, e) =>
                {
                    try { Directory.Delete(Dir(nightly), true); show(); }
                    catch (Exception ex) { status.Text = "Could not remove: " + ex.Message; }
                };
                var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                buttons.Children.Add(get);
                buttons.Children.Add(remove);
                var under = new StackPanel();
                under.Children.Add(status);
                under.Children.Add(bar);
                row(nightly ? "Nightly build" : "Stable build", null, buttons, under);
            }

            var own = new TextBlock { Opacity = 0.65, TextWrapping = TextWrapping.Wrap };
            var pick = new Button { Content = "From archive…", MinWidth = 110, VerticalAlignment = VerticalAlignment.Center };
            Action showOwn = () => own.Text = Version(LocalDir) ?? "Install from a .zip file.";
            refresh.Add(showOwn);
            pick.Click += async (s, e) =>
            {
                var from = api.Dialogs.SelectFile("Zip archive|*.zip");
                if (string.IsNullOrEmpty(from)) return;
                pick.IsEnabled = false;
                own.Text = "Unpacking…";
                string error = null;
                try { await Task.Run(() => InstallOwn(from)); version.SelectedIndex = 2; }
                catch (Exception ex) { error = ex.Message; }
                pick.IsEnabled = true;
                showOwn();
                if (error != null) own.Text = "Failed: " + error;
            };
            var make = new Button { Content = "Build from source", MinWidth = 130, Margin = new Thickness(6, 0, 0, 0) };
            make.Click += async (s, e) =>
            {
                pick.IsEnabled = make.IsEnabled = false;
                own.Text = "Building… this can take a few minutes.";
                string error = null;
                try { await Task.Run(BuildFromSource); version.SelectedIndex = 2; }
                catch (Exception ex) { error = ex.Message; }
                pick.IsEnabled = make.IsEnabled = true;
                showOwn();
                if (error != null) own.Text = "Failed: " + error;
            };
            var ownButtons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            ownButtons.Children.Add(pick);
            ownButtons.Children.Add(make);
            row("My own build", null, ownButtons, own);

            Func<bool, Action<bool>, CheckBox> option = (on, set) =>
            {
                var box = new CheckBox { IsChecked = on, VerticalAlignment = VerticalAlignment.Center };
                box.Checked += (s, e) => { set(true); Save(); };
                box.Unchecked += (s, e) => { set(false); Save(); };
                return box;
            };
            row("Save logs", "Keeps the log of the last run, for reporting problems.", option(state.Logs, v => state.Logs = v), null);
            row("Crash tracking", "Costs some speed. Use only when asked for it. Also saves logs.",
                option(state.CrashTracking, v => state.CrashTracking = v), null);
            row("Warn for Easy Anti-Cheat games", "Asks before the toggle is turned on for one.",
                option(!state.HideEacWarning, v => state.HideEacWarning = !v), null);
            var open = new Button { Content = "Open", MinWidth = 90, VerticalAlignment = VerticalAlignment.Center };
            open.Click += (s, e) =>
            {
                var logs = Path.Combine(root, "logs");
                Directory.CreateDirectory(logs);
                Process.Start("explorer.exe", "\"" + logs + "\"");
            };
            row("Log folder", null, open, null);

            panel.Loaded += (s, e) =>
            {
                refresh.ForEach(r => r());
                var style = panel.TryFindResource("SettingRow") as Style; // the settings page has it
                foreach (var border in rows)
                    if (style != null) border.Style = style;
                    else { border.Padding = new Thickness(12); border.BorderBrush = Brushes.DimGray; border.BorderThickness = new Thickness(0, 0, 0, 1); }
            };
            return panel;
        }

        public static void ShowDownloadPage()
        {
            var window = api.Dialogs.CreateWindow(new WindowCreationOptions { ShowMaximizeButton = false, ShowMinimizeButton = false });
            window.Title = "GTX 16 ray tracing";
            window.Width = 460;
            window.SizeToContent = SizeToContent.Height;
            window.Owner = api.Dialogs.GetCurrentAppWindow();
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            var content = CreateDownloads();
            content.Margin = new Thickness(20);
            window.Content = content;
            window.ShowDialog();
        }

        public static void AddPerGameSection(Panel panel, List<Game> games,
            Func<string, string, FrameworkElement, Expander> makeSection, Func<FrameworkElement, Border> makeRow,
            Func<string, TextBlock> textBlock, Window window)
        {
            if (games == null || games.Count == 0 || root == null) return;
            window.Resources["RtIconGeometry"] = Geometry.Parse("M12,2 L14,10 L22,12 L14,14 L12,22 L10,14 L2,12 L10,10 Z");
            var stack = new StackPanel();
            var toggle = new CheckBox { Content = "GTX 16 ray tracing (for GTX 16xx cards)", IsChecked = games.All(g => state.Games.Contains(g.Id)) };
            toggle.Checked += (s, e) =>
            {
                if (games.Any(g => Find(g, "EasyAntiCheat|start_protected_game").Any()) && !ConfirmEac()) { toggle.IsChecked = false; return; }
                state.Games = state.Games.Union(games.Select(g => g.Id)).ToList();
                Save();
                Changed?.Invoke(games);
                if (Installed() == null && !state.Local) Download();
            };
            toggle.Unchecked += (s, e) => { state.Games.RemoveAll(id => games.Any(g => g.Id == id)); Save(); Changed?.Invoke(games); };
            var page = new Button { Content = "Download page…", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
            page.Click += (s, e) => ShowDownloadPage();
            stack.Children.Add(toggle);
            stack.Children.Add(textBlock("Experimental. When on, Playnite starts the game's .exe itself (keep Steam running)."));
            stack.Children.Add(page);
            panel.Children.Add(makeSection("GTX 16 ray tracing", "RtIconGeometry", makeRow(stack)));
        }

        private static bool ConfirmEac()
        {
            if (state.HideEacWarning) return true;
            var window = api.Dialogs.CreateWindow(new WindowCreationOptions { ShowMaximizeButton = false, ShowMinimizeButton = false });
            window.Title = "Easy Anti-Cheat warning";
            window.Width = 420;
            window.SizeToContent = SizeToContent.Height;
            window.Owner = api.Dialogs.GetCurrentAppWindow();
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            var panel = new StackPanel { Margin = new Thickness(20) };
            panel.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Text = "This game uses Easy Anti-Cheat. It may refuse to start with these files, or your account may be banned. Anti-cheat is not bypassed." });
            var never = new CheckBox { Content = "Never show this again", Margin = new Thickness(0, 12, 0, 12) };
            var on = new Button { Content = "Turn on anyway", Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(12, 6, 12, 6) };
            var cancel = new Button { Content = "Cancel", IsCancel = true, IsDefault = true, Padding = new Thickness(12, 6, 12, 6) };
            on.Click += (s, e) => window.DialogResult = true;
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            buttons.Children.Add(on);
            buttons.Children.Add(cancel);
            panel.Children.Add(never);
            panel.Children.Add(buttons);
            window.Content = panel;
            if (window.ShowDialog() != true) return false;
            state.HideEacWarning = never.IsChecked == true;
            Save();
            return true;
        }

        private static string Folder(Game game)
        {
            try
            {
                var dir = api.ExpandGameVariables(game, game.InstallDirectory ?? "");
                if (Directory.Exists(dir)) return dir;
                // No install folder saved: use the folder of the play action's program.
                var action = game.GameActions?.FirstOrDefault(a => a.IsPlayAction && a.Type == GameActionType.File);
                if (action == null) return null;
                dir = api.ExpandGameVariables(game, action.WorkingDir ?? "");
                if (Directory.Exists(dir)) return dir;
                var path = api.ExpandGameVariables(game, action.Path ?? "");
                return File.Exists(path) ? Path.GetDirectoryName(path) : null;
            }
            catch { return null; }
        }

        // Everything under a folder. A folder Windows will not let us read is skipped, not fatal.
        private static IEnumerable<string> Walk(string dir, int depth)
        {
            string[] entries;
            try { entries = Directory.GetFileSystemEntries(dir); }
            catch { yield break; }
            foreach (var entry in entries)
            {
                yield return entry;
                if (depth > 0 && Directory.Exists(entry))
                    foreach (var inner in Walk(entry, depth - 1)) yield return inner;
            }
        }

        private static IEnumerable<string> Find(Game game, string pattern)
        {
            var dir = Folder(game);
            if (dir == null) return new string[0];
            return Walk(dir, 8).Where(p => Regex.IsMatch(Path.GetFileName(p), pattern, RegexOptions.IgnoreCase)).Take(1).ToList();
        }

        // Last resort: the biggest program in the folder that is not a helper.
        private static string BiggestExe(Game game)
        {
            var dir = Folder(game);
            if (dir == null) return null;
            return Walk(dir, 8)
                .Where(p => p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(p)
                    && !Regex.IsMatch(Path.GetFileName(p), "unins|setup|redist|crash|report|prereq|anticheat|battleye|launcher|helper|dxwebsetup|start_protected", RegexOptions.IgnoreCase))
                .OrderByDescending(p => new FileInfo(p).Length).FirstOrDefault();
        }

        private static void Note(string text) => api.Notifications.Add(new NotificationMessage("rtlayer", "GTX 16 ray tracing: " + text, NotificationType.Info));

        public static void GameStarting(Game game, string exe)
        {
            if (game == null || root == null || !state.Games.Contains(game.Id)) return;
            try
            {
                Restore();
                if (Find(game, "BattlEye|^BEService").Any()) { Note("not used, this game has BattlEye."); return; }
                var layer = LayerDir();
                if (layer == null) { Note("not downloaded yet, open the download page."); return; }
                // Unreal games: the real program is the Shipping .exe, not the small one at the top.
                var real = exe != null && exe.IndexOf("\\Binaries\\", StringComparison.OrdinalIgnoreCase) >= 0 ? exe
                    : Find(game, "-(Win64|WinGDK)-Shipping\\.exe$").FirstOrDefault() ?? exe ?? BiggestExe(game);
                if (real == null) { Note("no .exe found for " + game.Name + ". Install folder: " + (Folder(game) ?? "not set in Playnite (Edit game > Installation)")); return; }
                var dir = Path.GetDirectoryName(real);
                state.GameDir = dir;
                Save(); // before touching the folder, so it can always be undone
                MakeRoom(dir); // ReShade or OptiScaler may be using our file names
                foreach (var name in Dlls)
                {
                    var file = Path.Combine(dir, name);
                    if (File.Exists(file)) File.Move(file, file + ".gtx16_backup");
                    else File.WriteAllText(file + ".gtx16_added", "added by Playnite Overlay");
                    File.Copy(Path.Combine(layer, "dx12", name), file);
                }
                Env("VK_ADD_LAYER_PATH", layer);
                Env("VK_INSTANCE_LAYERS", "VK_LAYER_GTX16_rt");
                Env("GTX16_TRIANGLE", "1");
                Env("GTX16_NO_OWN_SCENE", "1");
                Env("GTX16_DRIVER_RT", "1");
                var logs = Path.Combine(root, "logs");
                if (state.Logs || state.CrashTracking)
                {
                    // Only the newest run is kept.
                    if (Directory.Exists(logs)) Directory.Delete(logs, true);
                    Directory.CreateDirectory(logs);
                    Env("GTX16_LOG", Path.Combine(logs, "gtx16_game_layer.log"));
                    Env("GTX16_TIMES", "1");
                    Env("VKD3D_DEBUG", "info");
                    Env("VKD3D_LOG_FILE", Path.Combine(logs, "vkd3d.log"));
                    Env("DXVK_LOG_PATH", logs);
                }
                else
                {
                    Env("VKD3D_DEBUG", "none");
                    Env("DXVK_LOG_LEVEL", "none");
                    Env("DXVK_LOG_PATH", "none");
                }
                Env("GTX16_CRUMBS", state.CrashTracking ? "1" : "0");
                if (state.CrashTracking) Env("VKD3D_CONFIG", "fault");
                Env("DXVK_CONFIG", "dxgi.hideNvidiaGpu = False");
                if (new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
                {
                    state.RegValue = Path.Combine(layer, "gtx16_layer.json"); // Vulkan ignores the path variable for admins
                    using (var key = Registry.LocalMachine.CreateSubKey(LayerKey)) key.SetValue(state.RegValue, 0, RegistryValueKind.DWord);
                    Save();
                }
                active = game.Id;
            }
            catch (Exception ex)
            {
                LogManager.GetLogger().Error(ex, "RT layer start failed");
                Note("could not be set up: " + ex.Message);
                try { Restore(); } catch { }
            }
        }

        private static string WhatIs(string file)
        {
            if (!File.Exists(file)) return "";
            var info = FileVersionInfo.GetVersionInfo(file);
            var text = info.ProductName + " " + info.FileDescription + " " + info.OriginalFilename;
            return text.IndexOf("OptiScaler", StringComparison.OrdinalIgnoreCase) >= 0 ? "OptiScaler"
                : text.IndexOf("ReShade", StringComparison.OrdinalIgnoreCase) >= 0 ? "ReShade" : "";
        }

        // Adds a file for this run only. Restore() removes it.
        private static void AddFile(string from, string file)
        {
            File.WriteAllText(file + ".gtx16_added", "added by Playnite Overlay");
            File.Copy(from, file);
        }

        // OptiScaler also works as winmm.dll or version.dll, and it can load ReShade as ReShade64.dll.
        // Only copies are made here; Restore() puts everything back after the game.
        private static void MakeRoom(string dir)
        {
            var proxies = new[] { "winmm.dll", "version.dll", "dbghelp.dll", "wininet.dll" };
            bool opti = proxies.Any(n => WhatIs(Path.Combine(dir, n)) == "OptiScaler");
            string reshade = null;
            foreach (var name in new[] { "dxgi.dll", "d3d12.dll" })
            {
                var file = Path.Combine(dir, name);
                var kind = WhatIs(file);
                if (kind == "ReShade") reshade = file;
                if (kind != "OptiScaler" || opti) continue;
                var free = proxies.Take(2).Select(n => Path.Combine(dir, n)).FirstOrDefault(f => !File.Exists(f));
                if (free == null) { Note("OptiScaler is off for this run: winmm.dll and version.dll are taken."); continue; }
                AddFile(file, free);
                opti = true;
            }
            var hosted = Path.Combine(dir, "ReShade64.dll");
            if (reshade == null) return;
            if (!opti) { Note("ReShade is off for this run. It works here only together with OptiScaler."); return; }
            if (!File.Exists(hosted)) AddFile(reshade, hosted);
            var ini = Path.Combine(dir, "OptiScaler.ini");
            if (File.Exists(ini)) File.Copy(ini, ini + ".gtx16_backup", true);
            else File.WriteAllText(ini + ".gtx16_added", "added by Playnite Overlay");
            OptiLoadsReShade(ini);
        }

        private static void OptiLoadsReShade(string ini)
        {
            var lines = File.Exists(ini) ? File.ReadAllLines(ini).ToList() : new List<string>();
            int at = lines.FindIndex(l => Regex.IsMatch(l, @"^\s*LoadReshade\s*=", RegexOptions.IgnoreCase));
            if (at >= 0) lines[at] = "LoadReshade=true";
            else
            {
                int section = lines.FindIndex(l => l.Trim().Equals("[Plugins]", StringComparison.OrdinalIgnoreCase));
                if (section < 0) { lines.Add("[Plugins]"); section = lines.Count - 1; }
                lines.Insert(section + 1, "LoadReshade=true");
            }
            File.WriteAllLines(ini, lines);
        }

        public static void GameStopped(Game game)
        {
            if (game == null || game.Id != active) return;
            active = Guid.Empty;
            // Windows can hold the DLLs for a moment after the game closes.
            Task.Run(async () =>
            {
                for (int i = 0; i < 20 && state.GameDir != null && active == Guid.Empty; i++)
                {
                    try { Restore(); } catch { }
                    await Task.Delay(500);
                }
            });
        }

        private static void Env(string name, string value)
        {
            if (!oldEnv.ContainsKey(name)) oldEnv[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, value);
        }

        private static readonly object restoring = new object();
        public static void Restore()
        {
            lock (restoring)
            {
                foreach (var pair in oldEnv) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
                oldEnv.Clear();
                if (state.RegValue != null)
                {
                    try { using (var key = Registry.LocalMachine.OpenSubKey(LayerKey, true)) key?.DeleteValue(state.RegValue, false); state.RegValue = null; }
                    catch { }
                }
                if (state.GameDir == null) return;
                foreach (var name in Dlls.Concat(new[] { "winmm.dll", "version.dll", "ReShade64.dll", "OptiScaler.ini" }))
                {
                    var file = Path.Combine(state.GameDir, name);
                    if (File.Exists(file + ".gtx16_added")) { File.Delete(file); File.Delete(file + ".gtx16_added"); }
                    if (File.Exists(file + ".gtx16_backup")) { File.Delete(file); File.Move(file + ".gtx16_backup", file); }
                }
                state.GameDir = null;
                Save();
            }
        }
    }
}
