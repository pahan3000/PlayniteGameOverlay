// Trainer panel: downloads and starts a FLiNG trainer per game, and switches a running FLiNG trainer by pressing its own numpad hotkeys, and remembers per game
// what was on and which values were picked. The overlay cannot read the trainer or type into its value boxes,
// so values are only kept as a note. Main files only carry hooks marked "// trainer".
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Button = System.Windows.Controls.Button;
using Border = System.Windows.Controls.Border;
using Panel = System.Windows.Controls.Panel;
using ScrollViewer = System.Windows.Controls.ScrollViewer;
using ScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility;
using StackPanel = System.Windows.Controls.StackPanel;
using TextBlock = System.Windows.Controls.TextBlock;
using Expander = System.Windows.Controls.Expander;
using Game = Playnite.SDK.Models.Game;
using IOPath = System.IO.Path;
using File = System.IO.File;
using Directory = System.IO.Directory;

namespace PlayniteGameOverlay
{
    public sealed class Cheat
    {
        public string Keys;
        public string Name;
        public double? Default;
    }

    public partial class OverlaySettings
    {
        private bool _showTrainerButton = true;
        private bool _showTrainerButtonBackup = true;

        /// <summary>The Trainer button in the overlay, and "start with the game". Off hides both.</summary>
        public bool ShowTrainerButton
        {
            get => _showTrainerButton;
            set => SetValue(ref _showTrainerButton, value);
        }
    }

    public sealed class TrainerInfo
    {
        public string Exe;
        public bool Auto;
    }

    public static class Trainer
    {
        public static string Folder;

        // Cronos: The New Dawn, FLiNG "Plus 27" trainer
        private const string Cronos = @"Num 1|God Mode / Ignore Hits
Num 2|Infinite Health
Num 3|Infinite Ammo
Num 4|No Reload
Num 5|Super Accuracy
Num 6|No Recoil
Num 7|Rapid Fire
Num 8|Instant Charge Shoot
Num 9|Infinite Throwables
Num 0|One Hit Kills
Num .|Damage Multiplier|2
Num +|Defense Multiplier|2
Ctrl+Num 1|Edit Energy|9999999
Ctrl+Num 2|Edit Core|99
Ctrl+Num 3|Edit Chemicals|99
Ctrl+Num 4|Edit Metal Scraps|99
Ctrl+Num 5|Energy Pickup Multiplier|2
Ctrl+Num 6|Infinite Consumables
Ctrl+Num 7|No Crafting Requirement
Ctrl+Num 8|Upgrade Without Core
Alt+Num 1|Increase Resource Cap|100
Alt+Num 2|Edit Inventory Size|100
Alt+Num 3|Movement Speed|2
Alt+Num 4|Player Speed|2
Alt+Num 5|AI Speed|0.5
Alt+Num 6|Game Speed|2.5
Alt+Num 7|FOV|100";

        private static readonly Dictionary<string, byte> NavigationKeys = new Dictionary<string, byte>
        {
            { "pageup", 0x21 }, { "pagedown", 0x22 }, { "end", 0x23 }, { "home", 0x24 }, { "insert", 0x2D }, { "delete", 0x2E }
        };

        /// <summary>The "Num 1 – God Mode" lines of a FLiNG trainer page, as "hotkey|name|default" lines.</summary>
        public static List<string> ParseOptions(string html)
        {
            var text = Regex.Replace(html ?? "", @"<(br|/p|/li|/div|/tr|/h\d)\b[^>]*>", "\n", RegexOptions.IgnoreCase);
            text = System.Net.WebUtility.HtmlDecode(Regex.Replace(text, "<[^>]*>", "")).Replace('\u00A0', ' ');
            var line = new Regex(@"^[\s•]*((?:(?:Ctrl|Alt|Shift)\s*\+\s*)*(?:Num(?:pad)?\s*[0-9.+\-*/]|F1[0-2]|F[1-9]|Home|End|Insert|Delete|PageUp|PageDown))\s*[\u2013\u2014-]\s*(\S.*?)\s*$",
                RegexOptions.IgnoreCase);
            var found = new List<string>();
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in text.Split('\n'))
            {
                var m = line.Match(row);
                if (!m.Success) continue;
                var keys = m.Groups[1].Value;
                var name = m.Groups[2].Value.Replace("|", "/");
                if (name.Length > 60 || KeyCodes(keys) == null || !used.Add(keys.Replace(" ", ""))) continue;
                // a value to remember, for the multipliers and speeds
                bool number = name.IndexOf("Multiplier", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Speed", StringComparison.OrdinalIgnoreCase) >= 0;
                found.Add(keys + "|" + name + (number ? "|2" : ""));
            }
            return found;
        }

        /// <summary>FLiNG publishes no starting values, so the cheats that take a number start from these.</summary>
        private static double? StartingValue(string name)
        {
            var n = (name ?? "").ToLowerInvariant();
            if (n.Contains("fov")) return 90;
            if (n.Contains("gravity")) return 1;
            if (n.Contains("multiplier") || n.Contains("speed")) return 2;
            if (n.StartsWith("edit ") || n.StartsWith("set ")) return 999;
            return null;
        }

        /// <summary>Virtual keys for a hotkey, modifiers first; null for a key this panel does not know.</summary>
        public static List<byte> KeyCodes(string text)
        {
            var rest = (text ?? "").Replace(" ", "").ToLowerInvariant().Replace("numpad", "num");
            var codes = new List<byte>();
            if (rest.StartsWith("ctrl+")) { codes.Add(0x11); rest = rest.Substring(5); }
            if (rest.StartsWith("alt+")) { codes.Add(0x12); rest = rest.Substring(4); }
            if (rest.StartsWith("shift+")) { codes.Add(0x10); rest = rest.Substring(6); }
            int f;
            byte named;
            if (rest.Length > 1 && rest[0] == 'f' && int.TryParse(rest.Substring(1), out f) && f >= 1 && f <= 12) codes.Add((byte)(0x6F + f));
            else if (NavigationKeys.TryGetValue(rest, out named)) codes.Add(named);
            else if (rest.Length == 4 && rest.StartsWith("num"))
            {
                char c = rest[3];
                if (c >= '0' && c <= '9') codes.Add((byte)(0x60 + (c - '0')));
                else if (c == '.') codes.Add(0x6E);
                else if (c == '+') codes.Add(0x6B);
                else if (c == '-') codes.Add(0x6D);
                else if (c == '*') codes.Add(0x6A);
                else if (c == '/') codes.Add(0x6F);
                else return null;
            }
            else return null;
            return codes;
        }

        /// <summary>trainer\\trainer.log, always written, started again with each game.</summary>
        public static void Log(string message)
        {
            try
            {
                Directory.CreateDirectory(Folder);
                File.AppendAllText(IOPath.Combine(Folder, "trainer.log"), DateTime.Now.ToString("HH:mm:ss ") + message + "\r\n");
            }
            catch { }
        }

        /// <summary>True when the process was started from inside the game's install folder.</summary>
        public static bool RunsFrom(int pid, string folder)
        {
            if (string.IsNullOrEmpty(folder) || folder.TrimEnd('\\', '/').Length < 4) return false;
            var path = ProcessPath(pid);
            return path != null && path.StartsWith(folder.TrimEnd('\\', '/') + "\\", StringComparison.OrdinalIgnoreCase);
        }

        private static string ProcessPath(int pid)
        {
            var handle = OpenProcess(0x1000, false, pid); // limited information: also works on protected games
            if (handle == IntPtr.Zero) return null;
            try
            {
                var path = new System.Text.StringBuilder(2048);
                int size = path.Capacity;
                return QueryFullProcessImageName(handle, 0, path, ref size) ? path.ToString() : null;
            }
            finally { CloseHandle(handle); }
        }

        [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(int access, bool inherit, int pid);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(IntPtr handle, int flags, System.Text.StringBuilder path, ref int size);

        private const string Site = "https://flingtrainer.com/";
        private static int _startGeneration;
        private static readonly HashSet<Guid> Busy = new HashSet<Guid>();

        public static bool Downloading(Guid game) { lock (Busy) return Busy.Contains(game); }

        private static string DirFor(Guid game) => IOPath.Combine(Folder, game.ToString());

        /// <summary>The game's trainer, or null. trainer.cfg holds "exe=" (inside the folder) and "auto=0|1".</summary>
        public static TrainerInfo Get(Guid game)
        {
            try
            {
                if (Folder == null || game == Guid.Empty) return null;
                string rel = null;
                bool auto = false;
                foreach (var line in File.ReadAllLines(IOPath.Combine(DirFor(game), "trainer.cfg")))
                {
                    if (line.StartsWith("exe=")) rel = line.Substring(4).Trim();
                    else if (line.StartsWith("auto=")) auto = line.Substring(5).Trim() == "1";
                }
                if (string.IsNullOrEmpty(rel) || IOPath.IsPathRooted(rel) || rel.Contains("..")) return null;
                var exe = IOPath.Combine(DirFor(game), rel);
                return File.Exists(exe) ? new TrainerInfo { Exe = exe, Auto = auto } : null;
            }
            catch { return null; }
        }

        private static void WriteConfig(string dir, string exe, bool auto)
        {
            File.WriteAllText(IOPath.Combine(dir, "trainer.cfg"), "exe=" + exe.Substring(dir.Length + 1) + "\nauto=" + (auto ? "1" : "0") + "\n");
        }

        public static void SetAuto(Guid game, bool auto)
        {
            var info = Get(game);
            if (info != null) try { WriteConfig(DirFor(game), info.Exe, auto); } catch { }
        }

        /// <summary>Drops the downloaded page's list; it belongs to the trainer that was downloaded.</summary>
        public static void ForgetList(Guid game) { try { File.Delete(FileFor(game, ".fling")); } catch { } }

        public static void Remove(Guid game)
        {
            try { Directory.Delete(DirFor(game), true); ForgetList(game); } catch (Exception ex) { Breadcrumb.Write("Trainer: could not remove: " + ex.Message); }
        }

        /// <summary>Takes a bare .exe or a .zip / .rar / .7z. The old trainer is only replaced when the new one unpacked.</summary>
        public static void Import(Guid game, string source)
        {
            var dir = DirFor(game);
            var temp = dir + ".new";
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
            Directory.CreateDirectory(temp);
            try
            {
                if (string.Equals(IOPath.GetExtension(source), ".exe", StringComparison.OrdinalIgnoreCase))
                    File.Copy(source, IOPath.Combine(temp, IOPath.GetFileName(source)));
                else if (Run("tar.exe", "-xf \"" + source + "\" -C \"" + temp + "\"") != 0)
                    throw new Exception("Windows could not open the archive. Unpack it and import the .exe");

                var skip = new[] { "unins", "vcredist", "vc_redist", "dotnet", "directx", "dxsetup", "crashpad" };
                var exe = Directory.GetFiles(temp, "*.exe", System.IO.SearchOption.AllDirectories)
                    .Where(f => !skip.Any(s => IOPath.GetFileName(f).ToLowerInvariant().Contains(s)))
                    .OrderByDescending(f => IOPath.GetFileName(f).IndexOf("trainer", StringComparison.OrdinalIgnoreCase) >= 0)
                    .ThenByDescending(f => new System.IO.FileInfo(f).Length)
                    .FirstOrDefault();
                if (exe == null) throw new Exception("No program (.exe) found in it");

                bool auto = Get(game)?.Auto ?? false;
                var relative = exe.Substring(temp.Length + 1);
                if (Directory.Exists(dir)) Directory.Delete(dir, true); // fails while the old trainer runs
                Directory.Move(temp, dir);
                WriteConfig(dir, IOPath.Combine(dir, relative), auto);
            }
            finally { try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch { } }
        }

        // curl.exe and tar.exe come with Windows 10 and later
        private static int Run(string tool, string arguments)
        {
            using (var p = Process.Start(new ProcessStartInfo
            {
                FileName = IOPath.Combine(Environment.SystemDirectory, tool),
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true
            }))
            {
                if (p.WaitForExit(200000)) return p.ExitCode;
                p.Kill();
                return -1;
            }
        }

        private static void Fetch(string url, string referer, string file)
        {
            int code = Run("curl.exe", "-fsSL --proto =https --proto-redir =https --connect-timeout 15 --max-time 180 --max-filesize 200000000"
                + " -A \"Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:140.0) Gecko/20100101 Firefox/140.0\""
                + " -e \"" + referer + "\" -o \"" + file + "\" \"" + url.Replace("\"", "%22") + "\"");
            if (code != 0) throw new Exception(code == 22 ? "FLiNG refused the request. Use Find on FLiNG and Import" : "Could not reach FLiNG (curl " + code + ")");
        }

        public static string SearchUrl(string game)
        {
            var name = Regex.Replace(Regex.Replace(game ?? "", "[\u2122\u00AE\u00A9]", ""), "\\s+", " ").Trim();
            return Site + "?s=" + Uri.EscapeDataString(name);
        }

        private static string Plain(string name)
        {
            var s = name.ToLowerInvariant().Replace("&", " and ");
            s = Regex.Replace(s, "['\u2019\u2122\u00AE\u00A9]", "");
            return Regex.Replace(s, @"[^\p{L}\p{Nd}]+", " ").Trim();
        }

        private static IEnumerable<KeyValuePair<string, string>> Links(string html, string prefix)
        {
            foreach (Match m in Regex.Matches(html, "<a\\s[^>]*?href=[\"'](" + Regex.Escape(prefix) + "[^\"'<>\\s]+)[\"'][^>]*>(.*?)</a>",
                RegexOptions.IgnoreCase | RegexOptions.Singleline))
            {
                var text = System.Net.WebUtility.HtmlDecode(Regex.Replace(m.Groups[2].Value, "<[^>]*>", "")).Trim();
                if (text.Length > 0) yield return new KeyValuePair<string, string>(m.Groups[1].Value, text);
            }
        }

        /// <summary>Finds, downloads and imports the newest trainer. Only an exact game name counts.</summary>
        private static void Download(Guid game, string title)
        {
            var work = DirFor(game) + ".dl";
            if (Directory.Exists(work)) Directory.Delete(work, true);
            Directory.CreateDirectory(work);
            try
            {
                var html = IOPath.Combine(work, "page.html");
                var search = SearchUrl(title);
                Fetch(search, Site, html);
                var wanted = new List<string> { Plain(title) };
                foreach (var edition in new[] { " deluxe edition", " definitive edition", " complete edition", " ultimate edition", " game of the year edition", " goty edition" })
                    if (wanted[0].EndsWith(edition)) wanted.Add(wanted[0].Substring(0, wanted[0].Length - edition.Length));
                var found = Links(File.ReadAllText(html), Site + "trainer/").ToList();
                var page = wanted.Select(w => found.FirstOrDefault(l => Plain(l.Value) == w + " trainer").Key).FirstOrDefault(k => k != null);
                if (page == null) throw new Exception("No FLiNG trainer named exactly \u201C" + title + "\u201D. Use Find on FLiNG and Import");

                Fetch(page, search, html);
                var pageText = File.ReadAllText(html);
                var options = ParseOptions(pageText);
                var link = Links(pageText, Site + "downloads/").FirstOrDefault().Key; // newest first
                if (link == null) throw new Exception("No download on FLiNG's page. Use Find on FLiNG and Import");

                var raw = IOPath.Combine(work, "file");
                Fetch(link, page, raw);
                var head = new byte[4];
                using (var stream = File.OpenRead(raw)) stream.Read(head, 0, 4);
                var magic = BitConverter.ToString(head);
                var ext = magic.StartsWith("50-4B") ? ".zip" : magic == "52-61-72-21" ? ".rar" : magic.StartsWith("37-7A") ? ".7z" : magic.StartsWith("4D-5A") ? ".exe" : null;
                if (ext == null) throw new Exception("FLiNG sent a web page instead of the file. Use Find on FLiNG and Import");

                var file = IOPath.Combine(work, "FLiNG Trainer" + ext);
                File.Move(raw, file);
                Import(game, file);
                if (options.Count > 0) File.WriteAllLines(FileFor(game, ".fling"), options);
                else File.Delete(FileFor(game, ".fling"));
            }
            finally { try { Directory.Delete(work, true); } catch { } }
        }

        /// <summary>Downloads in the background; done gets null, or what went wrong.</summary>
        public static void StartDownload(Guid game, string title, Action<string> done)
        {
            lock (Busy) if (!Busy.Add(game)) return;
            Task.Run(() =>
            {
                string error = null;
                try { Download(game, title); }
                catch (Exception ex) { error = ex.Message; try { Breadcrumb.Write("Trainer download: " + ex.Message); } catch { } }
                lock (Busy) Busy.Remove(game);
                done(error);
            });
        }

        public static void Start(Guid game)
        {
            var info = Get(game);
            if (info == null) return;
            try
            {
                Quiet(); // before the start, while the window to return to is still in front
                // the shell shows the administrator prompt trainers ask for
                Process.Start(new ProcessStartInfo { FileName = info.Exe, WorkingDirectory = IOPath.GetDirectoryName(info.Exe), UseShellExecute = true, WindowStyle = ProcessWindowStyle.Minimized });
            }
            catch (Exception ex) { try { Log("Could not start the trainer: " + ex.Message); } catch { } }
        }

        private static void Quiet()
        {
            TrainerQuiet.Watch(pid => GameAudioSession.TrySetMute(pid, null, true), WindowHelper.ForceFocusWindow, Log);
        }

        /// <summary>"Start with the game": waits for the game to be up, as trainers look for its window.</summary>
        public static void GameStarted(OverlaySettings settings, Guid game, string title, Func<int, bool> isGame)
        {
            int generation = Interlocked.Increment(ref _startGeneration);
            if (settings?.ShowTrainerButton != true || game == Guid.Empty) return;
            try { File.Delete(IOPath.Combine(Folder, "trainer.log")); } catch { }
            Log("Game started: " + title);
            if (Get(game)?.Auto ?? false)
                Task.Delay(12000).ContinueWith(_ => { if (generation == _startGeneration && !Running()) Start(game); });
            Task.Run(() => Watch(generation, settings, game, title, isGame));
        }

        /// <summary>While the game runs: sends the saved cheats to a trainer that started after the overlay closed,
        /// or that missed them because the game was not in front yet.</summary>
        private static void Watch(int generation, OverlaySettings settings, Guid game, string title, Func<int, bool> isGame)
        {
            int trainer = 0, upFor = 0, inFront = 0;
            var on = new HashSet<string>();
            var values = new Dictionary<string, double>();
            string last = null;
            Action<string> say = text => { if (text != last) Log(last = text); };
            while (generation == _startGeneration)
            {
                Thread.Sleep(1000);
                try
                {
                    if (settings.ShowTrainerButton != true || !Running()) { trainer = 0; say("No running trainer found"); continue; }
                    int now;
                    lock (Gate) now = _trainerPid;
                    if (now != trainer) { trainer = now; upFor = 0; inFront = 0; Quiet(); } // also one started by hand
                    say("Trainer is running (process " + now + ")");
                    // a trainer that has just opened ignores hotkeys until it has found the game
                    if (++upFor < 10) continue;

                    var list = List(game, title);
                    Load(game, on, values);
                    bool pending;
                    lock (Gate) pending = list.Any(c => on.Contains(c.Keys) != SentKeys.Contains(c.Keys));
                    if (!pending) { inFront = 0; if (on.Count == 0) say("No cheats are selected"); continue; }

                    uint front;
                    GetWindowThreadProcessId(GetForegroundWindow(), out front);
                    if (front == 0 || !isGame((int)front))
                    {
                        inFront = 0;
                        say("Waiting for the game to be in front. In front now: " + (ProcessPath((int)front) ?? "unknown"));
                        continue;
                    }
                    if (++inFront < 2) continue;
                    if (JustLaunched((int)front)) { say("Waiting for the game to finish loading"); continue; }

                    Send(game, list, (int)front);
                    inFront = 0;
                }
                catch (Exception ex) { try { Log("Error: " + ex.Message); } catch { } }
            }
        }

        /// <summary>A game that is still loading has nothing for the trainer to patch yet, so the keys are lost.</summary>
        private static bool JustLaunched(int pid)
        {
            try { using (var p = Process.GetProcessById(pid)) return (DateTime.Now - p.StartTime).TotalSeconds < 45; }
            catch { return false; } // no access to a protected game's start time
        }

        private static readonly object PressGate = new object();
        private static readonly object FileGate = new object(); // the saved switches are read while a click writes them

        /// <summary>A switch was just clicked: press its hotkey now. FLiNG hotkeys are global, so the game need not be in front.</summary>
        public static void SendNow(Guid game, string title, int gamePid)
        {
            var list = List(game, title);
            Task.Run(() =>
            {
                try
                {
                    if (!Running()) { Log("Switch saved: no running trainer yet"); return; }
                    if (gamePid > 0 && JustLaunched(gamePid)) return; // Watch sends it once the game has loaded
                    Send(game, list, 0);
                }
                catch (Exception ex) { try { Log("Error: " + ex.Message); } catch { } }
            });
        }

        /// <summary>Presses the hotkeys that differ from what the trainer has, as long as the game stays in front (0: wherever the focus is).</summary>
        private static void Send(Guid game, List<Cheat> list, int gamePid)
        {
            lock (PressGate)
            {
                var on = new HashSet<string>();
                Load(game, on, new Dictionary<string, double>()); // the newest choice, not the one from when this was queued
                List<Cheat> todo;
                lock (Gate) todo = list.Where(c => on.Contains(c.Keys) != SentKeys.Contains(c.Keys)).ToList();
                foreach (var cheat in todo)
                {
                    uint front;
                    GetWindowThreadProcessId(GetForegroundWindow(), out front);
                    if (gamePid > 0 && front != (uint)gamePid) return;
                    Press(KeyCodes(cheat.Keys));
                    lock (Gate) { if (!SentKeys.Remove(cheat.Keys)) SentKeys.Add(cheat.Keys); }
                    Log("Pressed " + cheat.Keys + " (" + cheat.Name + ")");
                    Thread.Sleep(350); // the trainer can be busy switching one on and miss the next key
                }
            }
        }

        public static void GameStopped(Guid game)
        {
            Interlocked.Increment(ref _startGeneration);
            Task.Run(() => Close(game));
        }

        /// <summary>Closes this game's trainer. It usually runs as administrator, so ending it may need the same.</summary>
        private static void Close(Guid game)
        {
            try
            {
                var info = Get(game);
                if (info == null) return;
                bool denied = false;
                foreach (var p in Process.GetProcessesByName(IOPath.GetFileNameWithoutExtension(info.Exe)))
                {
                    using (p)
                    {
                        try { p.Kill(); }
                        catch (System.ComponentModel.Win32Exception) { denied = true; }
                        catch (InvalidOperationException) { } // already gone
                    }
                }
                if (!denied) return;
                Process.Start(new ProcessStartInfo
                {
                    FileName = IOPath.Combine(Environment.SystemDirectory, "taskkill.exe"),
                    Arguments = "/F /IM \"" + IOPath.GetFileName(info.Exe) + "\"",
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                });
            }
            catch (Exception ex) { try { Breadcrumb.Write("Trainer close: " + ex.Message); } catch { } }
        }

        /// <summary>The "Trainer" section of a game's settings window: the same choices as the overlay's panel.</summary>
        public static void AddPerGameSection(Panel panel, List<Game> games, OverlaySettings s, Window window, Func<string, string, FrameworkElement, Expander> makeSection, Func<FrameworkElement, Border> makeRow, Func<string, TextBlock> textBlock)
        {
            try
            {
                if (panel == null || games == null || games.Count != 1 || s?.ShowTrainerButton != true || Folder == null) return;
                window.Resources["TrainerIconGeometry"] = System.Windows.Media.Geometry.Parse("M13,2 L4,14 L11,14 L10,22 L20,9 L13,9 Z");
                var game = games[0].Id;
                var title = games[0].Name;
                var stack = new StackPanel();
                Action<string> fill = null;
                fill = message =>
                {
                    stack.Children.Clear();
                    var info = Get(game);
                    bool busy = Downloading(game);
                    var trainerTitle = textBlock("FLiNG trainer");
                    trainerTitle.FontWeight = FontWeights.SemiBold;
                    stack.Children.Add(trainerTitle);
                    var status = textBlock(message ?? (busy ? "Downloading..." : info == null ? "No trainer downloaded for this game." : IOPath.GetFileNameWithoutExtension(info.Exe)));
                    status.TextWrapping = TextWrapping.Wrap;
                    stack.Children.Add(status);

                    if (info != null)
                    {
                        var auto = new System.Windows.Controls.CheckBox { Content = "Start with the game", IsChecked = info.Auto, Margin = new Thickness(0, 8, 0, 0) };
                        auto.Click += (a, e) => SetAuto(game, auto.IsChecked == true);
                        stack.Children.Add(auto);
                    }

                    Action<string> heading = text =>
                    {
                        var label = textBlock(text);
                        label.FontWeight = FontWeights.SemiBold;
                        label.Margin = new Thickness(0, 14, 0, 0);
                        stack.Children.Add(label);
                    };
                    Action engine = () =>
                    {
                        heading("Cheat Engine");
                        var b = new Button { Content = CheatEngine.ButtonText, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
                        b.Click += (a, e) => CheatEngine.ShowOrInstall();
                        stack.Children.Add(b);
                    };

                    var buttons = new System.Windows.Controls.WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
                    Action<string, Action<Button>> add = (text, click) =>
                    {
                        var b = new Button { Content = text, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 10, 8) };
                        b.Click += (a, e) => click(b);
                        buttons.Children.Add(b);
                    };
                    if (!busy)
                    {
                        add(info == null ? "Download from FLiNG" : "Update from FLiNG", b =>
                        {
                            StartDownload(game, title, error => window.Dispatcher.BeginInvoke(new Action(() => fill(error ?? "Trainer ready."))));
                            fill(null);
                        });
                        add("Find on FLiNG", b => { try { Process.Start(new ProcessStartInfo { FileName = SearchUrl(title), UseShellExecute = true }); } catch { } });
                        add("Import file...", b =>
                        {
                            var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "Trainer|*.exe;*.zip;*.rar;*.7z" };
                            if (dialog.ShowDialog() != true) return;
                            try { Import(game, dialog.FileName); ForgetList(game); fill(null); }
                            catch (Exception ex) { fill(ex.Message); }
                        });
                    }
                    if (info != null && !busy)
                    {
                        add("Start trainer", b => Start(game));
                        add("Remove trainer", b =>
                        {
                            if ((string)b.Content != "Press again to remove") { b.Content = "Press again to remove"; return; }
                            Remove(game);
                            fill(null);
                        });
                    }
                    stack.Children.Add(buttons);

                    var cheats = List(game, title);
                    if (cheats.Count == 0) { engine(); return; }
                    var on = new HashSet<string>();
                    var values = new Dictionary<string, double>();
                    Load(game, on, values);
                    var note = textBlock("Cheats are switched right away. Numbers are saved for you to type into the trainer.");
                    note.FontSize = 12;
                    note.TextWrapping = TextWrapping.Wrap;
                    note.SetResourceReference(TextBlock.ForegroundProperty, "ReShadeTextMuted");
                    stack.Children.Add(note);
                    foreach (var cheat in cheats)
                    {
                        var box = new System.Windows.Controls.CheckBox { Content = cheat.Name, IsChecked = on.Contains(cheat.Keys), Margin = new Thickness(0, 6, 0, 0) };
                        box.Click += (a, e) =>
                        {
                            Load(game, on, values); // the overlay may have changed it meanwhile
                            if (box.IsChecked == true) on.Add(cheat.Keys); else on.Remove(cheat.Keys);
                            Save(game, on, values);
                            if (games[0].IsRunning) SendNow(game, title, 0);
                        };
                        stack.Children.Add(box);
                        if (cheat.Default == null) continue;
                        double number;
                        if (!values.TryGetValue(cheat.Keys, out number)) number = cheat.Default.Value;
                        var field = new System.Windows.Controls.TextBox
                        {
                            Text = number.ToString(CultureInfo.InvariantCulture),
                            Width = 110,
                            HorizontalAlignment = HorizontalAlignment.Left,
                            Margin = new Thickness(0, 4, 0, 4),
                            Padding = new Thickness(6, 3, 6, 3)
                        };
                        field.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "ReShadeText");
                        field.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "UiCard");
                        field.SetResourceReference(System.Windows.Controls.Control.BorderBrushProperty, "UiBorder");
                        field.TextChanged += (a, e) =>
                        {
                            double typed;
                            if (!double.TryParse(field.Text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out typed)) return;
                            Load(game, on, values);
                            values[cheat.Keys] = typed;
                            Save(game, on, values);
                        };
                        stack.Children.Add(field);
                    }
                    engine();
                };
                fill(null);
                panel.Children.Add(makeSection("Cheats", "TrainerIconGeometry", makeRow(stack)));
            }
            catch (Exception ex) { try { Breadcrumb.Write("Trainer section failed: " + ex.Message); } catch { } }
        }

        private static string FileFor(Guid game, string extension) => IOPath.Combine(Folder, game + extension);

        /// <summary>trainer\&lt;game id&gt;.options ("hotkey|name|default" per line) wins; Cronos is built in.</summary>
        public static List<Cheat> List(Guid game, string title)
        {
            var found = new List<Cheat>();
            if (Folder == null || game == Guid.Empty) return found;
            string text = null;
            try
            {
                foreach (var kind in new[] { ".options", ".fling" })
                    if (text == null && File.Exists(FileFor(game, kind))) text = File.ReadAllText(FileFor(game, kind));
            }
            catch { }
            if (text == null && (title ?? "").IndexOf("cronos", StringComparison.OrdinalIgnoreCase) >= 0) text = Cronos;
            if (text == null) return found;
            foreach (var line in text.Split('\n'))
            {
                var parts = line.Trim().Split('|');
                if (parts.Length < 2 || KeyCodes(parts[0]) == null) continue;
                double value;
                bool has = parts.Length > 2 && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out value);
                found.Add(new Cheat
                {
                    Keys = parts[0].Trim(),
                    Name = parts[1].Trim(),
                    Default = has ? (double?)double.Parse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture) : StartingValue(parts[1].Trim())
                });
            }
            return found;
        }

        public static void Load(Guid game, HashSet<string> on, Dictionary<string, double> values)
        {
            on.Clear();
            values.Clear();
            try
            {
                lock (FileGate)
                {
                if (!File.Exists(FileFor(game, ".saved"))) return;
                foreach (var line in File.ReadAllLines(FileFor(game, ".saved")))
                {
                    var parts = line.Split('|');
                    double value;
                    if (parts.Length == 2 && parts[0] == "on") on.Add(parts[1]);
                    else if (parts.Length == 3 && parts[0] == "value" && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out value))
                        values[parts[1]] = value;
                }
                }
            }
            catch { }
        }

        public static void Save(Guid game, HashSet<string> on, Dictionary<string, double> values)
        {
            try
            {
                Directory.CreateDirectory(Folder);
                lock (FileGate) File.WriteAllLines(FileFor(game, ".saved"), on.Select(k => "on|" + k)
                    .Concat(values.Select(v => "value|" + v.Key + "|" + v.Value.ToString(CultureInfo.InvariantCulture))).ToArray());
            }
            catch (Exception ex) { try { Breadcrumb.Write("Trainer: could not save: " + ex.Message); } catch { } }
        }

        // What has been switched on in the trainer that runs now.
        private static readonly HashSet<string> SentKeys = new HashSet<string>();
        private static int _trainerPid;
        private static readonly object Gate = new object();

        /// <summary>True while a trainer runs. A restarted trainer has everything off.</summary>
        public static bool Running()
        {
            int pid = 0;
            foreach (var p in Process.GetProcesses())
            {
                using (p)
                {
                    // the lowest id, so that the answer does not change with the order of the list
                    if (p.ProcessName.IndexOf("trainer", StringComparison.OrdinalIgnoreCase) >= 0 && (pid == 0 || p.Id < pid)) pid = p.Id;
                }
            }
            lock (Gate)
            {
                if (pid != _trainerPid) SentKeys.Clear();
                _trainerPid = pid;
            }
            return pid != 0;
        }

        public static void ForgetSent() { lock (Gate) SentKeys.Clear(); }

        [DllImport("user32.dll")] private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
        [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint code, uint type);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);

        private static uint Extended(byte vk) => vk == 0x6F || NavigationKeys.ContainsValue(vk) ? 1u : 0u;

        private static void Press(List<byte> codes)
        {
            // Ctrl / Alt go down first and come up last, each step long enough for a trainer that polls the keys
            foreach (var vk in codes) { keybd_event(vk, (byte)MapVirtualKey(vk, 0), Extended(vk), UIntPtr.Zero); Thread.Sleep(60); }
            Thread.Sleep(120);
            for (int i = codes.Count - 1; i >= 0; i--) { keybd_event(codes[i], (byte)MapVirtualKey(codes[i], 0), 2 | Extended(codes[i]), UIntPtr.Zero); Thread.Sleep(30); }
        }

        /// <summary>After the overlay closed: presses the hotkeys that make the trainer match what is saved.</summary>
        public static void Apply(Guid game, string title, int gamePid)
        {
            var list = List(game, title);
            if (list.Count == 0) return;
            var on = new HashSet<string>();
            var values = new Dictionary<string, double>();
            Load(game, on, values);
            Task.Run(() =>
            {
                try
                {
                    if (!Running()) return;
                    lock (Gate) if (!list.Any(c => on.Contains(c.Keys) != SentKeys.Contains(c.Keys))) return;

                    // only type into the game: wait for it to be in front again
                    uint front = 0;
                    for (int i = 0; i < 30; i++)
                    {
                        Thread.Sleep(100);
                        GetWindowThreadProcessId(GetForegroundWindow(), out front);
                        if (front == (uint)gamePid && i >= 2) break;
                    }
                    if (front != (uint)gamePid) { Log("Overlay closed, but the game was not in front: keys not sent"); return; }

                    if (JustLaunched(gamePid)) return; // Watch sends them once the game has loaded

                    Send(game, list, gamePid);
                }
                catch (Exception ex) { try { Breadcrumb.Write("Trainer: " + ex.Message); } catch { } }
            });
        }
    }

    public partial class OverlayWindow
    {
        private Button _trainerButton;
        private Border _trainerPanel;
        private StackPanel _trainerRows;
        private TextBlock _trainerStatus;
        private List<Cheat> _cheats = new List<Cheat>();
        private readonly HashSet<string> _cheatsOn = new HashSet<string>();
        private readonly Dictionary<string, double> _cheatValues = new Dictionary<string, double>();

        /// <summary>Called when the overlay opens: shows the Trainer button for games that have a list.</summary>
        private void TrainerOnShow()
        {
            try
            {
                CloseTrainerPanel(false);
                _cheats = ViewModel == null ? new List<Cheat>() : Trainer.List(ViewModel.GameId, ViewModel.GameTitle);
                bool show = Settings?.ShowTrainerButton == true && ViewModel != null && ViewModel.GameId != Guid.Empty && Trainer.Folder != null;
                if (_trainerButton == null && show)
                {
                    var actions = CloseGameButton.Parent as Panel;
                    if (actions == null) return;
                    _trainerButton = TrainerStyledButton("", 70, 20);
                    _trainerButton.Padding = new Thickness(20, 10, 20, 10); // as the buttons around it
                    var icon = new System.Windows.Shapes.Path
                    {
                        Data = System.Windows.Media.Geometry.Parse("M13,2 L4,14 L11,14 L10,22 L20,9 L13,9 Z"),
                        Width = 18,
                        Height = 18,
                        Stretch = System.Windows.Media.Stretch.Uniform,
                        Margin = new Thickness(2, 0, 17, 0)
                    };
                    icon.SetBinding(System.Windows.Shapes.Shape.FillProperty, new System.Windows.Data.Binding("Foreground") { Source = _trainerButton });
                    var label = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
                    label.Children.Add(icon);
                    label.Children.Add(new TextBlock { Text = "Cheats", VerticalAlignment = VerticalAlignment.Center });
                    _trainerButton.Content = label;
                    _trainerButton.Margin = new Thickness(0, 0, 0, 20);
                    _trainerButton.Click += (s, e) => OpenTrainerPanel();
                    actions.Children.Insert(actions.Children.IndexOf(CloseGameButton), _trainerButton);
                }
                if (_trainerButton != null) _trainerButton.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            }
            catch (Exception ex) { Breadcrumb.Write("Trainer button failed: " + ex.Message); }
        }

        private void TrainerOnHide()
        {
            try
            {
                if (ViewModel == null || _cheats.Count == 0 || Settings?.ShowTrainerButton != true) return;
                int pid = _gameWindowPid > 0 ? _gameWindowPid : ViewModel.ProcessId;
                Trainer.Apply(ViewModel.GameId, ViewModel.GameTitle, pid);
            }
            catch (Exception ex) { Breadcrumb.Write("Trainer apply failed: " + ex.Message); }
        }

        private Button TrainerStyledButton(string text, double height, double size)
        {
            // the same look and focus highlight as the Exit Game button
            return new Button
            {
                Style = CloseGameButton.Style,
                Content = text,
                Height = height,
                Width = 260,
                FontSize = size,
                FontWeight = FontWeights.SemiBold,
                Padding = new Thickness(14, 4, 14, 4)
            };
        }

        private void OpenTrainerPanel()
        {
            var column = MainActionsPanel.Parent as Panel;
            if (column == null) return;
            if (_trainerPanel == null)
            {
                var stack = new System.Windows.Controls.DockPanel { Width = 260 }; // the list takes what is left
                _trainerStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(4, 0, 4, 8) };
                _trainerStatus.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
                var back = TrainerStyledButton("\u2190 Back", 40, 16);
                back.Click += (s, e) => CloseTrainerPanel(true);
                _trainerRows = new StackPanel();
                System.Windows.Controls.DockPanel.SetDock(back, System.Windows.Controls.Dock.Top);
                System.Windows.Controls.DockPanel.SetDock(_trainerStatus, System.Windows.Controls.Dock.Top);
                stack.Children.Add(back);
                stack.Children.Add(_trainerStatus);
                stack.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false, Content = _trainerRows });
                _trainerPanel = new Border
                {
                    Width = 300,
                    Padding = new Thickness(20),
                    Margin = new Thickness(0, 0, 0, 16),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Child = stack
                };
                _trainerPanel.SetResourceReference(Border.BackgroundProperty, "PanelBackgroundBrush");
                _trainerPanel.SetResourceReference(Border.BorderBrushProperty, "PanelBorderBrush");
                _trainerPanel.SetResourceReference(Border.BorderThicknessProperty, "PanelBorderThickness");
                _trainerPanel.SetResourceReference(Border.CornerRadiusProperty, "PanelCornerRadius");
                column.Children.Insert(column.Children.IndexOf(MainActionsPanel), _trainerPanel);
            }

            FillTrainerRows(null);
            // Longer than the buttons it replaces: what is under it is hidden while it is open.
            _trainerPanel.Height = 660; // of the 900 high canvas, above the hint bar
            HideUnderTrainer();
            MainActionsPanel.Visibility = Visibility.Collapsed;
            _trainerPanel.Visibility = Visibility.Visible;
            FocusFirstTrainerRow();
        }

        private readonly System.Collections.Generic.Dictionary<UIElement, Visibility> _underTrainer =
            new System.Collections.Generic.Dictionary<UIElement, Visibility>();

        // SetCurrentValue, so the settings bindings on these panels survive.
        private void HideUnderTrainer()
        {
            foreach (var panel in new UIElement[] { AchievementPanel, AudioPanel })
            {
                if (!_underTrainer.ContainsKey(panel)) _underTrainer[panel] = panel.Visibility;
                panel.SetCurrentValue(UIElement.VisibilityProperty, Visibility.Collapsed);
            }
        }

        private void ShowUnderTrainer()
        {
            foreach (var pair in _underTrainer)
            {
                pair.Key.SetCurrentValue(UIElement.VisibilityProperty, pair.Value);
                System.Windows.Data.BindingOperations.GetBindingExpression(pair.Key, UIElement.VisibilityProperty)?.UpdateTarget();
            }
            _underTrainer.Clear();
        }

        private void FocusFirstTrainerRow()
        {
            Dispatcher.BeginInvoke(new Action(() => (_trainerRows.Children.OfType<Button>().FirstOrDefault() ?? (UIElement)_trainerPanel).Focus()), DispatcherPriority.Loaded);
        }

        private void AddTrainerHeading(string text)
        {
            _trainerRows.Children.Add(new TextBlock { Text = text, FontWeight = FontWeights.SemiBold, Margin = new Thickness(4, 10, 4, 6), Foreground = _trainerStatus.Foreground });
        }

        private void AddTrainerAction(string text, Action<Button> click)
        {
            var button = TrainerStyledButton(text, 34, 14);
            button.Click += (s, e) => click(button);
            button.GotFocus += (s, e) => button.BringIntoView();
            _trainerRows.Children.Add(button);
        }

        private void FillTrainerRows(string message)
        {
            var game = ViewModel.GameId;
            var title = ViewModel.GameTitle;
            var info = Trainer.Get(game);
            bool busy = Trainer.Downloading(game);
            _cheats = Trainer.List(game, title);
            Trainer.Load(game, _cheatsOn, _cheatValues);
            _trainerStatus.Text = message ?? (busy ? "Downloading..."
                : info == null ? "No trainer downloaded for this game."
                : System.IO.Path.GetFileNameWithoutExtension(info.Exe));
            _trainerRows.Children.Clear();

            AddTrainerHeading("FLiNG trainer");
            if (info != null)
            {
                AddTrainerAction("Start trainer", b => { Hide(); Trainer.Start(game); });
                AddTrainerAction("Start with game: " + (info.Auto ? "On" : "Off"), b =>
                {
                    bool auto = !(Trainer.Get(game)?.Auto ?? false);
                    Trainer.SetAuto(game, auto);
                    b.Content = "Start with game: " + (auto ? "On" : "Off");
                });
            }
            if (!busy)
            {
                AddTrainerAction(info == null ? "Download from FLiNG" : "Update from FLiNG", b =>
                {
                    Trainer.StartDownload(game, title, error => Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (ViewModel == null || ViewModel.GameId != game || _trainerPanel.Visibility != Visibility.Visible) return;
                        FillTrainerRows(error ?? "Trainer ready.");
                        FocusFirstTrainerRow();
                    })));
                    FillTrainerRows(null);
                    FocusFirstTrainerRow();
                });
                AddTrainerAction("Find on FLiNG", b =>
                {
                    Hide();
                    try { Process.Start(new ProcessStartInfo { FileName = Trainer.SearchUrl(title), UseShellExecute = true }); } catch { }
                });
                AddTrainerAction("Import file...", b =>
                {
                    Hide();
                    var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "Trainer|*.exe;*.zip;*.rar;*.7z" };
                    if (dialog.ShowDialog() != true) return;
                    try { Trainer.Import(game, dialog.FileName); Trainer.ForgetList(game); }
                    catch (Exception ex) { MessageBox.Show(ex.Message, "Trainer"); }
                });
            }
            if (info != null && !busy)
            {
                AddTrainerAction("Remove trainer", b =>
                {
                    if ((string)b.Content != "Press again to remove") { b.Content = "Press again to remove"; return; }
                    Trainer.Remove(game);
                    FillTrainerRows(null);
                    FocusFirstTrainerRow();
                });
            }
            if (_cheats.Count > 0)
            {
                _trainerRows.Children.Add(new TextBlock { Text = "Cheats are switched right away. Type values in the trainer.", TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(4, 10, 4, 6), Foreground = _trainerStatus.Foreground });
                AddTrainerAction("Trainer shows all off", b => Trainer.ForgetSent());
            }
            foreach (var cheat in _cheats)
            {
                var row = TrainerStyledButton("", 34, 14);
                row.Tag = cheat;
                row.Content = TrainerRowText(cheat);
                row.Click += (s, e) =>
                {
                    if (!_cheatsOn.Remove(cheat.Keys)) _cheatsOn.Add(cheat.Keys);
                    row.Content = TrainerRowText(cheat);
                    Trainer.Save(ViewModel.GameId, _cheatsOn, _cheatValues);
                    Trainer.SendNow(ViewModel.GameId, ViewModel.GameTitle, _gameWindowPid > 0 ? _gameWindowPid : ViewModel.ProcessId);
                };
                row.GotFocus += (s, e) => row.BringIntoView();
                _trainerRows.Children.Add(row);
            }
            AddTrainerHeading("Cheat Engine");
            AddTrainerAction(CheatEngine.ButtonText, b => { Hide(); CheatEngine.ShowOrInstall(); });
        }

        private string TrainerRowText(Cheat cheat)
        {
            var text = (_cheatsOn.Contains(cheat.Keys) ? "\u25CF  " : "\u25CB  ") + cheat.Name;
            if (cheat.Default == null) return text;
            double value;
            if (!_cheatValues.TryGetValue(cheat.Keys, out value)) value = cheat.Default.Value;
            return text + "  \u2039 " + value.ToString(CultureInfo.InvariantCulture) + " \u203A";
        }

        private void CloseTrainerPanel(bool focusButton)
        {
            if (_trainerPanel == null || _trainerPanel.Visibility != Visibility.Visible) return;
            _trainerPanel.Visibility = Visibility.Collapsed;
            MainActionsPanel.Visibility = Visibility.Visible;
            ShowUnderTrainer();
            if (focusButton && _trainerButton != null)
                Dispatcher.BeginInvoke(new Action(() => _trainerButton.Focus()), DispatcherPriority.Loaded);
        }

        /// <summary>Left / right on a row with a value changes the remembered value.</summary>
        private bool TryAdjustTrainerValue(int direction)
        {
            var row = Keyboard.FocusedElement as Button;
            var cheat = row?.Tag as Cheat;
            if (cheat == null) return false;
            if (cheat.Default == null) return true; // nothing beside the list to move to
            double start = cheat.Default.Value, value;
            if (!_cheatValues.TryGetValue(cheat.Keys, out value)) value = start;
            double step = start <= 10 ? 0.5 : start <= 100 ? 5 : Math.Round(start / 10);
            _cheatValues[cheat.Keys] = Math.Max(0, Math.Min(99999999, value + direction * step));
            row.Content = TrainerRowText(cheat);
            Trainer.Save(ViewModel.GameId, _cheatsOn, _cheatValues);
            return true;
        }
    }
}
