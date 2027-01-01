// Downloads, Installed components and component updates, laid out like the other extensions.
// Downloads only installs, Installed components only removes, Updates checks and updates.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Playnite.SDK;

namespace PlayniteGameOverlay
{
    internal static class Downloads
    {
        private static readonly string[] Modes = { "Never", "Check on launch", "Check daily", "Check weekly", "Check monthly", "Check and install on launch" };
        private static IPlayniteAPI api;
        private static string stateFile;
        private static event Action Changed; // something was installed or removed

        public static void Refresh() => Changed?.Invoke();

        // ---- Downloads ----

        public static FrameworkElement Create()
        {
            var panel = new StackPanel();
            panel.Children.Add(CheatEngineCard());
            if (RtLayer.Supported) panel.Children.Add(RtCard());
            return panel;
        }

        private static FrameworkElement CheatEngineCard()
        {
            var badges = new WrapPanel();
            var status = Note("");
            var bar = new ProgressBar { Height = 6, Maximum = 100, Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
            var get = new Button { Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 8, 0) };
            var page = LinkButton("https://www.cheatengine.org");
            Action show = () =>
            {
                bool installed = CheatEngine.Installed() != null;
                badges.Children.Clear();
                if (installed) badges.Children.Add(Badge("INSTALLED"));
                get.Content = installed ? "Verify" : "Download & install";
            };
            get.Click += async (s, e) =>
            {
                if (CheatEngine.IsComplete()) { status.Text = "Cheat Engine files are OK."; return; }
                get.IsEnabled = false;
                status.Text = "Downloading, then the installer opens. Decline other programs it offers.";
                bar.Value = 0;
                bar.Visibility = Visibility.Visible;
                try
                {
                    await CheatEngine.Install(percent => bar.Dispatcher.BeginInvoke(new Action(() => bar.Value = percent)));
                    status.Text = "";
                }
                catch (Exception ex) { status.Text = "Failed: " + ex.Message; }
                bar.Visibility = Visibility.Collapsed;
                get.IsEnabled = true;
                Refresh();
            };
            var actions = Actions(get, page);
            return Watch(Card(Title("Cheat Engine", badges), Note("Memory editor for single player games."), actions, status, bar), show);
        }

        private static FrameworkElement RtCard()
        {
            var badges = new WrapPanel();
            var status = Note("");
            var bar = new ProgressBar { Height = 6, IsIndeterminate = true, Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
            var build = new ComboBox { Width = 210, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
            foreach (var name in new[] { "Stable", "Nightly", "My own build" }) build.Items.Add(name);
            build.SelectedIndex = 0;
            var get = new Button { Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 8, 0) };
            var archive = new Button { Content = "Install from archive", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 8, 0) };
            var page = LinkButton("https://github.com/pahan3000/gtx16-rt-layer");
            Func<string> chosen = () => RtLayer.Builds[build.SelectedIndex];
            Action show = () =>
            {
                badges.Children.Clear();
                foreach (var name in RtLayer.Builds)
                    if (RtLayer.BuildVersion(name) != null) badges.Children.Add(Badge((name == "own" ? "MY OWN" : name.ToUpperInvariant()) + " INSTALLED"));
                bool own = chosen() == "own";
                archive.Visibility = own ? Visibility.Visible : Visibility.Collapsed;
                get.Content = own ? "Build from source" : RtLayer.BuildVersion(chosen()) != null ? "Verify" : "Download & install";
            };
            build.SelectionChanged += (s, e) => { status.Text = ""; show(); };
            Func<string, string, Task> install = async (name, zip) =>
            {
                build.IsEnabled = get.IsEnabled = archive.IsEnabled = false;
                status.Text = name == "own" && zip == null ? "Building... this can take a few minutes." : "Installing...";
                bar.Visibility = Visibility.Visible;
                try { await RtLayer.InstallBuild(name, zip); status.Text = "Installed."; }
                catch (Exception ex) { status.Text = "Failed: " + ex.Message; }
                bar.Visibility = Visibility.Collapsed;
                build.IsEnabled = get.IsEnabled = archive.IsEnabled = true;
                Refresh();
            };
            get.Click += async (s, e) =>
            {
                var name = chosen();
                if (name != "own" && RtLayer.BuildIsComplete(name)) { status.Text = "Files are OK."; return; }
                await install(name, null);
            };
            archive.Click += async (s, e) =>
            {
                var zip = api.Dialogs.SelectFile("Zip archive|*.zip");
                if (!string.IsNullOrEmpty(zip)) await install("own", zip);
            };
            var actions = Actions(build, get, archive, page);
            return Watch(Card(Title("GTX 16 ray tracing", badges), Note("Choose a build to download. This does not change the version in use."), actions, status, bar), show);
        }

        // ---- Installed components ----

        public static FrameworkElement CreateInstalled()
        {
            var panel = new StackPanel();
            Action show = () =>
            {
                panel.Children.Clear();
                var version = CheatEngine.Installed();
                if (version != null)
                    panel.Children.Add(InstalledRow("Cheat Engine" + (version.Major > 0 ? " " + version : ""), CheatEngine.Remove));
                if (RtLayer.Supported)
                    foreach (var build in RtLayer.Builds)
                    {
                        var name = build;
                        if (RtLayer.BuildVersion(name) == null) continue;
                        var title = "GTX 16 ray tracing " + (name == "own" ? "(my own build)" : name) + ": " + RtLayer.BuildVersion(name);
                        panel.Children.Add(InstalledRow(title, () => { RtLayer.RemoveBuild(name); return Task.CompletedTask; }));
                    }
                if (panel.Children.Count == 0) panel.Children.Add(Note("Nothing installed yet."));
            };
            return Watch(panel, show);
        }

        private static FrameworkElement InstalledRow(string title, Func<Task> remove)
        {
            var button = new Button { Content = "Remove", Padding = new Thickness(10, 4, 10, 4) };
            button.Click += async (s, e) =>
            {
                button.IsEnabled = false;
                try { await remove(); }
                catch (Exception ex) { MessageBox.Show(ex.Message, "Playnite Overlay 3000"); }
                button.IsEnabled = true;
                Refresh();
            };
            var dock = new DockPanel();
            DockPanel.SetDock(button, Dock.Right);
            dock.Children.Add(button);
            dock.Children.Add(new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
            return Styled(new Border { Child = dock });
        }

        // ---- Updates ----

        private static string ReadState(int line, string fallback)
        {
            try
            {
                var lines = File.ReadAllLines(stateFile);
                return lines.Length > line && lines[line].Length > 0 ? lines[line] : fallback;
            }
            catch { return fallback; }
        }

        private static void WriteState(string mode, long lastCheck)
        {
            try { File.WriteAllLines(stateFile, new[] { mode, lastCheck.ToString() }); }
            catch { }
        }

        private static string Mode => ReadState(0, "Check weekly");
        private static long LastCheck => long.TryParse(ReadState(1, "0"), out var ticks) ? ticks : 0;

        private static async Task<List<string>> Check()
        {
            var found = new List<string>();
            if (CheatEngine.HasUpdate()) found.Add("cheatengine");
            if (RtLayer.Supported)
                foreach (var build in new[] { "stable", "nightly" })
                {
                    if (RtLayer.BuildVersion(build) == null) continue;
                    var newer = await RtLayer.BuildHasUpdate(build);
                    if (newer == null) throw new InvalidOperationException("Could not reach GitHub. Try again later.");
                    if (newer.Value) found.Add(build);
                }
            WriteState(Mode, DateTime.UtcNow.Ticks);
            return found;
        }

        private static string NameOf(string id) => id == "cheatengine" ? "Cheat Engine " + CheatEngine.Latest : "GTX 16 ray tracing (" + id + ")";

        private static async Task Update(IEnumerable<string> ids)
        {
            foreach (var id in ids)
                if (id == "cheatengine") await CheatEngine.Install(null);
                else await RtLayer.InstallBuild(id, null);
        }

        public static FrameworkElement CreateUpdates()
        {
            var panel = new StackPanel();
            var status = Note("");
            var check = new Button { Content = "Check for updates", Padding = new Thickness(12, 7, 12, 7), HorizontalAlignment = HorizontalAlignment.Left };
            check.Click += async (s, e) =>
            {
                check.IsEnabled = false;
                status.Text = "Checking installed components for updates...";
                try
                {
                    var found = await Check();
                    if (found.Count == 0) status.Text = "No component updates found.";
                    else if (MessageBox.Show("Updates were found:\n\n" + string.Join("\n", found.Select(NameOf)) + "\n\nInstall them now?",
                        "Playnite Overlay 3000", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                    {
                        status.Text = "Updating...";
                        await Update(found);
                        status.Text = "Updated.";
                        Refresh();
                    }
                    else status.Text = "Updates are available.";
                }
                catch (Exception ex) { status.Text = "Failed: " + ex.Message; }
                check.IsEnabled = true;
            };
            panel.Children.Add(Styled(new Border { Child = check }));

            var mode = new ComboBox { Width = 230, VerticalAlignment = VerticalAlignment.Center };
            foreach (var name in Modes) mode.Items.Add(name);
            mode.SelectedItem = Mode;
            mode.SelectionChanged += (s, e) => WriteState((string)mode.SelectedItem, LastCheck);
            var dock = new DockPanel();
            DockPanel.SetDock(mode, Dock.Right);
            dock.Children.Add(mode);
            dock.Children.Add(new TextBlock { Text = "Automatic updates", VerticalAlignment = VerticalAlignment.Center });
            panel.Children.Add(Styled(new Border { Child = dock }));
            panel.Children.Add(status);
            return panel;
        }

        /// <summary>Runs the automatic component check shortly after Playnite starts.</summary>
        public static void Init(IPlayniteAPI playnite, string userData)
        {
            api = playnite;
            stateFile = Path.Combine(userData, "component-updates.txt");
            Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30));
                    var mode = Mode;
                    if (mode == "Never") return;
                    var days = mode == "Check daily" ? 1 : mode == "Check weekly" ? 7 : mode == "Check monthly" ? 30 : 0;
                    if (DateTime.UtcNow.Ticks - LastCheck < TimeSpan.FromDays(days).Ticks) return;
                    var found = await Check();
                    // Cheat Engine has an installer with its own questions, so it is never installed by itself.
                    if (mode == "Check and install on launch" && !RtLayer.Running)
                    {
                        var quiet = found.Where(id => id != "cheatengine").ToList();
                        await Update(quiet);
                        found = found.Except(quiet).ToList();
                    }
                    if (found.Count > 0)
                        api.Notifications.Add(new NotificationMessage("PlayniteOverlay3000-components",
                            "Updates available: " + string.Join(", ", found.Select(NameOf)) + ". Open the extension settings > Updates.", NotificationType.Info));
                }
                catch (Exception ex) { LogManager.GetLogger().Warn(ex, "Component update check failed"); }
            });
        }

        // ---- shared pieces ----

        private static TextBlock Note(string text) => new TextBlock { Text = text, Opacity = 0.65, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) };

        private static FrameworkElement Title(string name, WrapPanel badges)
        {
            var title = new WrapPanel();
            title.Children.Add(new TextBlock { Text = name, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
            title.Children.Add(badges);
            return title;
        }

        private static Border Badge(string text) => new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0x26, 0x3D, 0xCF, 0x7A)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, 0x3D, 0xCF, 0x7A)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1, 6, 1),
            Margin = new Thickness(0, 0, 6, 0),
            Child = new TextBlock { Text = "\u2713 " + text, FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(0x3D, 0xCF, 0x7A)) }
        };

        private static Button LinkButton(string url)
        {
            var button = new Button { Content = "Homepage", Padding = new Thickness(10, 4, 10, 4) };
            button.Click += (s, e) => { try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { } };
            return button;
        }

        private static WrapPanel Actions(params UIElement[] items)
        {
            var actions = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            foreach (var item in items) actions.Children.Add(item);
            return actions;
        }

        private static Border Card(params UIElement[] parts)
        {
            var stack = new StackPanel();
            foreach (var part in parts) stack.Children.Add(part);
            return Styled(new Border { Child = stack });
        }

        // The settings page has a row style; the separate download window does not.
        private static Border Styled(Border border)
        {
            border.Loaded += (s, e) =>
            {
                var style = border.TryFindResource("SettingRow") as Style;
                if (style != null) border.Style = style;
                else { border.Padding = new Thickness(12); border.BorderBrush = Brushes.DimGray; border.BorderThickness = new Thickness(0, 0, 0, 1); }
            };
            return border;
        }

        // Keeps a part up to date while it is on screen.
        private static FrameworkElement Watch(FrameworkElement element, Action show)
        {
            element.Loaded += (s, e) => { Changed -= show; Changed += show; show(); };
            element.Unloaded += (s, e) => Changed -= show;
            return element;
        }
    }
}
