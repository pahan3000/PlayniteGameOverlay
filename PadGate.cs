using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace PlayniteGameOverlay
{
    // Pad-Gate: while the overlay is open the game is shown a controller with nothing pressed, so a press meant for the
    // overlay is not also a press in the game. It is the Windows counterpart of the exclusive pad grab Lumen takes on
    // Linux, and it makes minimizing Unreal Engine games while the overlay is open (the "fullscreen fix") unnecessary.
    //
    // How: a tiny pass-through XInput proxy (PadGate\x64|x86\padgate.dll, built from native\padgate_xinput.c) is copied into
    // the game's folder as xinput1_4.dll / xinput1_3.dll / xinput9_1_0.dll before the game starts. It forwards everything to
    // the real DLL except that, while the named mapping written below says "overlay open", it reports no buttons, sticks
    // or triggers. No process injection. Our own DLLs carry a "<name>.padgate" marker file; anybody else's xinput DLL in
    // the game folder is never touched. Everything lives in this file; the main files carry one-line hooks marked "// pad-gate".

    public partial class OverlaySettings
    {
        private bool _padGateEnabled;
        private bool _padGateEnabledBackup;
        private bool _padGateBlockRumble;
        private bool _padGateBlockRumbleBackup;
        private bool _padGateForceXInput = true;
        private bool _padGateForceXInputBackup;
        private bool _padGateRumbleInGame;
        private bool _padGateRumbleInGameBackup;

        /// <summary>Block controller input to the game while the overlay is open (installs the XInput proxy into game folders). Default OFF.</summary>
        public bool PadGateEnabled
        {
            get => _padGateEnabled;
            set => SetValue(ref _padGateEnabled, value);
        }

        /// <summary>Stop controller rumble (vibration) while the overlay is open. Works with or without the pad gate: Playnite itself keeps the XInput motors at zero, and the proxy (when in place) also blocks the game's own calls. Default OFF.</summary>
        public bool PadGateBlockRumble
        {
            get => _padGateBlockRumble;
            set => SetValue(ref _padGateBlockRumble, value);
        }

        /// <summary>Also keep rumble off while the game is running, overlay open or not. The XInput proxy is placed in the game folder for this even when the pad gate itself is off. Default OFF.</summary>
        public bool PadGateRumbleInGame
        {
            get => _padGateRumbleInGame;
            set => SetValue(ref _padGateRumbleInGame, value);
        }

        /// <summary>
        /// Start games with SDL_JOYSTICK_HIDAPI / RAWINPUT / WGI set to 0, so SDL-based games (many ports and emulators) read an Xbox pad
        /// through XInput, which the proxy blocks, instead of through Windows.Gaming.Input / raw HID, which it cannot. Default ON.
        /// </summary>
        public bool PadGateForceXInput
        {
            get => _padGateForceXInput;
            set => SetValue(ref _padGateForceXInput, value);
        }

        /// <summary>The single "Disable rumble" switch: silences rumble while the overlay is open AND while playing. Shows as on when either of the two older settings was on, so upgrading keeps what was active.</summary>
        public bool PadGateDisableRumble
        {
            get => PadGateBlockRumble || PadGateRumbleInGame;
            set
            {
                PadGateBlockRumble = value;
                PadGateRumbleInGame = value;
                OnPropertyChanged(nameof(PadGateDisableRumble));
            }
        }

        private List<string> _padGateOffGames = new List<string>();

        /// <summary>Game ids for which the pad gate is switched off in the game's own Controller settings (missing = follows the global switch).</summary>
        public List<string> PadGateOffGames
        {
            get => _padGateOffGames ?? (_padGateOffGames = new List<string>());
            set => SetValue(ref _padGateOffGames, value ?? new List<string>());
        }

        public bool IsPadGateOffFor(Guid gameId)
        {
            try { return gameId != Guid.Empty && PadGateOffGames.Contains(gameId.ToString()); }
            catch { return false; }   // the list can change on the UI thread while the gate timer reads it
        }

        public void SetPadGateOffFor(Guid gameId, bool off)
        {
            if (gameId == Guid.Empty) return;
            string id = gameId.ToString();
            if (off) { if (!PadGateOffGames.Contains(id)) PadGateOffGames.Add(id); }
            else PadGateOffGames.RemoveAll(x => x == id);
            OnPropertyChanged(nameof(PadGateOffGames));
        }

        private void PadGate_Load(OverlaySettings saved)
        {
            if (saved == null) return;
            if (saved.PadGateOffGames != null) PadGateOffGames = new List<string>(saved.PadGateOffGames);
            PadGateEnabled = saved.PadGateEnabled;
            PadGateBlockRumble = saved.PadGateBlockRumble;
            PadGateForceXInput = saved.PadGateForceXInput;
            PadGateRumbleInGame = saved.PadGateRumbleInGame;
        }

        private void PadGate_Backup() { _padGateEnabledBackup = PadGateEnabled; _padGateBlockRumbleBackup = PadGateBlockRumble; _padGateForceXInputBackup = PadGateForceXInput; _padGateRumbleInGameBackup = PadGateRumbleInGame; }

        private void PadGate_Restore() { PadGateEnabled = _padGateEnabledBackup; PadGateBlockRumble = _padGateBlockRumbleBackup; PadGateForceXInput = _padGateForceXInputBackup; PadGateRumbleInGame = _padGateRumbleInGameBackup; }
    }

    /// <summary>padgate.log next to the other logs. Always written while the pad gate is in use (it is a handful of lines per game).</summary>
    internal static class PadGateLog
    {
        private static readonly object Gate = new object();

        public static string Directory()
        {
            string d = Breadcrumb.DirectoryPath;
            if (string.IsNullOrEmpty(d))
                d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PlayniteGameOverlay");
            return d;
        }

        public static void Write(string message)
        {
            try
            {
                lock (Gate)
                {
                    string dir = Directory();
                    System.IO.Directory.CreateDirectory(dir);
                    string path = Path.Combine(dir, "padgate.log");
                    try
                    {
                        var fi = new FileInfo(path);
                        if (fi.Exists && fi.Length > 1024 * 1024) { File.Copy(path, path + ".old", true); File.Delete(path); }
                    }
                    catch { }
                    File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " [t" + Thread.CurrentThread.ManagedThreadId + "] " + message + "\r\n");
                }
            }
            catch { }
        }
    }

    public static class PadGate
    {
        /// <summary>
        /// The "Controller" section of a game's settings window: switches the pad gate off for this game (it is on for every game while the
        /// global "Block controller input" setting is on). Only shown while that global setting is on.
        /// </summary>
        public static void AddPerGameSection(System.Windows.Controls.Panel panel, List<Playnite.SDK.Models.Game> games, OverlaySettings settings, System.Windows.Window window,
            Func<string, string, System.Windows.FrameworkElement, System.Windows.Controls.Expander> makeSection,
            Func<System.Windows.FrameworkElement, System.Windows.Controls.Border> makeRow,
            Func<string, System.Windows.Controls.TextBlock> textBlock,
            Action save)
        {
            try
            {
                if (panel == null || games == null || games.Count == 0 || settings == null || !settings.PadGateEnabled) return;
                window.Resources["PadIconGeometry"] = System.Windows.Media.Geometry.Parse("M6,8 H18 L21,17 L17,17 L15,14 H9 L7,17 L3,17 Z M8,10 V12 M7,11 H9 M16,10.5 H16.01 M18,12 H18.01");

                int blocked = games.Count(g => !settings.IsPadGateOffFor(g.Id));
                var box = new System.Windows.Controls.CheckBox { IsChecked = blocked == games.Count, HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch };
                var labelPanel = new System.Windows.Controls.StackPanel();
                labelPanel.Children.Add(textBlock("Block controller input" + (blocked > 0 && blocked < games.Count ? "  (" + blocked + " of " + games.Count + " on)" : "")));
                var note = textBlock("Takes effect the next time the game starts.");
                note.FontSize = 12;
                note.Margin = new System.Windows.Thickness(0, 3, 0, 0);
                note.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "ReShadeTextMuted");
                labelPanel.Children.Add(note);
                box.Content = labelPanel;
                box.Click += (s, e) =>
                {
                    bool on = box.IsChecked == true;
                    foreach (var g in games) settings.SetPadGateOffFor(g.Id, !on);
                    try { save?.Invoke(); } catch { }
                };
                panel.Children.Add(makeSection("Controller", "PadIconGeometry", makeRow(box)));
            }
            catch (Exception ex) { try { Breadcrumb.Write("Controller section failed: " + ex.Message); } catch { } }
        }

        private const string MapName = "Local\\PlayniteGameOverlay.PadGate.v1";
        private const string MarkerExt = ".padgate";
        private static readonly string[] ProxyNames = { "xinput1_4.dll", "xinput1_3.dll", "xinput9_1_0.dll" };
        private static readonly object Sync = new object();

        private static MemoryMappedFile _map;
        private static MemoryMappedViewAccessor _view;
        private static Timer _timer;
        private static Func<bool> _overlayOpen;
        private static Func<bool> _enabled;
        private static Func<bool> _blockRumble;
        private static Func<bool> _rumbleInGame;
        private static volatile bool _gameActive;

        private static volatile bool _gatePlaced;
        private static volatile bool _proxyLoaded;
        private static readonly List<string> PlacedFolders = new List<string>();
        // Folders searched for the running game while its real exe is still unknown (nothing is placed yet, so PlacedFolders is empty).
        private static readonly List<string> LearnFolders = new List<string>();
        private static readonly HashSet<string> PlacedProxies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static ulong _lastCheck;
        private static bool _loggedLoaded;

        private enum LoadState { Unknown, Loaded, NotLoaded }

        /// <summary>
        /// True while the game that is starting / running is really gated (read by UnrealPause). Placing the proxy is not enough:
        /// a game that reads its pad through DirectInput, SDL's HID driver, raw HID or Windows.Gaming.Input never loads it, and
        /// such a game must keep the normal fallbacks (minimize / suspend). So once the game has been running a while this turns
        /// false if the proxy was verifiably never loaded. While that cannot be told (no process found, access denied) it stays true.
        /// </summary>
        public static bool GameIsGated
        {
            get
            {
                if (!_gatePlaced) return false;
                // An SDL3 game with our SDL3 wrapper in place is gated by the wrapper (it blocks the pad reads while the overlay is open), even when the
                // game never polls the XInput proxy and its window is not an SDL window (recomps with their own window class). No suspend needed then.
                if (Sdl3WrapperActive()) return true;
                var st = CheckProxyLoaded();
                if (st == LoadState.NotLoaded) return false;
                // A DualShock / DualSense that is not emulated as an XInput pad (DS4Windows, Steam Input...) is read through HID or DirectInput,
                // never through the proxy: with no XInput pad connected the game is not gated, whatever the proxy is doing.
                if (GetTickCount64() - _startTick > 3000 && !AnyXInputPadConnected())
                {
                    if (!_noXInputLogged) { _noXInputLogged = true; PadGateLog.Write("no XInput pad is connected (a DualShock / DualSense or other non-XInput pad): the proxy cannot gate it, so the normal fallbacks (minimize / suspend) apply"); }
                    return false;
                }
                _noXInputLogged = false;
                if (st == LoadState.Loaded)
                {
                    // Loading the proxy is not enough: many games (SDL ones, for example) use XInput only to detect the pad and then read it
                    // another way. Gated only while the proxy is really being polled; otherwise the normal fallbacks apply.
                    long pid, calls, ago;
                    if (ProxyReported(out pid, out calls, out ago))
                    {
                        bool polling = ago >= 0 && ago <= PollStaleMs;
                        if (polling != _lastPolling) { _lastPolling = polling; PadGateLog.Write(polling ? "the game polls the XInput proxy again" : "the game is NOT polling the XInput proxy (last poll " + (ago < 0 ? "never" : ago + " ms ago") + ", " + calls + " calls in total): it reads the pad another way, so the normal fallbacks apply"); }
                        return polling;
                    }
                }
                return true;
            }
            set
            {
                _gatePlaced = value;
                if (!value)
                {
                    Interlocked.Increment(ref _monitorGen);
                    lock (PlacedFolders) { PlacedFolders.Clear(); PlacedProxies.Clear(); }
                    _proxyLoaded = false; _loggedLoaded = false; _lastCheck = 0;
                    _gameActive = false; _noXInputLogged = false; _gateRequested = false;
                    _sdlGateEnv = false; _sdlGame = false; Interlocked.Increment(ref _sdlGen);
                    RestoreSdlEnv();
                }
            }
        }

        [DllImport("kernel32.dll")]
        private static extern ulong GetTickCount64();

        private static volatile bool _sdl3WrapperPlaced;   // our SDL3 wrapper was put in (or found current in) the game folder this launch
        private static DateTime _startUtc = DateTime.MinValue;
        private static ulong _wrapperCheckTick; private static bool _wrapperCheckResult; private static bool _wrapperLogged;

        /// <summary>True when the wrapper was placed this launch and the running game has loaded it (it writes padgate-sdl3.log from inside the game).</summary>
        private static bool Sdl3WrapperActive()
        {
            if (!_sdl3WrapperPlaced) return false;
            ulong now = GetTickCount64();
            if (now - _wrapperCheckTick < 1000) return _wrapperCheckResult;
            _wrapperCheckTick = now;
            bool active = false; string how = "";
            try
            {
                var logs = new List<string> { Path.Combine(PadGateLog.Directory(), "padgate-sdl3.log") };
                lock (PlacedFolders) foreach (var f in PlacedFolders) logs.Add(Path.Combine(f, "padgate-sdl3.log"));
                foreach (var log in logs)
                {
                    var fi = new FileInfo(log);
                    if (fi.Exists && fi.LastWriteTimeUtc >= _startUtc.AddSeconds(-2)) { active = true; how = "padgate-sdl3.log is being written"; break; }
                }
                // The wrapper replaced the SDL3.dll the game loads from its own folder. When the game has been running a few seconds with it in place,
                // trust it even if no wrapper log was found (the log location is not known to the host).
                if (!active && now - _startTick > 8000 && PlacedFolders.Count > 0 && RunningGamePid() > 0) { active = true; how = "the wrapper is in the game's folder and the game is running"; }
            }
            catch { }
            _wrapperCheckResult = active;
            if (active && !_wrapperLogged) { _wrapperLogged = true; PadGateLog.Write("SDL3 wrapper trusted as the gate (" + how + "): the game is NOT suspended while the overlay is open"); }
            return active;
        }

        // ---- the shared flags the proxy reads: [0] 1 = overlay open, [1] heartbeat (GetTickCount64), [2] 1 = also block rumble ----

        public static void Start(Func<bool> overlayOpen, Func<bool> enabled, Func<bool> blockRumble = null, Func<bool> rumbleInGame = null)
        {
            lock (Sync)
            {
                _overlayOpen = overlayOpen;
                _enabled = enabled;
                _blockRumble = blockRumble;
                _rumbleInGame = rumbleInGame;
                if (_timer == null) _timer = new Timer(Tick, null, 0, 100);
            }
        }

        public static void Stop()
        {
            lock (Sync)
            {
                try { if (_timer != null) _timer.Dispose(); } catch { }
                _timer = null;
                try { if (_view != null) _view.Write(0, 0L); } catch { }
                try { if (_view != null) _view.Dispose(); } catch { }
                try { if (_map != null) _map.Dispose(); } catch { }
                _view = null; _map = null;
            }
        }

        private const int MapBytes = 1024;
        private static bool _lastOn, _lastOpen, _lastRumble, _lastRumbleGame;
        private static string _lastLogDir;

        /// <summary>The folder the proxies write padgate-proxy.log to: UTF-16 at offset 64 of the mapping.</summary>
        private static void WriteLogDir(string dir)
        {
            if (_view == null || string.IsNullOrEmpty(dir)) return;
            int n = Math.Min(dir.Length, 259);
            for (int i = 0; i < n; i++) _view.Write(64 + 2L * i, dir[i]);
            _view.Write(64 + 2L * n, '\0');
        }

        // The proxy reports back through the same mapping: [3] pid, [4] tick of its last XInputGetState, [5] call count,
        // [6] tick of the first call seen (0 = nothing yet). Works whatever the bitness / elevation of the game, unlike reading its modules.
        private static void ResetProxyReport()
        {
            try { var v = _view; if (v == null) return; v.Write(24, 0L); v.Write(32, 0L); v.Write(40, 0L); v.Write(48, 0L); }
            catch { }
        }

        private static bool ProxyReported(out long pid, out long calls, out long msSinceLastPoll)
        {
            pid = 0; calls = 0; msSinceLastPoll = -1;
            try
            {
                var v = _view;
                if (v == null || v.ReadInt64(48) == 0) return false;
                pid = v.ReadInt64(24); calls = v.ReadInt64(40);
                long last = v.ReadInt64(32);
                if (last != 0) msSinceLastPoll = (long)GetTickCount64() - last;
                return true;
            }
            catch { return false; }
        }

        private static string ProxyPollInfo()
        {
            long pid, calls, ago;
            if (!_gatePlaced || !ProxyReported(out pid, out calls, out ago)) return "";
            return " [proxy: pid " + pid + ", " + calls + " XInputGetState calls, last poll " + (ago < 0 ? "never" : ago + " ms ago") + "]";
        }

        /// <summary>Writes a line to padgate.log (used by the overlay to record what it did when it opened).</summary>
        public static void Note(string message) { PadGateLog.Write(message); }

        private static int _gamePidCached; private static ulong _gamePidTick;

        /// <summary>
        /// The pid of the running game process itself (an exe inside a folder we placed a proxy in, with a visible window), or 0. Playnite often tracks a
        /// launcher / stub (RecompNite, a script, a launcher exe) rather than the game, and suspending the stub leaves the game reading the pad.
        /// </summary>
        public static int RunningGamePid()
        {
            ulong now = GetTickCount64();
            if (now - _gamePidTick < 1500) return _gamePidCached;
            _gamePidTick = now;
            int best = 0; long bestMem = -1;
            try
            {
                string[] folders;
                lock (PlacedFolders) folders = PlacedFolders.Concat(LearnFolders).ToArray();
                if (folders.Length == 0) { _gamePidCached = 0; return 0; }
                foreach (var p in Process.GetProcesses())
                {
                    try
                    {
                        string img = ImagePath(p.Id);
                        if (string.IsNullOrEmpty(img) || !folders.Any(f => img.StartsWith(f + "\\", StringComparison.OrdinalIgnoreCase))) continue;
                        string n = Path.GetFileName(img).ToLowerInvariant();
                        if (SkipExe.Any(x => n.Contains(x))) continue;
                        if (p.MainWindowHandle == IntPtr.Zero) continue;
                        long mem = p.WorkingSet64;
                        if (mem > bestMem) { bestMem = mem; best = p.Id; }
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
            }
            catch { }
            _gamePidCached = best;
            return best;
        }

        private static int _killerGen;

        /// <summary>
        /// In-game rumble off for games that do not go through the proxy (SDL3 loads XInput from the system folder, Windows.Gaming.Input...):
        /// every ~8 ms a zero is written to the connected XInput pads, so a rumble the game starts lasts a few milliseconds. Not needed, and
        /// not run, while the proxy is polled: it silences the game's own calls exactly.
        /// </summary>
        private static void StartRumbleKiller()
        {
            int gen = Interlocked.Increment(ref _killerGen);
            var t = new Thread(() =>
            {
                bool timerRaised = false;
                try
                {
                    var zero = new XVibration();
                    var buf = new byte[16];
                    bool[] present = new bool[4];
                    ulong lastScan = 0; bool logged = false;
                    // Thread.Sleep(8) really sleeps one 15.6 ms timer tick, which is no faster than a game rewriting its rumble every frame.
                    // With a 1 ms timer the motors are zeroed about every 2 ms, too short for them to spin up enough to feel.
                    try { timerRaised = timeBeginPeriod(1) == 0; } catch { }
                    while (gen == _killerGen && _gameActive)
                    {
                        Thread.Sleep(2);
                        if (_xinputUnavailable) break;
                        if (!(_rumbleInGame != null && _rumbleInGame())) continue;
                        if (ProxyIsPolling()) continue;
                        ulong now = GetTickCount64();
                        if (now - lastScan > 1000) { lastScan = now; for (uint i = 0; i < 4; i++) present[i] = XInputGetState14(i, buf) == 0; }
                        for (uint i = 0; i < 4; i++)
                            if (present[i]) { XInputSetState14(i, ref zero); if (!logged) { logged = true; PadGateLog.Write("rumble off in game: the game does not go through the XInput proxy, so the motors are zeroed every 2 ms from Playnite instead (best effort; works for XInput and for most Xbox-pad rumble from other APIs, not for a pad rumbled over HID)"); } }
                    }
                }
                catch (DllNotFoundException) { _xinputUnavailable = true; }
                catch (EntryPointNotFoundException) { _xinputUnavailable = true; }
                catch { }
                finally { if (timerRaised) { try { timeEndPeriod(1); } catch { } } }
            }) { IsBackground = true, Name = "PadGateRumbleOff" };
            t.Start();
        }

        [DllImport("winmm.dll")]
        private static extern uint timeBeginPeriod(uint ms);

        [DllImport("winmm.dll")]
        private static extern uint timeEndPeriod(uint ms);

        private static bool ProxyIsPolling()
        {
            long pid, calls, ago;
            return ProxyReported(out pid, out calls, out ago) && ago >= 0 && ago <= PollStaleMs;
        }

        private static ulong _startTick;
        private const long PollStaleMs = 3000;
        private static volatile bool _lastPolling = true;

        [StructLayout(LayoutKind.Sequential)]
        private struct XVibration { public ushort Left, Right; }

        [DllImport("xinput1_4.dll", EntryPoint = "XInputSetState")]
        private static extern uint XInputSetState14(uint userIndex, ref XVibration vibration);

        [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
        private static extern uint XInputGetState14(uint userIndex, byte[] state);

        private static volatile bool _noXInputLogged;
        private static volatile bool _gateRequested;

        /// <summary>True while a game is running with the pad gate on but cannot be gated (its pad is read some way the proxy cannot block): the overlay then pauses / minimizes it, even when "Suspend game while overlay open" is off.</summary>
        public static bool GateFallbackNeeded { get { return false; } }   // never suspend / minimize on its own: only the "Suspend game while overlay open" setting does that

        // Games that are never suspended by the pad-gate fallback (the game keeps running behind the overlay and may still see the pad):
        // recompilation projects (RecompNite) and any game named in padgate-nosuspend.txt (one game name per line, next to padgate.log).
        private static volatile bool _noSuspend;
        private static string NoSuspendFile() { return Path.Combine(PadGateLog.Directory(), "padgate-nosuspend.txt"); }
        private static bool IsNoSuspendGame(string game, string installDir, out string why)
        {
            why = "";
            try
            {
                if (!string.IsNullOrWhiteSpace(game) && ReadLines(NoSuspendFile()).Any(l => string.Equals(l, game, StringComparison.OrdinalIgnoreCase))) { why = "it is listed in padgate-nosuspend.txt"; return true; }
                if (!string.IsNullOrWhiteSpace(installDir) && installDir.IndexOf("recompnite", StringComparison.OrdinalIgnoreCase) >= 0) { why = "it is a RecompNite recompilation"; return true; }
            }
            catch { }
            return false;
        }

        // ---- SDL focus gate: lets an SDL game be gated WITHOUT suspending it ----
        // SDL_JOYSTICK_ALLOW_BACKGROUND_EVENTS=0 is in the game's environment (see ApplySdlEnv), so an SDL game drops every pad event while the overlay holds
        // the focus, whichever driver SDL reads the pad through. Once the running game is known to be an SDL game, that is a real gate and the
        // suspend fallback is not needed. Until the check has finished (or for a game that is not SDL) the fallback stays as it was.
        private static volatile bool _sdlGateEnv;
        private static volatile bool _sdlGame;
        private static int _sdlGen;

        /// <summary>True while the running game is an SDL game started with the SDL focus gate in its environment: it is gated without being suspended.</summary>
        public static bool SdlFocusGateTrusted { get { return _gateRequested && _sdlGateEnv && _sdlGame; } }

        private static readonly byte[] SdlMarker = Encoding.ASCII.GetBytes("SDL_JOYSTICK_ALLOW_BACKGROUND_EVENTS");

        private static bool FileContains(string path, byte[] needle, long maxBytes)
        {
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16))
                {
                    if (fs.Length > maxBytes || fs.Length < needle.Length) return false;
                    var buf = new byte[(4 << 20) + needle.Length];
                    int keep = 0;
                    while (true)
                    {
                        int n = fs.Read(buf, keep, buf.Length - keep);
                        if (n <= 0) return false;
                        int total = keep + n, last = total - needle.Length;
                        for (int i = 0; i <= last; i++)
                        {
                            if (buf[i] != needle[0]) continue;
                            int j = 1;
                            while (j < needle.Length && buf[i + j] == needle[j]) j++;
                            if (j == needle.Length) return true;
                        }
                        keep = Math.Min(needle.Length - 1, total);
                        Buffer.BlockCopy(buf, total - keep, buf, 0, keep);
                    }
                }
            }
            catch { return false; }
        }

        /// <summary>An SDL game ships SDL2.dll / SDL3.dll next to its exe, or has SDL linked in, which leaves the SDL hint names inside the exe or one of its DLLs.</summary>
        private static bool IsSdlGame(string exePath, out string why)
        {
            why = "";
            try
            {
                string dir = Path.GetDirectoryName(exePath);
                if (string.IsNullOrEmpty(dir)) return false;
                foreach (var n in new[] { "SDL3.dll", "SDL2.dll" })
                    if (File.Exists(Path.Combine(dir, n))) { why = n + " is next to the exe"; return true; }
                const long Max = 800L * 1024 * 1024;
                if (FileContains(exePath, SdlMarker, Max)) { why = "SDL is linked into " + Path.GetFileName(exePath); return true; }
                int scanned = 0;
                foreach (var dll in Directory.GetFiles(dir, "*.dll"))
                {
                    if (scanned >= 40) break;
                    try { if (new FileInfo(dll).Length < 200 * 1024) continue; } catch { continue; }
                    scanned++;
                    if (FileContains(dll, SdlMarker, Max)) { why = "SDL is linked into " + Path.GetFileName(dll); return true; }
                }
                why = "no SDL found in " + Path.GetFileName(exePath) + " or the " + scanned + " DLL(s) beside it";
            }
            catch (Exception ex) { why = "check failed: " + ex.Message; }
            return false;
        }

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int max);

        /// <summary>Looks (for up to ~15 s, the game may still be starting) at the visible top-level windows of the game: 1 = one is an SDL window,
        /// 0 = it has windows but none is SDL's, -1 = no window appeared (then the old behaviour is kept).</summary>
        private static int SdlWindowState(int pid, out string classes)
        {
            classes = "";
            for (int attempt = 0; attempt < 15; attempt++)
            {
                bool any = false, sdl = false;
                var seen = new List<string>();
                EnumWindows((h, l) =>
                {
                    uint wpid; GetWindowThreadProcessId(h, out wpid);
                    if ((int)wpid != pid || !IsWindowVisible(h)) return true;
                    var sb = new StringBuilder(128);
                    GetClassName(h, sb, sb.Capacity);
                    string c = sb.ToString();
                    if (c.Length == 0) return true;
                    any = true;
                    if (c.StartsWith("SDL", StringComparison.OrdinalIgnoreCase)) sdl = true;
                    if (!seen.Contains(c)) seen.Add(c);
                    return true;
                }, IntPtr.Zero);
                classes = string.Join(", ", seen);
                if (sdl) return 1;
                if (any && attempt >= 3) return 0;   // give a late SDL window a few seconds to appear
                Thread.Sleep(1000);
            }
            return classes.Length > 0 ? 0 : -1;
        }

        /// <summary>Nothing was placed because the real exe is not known: wait for the game to run and remember its folder for next time.</summary>
        private static void StartLearnOnly()
        {
            int gen = Interlocked.Increment(ref _sdlGen);
            string game = _currentGame;
            var t = new Thread(() =>
            {
                try
                {
                    var started = DateTime.UtcNow;
                    while (gen == _sdlGen && (DateTime.UtcNow - started).TotalSeconds < 180)
                    {
                        int pid = RunningGamePid();
                        if (pid > 0)
                        {
                            string img = ImagePath(pid);
                            if (!string.IsNullOrEmpty(img)) { LearnFolder(game, Path.GetDirectoryName(img)); lock (PlacedFolders) LearnFolders.Clear(); return; }
                        }
                        Thread.Sleep(2000);
                    }
                }
                catch { }
            }) { IsBackground = true, Name = "PadGateLearn", Priority = ThreadPriority.BelowNormal };
            t.Start();
        }

        /// <summary>Waits for the real game process, then looks once whether it is an SDL game (in the background; the files can be big).</summary>
        private static void StartSdlDetect()
        {
            int gen = Interlocked.Increment(ref _sdlGen);
            var t = new Thread(() =>
            {
                try
                {
                    var started = DateTime.UtcNow;
                    int pid = 0;
                    while (gen == _sdlGen && _gatePlaced && (DateTime.UtcNow - started).TotalSeconds < 120)
                    {
                        pid = RunningGamePid();
                        if (pid > 0) break;
                        Thread.Sleep(2000);
                    }
                    if (gen != _sdlGen || pid <= 0) return;
                    string img = ImagePath(pid);
                    if (string.IsNullOrEmpty(img)) return;
                    try { LearnFolder(_currentGame, Path.GetDirectoryName(img)); } catch { }
                    string why;
                    bool sdl = IsSdlGame(img, out why);
                    if (gen != _sdlGen) return;
                    // SDL only drops pad events while SDL has a window that lost the focus. An SDL game that draws into its own window
                    // (Ship of Harkinian, class "N64GAME") uses SDL for the pad alone, so SDL has no window and never drops anything:
                    // the focus gate does nothing there and the game must be paused instead.
                    if (sdl)
                    {
                        string winInfo;
                        int windowState = SdlWindowState(pid, out winInfo);   // 1 = SDL window, 0 = only non-SDL windows, -1 = none seen yet
                        if (windowState == 0)
                        {
                            sdl = false;
                            why = "but its window (" + winInfo + ") is not an SDL window, so SDL never sees the focus change and the focus gate would do nothing";
                        }
                    }
                    if (gen != _sdlGen) return;
                    _sdlGame = sdl;
                    PadGateLog.Write("SDL check for " + Path.GetFileName(img) + " (pid " + pid + "): " + (sdl ? "SDL game (" + why + ")" : "not an SDL game (" + why + ")")
                        + (sdl && _sdlGateEnv ? ". The SDL focus gate (SDL_JOYSTICK_ALLOW_BACKGROUND_EVENTS=0) is trusted, so the game is NOT suspended while the overlay is open" : ""));
                }
                catch (Exception ex) { PadGateLog.Write("SDL check failed: " + ex.Message); }
            }) { IsBackground = true, Name = "PadGateSdlDetect", Priority = ThreadPriority.BelowNormal };
            t.Start();
        }

        private static bool AnyXInputPadConnected()
        {
            if (_xinputUnavailable) return true;   // cannot tell: assume yes
            try
            {
                var buf = new byte[16];
                for (uint i = 0; i < 4; i++) if (XInputGetState14(i, buf) == 0) return true;
                return false;
            }
            catch (DllNotFoundException) { _xinputUnavailable = true; return true; }
            catch (EntryPointNotFoundException) { _xinputUnavailable = true; return true; }
            catch { return true; }
        }

        private static bool _xinputUnavailable;
        private static bool _loggedRumbleStop;

        /// <summary>Sets all four XInput pads' motors to zero. Called every 100 ms while the overlay is open and rumble is disabled.</summary>
        private static void StopRumbleNow()
        {
            if (_xinputUnavailable) return;
            try
            {
                var zero = new XVibration();
                for (uint i = 0; i < 4; i++) XInputSetState14(i, ref zero);
                if (!_loggedRumbleStop) { _loggedRumbleStop = true; PadGateLog.Write("rumble disabled: keeping the XInput motors at zero while the overlay is open"); }
            }
            catch (DllNotFoundException) { _xinputUnavailable = true; PadGateLog.Write("rumble disable: xinput1_4.dll not available in Playnite"); }
            catch (EntryPointNotFoundException) { _xinputUnavailable = true; }
            catch { }
        }

        private static void Tick(object state)
        {
            try
            {
                lock (Sync)
                {
                    bool on = _enabled != null && _enabled();
                    bool rumbleSet = _blockRumble != null && _blockRumble();
                    bool rumbleGame = _rumbleInGame != null && _rumbleInGame();
                    if (on != _lastOn) { _lastOn = on; PadGateLog.Write("pad gate " + (on ? "enabled" : "disabled") + " in settings"); }
                    if (!on && !rumbleSet && !rumbleGame && _view == null) return;   // never created while all three features are off
                    if (_view == null)
                    {
                        _map = MemoryMappedFile.CreateOrOpen(MapName, MapBytes, MemoryMappedFileAccess.ReadWrite);
                        _view = _map.CreateViewAccessor(0, MapBytes, MemoryMappedFileAccess.ReadWrite);
                        PadGateLog.Write("shared flag mapping created: " + MapName + " (" + MapBytes + " bytes)");
                    }
                    bool overlayOpen = _overlayOpen != null && _overlayOpen();
                    bool open = on && overlayOpen;
                    bool rumble = rumbleSet;
                    if (overlayOpen && rumble) StopRumbleNow();   // whatever the game does, whichever API it uses for XInput pads
                    if (overlayOpen != _lastOpen)
                    {
                        _lastOpen = overlayOpen;
                        PadGateLog.Write("overlay " + (overlayOpen ? "OPEN" : "closed") + (open ? ", gate ON" : ", gate off") + ProxyPollInfo() + " (rumble block " + (rumble ? "on" : "off") + ", game has proxy in place: " + _gatePlaced + ", proxy confirmed loaded: " + _proxyLoaded + ")");
                    }
                    if (rumble != _lastRumble) { _lastRumble = rumble; PadGateLog.Write("rumble block setting " + (rumble ? "on" : "off")); }
                    if (rumbleGame != _lastRumbleGame) { _lastRumbleGame = rumbleGame; PadGateLog.Write("rumble off in game setting " + (rumbleGame ? "on" : "off")); }
                    string logDir = PadGateLog.Directory();
                    if (logDir != _lastLogDir) { _lastLogDir = logDir; WriteLogDir(logDir); PadGateLog.Write("proxy log folder published to the proxies: " + logDir); }
                    string pend = _pendingGame;
                    if (pend != null) { long rp, rc, ra; if (ProxyReported(out rp, out rc, out ra)) { ClearPending(pend); PadGateLog.Write("proxy confirmed: it reported in from inside the game (pid " + rp + "), so this game starts fine with it"); } }
                    _view.Write(8, (long)GetTickCount64());
                    _view.Write(16, (rumble ? 1L : 0L) | (rumbleGame ? 2L : 0L));
                    _view.Write(0, open ? 1L : 0L);
                }
            }
            catch (Exception ex) { PadGateLog.Write("flag update failed: " + ex.Message); }
        }

        // ---- the proxy DLLs in the game folder ----

        /// <summary>The proxy build that exports the same ordinal numbers as the real DLL called name (xinput1_3.dll -> padgate_1_3.dll); the generic one when that file is missing.</summary>
        private static string SourceVariant(bool x64, string name)
        {
            string generic = SourceDll(x64);
            try
            {
                string n = name.ToLowerInvariant();
                if (n.StartsWith("xinput") && n.EndsWith(".dll"))
                {
                    string v = Path.Combine(Path.GetDirectoryName(generic) ?? "", "padgate_" + n.Substring(6, n.Length - 10) + ".dll");
                    if (File.Exists(v)) return v;
                }
            }
            catch { }
            return generic;
        }

        private static string SourceDll(bool x64)
        {
            string dir = Path.GetDirectoryName(typeof(PadGate).Assembly.Location) ?? "";
            return Path.Combine(dir, "PadGate", x64 ? "x64" : "x86", "padgate.dll");
        }

        private static volatile string _currentGame;
        private static readonly object LearnSync = new object();

        private static bool SameFolder(string a, string b)
        {
            try { return string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }

        // ---- safe mode: a game whose proxy never reported in from inside the game stops getting one ----
        private static volatile string _pendingGame;
        private static volatile bool _xinputProxyPlaced;   // an XInput proxy file (not just the SDL3 wrapper) was placed this launch
        private static string BadFile() { return Path.Combine(PadGateLog.Directory(), "padgate-bad-games.txt"); }
        private static string PendingFile() { return Path.Combine(PadGateLog.Directory(), "padgate-pending.txt"); }

        private static List<string> ReadLines(string f)
        {
            try { if (File.Exists(f)) return File.ReadAllLines(f).Select(l => l.Trim()).Where(l => l.Length > 0).ToList(); } catch { }
            return new List<string>();
        }

        private static bool IsBadGame(string g) { lock (LearnSync) return ReadLines(BadFile()).Any(l => string.Equals(l, g, StringComparison.OrdinalIgnoreCase)); }
        private static bool IsPending(string g) { lock (LearnSync) return ReadLines(PendingFile()).Any(l => string.Equals(l, g, StringComparison.OrdinalIgnoreCase)); }

        private static void MarkBadGame(string g)
        {
            try { lock (LearnSync) { if (!ReadLines(BadFile()).Any(l => string.Equals(l, g, StringComparison.OrdinalIgnoreCase))) File.AppendAllText(BadFile(), g + Environment.NewLine); } } catch { }
        }

        private static void SetPending(string g)
        {
            _pendingGame = g;
            try { lock (LearnSync) { var l = ReadLines(PendingFile()); if (!l.Any(x => string.Equals(x, g, StringComparison.OrdinalIgnoreCase))) { l.Add(g); File.WriteAllLines(PendingFile(), l); } } } catch { }
        }

        private static void ClearPending(string g)
        {
            if (string.Equals(_pendingGame, g, StringComparison.OrdinalIgnoreCase)) _pendingGame = null;
            try
            {
                lock (LearnSync)
                {
                    var l = ReadLines(PendingFile());
                    int n = l.RemoveAll(x => string.Equals(x, g, StringComparison.OrdinalIgnoreCase));
                    if (n == 0) return;
                    if (l.Count == 0) File.Delete(PendingFile()); else File.WriteAllLines(PendingFile(), l);
                }
            }
            catch { }
        }

        private static string LearnFile() { return Path.Combine(PadGateLog.Directory(), "padgate-game-folders.txt"); }

        /// <summary>The folder of the exe that really ran for this game on an earlier launch (null when unknown).</summary>
        private static string LearnedFolder(string game)
        {
            if (string.IsNullOrWhiteSpace(game)) return null;
            try
            {
                lock (LearnSync)
                {
                    string f = LearnFile();
                    if (!File.Exists(f)) return null;
                    foreach (var line in File.ReadAllLines(f))
                    {
                        int tab = line.IndexOf('\t');
                        if (tab <= 0) continue;
                        if (string.Equals(line.Substring(0, tab), game, StringComparison.OrdinalIgnoreCase))
                        {
                            string dir = line.Substring(tab + 1);
                            return Directory.Exists(dir) ? dir : null;
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        private static void LearnFolder(string game, string folder)
        {
            if (string.IsNullOrWhiteSpace(game) || string.IsNullOrWhiteSpace(folder)) return;
            try
            {
                lock (LearnSync)
                {
                    string f = LearnFile();
                    var lines = File.Exists(f) ? File.ReadAllLines(f).ToList() : new List<string>();
                    int i = lines.FindIndex(l => l.StartsWith(game + "\t", StringComparison.OrdinalIgnoreCase));
                    string entry = game + "\t" + folder;
                    if (i >= 0) { if (lines[i] == entry) return; lines[i] = entry; } else lines.Add(entry);
                    File.WriteAllLines(f, lines);
                    PadGateLog.Write("learned the folder of the real exe for " + game + ": " + folder);
                }
            }
            catch { }
        }

        private static readonly string[] AcDirs = { "EasyAntiCheat", "EasyAntiCheat_EOS", "BattlEye", "BattleEye" };
        private static readonly string[] AcFiles = { "EasyAntiCheat_EOS_Setup.exe", "EasyAntiCheat_Setup.exe", "EasyAntiCheat_Launcher.exe", "start_protected_game.exe", "BEClient_x64.dll", "BEClient.dll", "BEService.exe", "BEService_x64.exe" };

        private static string AntiCheatIn(string dir)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return null;
                foreach (var d in AcDirs) if (Directory.Exists(Path.Combine(dir, d))) return d + " folder in " + dir;
                foreach (var f in AcFiles) if (File.Exists(Path.Combine(dir, f))) return f + " in " + dir;
            }
            catch { }
            return null;
        }

        /// <summary>Easy Anti-Cheat / BattlEye marker next to the game exe, in a parent folder (EAC sits in the game root while the exe is in Binaries\Win64), or in the install folder.</summary>
        private static string FindAntiCheat(string exactExe, string installDir, List<string> folders)
        {
            try
            {
                var dirs = new List<string>();
                if (!string.IsNullOrWhiteSpace(installDir)) dirs.Add(installDir);
                if (exactExe != null) dirs.Add(Path.GetDirectoryName(exactExe));
                foreach (var f in folders) dirs.Add(f);
                foreach (var d in dirs.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    string cur = d;
                    for (int up = 0; up < 5 && !string.IsNullOrEmpty(cur); up++)
                    {
                        if (cur.Length < 4) break;   // never a drive root
                        string hit = AntiCheatIn(cur);
                        if (hit != null) return "found " + hit;
                        // never climb out of the game's own install folder
                        if (!string.IsNullOrWhiteSpace(installDir) && string.Equals(cur.TrimEnd('\\'), installDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) break;
                        cur = Path.GetDirectoryName(cur);
                    }
                }
            }
            catch { }
            return null;
        }

        /// <summary>Called from OnGameStarting, before the game process exists.</summary>
        public static void OnStarting(string exePath, string installDir, bool enabled, string gameName = null, bool forceXInput = false, bool rumbleInGame = false)
        {
            GameIsGated = false;
            try
            {
                bool install = enabled || rumbleInGame;   // the proxy is needed for the gate and for in-game rumble off
                string skipWhy = null;
                _xinputProxyPlaced = false;
                { string nsWhy; _noSuspend = IsNoSuspendGame(gameName, installDir, out nsWhy); if (_noSuspend) PadGateLog.Write("NO-SUSPEND: " + nsWhy + ", so the pad-gate fallback never suspends or minimizes this game (it may still react to the pad while the overlay is open)"); }
                _sdl3WrapperPlaced = false; _wrapperLogged = false; _wrapperCheckTick = 0; _wrapperCheckResult = false; _startUtc = DateTime.UtcNow;
                if (install && !string.IsNullOrWhiteSpace(gameName))
                {
                    if (IsBadGame(gameName)) { install = false; skipWhy = "SAFE MODE: no proxy for this game. It is on the list in padgate-bad-games.txt (delete its line there to try the proxy again)"; }
                    else if (IsPending(gameName))
                    {
                        // Last launch put a proxy in this game's folder, and the proxy never reported back from inside the game: the game may not have
                        // started at all. Never risk a game that will not start: this game now gets no proxy.
                        MarkBadGame(gameName); ClearPending(gameName); install = false;
                        skipWhy = "SAFE MODE: the proxy from the last launch of this game never reported in from the game, so the game may not have started with it. No proxy is placed for this game any more (padgate-bad-games.txt; delete its line there to try again)";
                    }
                }
                ApplySdlEnv(install && forceXInput, enabled);
                RotateProxyLog();
                ResetProxyReport();
                _lastPolling = true;
                _startTick = GetTickCount64();
                PadGateLog.Write("---- game starting: " + (gameName ?? "?") + " ----");
                PadGateLog.Write("Playnite process: " + (Environment.Is64BitProcess ? "64" : "32") + "-bit" + (Environment.Is64BitOperatingSystem ? " on 64-bit Windows" : ""));
                PadGateLog.Write("pad gate " + (enabled ? "ON" : "OFF") + "; rumble off in game " + (rumbleInGame ? "ON" : "OFF") + "; exe=" + (string.IsNullOrWhiteSpace(exePath) ? "(unknown)" : exePath) + "; install folder=" + (string.IsNullOrWhiteSpace(installDir) ? "(none)" : installDir));
                if (skipWhy != null) PadGateLog.Write(skipWhy);
                string exact = null;
                try { if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath)) exact = Path.GetFullPath(exePath); } catch { }
                if (!string.IsNullOrWhiteSpace(exePath) && exact == null) PadGateLog.Write("the exe path does not exist on disk, so only the install folder is used");
                bool any = false;
                var folders = GameFolders(exePath, installDir);
                if (install)
                {
                    string acWhy = FindAntiCheat(exact, installDir, folders);
                    if (acWhy != null)
                    {
                        install = false;
                        PadGateLog.Write("ANTI-CHEAT: " + acWhy + ". No proxy / SDL3 wrapper DLLs are placed for this game (a modified or extra DLL in the game folder can get you kicked or banned), and any left over from before are removed. The pad gate and rumble block do nothing for it");
                    }
                }
                PadGateLog.Write("candidate folders: " + folders.Count + (folders.Count == 0 ? " (no exe path and no usable install folder: nothing can be gated)" : ""));
                // Files go into ONE folder only: the exe Playnite launches, or (for launchers / Steam) the folder of the exe that really ran
                // last time, which is learned from the first launch. Every other candidate folder is cleaned of proxies an earlier build placed.
                _currentGame = gameName;
                var keep = new List<string>();
                try { if (exact != null) keep.Add(Path.GetDirectoryName(exact)); } catch { }
                string learned = LearnedFolder(gameName);
                if (learned != null && !keep.Any(k => SameFolder(k, learned))) keep.Add(learned);
                foreach (var k in keep) if (!folders.Any(f => SameFolder(f, k))) folders.Add(k);
                lock (PlacedFolders) { LearnFolders.Clear(); if (install && keep.Count == 0) LearnFolders.AddRange(folders); }
                bool firstLaunch = install && keep.Count == 0;
                if (firstLaunch) PadGateLog.Write("the folder of the game's real exe is not known yet (launcher / Steam). This launch the proxy goes into every candidate folder whose files mention an XInput DLL; the real folder is learned now, and from the next launch only that one folder gets it");
                foreach (var folder in folders)
                {
                    bool mine = keep.Any(k => SameFolder(k, folder));
                    if (install && !mine && !firstLaunch)
                    {
                        int cleaned = RemoveFrom(folder);
                        if (cleaned > 0) PadGateLog.Write("  " + folder + " -> removed " + cleaned + " proxy file(s) (only one folder per game gets them now)");
                        continue;
                    }
                    if (install)
                    {
                        bool ok = InstallInto(folder, exact);
                        if (ok) any = true;
                        PadGateLog.Write("  " + folder + " -> " + (ok ? "proxy in place" : "no proxy"));
                    }
                    else
                    {
                        int removed = RemoveFrom(folder);
                        if (removed > 0) PadGateLog.Write("  " + folder + " -> removed " + removed + " proxy file(s)");
                    }
                }
                _gateRequested = enabled;
                _gatePlaced = enabled && any;   // not through the property: its setter would undo the SDL environment just applied
                _gameActive = install && any;
                if (rumbleInGame && _gameActive) StartRumbleKiller();
                Breadcrumb.Write("PadGate: enabled=" + enabled + " rumbleInGame=" + rumbleInGame + " proxyInPlace=" + any);
                if (firstLaunch) StartLearnOnly();
                if (install && any && _xinputProxyPlaced && !string.IsNullOrWhiteSpace(gameName)) SetPending(gameName); else if (!string.IsNullOrWhiteSpace(gameName)) ClearPending(gameName);
                if (!install && enabled) { PadGateLog.Write("RESULT: no proxy for this game (safe mode); only the SDL focus gate applies"); StartSdlDetect(); }
                else if (install && !any) PadGateLog.Write("RESULT: no proxy could be placed, so this game gets normal controller input and rumble (see the lines above for why)");
                else if (install && !enabled) { PadGateLog.Write("RESULT: proxy in place for rumble only (pad gate is off); it only silences games that use XInput rumble"); }
                else if (enabled) { PadGateLog.Write("RESULT: proxy in place; it only blocks games that read the pad through XInput. Watching the game to see whether it loads it..."); StartMonitor();  StartSdlDetect(); }
            }
            catch (Exception ex) { Breadcrumb.Write("PadGate failed: " + ex.Message); PadGateLog.Write("OnStarting failed: " + ex); }
        }

        // SDL reads these as hints from the environment, and an environment value beats the game's own SDL_SetHint calls. The game inherits
        // them from Playnite when it starts; they are put back when the game stops. A launcher that is already running (Steam, say) does not.
        private static readonly string[] SdlEnv = { "SDL_JOYSTICK_HIDAPI", "SDL_JOYSTICK_RAWINPUT", "SDL_JOYSTICK_WGI", "SDL_JOYSTICK_GAMEINPUT" };
        private static readonly Dictionary<string, string> SdlEnvBackup = new Dictionary<string, string>();

        // The gate for SDL games that load XInput from the system folder (SDL3 does) or read the pad some other way: SDL ignores joystick
        // presses and axes while its window has no keyboard focus, unless the game sets this hint. The environment beats the game's own SetHint,
        // so while the overlay is in front such a game sees nothing, whichever driver SDL uses (XInput, HID, DirectInput). Applies to SDL2 and SDL3.
        private static readonly string[] SdlGateEnv = { "SDL_JOYSTICK_ALLOW_BACKGROUND_EVENTS" };

        private static void ApplySdlEnv(bool forceXInput, bool gate)
        {
            try
            {
                lock (SdlEnvBackup)
                {
                    var names = new List<string>();
                    if (forceXInput) names.AddRange(SdlEnv);
                    if (gate) names.AddRange(SdlGateEnv);
                    foreach (var n in names)
                    {
                        if (!SdlEnvBackup.ContainsKey(n)) SdlEnvBackup[n] = Environment.GetEnvironmentVariable(n);
                        Environment.SetEnvironmentVariable(n, "0");
                    }
                }
                _sdlGateEnv = gate;
                if (gate) PadGateLog.Write("SDL games: " + string.Join(", ", SdlGateEnv) + "=0 for this launch, so an SDL game ignores the pad while its window is not the focused one (the overlay in front). This is the gate for SDL games that bypass the XInput proxy");
                if (forceXInput)
                PadGateLog.Write("SDL games: HIDAPI / raw input / Windows.Gaming.Input drivers switched off for this launch (" + string.Join(", ", SdlEnv) + "=0), so an SDL game reads the pad through XInput, which the proxy blocks");
            }
            catch (Exception ex) { PadGateLog.Write("could not set the SDL environment: " + ex.Message); }
        }

        private static void RestoreSdlEnv()
        {
            try
            {
                lock (SdlEnvBackup)
                {
                    if (SdlEnvBackup.Count == 0) return;
                    foreach (var kv in SdlEnvBackup) Environment.SetEnvironmentVariable(kv.Key, kv.Value);
                    SdlEnvBackup.Clear();
                }
            }
            catch { }
        }

        /// <summary>Keeps padgate-proxy.log from growing forever; the proxies append to it from inside the games.</summary>
        private static void RotateProxyLog()
        {
            try
            {
                string path = Path.Combine(PadGateLog.Directory(), "padgate-proxy.log");
                var fi = new FileInfo(path);
                if (fi.Exists && fi.Length > 1024 * 1024) File.Copy(path, path + ".old", true);
                if (fi.Exists && fi.Length > 1024 * 1024) File.Delete(path);
            }
            catch { }
        }

        private const long MinExeBytes = 200 * 1024;
        private static readonly string[] SkipExe = { "unins", "crash", "setup", "redist", "dxsetup", "prereq", "installer", "updater", "ld.lld", "llvm-", "ninja", "clang" };
        private static readonly string[] SkipDir = { "_commonredist", "redist", "directx", "__installer", "crashreport" };
        // Build-tool / backup folders of recomp projects (RecompNite): never the game, and scanning their big toolchain exes froze Playnite for seconds.
        private static readonly string[] SkipDirExact = { ".recompnite-backup", "llvm", "temp", "tmp", ".git", "node_modules" };

        /// <summary>The folders a game's exe could live in: its own, the install folder, and sub-folders (4 deep) that hold a real exe.</summary>
        private static List<string> GameFolders(string exePath, string installDir)
        {
            var result = new List<string>();
            Action<string> add = p =>
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(p) || !Directory.Exists(p)) return;
                    string full = Path.GetFullPath(p).TrimEnd('\\');
                    if (full.Length < 4) return;   // never a drive root
                    if (!result.Contains(full, StringComparer.OrdinalIgnoreCase)) result.Add(full);
                }
                catch { }
            };
            if (!string.IsNullOrWhiteSpace(exePath)) { try { add(Path.GetDirectoryName(exePath)); } catch { } }
            if (!string.IsNullOrWhiteSpace(installDir))
            {
                add(installDir);
                int budget = 4000;
                Walk(installDir, 4, ref budget, add);
            }
            return result.Take(16).ToList();
        }

        private static void Walk(string dir, int depth, ref int budget, Action<string> add)
        {
            if (depth < 0 || budget <= 0) return;
            try
            {
                if (HasGameExe(dir)) add(dir);
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    if (--budget <= 0) return;
                    string name = Path.GetFileName(sub).ToLowerInvariant();
                    if (SkipDir.Any(s => name.Contains(s)) || SkipDirExact.Contains(name)) continue;
                    Walk(sub, depth - 1, ref budget, add);
                }
            }
            catch { }
        }

        private static bool HasGameExe(string folder)
        {
            return GameExes(folder).Any();
        }

        private static IEnumerable<string> GameExes(string folder)
        {
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(folder, "*.exe"); }
            catch { yield break; }
            foreach (var f in files)
            {
                string n = Path.GetFileName(f).ToLowerInvariant();
                if (SkipExe.Any(s => n.Contains(s))) continue;
                long len = 0;
                try { len = new FileInfo(f).Length; } catch { }
                if (len >= MinExeBytes) yield return f;   // Unity and other small player exes are well under 1 MB
            }
        }

        /// <summary>0 = unknown, 32 or 64: the machine type in the exe's PE header.</summary>
        private static int Bits(string exe)
        {
            try
            {
                using (var fs = new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var br = new BinaryReader(fs))
                {
                    fs.Seek(0x3C, SeekOrigin.Begin);
                    int pe = br.ReadInt32();
                    fs.Seek(pe + 4, SeekOrigin.Begin);
                    ushort machine = br.ReadUInt16();
                    if (machine == 0x8664) return 64;
                    if (machine == 0x014C) return 32;
                }
            }
            catch { }
            return 0;
        }

        private static bool RealXInputExists(string name, bool x64)
        {
            try
            {
                string win = Environment.GetEnvironmentVariable("windir") ?? @"C:\Windows";
                string dir;
                if (!Environment.Is64BitOperatingSystem) dir = Path.Combine(win, "System32");
                else if (x64) dir = Path.Combine(win, Environment.Is64BitProcess ? "System32" : "Sysnative");
                else dir = Path.Combine(win, "SysWOW64");
                return File.Exists(Path.Combine(dir, name));
            }
            catch { return true; }
        }

        private static int IndexOfBytes(byte[] b, int len, byte[] n)
        {
            for (int i = 0; i <= len - n.Length; i++)
            {
                if (b[i] != n[0]) continue;
                int j = 1;
                while (j < n.Length && b[i + j] == n[j]) j++;
                if (j == n.Length) return i;
            }
            return -1;
        }

        /// <summary>Which of the XInput DLL names appear (any case, ANSI or UTF-16) in the game's exe(s) or the DLLs beside them.</summary>
        private static HashSet<string> XInputNamesUsed(string folder, string exactExe)
        {
            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var files = new List<string>();
                if (exactExe != null) files.Add(exactExe);
                files.AddRange(GameExes(folder));
                int dlls = 0;
                foreach (var dll in Directory.GetFiles(folder, "*.dll"))
                {
                    if (dlls >= 40) break;
                    string fn = Path.GetFileName(dll);
                    if (ProxyNames.Any(n => string.Equals(n, fn, StringComparison.OrdinalIgnoreCase))) continue;
                    try { long len = new FileInfo(dll).Length; if (len < 200 * 1024 || len > 200L * 1024 * 1024) continue; } catch { continue; }
                    dlls++;
                    files.Add(dll);
                }
                var ascii = ProxyNames.Select(n => Encoding.ASCII.GetBytes(n.ToLowerInvariant())).ToArray();
                var wide = ProxyNames.Select(n => Encoding.Unicode.GetBytes(n.ToLowerInvariant())).ToArray();
                var buf = new byte[(4 << 20) + 64];
                foreach (var f in files.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        using (var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16))
                        {
                            if (fs.Length > 600L * 1024 * 1024) continue;
                            int keep = 0;
                            while (true)
                            {
                                int n = fs.Read(buf, keep, buf.Length - keep);
                                if (n <= 0) break;
                                int total = keep + n;
                                for (int i = 0; i < total; i++) { byte c = buf[i]; if (c >= (byte)'A' && c <= (byte)'Z') buf[i] = (byte)(c + 32); }
                                for (int k = 0; k < ProxyNames.Length; k++)
                                {
                                    if (found.Contains(ProxyNames[k])) continue;
                                    if (IndexOfBytes(buf, total, ascii[k]) >= 0 || IndexOfBytes(buf, total, wide[k]) >= 0) found.Add(ProxyNames[k]);
                                }
                                keep = Math.Min(40, total);
                                Buffer.BlockCopy(buf, total - keep, buf, 0, keep);
                            }
                        }
                    }
                    catch { }
                    if (found.Count == ProxyNames.Length) break;
                }
            }
            catch (Exception ex) { PadGateLog.Write("    XInput name scan failed: " + ex.Message); }
            PadGateLog.Write("    XInput DLL names found in the game's files: " + (found.Count == 0 ? "none" : string.Join(", ", found)));
            return found;
        }

        private static readonly HashSet<string> ProxyApi = new HashSet<string>(StringComparer.Ordinal)
        {
            "XInputEnable", "XInputGetAudioDeviceIds", "XInputGetBatteryInformation", "XInputGetCapabilities", "XInputGetDSoundAudioDeviceGuids",
            "XInputGetKeystroke", "XInputGetState", "XInputSetState", "XInputGetStateEx", "XInputWaitForGuideButton", "XInputCancelGuideButtonWait", "XInputPowerOffController"
        };

        // The ordinal numbers the padgate_1_3 / _1_4 / _9_1_0 builds export (the same as the real DLLs), so an exe that imports by ordinal still resolves.
        private static HashSet<int> ProxyOrdinals(string dllName)
        {
            string n = (dllName ?? "").ToLowerInvariant();
            if (n == "xinput1_3.dll") return new HashSet<int> { 2, 3, 4, 5, 6, 7, 8, 100, 101, 102, 103 };
            if (n == "xinput1_4.dll") return new HashSet<int> { 2, 3, 4, 5, 7, 8, 10, 100, 101, 102, 103 };
            if (n == "xinput9_1_0.dll") return new HashSet<int> { 1, 2, 3, 4 };
            return new HashSet<int>();
        }

        private static byte[] ReadAt(FileStream fs, long off, int len)
        {
            if (off < 0 || off >= fs.Length) return new byte[0];
            if (off + len > fs.Length) len = (int)(fs.Length - off);
            var b = new byte[len];
            fs.Seek(off, SeekOrigin.Begin);
            int got = 0;
            while (got < len) { int n = fs.Read(b, got, len - got); if (n <= 0) break; got += n; }
            if (got < len) Array.Resize(ref b, got);
            return b;
        }

        /// <summary>Looks at the exe's import table. Returns why a proxy named dllName could keep this exe from starting (it imports that DLL
        /// by ordinal, or imports a function the proxy does not provide); null when nothing is wrong or it cannot tell.</summary>
        private static string PeImportRisk(string path, string dllName)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                byte[] h = ReadAt(fs, 0, 16384);
                if (h.Length < 0x200) return null;
                int pe = BitConverter.ToInt32(h, 0x3C);
                if (pe <= 0 || pe + 264 > h.Length || BitConverter.ToUInt32(h, pe) != 0x4550) return null;
                int nsec = BitConverter.ToUInt16(h, pe + 6);
                int optSize = BitConverter.ToUInt16(h, pe + 20);
                int opt = pe + 24;
                ushort magic = BitConverter.ToUInt16(h, opt);
                bool p64 = magic == 0x20B;
                if (!p64 && magic != 0x10B) return null;
                int secs = opt + optSize;
                if (nsec <= 0 || nsec > 96 || secs + 40 * nsec > h.Length) return null;
                uint impRva = BitConverter.ToUInt32(h, opt + (p64 ? 120 : 104));
                if (impRva == 0) return null;
                Func<uint, long> toOff = rva =>
                {
                    for (int i = 0; i < nsec; i++)
                    {
                        int s = secs + 40 * i;
                        uint vs = BitConverter.ToUInt32(h, s + 8), va = BitConverter.ToUInt32(h, s + 12), raw = BitConverter.ToUInt32(h, s + 20);
                        if (rva >= va && rva < va + Math.Max(vs, 1u)) return (long)raw + (rva - va);
                    }
                    return -1;
                };
                Func<uint, string> cstr = rva =>
                {
                    long o = toOff(rva); if (o < 0) return null;
                    byte[] nb = ReadAt(fs, o, 128);
                    int e = 0; while (e < nb.Length && nb[e] != 0) e++;
                    return Encoding.ASCII.GetString(nb, 0, e);
                };
                long io = toOff(impRva); if (io < 0) return null;
                byte[] d = ReadAt(fs, io, 20 * 600);
                for (int i = 0; i + 20 <= d.Length; i += 20)
                {
                    uint oft = BitConverter.ToUInt32(d, i), nameRva = BitConverter.ToUInt32(d, i + 12), ft = BitConverter.ToUInt32(d, i + 16);
                    if (nameRva == 0 && ft == 0) break;
                    string dn = cstr(nameRva);
                    if (dn == null || !string.Equals(dn, dllName, StringComparison.OrdinalIgnoreCase)) continue;
                    long to = toOff(oft != 0 ? oft : ft); if (to < 0) return null;
                    int sz = p64 ? 8 : 4;
                    byte[] t = ReadAt(fs, to, sz * 80);
                    for (int k = 0; k + sz <= t.Length; k += sz)
                    {
                        ulong v = p64 ? BitConverter.ToUInt64(t, k) : BitConverter.ToUInt32(t, k);
                        if (v == 0) break;
                        if ((p64 ? (v >> 63) != 0 : (v & 0x80000000UL) != 0))
                        {
                            int ord = (int)(v & 0xFFFF);
                            if (ProxyOrdinals(dllName).Contains(ord)) continue;   // the matching proxy build exports that ordinal
                            return "it imports ordinal " + ord + " of " + dllName + ", which the proxy does not export";
                        }
                        string fn = cstr((uint)(v & 0x7FFFFFFF) + 2);
                        if (fn != null && !ProxyApi.Contains(fn)) return "it imports " + fn + " from " + dllName + ", which the proxy does not provide";
                    }
                }
            }
            return null;
        }

        private static bool InstallInto(string folder, string exactExe)
        {
            // The exe Playnite launches decides the bitness for its own folder, whatever its size or name. Elsewhere the
            // folder's exes decide, and a folder that mixes 32- and 64-bit exes is skipped: the wrong bitness would make
            // the game fail to load its XInput DLL.
            bool x64;
            int exactBits = 0;
            try
            {
                if (exactExe != null && string.Equals(Path.GetDirectoryName(exactExe), folder, StringComparison.OrdinalIgnoreCase))
                    exactBits = Bits(exactExe);
            }
            catch { }
            if (exactBits != 0) x64 = exactBits == 64;
            else
            {
                var exes = GameExes(folder).ToList();
                if (exes.Count == 0) { PadGateLog.Write("    skipped: no game exe (at least " + (MinExeBytes / 1024) + " KB, not an installer / crash tool) in this folder"); return false; }
                var bits = exes.Select(Bits).Where(b => b != 0).Distinct().ToList();
                if (bits.Count == 0) { PadGateLog.Write("    skipped: could not read the PE header of " + string.Join(", ", exes.Select(Path.GetFileName))); return false; }
                if (bits.Count > 1) { Breadcrumb.Write("PadGate: mixed 32/64-bit exes in " + folder + ", skipped"); PadGateLog.Write("    skipped: mixes 32- and 64-bit exes (" + string.Join(", ", exes.Select(Path.GetFileName)) + "), the right bitness is unknown"); return false; }
                x64 = bits[0] == 64;
                PadGateLog.Write("    bitness " + bits[0] + " from " + string.Join(", ", exes.Select(Path.GetFileName)));
            }
            if (exactBits != 0) PadGateLog.Write("    bitness " + exactBits + " from the launched exe " + Path.GetFileName(exactExe));
            string src = SourceDll(x64);
            if (!File.Exists(src)) { Breadcrumb.Write("PadGate: missing " + src); PadGateLog.Write("    FAILED: the proxy DLL is missing from the extension: " + src); return false; }
            long srcLen = new FileInfo(src).Length;
            bool placed = false;
            // Only the XInput DLL names the game's exe (or a DLL beside it) actually mentions get a proxy, and only when the real DLL
            // exists in the system folder (the proxy forwards to it; xinput1_3.dll is missing on many Windows installs and a game that
            // loads a proxy with nothing behind it can refuse to start). Earlier builds dropped all three names into every folder.
            var used = XInputNamesUsed(folder, exactBits != 0 ? exactExe : null);
            var exeFiles = new List<string>();
            if (exactBits != 0) exeFiles.Add(exactExe);
            try { exeFiles.AddRange(GameExes(folder)); } catch { }
            foreach (var name in ProxyNames)
            {
                string dst = Path.Combine(folder, name);
                string marker = dst + MarkerExt;
                bool wanted = used.Contains(name), realThere = RealXInputExists(name, x64);
                if (wanted && realThere)
                {
                    foreach (var ex in exeFiles.Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        string risk = null;
                        try { risk = PeImportRisk(ex, name); } catch { }
                        if (risk != null) { PadGateLog.Write("    " + name + ": NOT placed, it could keep the game from starting (" + Path.GetFileName(ex) + ": " + risk + ")"); wanted = false; break; }
                    }
                }
                if (!wanted || !realThere)
                {
                    try
                    {
                        if (File.Exists(marker))   // one of ours from an earlier launch: take it out again
                        {
                            if (File.Exists(dst)) File.Delete(dst);
                            File.Delete(marker);
                            PadGateLog.Write("    " + name + ": removed (an earlier build put it here; " + (!wanted ? "the game does not mention it" : "the real " + name + " is missing from the system folder") + ")");
                        }
                        else PadGateLog.Write("    " + name + ": not placed (" + (!wanted ? "the game does not mention it" : "the real " + name + " is missing from the system folder") + ")");
                    }
                    catch (Exception ex) { PadGateLog.Write("    " + name + ": could not clean up: " + ex.Message); }
                    continue;
                }
                string nsrc = SourceVariant(x64, name);
                try
                {
                    if (File.Exists(dst))
                    {
                        if (!File.Exists(marker))   // somebody else's xinput DLL: leave it alone
                        {
                            PadGateLog.Write("    " + name + ": a different " + name + " is already there (not ours), left alone. A game that loads it is NOT gated");
                            continue;
                        }
                        string tag = File.ReadAllText(marker).Trim();
                        if (new FileInfo(dst).Length == new FileInfo(nsrc).Length && tag == (x64 ? "64" : "32") && SameBytes(nsrc, dst)) { placed = true; _xinputProxyPlaced = true; Remember(folder, dst); PadGateLog.Write("    " + name + ": already current"); continue; }
                    }
                    File.Copy(nsrc, dst, true);
                    File.WriteAllText(marker, x64 ? "64" : "32");
                    placed = true; _xinputProxyPlaced = true;
                    Remember(folder, dst);
                    PadGateLog.Write("    " + name + ": copied (" + (x64 ? "64" : "32") + "-bit)");
                }
                catch (Exception ex) { Breadcrumb.Write("PadGate: " + name + " in " + folder + ": " + ex.Message); PadGateLog.Write("    " + name + ": FAILED: " + ex.Message); }
            }
            if (x64 && InstallSdl3Wrapper(folder)) placed = true;
            return placed;
        }

        // ---- SDL3 wrapper: SDL3.dll next to the exe becomes our small wrapper, the game's own DLL is kept as SDL3_real.dll ----
        // (built from native\padgate_sdl3.c). It gates the pad reads and blocks SDL rumble for SDL3 games that bypass the XInput proxy.
        // Only done when the game's own SDL3.dll is 64-bit and exports nothing the bundled wrapper lacks; otherwise the game is left alone.
        private const string Sdl3Marker = "SDL3.dll" + MarkerExt;

        private static HashSet<string> PeExports(string path, out bool is64)
        {
            is64 = false;
            byte[] b = File.ReadAllBytes(path);
            if (b.Length < 0x200) return null;
            int pe = BitConverter.ToInt32(b, 0x3C);
            if (pe <= 0 || pe + 264 > b.Length || BitConverter.ToUInt32(b, pe) != 0x4550) return null;
            int nsec = BitConverter.ToUInt16(b, pe + 6);
            int optSize = BitConverter.ToUInt16(b, pe + 20);
            int opt = pe + 24;
            if (BitConverter.ToUInt16(b, opt) != 0x20B) return null;   // PE32+ only
            is64 = true;
            uint expRva = BitConverter.ToUInt32(b, opt + 112);
            if (expRva == 0) return null;
            int secs = opt + optSize;
            Func<uint, int> toOff = rva =>
            {
                for (int i = 0; i < nsec; i++)
                {
                    int s = secs + 40 * i;
                    if (s + 40 > b.Length) break;
                    uint vs = BitConverter.ToUInt32(b, s + 8), va = BitConverter.ToUInt32(b, s + 12), raw = BitConverter.ToUInt32(b, s + 20);
                    if (rva >= va && rva < va + Math.Max(vs, 1u)) return (int)(raw + (rva - va));
                }
                return -1;
            };
            int exp = toOff(expRva);
            if (exp < 0) return null;
            uint count = BitConverter.ToUInt32(b, exp + 24);
            int names = toOff(BitConverter.ToUInt32(b, exp + 32));
            if (names < 0 || count > 100000) return null;
            var set = new HashSet<string>(StringComparer.Ordinal);
            for (uint i = 0; i < count; i++)
            {
                int o = toOff(BitConverter.ToUInt32(b, names + 4 * (int)i));
                if (o < 0) continue;
                int e = o;
                while (e < b.Length && b[e] != 0) e++;
                set.Add(Encoding.ASCII.GetString(b, o, e - o));
            }
            return set;
        }

        private const long RealSdl3MinBytes = 1024 * 1024;   // the real SDL3.dll is about 4 MB, our wrapper about 245 KB

        // Throws when the file cannot be read: callers must treat that as "unknown" and leave everything alone
        // (reading it as "not ours" once made the wrapper get copied over SDL3_real.dll).
        private static bool IsOurSdl3Wrapper(string path)
        {
            if (new FileInfo(path).Length >= RealSdl3MinBytes) return false;
            var needle = Encoding.ASCII.GetBytes("padgate-sdl3.log");
            var b = File.ReadAllBytes(path);
            for (int i = 0; i + needle.Length <= b.Length; i++)
            {
                int j = 0;
                while (j < needle.Length && b[i + j] == needle[j]) j++;
                if (j == needle.Length) return true;
            }
            return false;
        }

        private static bool InstallSdl3Wrapper(string folder)
        {
            try
            {
                string sdl = Path.Combine(folder, "SDL3.dll"), real = Path.Combine(folder, "SDL3_real.dll"), marker = Path.Combine(folder, Sdl3Marker);
                if (!File.Exists(sdl)) return false;
                string wrapper = SourceDll(true).Replace("padgate.dll", "SDL3_wrapper.dll");
                if (!File.Exists(wrapper)) { PadGateLog.Write("    SDL3.dll: the SDL3 wrapper is missing from the extension, skipped"); return false; }
                bool wrapperThere = IsOurSdl3Wrapper(sdl);
                if (!wrapperThere && new FileInfo(sdl).Length < RealSdl3MinBytes) { PadGateLog.Write("    SDL3.dll: small (" + new FileInfo(sdl).Length + " bytes) and not our wrapper, left alone"); return false; }
                string original = wrapperThere ? real : sdl;   // the game's own SDL3 build
                if (!File.Exists(original)) { PadGateLog.Write("    SDL3.dll: it is a wrapper but SDL3_real.dll is missing, left alone"); return false; }
                // The game's own library is always about 4 MB. A small SDL3_real.dll (or one that is our wrapper) would make the wrapper load itself and the game never reach gameplay.
                if (new FileInfo(original).Length < RealSdl3MinBytes || IsOurSdl3Wrapper(original))
                {
                    PadGateLog.Write("    SDL3.dll: " + Path.GetFileName(original) + " is not the game's real SDL3 library (" + new FileInfo(original).Length + " bytes). Put the original SDL3.dll back in the game folder and delete SDL3_real.dll and SDL3.dll.padgate");
                    return false;
                }
                bool is64;
                var gameExports = PeExports(original, out is64);
                if (gameExports == null || !is64 || !gameExports.Contains("SDL_PollEvent") || !gameExports.Contains("SDL_GetGamepadAxis")) { PadGateLog.Write("    SDL3.dll: not a 64-bit SDL3 (or unreadable), no wrapper"); return false; }
                bool wb;
                var wrapperExports = PeExports(wrapper, out wb);
                if (wrapperExports == null) { PadGateLog.Write("    SDL3.dll: the bundled wrapper cannot be read, skipped"); return false; }
                var missing = gameExports.Where(n => !wrapperExports.Contains(n)).ToList();
                if (missing.Count > 0)
                {
                    PadGateLog.Write("    SDL3.dll: this game's SDL3 exports " + missing.Count + " function(s) the bundled wrapper lacks (e.g. " + missing[0] + "), so no wrapper. Rebuild one with build-sdl3-wrapper.bat from this game's SDL3.dll");
                    return false;
                }
                if (wrapperThere && SameBytes(wrapper, sdl))
                {
                    if (!File.Exists(marker)) File.WriteAllText(marker, "wrapper");
                    RememberFolder(folder);
                    PadGateLog.Write("    SDL3.dll: wrapper already current");
                    _sdl3WrapperPlaced = true;
                    return true;
                }
                if (!wrapperThere) File.Copy(sdl, real, true);   // keep the game's own SDL3 beside it
                File.Copy(wrapper, sdl, true);
                File.WriteAllText(marker, "wrapper");
                RememberFolder(folder);
                PadGateLog.Write("    SDL3.dll: SDL3 wrapper installed (the game's own SDL3.dll is kept as SDL3_real.dll)");
                _sdl3WrapperPlaced = true;
                return true;
            }
            catch (Exception ex) { PadGateLog.Write("    SDL3.dll: wrapper FAILED: " + ex.Message); return false; }
        }

        /// <summary>Puts the game's own SDL3.dll back (only when we installed the wrapper, or the small wrapper of ours is there with SDL3_real.dll beside it).</summary>
        private static int RemoveSdl3Wrapper(string folder)
        {
            try
            {
                string sdl = Path.Combine(folder, "SDL3.dll"), real = Path.Combine(folder, "SDL3_real.dll"), marker = Path.Combine(folder, Sdl3Marker);
                if (!File.Exists(marker)) return 0;
                if (File.Exists(real) && File.Exists(sdl) && IsOurSdl3Wrapper(sdl) && new FileInfo(real).Length >= RealSdl3MinBytes)
                {
                    File.Delete(sdl);
                    File.Move(real, sdl);
                    File.Delete(marker);
                    return 1;
                }
                File.Delete(marker);
            }
            catch (Exception ex) { PadGateLog.Write("    could not restore SDL3.dll in " + folder + ": " + ex.Message); }
            return 0;
        }

        private static bool SameBytes(string a, string b)
        {
            try { return File.ReadAllBytes(a).SequenceEqual(File.ReadAllBytes(b)); }
            catch { return false; }
        }

        private static void RememberFolder(string folder)
        {
            lock (PlacedFolders) { if (!PlacedFolders.Contains(folder, StringComparer.OrdinalIgnoreCase)) PlacedFolders.Add(folder); }
        }

        private static void Remember(string folder, string proxyPath)
        {
            lock (PlacedFolders)
            {
                if (!PlacedFolders.Contains(folder, StringComparer.OrdinalIgnoreCase)) PlacedFolders.Add(folder);
                PlacedProxies.Add(proxyPath);
            }
        }

        // ---- did the running game really load one of our proxies? ----

        private const int ProcessQueryLimited = 0x1000, ProcessQueryInfo = 0x0400, ProcessVmRead = 0x0010, ListModulesAll = 0x03;
        private const int MinAgeSeconds = 20;
        private const int MinAgeSecondsUnreadable = 60;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(int access, bool inherit, int pid);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageNameW(IntPtr process, int flags, StringBuilder name, ref int size);

        [DllImport("psapi.dll", SetLastError = true)]
        private static extern bool EnumProcessModulesEx(IntPtr process, [Out] IntPtr[] modules, int cb, out int needed, int filter);

        [DllImport("psapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int GetModuleFileNameExW(IntPtr process, IntPtr module, StringBuilder name, int size);

        private static string ImagePath(int pid)
        {
            IntPtr h = IntPtr.Zero;
            try
            {
                h = OpenProcess(ProcessQueryLimited, false, pid);
                if (h == IntPtr.Zero) return null;
                var sb = new StringBuilder(1024);
                int size = sb.Capacity;
                return QueryFullProcessImageNameW(h, 0, sb, ref size) ? sb.ToString() : null;
            }
            catch { return null; }
            finally { if (h != IntPtr.Zero) CloseHandle(h); }
        }

        /// <summary>Every module path of a process (32-bit ones too), or null when it cannot be read.</summary>
        private static List<string> ModulePaths(int pid, out string why, bool allowProbe = false)
        {
            IntPtr h = IntPtr.Zero;
            why = null;
            try
            {
                h = OpenProcess(ProcessQueryInfo | ProcessVmRead, false, pid);
                if (h == IntPtr.Zero) { why = "OpenProcess failed, error " + Marshal.GetLastWin32Error() + " (5 = access denied: the game runs elevated)"; return null; }
                var mods = new IntPtr[1024];
                int needed;
                if (!EnumProcessModulesEx(h, mods, mods.Length * IntPtr.Size, out needed, ListModulesAll)) {
                    int err = Marshal.GetLastWin32Error();
                    // A 32-bit Playnite cannot list a 64-bit game's modules itself: ask a 64-bit PowerShell (via the sysnative alias) instead.
                    var viaPs = ModulesViaPowerShell(pid, allowProbe, out why);
                    if (viaPs != null) return viaPs;
                    why = "EnumProcessModulesEx failed, error " + err + " (299 = a 32-bit Playnite cannot read a 64-bit game)" + (string.IsNullOrEmpty(why) ? "" : "; 64-bit PowerShell fallback: " + why);
                    return null;
                }
                if (needed > mods.Length * IntPtr.Size)
                {
                    mods = new IntPtr[needed / IntPtr.Size + 16];
                    if (!EnumProcessModulesEx(h, mods, mods.Length * IntPtr.Size, out needed, ListModulesAll)) { why = "EnumProcessModulesEx failed, error " + Marshal.GetLastWin32Error(); return null; }
                }
                int count = Math.Min(needed / IntPtr.Size, mods.Length);
                var list = new List<string>(count);
                var sb = new StringBuilder(1024);
                for (int i = 0; i < count; i++)
                {
                    sb.Length = 0;
                    if (GetModuleFileNameExW(h, mods[i], sb, sb.Capacity) > 0) list.Add(sb.ToString());
                }
                return list;
            }
            catch (Exception ex) { why = ex.Message; return null; }
            finally { if (h != IntPtr.Zero) CloseHandle(h); }
        }

        private static readonly Dictionary<int, KeyValuePair<ulong, List<string>>> PsModuleCache = new Dictionary<int, KeyValuePair<ulong, List<string>>>();
        private const ulong PsProbeEveryMs = 8000;

        /// <summary>Module paths of a 64-bit process, listed by the 64-bit PowerShell. Only the monitor thread may start it (it takes about a second); everybody else gets the last result.</summary>
        private static List<string> ModulesViaPowerShell(int pid, bool allowProbe, out string why)
        {
            why = null;
            try
            {
                if (!Environment.Is64BitOperatingSystem || Environment.Is64BitProcess) { why = "not a 32-bit Playnite on 64-bit Windows"; return null; }
                ulong now = GetTickCount64();
                lock (PsModuleCache)
                {
                    KeyValuePair<ulong, List<string>> hit;
                    if (PsModuleCache.TryGetValue(pid, out hit) && (!allowProbe || now - hit.Key < PsProbeEveryMs)) return hit.Value;
                }
                if (!allowProbe) { why = "no result yet"; return null; }
                string win = Environment.GetEnvironmentVariable("windir") ?? @"C:\Windows";
                string ps = Path.Combine(win, "sysnative", "WindowsPowerShell", "v1.0", "powershell.exe");
                if (!File.Exists(ps)) { why = "64-bit PowerShell not found"; return null; }
                var psi = new ProcessStartInfo(ps, "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"try { (Get-Process -Id " + pid + " -ErrorAction Stop).Modules | ForEach-Object { $_.FileName } } catch { Write-Output ('ERR ' + $_.Exception.Message) }\"")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                using (var proc = Process.Start(psi))
                {
                    string output = proc.StandardOutput.ReadToEnd();
                    if (!proc.WaitForExit(15000)) { try { proc.Kill(); } catch { } why = "PowerShell timed out"; return null; }
                    var list = new List<string>();
                    foreach (var line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        string t = line.Trim();
                        if (t.StartsWith("ERR ")) { why = t.Substring(4); return null; }   // e.g. access denied: the game runs elevated
                        if (t.Length > 3) list.Add(t);
                    }
                    if (list.Count == 0) { why = "PowerShell returned no modules"; return null; }
                    lock (PsModuleCache) PsModuleCache[pid] = new KeyValuePair<ulong, List<string>>(now, list);
                    return list;
                }
            }
            catch (Exception ex) { why = ex.Message; return null; }
        }

        private static readonly string[] InputHints =
        {
            "xinput", "dinput", "sdl", "hid", "gaming.input", "gameinput", "joy", "gamepad", "controller", "steam_api", "steamclient",
            "libusb", "dualsense", "dualshock", "ds4", "rewired", "openvr", "openxr", "inputhost", "glfw", "x360", "ps5", "ps4"
        };
        private static readonly HashSet<int> LoggedPids = new HashSet<int>();
        private static string _lastSummary;
        private static void ClearPsCache() { lock (PsModuleCache) PsModuleCache.Clear(); }

        /// <summary>One line per game process: which pad-related modules it loaded, and whether the xinput one is our proxy.</summary>
        private static void LogInputModules(int pid, string exeName, List<string> mods, HashSet<string> proxies)
        {
            // once soon after the start, once more when the game has had time to load its input libraries
            bool late = GetTickCount64() - _startTick >= 15000;
            lock (LoggedPids) { if (!LoggedPids.Add(late ? -pid : pid)) return; }
            var parts = new List<string>();
            bool ours = false, otherXinput = false, anyXinput = false;
            foreach (var m in mods)
            {
                string n = Path.GetFileName(m) ?? m;
                string low = n.ToLowerInvariant();
                if (!InputHints.Any(h => low.Contains(h))) continue;
                if (low.StartsWith("xinput"))
                {
                    anyXinput = true;
                    if (proxies.Contains(m)) { ours = true; parts.Add(n + " [OUR PROXY]"); }
                    else { otherXinput = true; parts.Add(n + " [NOT our proxy: " + Path.GetDirectoryName(m) + "]"); }
                }
                else if (low.StartsWith("dinput")) parts.Add(n + " [DirectInput: not gated]");
                else parts.Add(n);
            }
            string verdict = ours ? "gated for XInput" : anyXinput ? "loaded an xinput DLL, but not ours" : "no xinput DLL loaded";
            PadGateLog.Write("process " + exeName + " (pid " + pid + ") input modules: " + (parts.Count == 0 ? "(none recognised)" : string.Join("; ", parts)) + " => " + verdict
                + (otherXinput && !ours ? " (the game loads xinput from somewhere else, e.g. the system folder by full path, or a copy in a folder we did not place a proxy in)" : "")
                + (!anyXinput ? " (so it reads the pad some other way: DirectInput, raw HID, SDL's HID driver or Windows.Gaming.Input, which this proxy cannot block)" : ""));
        }

        private static LoadState CheckProxyLoaded(bool force = false)
        {
            if (_proxyLoaded) return LoadState.Loaded;
            ulong now = GetTickCount64();
            if (!force && _lastCheck != 0 && now - _lastCheck < 2000) return _lastState;
            _lastCheck = now;
            LoadState result = LoadState.Unknown;
            try
            {
                string[] folders; HashSet<string> proxies;
                lock (PlacedFolders)
                {
                    folders = PlacedFolders.ToArray();
                    proxies = new HashSet<string>(PlacedProxies, StringComparer.OrdinalIgnoreCase);
                }
                if (folders.Length > 0)
                {
                    int candidates = 0;
                    bool unreadable = false, loaded = false, reportedByProxy = false;
                    double youngest = double.MaxValue;
                    long rpid, rcalls, rago;
                    if (ProxyReported(out rpid, out rcalls, out rago)) { loaded = true; reportedByProxy = true; }
                    foreach (var p in (loaded ? new Process[0] : Process.GetProcesses()))
                    {
                        try
                        {
                            if (loaded) continue;
                            string img = ImagePath(p.Id);
                            if (string.IsNullOrEmpty(img)) continue;
                            if (!folders.Any(f => img.StartsWith(f + "\\", StringComparison.OrdinalIgnoreCase))) continue;
                            string exeName = Path.GetFileName(img).ToLowerInvariant();
                            if (SkipExe.Any(x => exeName.Contains(x))) continue;   // crash handlers, installers...
                            candidates++;
                            try { youngest = Math.Min(youngest, (DateTime.Now - p.StartTime).TotalSeconds); }
                            catch { youngest = Math.Min(youngest, (GetTickCount64() - _startTick) / 1000.0); }   // elevated: no start time, count from the launch
                            string why;
                            var mods = ModulePaths(p.Id, out why, force);
                            if (mods == null)
                            {
                                // Cannot look inside: the proxy's own report (above) is the only evidence. Log once per process, not every 3 s.
                                bool first; lock (LoggedPids) first = LoggedPids.Add(p.Id);
                                if (first) PadGateLog.Write("process " + exeName + " (pid " + p.Id + "): its modules cannot be read (" + why + "); relying on the proxy reporting in");
                                unreadable = true;
                                continue;
                            }
                            LogInputModules(p.Id, exeName, mods, proxies);
                            if (mods.Any(m => proxies.Contains(m))) { loaded = true; continue; }
                        }
                        catch { unreadable = true; }
                        finally { p.Dispose(); }
                    }
                    if (loaded)
                    {
                        _proxyLoaded = true;
                        result = LoadState.Loaded;
                        if (!_loggedLoaded) { _loggedLoaded = true; Breadcrumb.Write("PadGate: the running game loaded the XInput proxy"); PadGateLog.Write("CONFIRMED: the running game loaded the XInput proxy" + (reportedByProxy ? " (the proxy reported in itself: pid " + rpid + ", " + rcalls + " XInputGetState calls)" : "") + ". If it still reacts to the pad while the overlay is open, it also reads the pad another way; see padgate-proxy.log for what the proxy itself saw"); }
                    }
                    else if (candidates > 0 && youngest >= (unreadable ? MinAgeSecondsUnreadable : MinAgeSeconds))
                    {
                        // Modules readable and no proxy in them after 20 s, or unreadable and the proxy has not reported in after 60 s.
                        // Not final: if the proxy reports in later (a game that starts polling late) this flips back to Loaded.
                        result = LoadState.NotLoaded;
                        if (_lastState != LoadState.NotLoaded) Breadcrumb.Write("PadGate: the running game has not loaded the XInput proxy (it reads its pad some other way), using the normal fallbacks");
                    }
                    string summary = "candidates=" + candidates + ", unreadable=" + unreadable + ", loaded=" + loaded + ", result=" + result
                        + (youngest < double.MaxValue ? ", youngest process age " + (int)youngest + " s" : "");
                    if (summary != _lastSummary)
                    {
                        _lastSummary = summary;
                        PadGateLog.Write("check: " + summary + (result == LoadState.NotLoaded ? " => the game never loaded the proxy; the normal fallbacks (minimize / suspend) apply" : ""));
                    }
                }
            }
            catch (Exception ex) { result = LoadState.Unknown; PadGateLog.Write("check failed: " + ex.Message); }
            _lastState = result;
            return result;
        }

        private static int _monitorGen;

        /// <summary>For the first 3 minutes of a game, looks every 3 s whether it has loaded the proxy and logs what it finds.</summary>
        private static void StartMonitor()
        {
            int gen = Interlocked.Increment(ref _monitorGen);
            lock (LoggedPids) LoggedPids.Clear();
            ClearPsCache();
            _lastSummary = null;
            var t = new Thread(() =>
            {
                try
                {
                    var started = DateTime.UtcNow;
                    while (gen == _monitorGen && _gatePlaced && (DateTime.UtcNow - started).TotalSeconds < 180)
                    {
                        Thread.Sleep(3000);
                        if (gen != _monitorGen || !_gatePlaced) break;
                        if (CheckProxyLoaded(true) == LoadState.Loaded) break;
                    }
                    if (gen == _monitorGen && _gatePlaced && !_proxyLoaded)
                        PadGateLog.Write("monitor ended after 3 minutes without the proxy being loaded");
                }
                catch (Exception ex) { PadGateLog.Write("monitor failed: " + ex.Message); }
            }) { IsBackground = true, Name = "PadGateMonitor" };
            t.Start();
        }

        private static volatile LoadState _lastState = LoadState.Unknown;

        private static int RemoveFrom(string folder)
        {
            int removed = 0;
            foreach (var name in ProxyNames)
            {
                string dst = Path.Combine(folder, name);
                string marker = dst + MarkerExt;
                try
                {
                    if (!File.Exists(marker)) continue;
                    if (File.Exists(dst)) File.Delete(dst);
                    File.Delete(marker);
                    removed++;
                }
                catch (Exception ex) { PadGateLog.Write("    could not remove " + dst + ": " + ex.Message); }
            }
            removed += RemoveSdl3Wrapper(folder);
            return removed;
        }
    }
}
