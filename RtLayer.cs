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
            public string GameDir { get; set; }   // game folder of the running game
            public Dictionary<string, string> Placed { get; set; } = new Dictionary<string, string>(); // files that stay
            public string RegValue { get; set; }  // registry entry to remove again
            public string ReShadeRegValue { get; set; }
            public string Source { get; set; }    // own source folder
            public bool? UseFolder { get; set; }  // use what is built in it
            public string LogTo { get; set; }     // where ReShade.log is copied after the game
            public Dictionary<string, GameOptions> Options { get; set; } = new Dictionary<string, GameOptions>();
        }
        public class GameOptions
        {
            public bool NoReShade { get; set; }
            public bool? Logs { get; set; }           // null: as in Global settings
            public bool? CrashTracking { get; set; }
        }
        public class Asset { public string name { get; set; } public string browser_download_url { get; set; } public string updated_at { get; set; } }
        public class Release { public string tag_name { get; set; } public List<Asset> assets { get; set; } }

        public static Action<List<Game>> Changed;  // a toggle was switched: the Play button must follow
        private static bool? supported;
        /// <summary>Only GTX 16xx cards see or use the layer.</summary>
        public static bool Supported => supported ?? (supported = Regex.IsMatch(GpuInfo.Dedicated?.Name ?? "", @"GTX\s*16\d\d", RegexOptions.IgnoreCase)).Value;
        public static bool IsOn(Guid game) => Supported && state.Games.Contains(game);
        public static bool Any => Supported && state.Games.Count > 0;
        public static bool Running => active != Guid.Empty; // a game with the layer is running

        private static string StateFile => Path.Combine(root, "state.json");
        private static void Save() => File.WriteAllText(StateFile, Serialization.ToJson(state));
        private static string Dir(bool nightly) => Path.Combine(root, nightly ? "nightly" : "stable");
        private static string LocalDir => Path.Combine(root, "local");
        private static string SourceDir => !string.IsNullOrEmpty(state.Source) ? state.Source
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "gtx16-rt-layer-git");
        private static bool UseFolder => state.UseFolder ?? File.Exists(Path.Combine(SourceDir, "build.bat"));
        private static string ChannelDir => UseFolder ? Path.Combine(SourceDir, "out") : state.Local ? LocalDir : Dir(state.Nightly);
        private static string LogsDir => UseFolder ? Path.Combine(SourceDir, "out", "logs") : Path.Combine(root, "logs");
        private static GameOptions OptionsOf(Guid game) =>
            state.Options.TryGetValue(game.ToString(), out var found) ? found : new GameOptions();

        public static void Init(IPlayniteAPI playnite, string userData)
        {
            api = playnite;
            root = Path.Combine(userData, "rtlayer");
            try
            {
                Directory.CreateDirectory(root);
                if (File.Exists(StateFile)) state = Serialization.FromJson<State>(File.ReadAllText(StateFile)) ?? new State();
                Restore(); // left over from a crash or restart
                Sweep();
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

        private static async Task<Asset> Latest(HttpClient http, bool nightly)
        {
            http.DefaultRequestHeaders.UserAgent.ParseAdd("PlayniteOverlay3000");
            var all = Serialization.FromJson<List<Release>>(await http.GetStringAsync(Releases));
            var release = all.FirstOrDefault(r => (r.tag_name == "nightly") == nightly);
            return release?.assets?.FirstOrDefault(a => a.name.EndsWith(".zip"));
        }

        // null: could not check
        private static async Task<bool?> HasUpdate(bool nightly)
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                using (var http = new HttpClient())
                {
                    var asset = await Latest(http, nightly);
                    if (asset == null) return null;
                    var stamp = Path.Combine(Dir(nightly), "release.txt");
                    return File.Exists(stamp) ? File.ReadAllText(stamp) != asset.updated_at : Installed(nightly) != asset.name;
                }
            }
            catch { return null; }
        }

        private static async Task DownloadAsync(bool nightly)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            using (var http = new HttpClient())
            {
                var asset = await Latest(http, nightly);
                if (asset == null) throw new InvalidOperationException("No " + (nightly ? "nightly" : "stable") + " release is published yet.");
                var zip = Path.Combine(root, (nightly ? "nightly" : "stable") + ".zip");
                File.WriteAllBytes(zip, await http.GetByteArrayAsync(asset.browser_download_url));
                var dir = Dir(nightly);
                var fresh = dir + ".new";
                if (Directory.Exists(fresh)) Directory.Delete(fresh, true);
                ZipFile.ExtractToDirectory(zip, fresh);
                KeepWhatGamesNeed(fresh);
                File.WriteAllText(Path.Combine(fresh, "version.txt"), asset.name);
                File.WriteAllText(Path.Combine(fresh, "release.txt"), asset.updated_at ?? "");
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
            RunBuild(source);
            var built = Path.Combine(work, "built.zip");
            ZipFile.CreateFromDirectory(Path.Combine(source, "out"), built);
            InstallOwn(built);
            File.WriteAllText(Path.Combine(LocalDir, "version.txt"), "built from source, " + DateTime.Now.ToString("g"));
        }

        // The build window shows the progress and stays open if the build fails.
        private static void RunBuild(string source)
        {
            if (!File.Exists(Path.Combine(source, "build.bat"))) throw new InvalidOperationException("No build.bat in " + source);
            using (var build = Process.Start(new ProcessStartInfo("cmd.exe", "/c build.bat") { WorkingDirectory = source, UseShellExecute = true }))
            {
                build.WaitForExit();
                if (build.ExitCode != 0) throw new InvalidOperationException("The build failed. Its window said why.");
            }
        }

        private static ComboBox VersionBox()
        {
            var box = new ComboBox { Width = 140, VerticalAlignment = VerticalAlignment.Center };
            foreach (var item in new[] { "Stable", "Nightly", "My own", "My folder" }) box.Items.Add(item);
            box.SelectedIndex = UseFolder ? 3 : state.Local ? 2 : state.Nightly ? 1 : 0;
            box.SelectionChanged += (s, e) =>
            {
                state.UseFolder = box.SelectedIndex == 3;
                if (box.SelectedIndex < 3) state.Local = box.SelectedIndex == 2;
                if (box.SelectedIndex < 2) state.Nightly = box.SelectedIndex == 1;
                Save();
            };
            return box;
        }

        // The source folder with its buttons: choose it, open it, build it.
        private static FrameworkElement FolderControls(Func<string, TextBlock> text, ComboBox version)
        {
            var status = text("");
            status.Opacity = 0.65;
            Action show = () =>
            {
                var dll = Path.Combine(SourceDir, "out", "gtx16_layer.dll");
                status.Text = SourceDir + "\n" + (!Directory.Exists(SourceDir) ? "Folder not found."
                    : File.Exists(dll) ? "Built " + File.GetLastWriteTime(dll).ToString("g") : "Not built yet.");
            };
            var choose = new Button { Content = "Choose…", MinWidth = 90 };
            var open = new Button { Content = "Open", MinWidth = 70, Margin = new Thickness(6, 0, 0, 0) };
            var build = new Button { Content = "Build", MinWidth = 90, Margin = new Thickness(6, 0, 0, 0) };
            choose.Click += (s, e) =>
            {
                var picked = api.Dialogs.SelectFolder();
                if (string.IsNullOrEmpty(picked)) return;
                state.Source = picked;
                version.SelectedIndex = 3;
                Save();
                show();
            };
            open.Click += (s, e) => { if (Directory.Exists(SourceDir)) Process.Start("explorer.exe", "\"" + SourceDir + "\""); };
            build.Click += async (s, e) =>
            {
                build.IsEnabled = choose.IsEnabled = false;
                status.Text = "Building… watch the build window.";
                string error = null;
                var folder = SourceDir;
                try { await Task.Run(() => RunBuild(folder)); version.SelectedIndex = 3; }
                catch (Exception ex) { error = ex.Message; }
                build.IsEnabled = choose.IsEnabled = true;
                show();
                if (error != null) status.Text = error;
            };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            buttons.Children.Add(choose);
            buttons.Children.Add(open);
            buttons.Children.Add(build);
            var panel = new StackPanel();
            panel.Children.Add(status);
            panel.Children.Add(buttons);
            show();
            return panel;
        }

        private static void OpenLogs()
        {
            Directory.CreateDirectory(LogsDir);
            Process.Start("explorer.exe", "\"" + LogsDir + "\"");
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

            var version = VersionBox();
            row("Version to use", "For GTX 16xx cards. Experimental.", version, null);
            row("My source folder", null, null, FolderControls(t => new TextBlock { Text = t, TextWrapping = TextWrapping.Wrap }, version));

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
                panel.Loaded += async (s, e) =>
                {
                    if (Installed(nightly) == null) return;
                    var newer = await HasUpdate(nightly);
                    if (!get.IsEnabled || Installed(nightly) == null) return; // busy or removed meanwhile
                    status.Text = Installed(nightly) + (newer == null ? " (could not check for updates)" : newer.Value ? " (update available)" : " (up to date)");
                    get.Content = newer == false ? "Reinstall" : "Update";
                };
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
            open.Click += (s, e) => OpenLogs();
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
            window.Title = "Downloads";
            window.Width = 520;
            window.SizeToContent = SizeToContent.Height;
            window.MaxHeight = SystemParameters.WorkArea.Height * 0.9;
            window.Owner = api.Dialogs.GetCurrentAppWindow();
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            var content = Downloads.Create();
            content.Margin = new Thickness(20);
            window.Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = content };
            window.ShowDialog();
        }

        public static void AddPerGameSection(Panel panel, List<Game> games,
            Func<string, string, FrameworkElement, Expander> makeSection, Func<FrameworkElement, Border> makeRow,
            Func<string, TextBlock> textBlock, Window window)
        {
            if (!Supported || games == null || games.Count == 0 || root == null) return;
            window.Resources["RtIconGeometry"] = Geometry.Parse("M12,2 L14,10 L22,12 L14,14 L12,22 L10,14 L2,12 L10,10 Z");
            var rows = new StackPanel();
            Action<FrameworkElement> add = content =>
            {
                var row = makeRow(content);
                row.Margin = new Thickness(0, 0, 0, 2);
                rows.Children.Add(row);
            };
            Func<string, string, bool, CheckBox> option = (title, note, on) =>
            {
                var label = new StackPanel();
                label.Children.Add(textBlock(title));
                var small = textBlock(note);
                small.FontSize = 12;
                small.Opacity = 0.65;
                label.Children.Add(small);
                var box = new CheckBox { Content = label, IsChecked = on, HorizontalAlignment = HorizontalAlignment.Stretch };
                add(box);
                return box;
            };
            Action<Action<GameOptions>> change = set =>
            {
                foreach (var g in games)
                {
                    var own = OptionsOf(g.Id);
                    set(own);
                    state.Options[g.Id.ToString()] = own;
                }
                Save();
            };

            var toggle = option("GTX 16 ray tracing", "Experimental. The files stay in the game folder while this is on. Start the game from Playnite (keep Steam running).",
                games.All(g => state.Games.Contains(g.Id)));
            toggle.Checked += (s, e) =>
            {
                if (games.Any(g => Find(g, "EasyAntiCheat|start_protected_game").Any()) && !ConfirmEac()) { toggle.IsChecked = false; return; }
                state.Games = state.Games.Union(games.Select(g => g.Id)).ToList();
                Save();
                Changed?.Invoke(games);
                if (Installed() == null && !state.Local && !UseFolder) Download();
                Apply(games);
            };
            toggle.Unchecked += (s, e) => { state.Games.RemoveAll(id => games.Any(g => g.Id == id)); Save(); Sweep(); Changed?.Invoke(games); };

            var reshade = option("ReShade", "Add it to the game with ReShade Manager first.", games.All(g => !OptionsOf(g.Id).NoReShade));
            reshade.Click += (s, e) => { change(o => o.NoReShade = reshade.IsChecked != true); Apply(games); };
            var keep = option("Save logs", "Keeps the logs of the last run, also ReShade.log.", games.All(g => OptionsOf(g.Id).Logs ?? state.Logs));
            keep.Click += (s, e) => change(o => o.Logs = keep.IsChecked == true);
            var crash = option("Crash tracking", "Slower. Also saves logs.", games.All(g => OptionsOf(g.Id).CrashTracking ?? state.CrashTracking));
            crash.Click += (s, e) => change(o => o.CrashTracking = crash.IsChecked == true);

            var version = VersionBox();
            version.HorizontalAlignment = HorizontalAlignment.Left;
            var use = new StackPanel();
            use.Children.Add(textBlock("Version to use (all games)"));
            version.Margin = new Thickness(0, 6, 0, 0);
            use.Children.Add(version);
            add(use);

            var source = new StackPanel();
            source.Children.Add(textBlock("My source folder (all games)"));
            source.Children.Add(FolderControls(textBlock, version));
            add(source);

            var logs = new Button { Content = "Open logs", MinWidth = 90 };
            logs.Click += (s, e) => OpenLogs();
            var page = new Button { Content = "Download page…", Margin = new Thickness(6, 0, 0, 0) };
            page.Click += (s, e) => ShowDownloadPage();
            var last = new StackPanel { Orientation = Orientation.Horizontal };
            last.Children.Add(logs);
            last.Children.Add(page);
            add(last);
            panel.Children.Add(makeSection("GTX 16 ray tracing", "RtIconGeometry", rows));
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

        public static void GameStarting(Game game, string exe, int vramMb)
        {
            if (game == null || root == null || !IsOn(game.Id)) return;
            try
            {
                Restore();
                if (Find(game, "BattlEye|^BEService").Any()) { Note("not used, this game has BattlEye."); return; }
                var layer = LayerDir();
                if (layer == null) { Note(UseFolder ? "your folder is not built yet, press Build." : "not downloaded yet, open the download page."); return; }
                var real = RealExe(game, exe);
                if (real == null) { Note("no .exe found for " + game.Name + ". Install folder: " + (Folder(game) ?? "not set in Playnite (Edit game > Installation)")); return; }
                var dir = Path.GetDirectoryName(real);
                var own = OptionsOf(game.Id);
                bool track = own.CrashTracking ?? state.CrashTracking;
                bool save = track || (own.Logs ?? state.Logs);
                var reshade = Place(game, dir, layer, !own.NoReShade);
                state.GameDir = dir;
                // ReShade goes in as a Vulkan layer, above ours, so it needs no file name in the game folder.
                Env("VK_ADD_LAYER_PATH", reshade == null ? layer : layer + ";" + reshade);
                Env("VK_INSTANCE_LAYERS", reshade == null ? "VK_LAYER_GTX16_rt" : "VK_LAYER_reshade;VK_LAYER_GTX16_rt");
                if (reshade != null)
                {
                    Env("RESHADE_DISABLE_LOADING_CHECK", "1");
                    Env("RESHADE_DISABLE_GRAPHICS_HOOK", "1"); // Vulkan only
                }
                if (own.NoReShade) Env("DISABLE_VK_LAYER_reshade_1", "1");
                Env("GTX16_TRIANGLE", "1");
                Env("GTX16_NO_OWN_SCENE", "1");
                Env("GTX16_DRIVER_RT", "1");
                var logs = LogsDir;
                state.LogTo = save ? logs : null;
                Save();
                if (save)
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
                Env("GTX16_CRUMBS", track ? "1" : "0");
                if (track) Env("VKD3D_CONFIG", "fault");
                // The overlay's VRAM limit: DXVK reports the smaller card, our layer the smaller live budget.
                if (vramMb > 0) Env("GTX16_VRAM_MB", vramMb.ToString());
                Env("DXVK_CONFIG", "dxgi.hideNvidiaGpu = False" + (vramMb > 0 ? "; dxgi.maxDeviceMemory = " + vramMb : ""));
                if (new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
                {
                    state.RegValue = Path.Combine(layer, "gtx16_layer.json"); // Vulkan ignores the path variable for admins
                    state.ReShadeRegValue = reshade == null ? null : Path.Combine(reshade, "ReShade64.json");
                    using (var key = Registry.LocalMachine.CreateSubKey(LayerKey))
                    {
                        key.SetValue(state.RegValue, 0, RegistryValueKind.DWord);
                        if (state.ReShadeRegValue != null) key.SetValue(state.ReShadeRegValue, 0, RegistryValueKind.DWord);
                    }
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

        // Unreal games: the real program is the Shipping .exe, not the small one at the top.
        private static string RealExe(Game game, string exe) =>
            exe != null && exe.IndexOf("\\Binaries\\", StringComparison.OrdinalIgnoreCase) >= 0 ? exe
                : Find(game, "-(Win64|WinGDK)-Shipping\\.exe$").FirstOrDefault() ?? exe ?? BiggestExe(game);

        // Easy Anti-Cheat games keep the files only while they run: a start from the store must find the folder clean.
        private static bool HasEac(Game game) => Find(game, "EasyAntiCheat|start_protected_game").Any();

        // Puts our files into the game folder, undoing an earlier time first. Returns the ReShade layer folder.
        private static string Place(Game game, string dir, string layer, bool useReShade)
        {
            var key = game.Id.ToString();
            if (state.Placed.TryGetValue(key, out var old) && old != dir) Unplace(old);
            Unplace(dir);
            // Written down before touching the folder, so it can always be undone.
            if (HasEac(game)) { state.Placed.Remove(key); state.GameDir = dir; }
            else state.Placed[key] = dir;
            Save();
            try
            {
                var reshade = MakeRoom(dir, useReShade); // ReShade or OptiScaler may be using our file names
                foreach (var name in Dlls)
                {
                    var file = Path.Combine(dir, name);
                    if (File.Exists(file)) File.Move(file, file + ".gtx16_backup");
                    else File.WriteAllText(file + ".gtx16_added", "added by Playnite Overlay");
                    File.Copy(Path.Combine(layer, "dx12", name), file);
                    Mark(file);
                }
                return reshade;
            }
            catch
            {
                // Never leave half a set behind.
                try { Unplace(dir); state.Placed.Remove(key); Save(); } catch { }
                throw;
            }
        }

        // Puts the files into the folders right away, when a switch is changed.
        private static void Apply(List<Game> games)
        {
            foreach (var game in games)
            {
                if (!IsOn(game.Id) || game.Id == active) continue;
                try
                {
                    var layer = LayerDir();
                    var real = RealExe(game, null);
                    if (layer == null || real == null || HasEac(game) || Find(game, "BattlEye|^BEService").Any()) continue;
                    Place(game, Path.GetDirectoryName(real), layer, !OptionsOf(game.Id).NoReShade);
                }
                catch (Exception ex) { Note("files not added for " + game.Name + " (is it running?): " + ex.Message); }
            }
        }

        // Takes the files out of games whose switch is off.
        private static void Sweep()
        {
            foreach (var pair in state.Placed.ToList())
            {
                if ((Supported && state.Games.Any(id => id.ToString() == pair.Key)) || active.ToString() == pair.Key) continue;
                try { Unplace(pair.Value); state.Placed.Remove(pair.Key); }
                catch (Exception ex) { Note("files not removed yet, close the game: " + ex.Message); }
            }
            Save();
        }

        private static string Stamp(string file)
        {
            var info = new FileInfo(file);
            return info.Exists ? info.Length + "|" + info.LastWriteTimeUtc.Ticks : "none";
        }

        // Remembers what we left, to notice when an update or a mod tool has put its own file there.
        private static void Mark(string file) => File.WriteAllText(file + ".gtx16_ours", Stamp(file));

        private static void Unplace(string dir)
        {
            if (!Directory.Exists(dir)) return;
            foreach (var name in Dlls.Concat(new[] { "d3d11.dll", "winmm.dll", "version.dll", "ReShade64.dll", "OptiScaler.ini" }))
            {
                var file = Path.Combine(dir, name);
                bool replaced = File.Exists(file + ".gtx16_ours") && File.Exists(file) && File.ReadAllText(file + ".gtx16_ours") != Stamp(file);
                if (File.Exists(file + ".gtx16_added")) { if (!replaced) File.Delete(file); File.Delete(file + ".gtx16_added"); }
                if (File.Exists(file + ".gtx16_backup"))
                {
                    if (replaced)
                    {
                        // The newer file stays. The old one is kept beside it, nothing is lost.
                        File.Delete(file + ".gtx16_old");
                        File.Move(file + ".gtx16_backup", file + ".gtx16_old");
                    }
                    else { File.Delete(file); File.Move(file + ".gtx16_backup", file); }
                }
                File.Delete(file + ".gtx16_ours");
            }
            var ini = Path.Combine(dir, "OptiScaler.ini");
            if (!File.Exists(ini + ".gtx16_reshade_off")) return;
            if (File.Exists(ini)) SetLoadReShade(ini, true);
            File.Delete(ini + ".gtx16_reshade_off");
        }

        private static void SetLoadReShade(string ini, bool on) => File.WriteAllLines(ini, File.ReadAllLines(ini)
            .Select(l => Regex.IsMatch(l, @"^\s*LoadReshade\s*=", RegexOptions.IgnoreCase) ? "LoadReshade=" + (on ? "true" : "false") : l).ToArray());

        private static string WhatIs(string file)
        {
            if (!File.Exists(file)) return "";
            var info = FileVersionInfo.GetVersionInfo(file);
            var text = info.ProductName + " " + info.FileDescription + " " + info.OriginalFilename;
            return text.IndexOf("OptiScaler", StringComparison.OrdinalIgnoreCase) >= 0 ? "OptiScaler"
                : text.IndexOf("ReShade", StringComparison.OrdinalIgnoreCase) >= 0 ? "ReShade" : "";
        }

        // Adds a file of ours. Unplace() removes it.
        private static void AddFile(string from, string file)
        {
            File.WriteAllText(file + ".gtx16_added", "added by Playnite Overlay");
            File.Copy(from, file);
            Mark(file);
        }

        // OptiScaler also works as winmm.dll or version.dll, and it can load ReShade as ReShade64.dll.
        // Only copies are made here; Unplace() puts everything back.
        // Returns the folder with the ReShade Vulkan layer, or null when ReShade is not used.
        private static string MakeRoom(string dir, bool useReShade)
        {
            var proxies = new[] { "winmm.dll", "version.dll", "dbghelp.dll", "wininet.dll" };
            bool opti = proxies.Any(n => WhatIs(Path.Combine(dir, n)) == "OptiScaler");
            var found = new[] { "ReShade64.dll", "dxgi.dll", "d3d12.dll", "d3d11.dll", "winmm.dll", "version.dll" }
                .Select(n => Path.Combine(dir, n)).Where(f => WhatIs(f) == "ReShade").ToList();
            string layer = useReShade && found.Count > 0 ? ReShadeLayer(found[0]) : null;
            if (useReShade && found.Count == 0 && File.Exists(Path.Combine(dir, "ReShade.ini")))
                Note("ReShade is off: its .dll was not found in the game folder. Add it again with ReShade Manager.");
            // A ReShade loaded under another name would block the layer. dxgi and d3d12 are replaced anyway.
            foreach (var file in found.Where(f => !Dlls.Contains(Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                && !f.EndsWith("ReShade64.dll", StringComparison.OrdinalIgnoreCase)))
            {
                File.Move(file, file + ".gtx16_backup");
                Mark(file);
            }
            foreach (var name in new[] { "dxgi.dll", "d3d12.dll" })
            {
                var file = Path.Combine(dir, name);
                if (WhatIs(file) != "OptiScaler" || opti) continue;
                var free = proxies.Take(2).Select(n => Path.Combine(dir, n)).FirstOrDefault(f => !File.Exists(f));
                if (free == null) { Note("OptiScaler is off for this run: winmm.dll and version.dll are taken."); continue; }
                AddFile(file, free);
                opti = true;
            }
            // OptiScaler must not load a second ReShade.
            var ini = Path.Combine(dir, "OptiScaler.ini");
            if (opti && File.Exists(ini) && File.ReadAllLines(ini).Any(l => Regex.IsMatch(l, @"^\s*LoadReshade\s*=\s*true", RegexOptions.IgnoreCase)))
            {
                File.WriteAllText(ini + ".gtx16_reshade_off", "set by Playnite Overlay");
                SetLoadReShade(ini, false);
            }
            return layer;
        }

        // A copy of the game's own ReShade with the description file Vulkan needs.
        private static string ReShadeLayer(string dll)
        {
            var dir = Path.Combine(root, "reshade");
            Directory.CreateDirectory(dir);
            File.Copy(dll, Path.Combine(dir, "ReShade64.dll"), true);
            File.WriteAllText(Path.Combine(dir, "ReShade64.json"),
                "{\"file_format_version\":\"1.0.0\",\"layer\":{\"name\":\"VK_LAYER_reshade\",\"type\":\"GLOBAL\"," +
                "\"library_path\":\".\\\\ReShade64.dll\",\"api_version\":\"1.3.268\",\"implementation_version\":\"1\"," +
                "\"description\":\"ReShade\",\"device_extensions\":[{\"name\":\"VK_EXT_tooling_info\",\"spec_version\":\"1\"," +
                "\"entrypoints\":[\"vkGetPhysicalDeviceToolPropertiesEXT\"]}]}}");
            return dir;
        }

        public static void GameStopped(Game game)
        {
            if (game == null || game.Id != active) return;
            active = Guid.Empty;
            Sweep();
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
                    try
                    {
                        using (var key = Registry.LocalMachine.OpenSubKey(LayerKey, true))
                        {
                            key?.DeleteValue(state.RegValue, false);
                            if (state.ReShadeRegValue != null) key?.DeleteValue(state.ReShadeRegValue, false);
                        }
                        state.RegValue = state.ReShadeRegValue = null;
                    }
                    catch { }
                }
                if (state.GameDir == null) return;
                try
                {
                    var log = Path.Combine(state.GameDir, "ReShade.log");
                    if (state.LogTo != null && Directory.Exists(state.LogTo) && File.Exists(log))
                        File.Copy(log, Path.Combine(state.LogTo, "ReShade.log"), true);
                }
                catch { }
                // Files that stay are left alone; the rest (anti-cheat games, older versions) are removed now.
                if (!state.Placed.ContainsValue(state.GameDir)) Unplace(state.GameDir);
                state.GameDir = null;
                Save();
            }
        }
    }
}
