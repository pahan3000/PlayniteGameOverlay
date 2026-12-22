using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using Playnite.SDK;
using Playnite.SDK.Models;

namespace PlayniteGameOverlay
{
    // Gpu-Default: prefer the discrete (NVIDIA/AMD) GPU for ALL games, not only the ones ticked one by one.
    // It uses the same Windows per-app switch as Settings > System > Display > Graphics (and what the
    // NVIDIA Control Panel shows as "Windows OS now manages selection of the graphics processor").
    // Everything lives in this file; the main files only carry one-line hooks marked "// gpu-default".

    // ---- settings ----------------------------------------------------------------------------
    public partial class OverlaySettings
    {
        private bool _forceDiscreteGpuAll = true;
        private bool _forceDiscreteGpuAllBackup = true;
        private int _gpuApplyMethod = 0;
        private int _gpuApplyMethodBackup = 0;
        private Dictionary<string, string> _gpuOptOutGames = new Dictionary<string, string>();

        /// <summary>Run every game on the discrete GPU (high performance). Default ON.</summary>
        public bool ForceDiscreteGpuAll
        {
            get => _forceDiscreteGpuAll;
            set => SetValue(ref _forceDiscreteGpuAll, value);
        }

        /// <summary>How the GPU choice is applied: 0 = Windows graphics settings and NVIDIA driver profile, 1 = Windows only, 2 = NVIDIA Control Panel (driver profile) only.</summary>
        public int GpuApplyMethod
        {
            get => _gpuApplyMethod;
            set => SetValue(ref _gpuApplyMethod, value < 0 || value > 2 ? 0 : value);
        }

        /// <summary>Games that were switched back to "let Windows decide" while the global switch is on.</summary>
        public Dictionary<string, string> GpuOptOutGames
        {
            get => _gpuOptOutGames ?? (_gpuOptOutGames = new Dictionary<string, string>());
            set => SetValue(ref _gpuOptOutGames, value ?? new Dictionary<string, string>());
        }

        public bool IsGpuOptedOut(Guid gameId)
        {
            return GpuOptOutGames.ContainsKey(gameId.ToString());
        }

        public void SetGpuOptOut(Guid gameId, bool optOut)
        {
            if (gameId == Guid.Empty) return;
            bool has = GpuOptOutGames.ContainsKey(gameId.ToString());
            if (optOut == has) return;
            if (optOut) GpuOptOutGames[gameId.ToString()] = "1";
            else GpuOptOutGames.Remove(gameId.ToString());
            OnPropertyChanged(nameof(GpuOptOutGames));
        }

        private void GpuDefault_Load(OverlaySettings saved)
        {
            if (saved == null) return;
            ForceDiscreteGpuAll = saved.ForceDiscreteGpuAll;
            GpuApplyMethod = saved.GpuApplyMethod;
            if (saved.GpuOptOutGames != null)
                GpuOptOutGames = new Dictionary<string, string>(saved.GpuOptOutGames);
        }

        private void GpuDefault_Backup() { _forceDiscreteGpuAllBackup = ForceDiscreteGpuAll; _gpuApplyMethodBackup = GpuApplyMethod; }

        private void GpuDefault_Restore() { ForceDiscreteGpuAll = _forceDiscreteGpuAllBackup; GpuApplyMethod = _gpuApplyMethodBackup; }
    }

    // ---- applying the preference -------------------------------------------------------------
    /// <summary>Tells whether this PC has BOTH an integrated GPU and an NVIDIA card.
    /// The "run on the discrete GPU" settings only make sense then, so they are hidden and do nothing otherwise.</summary>
    public static class GpuHardware
    {
        private static readonly object Gate = new object();
        private static bool? _both;

        public static bool HasIntegratedAndNvidia
        {
            get { lock (Gate) { if (_both == null) _both = Detect(); return _both.Value; } }
        }

        /// <summary>Start the (slow, first-time) WMI query in the background so the settings page does not wait for it.</summary>
        public static void Warm() { Task.Run(() => { try { var x = HasIntegratedAndNvidia; } catch { } }); }

        private static readonly System.Text.RegularExpressions.Regex AmdIntegrated = new System.Text.RegularExpressions.Regex(
            @"radeon(\(tm\))?\s+graphics|vega\s*\d*\s*graphics|radeon\(tm\)\s*vega|radeon\s+\d{3,4}m\b|radeon\s+hd\s+\d+\s*graphics|radeon\s+r\d\s*graphics",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

        private static readonly System.Text.RegularExpressions.Regex IntelArcCard = new System.Text.RegularExpressions.Regex(
            @"arc.*\b(a[3-7]\d0m?|b5[78]0)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        private static bool Detect()
        {
            try
            {
                bool integrated = false, nvidia = false;
                using (var searcher = new System.Management.ManagementObjectSearcher("SELECT Name, AdapterCompatibility, PNPDeviceID FROM Win32_VideoController"))
                using (var results = searcher.Get())
                {
                    foreach (System.Management.ManagementBaseObject o in results)
                    {
                        string name = (Convert.ToString(o["Name"]) ?? "").Trim();
                        string vendor = (Convert.ToString(o["AdapterCompatibility"]) ?? "").Trim();
                        string pnp = (Convert.ToString(o["PNPDeviceID"]) ?? "").ToUpperInvariant();
                        string all = (name + " " + vendor).ToLowerInvariant();
                        if (name.Length == 0) continue;
                        // virtual / remote / basic adapters are not real GPUs
                        if (all.Contains("basic render") || all.Contains("basic display") || all.Contains("remote") || all.Contains("virtual") ||
                            all.Contains("parsec") || all.Contains("indirect") || all.Contains("displaylink") || all.Contains("meta ") || all.Contains("vmware") || all.Contains("hyper-v"))
                            continue;

                        if (all.Contains("nvidia") || all.Contains("geforce") || all.Contains("quadro") || pnp.Contains("VEN_10DE"))
                            nvidia = true;
                        else if (all.Contains("intel") || pnp.Contains("VEN_8086"))
                        {
                            // "Arc" alone also names Intel's built-in graphics; only these model numbers are cards.
                            if (!IntelArcCard.IsMatch(name)) integrated = true;
                        }
                        else if (all.Contains("amd") || all.Contains("radeon") || all.Contains("ati ") || pnp.Contains("VEN_1002"))
                        {
                            if (AmdIntegrated.IsMatch(name)) integrated = true;
                        }
                    }
                }
                return integrated && nvidia;
            }
            catch
            {
                return false;   // could not tell: only show the settings when both GPUs are confirmed
            }
        }
    }

    public static class GpuDefault
    {
        private static IPlayniteAPI _api;
        private static string _dataDir;
        private static Func<Dictionary<Guid, List<string>>> _readMap;
        private static OverlaySettings _settings;
        private static int _lastMethod;
        private static bool _lastGlobal;
        private static readonly object Gate = new object();
        private static readonly object DoneGate = new object();
        private static readonly HashSet<Guid> Pending = new HashSet<Guid>();
        private static bool _pendingScheduled, _watching;

        private const int MaxDepth = 4;          // Game\Binaries\Win64\Game.exe is 3 folders down
        private const int MaxExesPerGame = 150;

        private static readonly string[] SkipDirs =
        {
            "_commonredist", "redist", "redistributables", "directx", "dotnet", "vcredist", "__installer",
            "crashreporter", "crashpad", "easyanticheat", "battleye", "prereqs", "support"
        };

        private static readonly string[] SkipNames =
        {
            "unins", "uninstall", "setup", "vcredist", "vc_redist", "dxsetup", "dxwebsetup", "crashhandler",
            "crashreport", "crashpad", "unitycrash", "ue4prereq", "ueprereq", "installer", "updater",
            "easyanticheat", "beclient", "launcher_helper", "dotnet", "oalinst", "physx"
        };

        public static void Init(IPlayniteAPI api, string dataDir, Func<Dictionary<Guid, List<string>>> readMap, OverlaySettings settings)
        {
            _api = api;
            _dataDir = dataDir;
            NvDrs.Init(dataDir);
            _readMap = readMap;
            _settings = settings;
            _lastMethod = settings != null ? settings.GpuApplyMethod : 0;
            _lastGlobal = settings != null && settings.ForceDiscreteGpuAll;
            GpuHardware.Warm();
        }

        // ---- which way the preference is applied ----------------------------------------------
        public static bool UseWindows { get { return _settings == null || _settings.GpuApplyMethod != 2; } }
        public static bool UseNvidia { get { return _settings == null || _settings.GpuApplyMethod != 1; } }

        /// <summary>Apply the GPU preference to one exe the way the setting says. True when the Windows value changed.</summary>
        public static bool ApplyExe(string exe, bool always)
        {
            bool changed = false;
            try
            {
                if (string.IsNullOrWhiteSpace(exe)) return false;
                if (UseWindows) changed = WindowHelper.SetHighPerformanceGpu(exe);
                if (UseNvidia) NvDrs.Enqueue(exe, always);
            }
            catch { }
            return changed;
        }

        private static Dictionary<Guid, List<string>> ReadMapSafe()
        {
            try { return _readMap != null ? _readMap() ?? new Dictionary<Guid, List<string>>() : new Dictionary<Guid, List<string>>(); }
            catch { return new Dictionary<Guid, List<string>>(); }
        }

        private static HashSet<string> ExplicitExes()
        {
            return new HashSet<string>(ReadMapSafe().Values.SelectMany(l => l), StringComparer.OrdinalIgnoreCase);
        }

        public static bool AppliesTo(OverlaySettings s, Guid gameId)
        {
            return s != null && s.ForceDiscreteGpuAll && !s.IsGpuOptedOut(gameId) && GpuHardware.HasIntegratedAndNvidia;
        }

        private static string TrackFile()
        {
            try
            {
                if (string.IsNullOrEmpty(_dataDir)) return null;
                return Path.Combine(_dataDir, "gpu_default_exes.txt");
            }
            catch { return null; }
        }

        /// <summary>Remember a program we set because of the global switch, so switching it off can undo it.</summary>
        public static void Track(string exe)
        {
            try
            {
                string p = TrackFile();
                if (p == null || string.IsNullOrWhiteSpace(exe)) return;
                lock (Gate)
                {
                    var set = ReadTracked();
                    if (!set.Add(exe)) return;
                    Directory.CreateDirectory(Path.GetDirectoryName(p));
                    File.WriteAllLines(p, set.ToArray());
                }
            }
            catch { }
        }

        private static HashSet<string> ReadTracked()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                string p = TrackFile();
                if (p != null && File.Exists(p))
                    foreach (var l in File.ReadAllLines(p)) if (!string.IsNullOrWhiteSpace(l)) set.Add(l.Trim());
            }
            catch { }
            return set;
        }

        /// <summary>Undo what the global switch wrote (programs forced one by one stay as they are).</summary>
        public static int ClearTracked()
        {
            int cleared = 0;
            try
            {
                lock (Gate)
                {
                    var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    try { keep = ExplicitExes(); } catch { }
                    foreach (var exe in ReadTracked())
                    {
                        if (keep.Contains(exe)) continue;
                        if (WindowHelper.ClearGpuPreference(exe)) cleared++;
                    }
                    string p = TrackFile();
                    if (p != null && File.Exists(p)) File.Delete(p);
                    cleared += NvDrs.Remove(null, keep);   // NVIDIA driver profile entries written by the global switch
                }
                Breadcrumb.Write("Discrete GPU for all games OFF, cleared " + cleared + " program(s)");
            }
            catch { }
            return cleared;
        }

        private static bool Skip(string fileName)
        {
            string n = Path.GetFileNameWithoutExtension(fileName) ?? "";
            foreach (var bad in SkipNames)
                if (n.IndexOf(bad, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        private static void Scan(string dir, int depth, List<string> found, int maxDepth = MaxDepth)
        {
            if (found.Count >= MaxExesPerGame) return;
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir, "*.exe"))
                {
                    if (found.Count >= MaxExesPerGame) return;
                    if (!Skip(f)) found.Add(f);
                }
                if (depth >= maxDepth) return;
                foreach (var d in Directory.EnumerateDirectories(dir))
                {
                    string name = Path.GetFileName(d) ?? "";
                    if (SkipDirs.Any(s => string.Equals(s, name, StringComparison.OrdinalIgnoreCase))) continue;
                    Scan(d, depth + 1, found, maxDepth);
                }
            }
            catch { }
        }

        /// <summary>
        /// Launchers (Steam, Epic, GOG...) start the real game exe themselves, and Windows reads the GPU choice
        /// when that exe starts. So every game exe inside the install folder gets the preference up front.
        /// Runs in the background; the exe the play action points at is already handled synchronously.
        /// </summary>
        public static int ApplyToInstallDir(Game game, bool track)
        {
            int changed = 0;
            try
            {
                if (game == null || _api == null) return 0;
                // Emulated games: the install folder is the ROM folder, the exe that matters is the emulator's.
                if (!IsEmulated(game)) changed += ApplyToDirectory(ExpandDir(game, game.InstallDirectory), track, MaxDepth);
                changed += ApplyEmulators(game, track);
            }
            catch { }
            return changed;
        }

        private static string ExpandDir(Game game, string dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return null;
            try { dir = _api.ExpandGameVariables(game, dir); } catch { }
            return dir;
        }

        /// <summary>True when every way to play the game goes through an emulator.</summary>
        private static bool IsEmulated(Game game)
        {
            try
            {
                var acts = game?.GameActions;
                if (acts == null || acts.Count == 0) return false;
                return acts.Any(a => a.Type == GameActionType.Emulator) && !acts.Any(a => a.Type == GameActionType.File);
            }
            catch { return false; }
        }

        /// <summary>Install folders of the emulators the game's play actions use.</summary>
        private static List<string> EmulatorDirs(Game game)
        {
            var res = new List<string>();
            try
            {
                if (game?.GameActions == null || _api == null) return res;
                foreach (var a in game.GameActions.Where(x => x.Type == GameActionType.Emulator))
                {
                    var emu = _api.Database.Emulators.Get(a.EmulatorId);
                    string d = emu?.InstallDir;
                    if (string.IsNullOrWhiteSpace(d)) continue;
                    try { d = d.Replace("{PlayniteDir}", _api.Paths.ApplicationPath); } catch { }
                    if (!res.Contains(d, StringComparer.OrdinalIgnoreCase)) res.Add(d);
                }
            }
            catch { }
            return res;
        }

        /// <summary>The emulator's exe gets the preference (emulated games have none of their own). Quick: only the top folder.</summary>
        public static int ApplyEmulators(Game game, bool track)
        {
            int n = 0;
            try { foreach (var d in EmulatorDirs(game)) n += ApplyToDirectory(d, track, 1); } catch { }
            return n;
        }

        private static int ApplyToDirectory(string dir, bool track, int maxDepth)
        {
            int changed = 0;
            try
            {
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return 0;

                // Never walk a whole drive / user profile by accident.
                string root = Path.GetPathRoot(dir) ?? "";
                if (string.Equals(dir.TrimEnd('\\', '/'), root.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)) return 0;

                var found = new List<string>();
                Scan(dir, 0, found, maxDepth);
                if (UseWindows)
                    foreach (var exe in found)
                    {
                        if (WindowHelper.SetHighPerformanceGpu(exe)) changed++;
                        if (track) Track(exe);
                    }
                // NVIDIA driver profile (what the NVIDIA Control Panel uses): one profile per program, so only the likely game exes
                if (UseNvidia)
                    foreach (var exe in DriverPicks(dir, found)) NvDrs.Enqueue(exe, true);
            }
            catch { }
            return changed;
        }

        private static long SizeOf(string f) { try { return new FileInfo(f).Length; } catch { return 0; } }

        /// <summary>Exes next to the install folder's root (Unity, most games) plus the two biggest ones (Unreal's Binaries\Win64 exe).</summary>
        private static List<string> DriverPicks(string dir, List<string> found)
        {
            var picks = new List<string>();
            string d = (dir ?? "").TrimEnd('\\', '/');
            foreach (var f in found)
            {
                if (picks.Count >= 4) break;
                string fd = (Path.GetDirectoryName(f) ?? "").TrimEnd('\\', '/');
                if (string.Equals(fd, d, StringComparison.OrdinalIgnoreCase)) picks.Add(f);
            }
            foreach (var f in found.OrderByDescending(SizeOf).Take(2))
                if (!picks.Contains(f, StringComparer.OrdinalIgnoreCase)) picks.Add(f);
            return picks;
        }

        /// <summary>Opt a game out again: remove the preference from the programs in its install folder.</summary>
        public static int ClearInstallDir(Game game, HashSet<string> keep)
        {
            int cleared = 0;
            try
            {
                if (game == null || _api == null) return 0;
                if (IsEmulated(game)) return 0;   // the emulator is shared with other games, leave it
                string dir = game.InstallDirectory;
                if (string.IsNullOrWhiteSpace(dir)) return 0;
                try { dir = _api.ExpandGameVariables(game, dir); } catch { }
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return 0;
                var found = new List<string>();
                Scan(dir, 0, found);
                foreach (var exe in found)
                {
                    if (keep != null && keep.Contains(exe)) continue;
                    if (WindowHelper.ClearGpuPreference(exe)) cleared++;
                }
                cleared += NvDrs.Remove(found, keep);
            }
            catch { }
            return cleared;
        }

        public static void ApplyToInstallDirAsync(Game game, bool track)
        {
            Task.Run(() =>
            {
                try
                {
                    int n = ApplyToInstallDir(game, track);
                    if (n > 0) Breadcrumb.Write("GPU preference set to High performance for " + n + " program(s) of " + game?.Name);
                }
                catch { }
            });
        }

        // ---- games already handled (so the automatic run at startup doesn't rescan the whole library) ----
        private static string DoneFile()
        {
            try { return string.IsNullOrEmpty(_dataDir) ? null : Path.Combine(_dataDir, "gpu_default_done.txt"); }
            catch { return null; }
        }

        private static HashSet<string> ReadDone()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                string p = DoneFile();
                if (p != null && File.Exists(p)) foreach (var l in File.ReadAllLines(p)) if (l.Length > 0) set.Add(l);
            }
            catch { }
            return set;
        }

        private static void WriteDone(HashSet<string> set)
        {
            try
            {
                string p = DoneFile();
                if (p == null) return;
                Directory.CreateDirectory(Path.GetDirectoryName(p));
                File.WriteAllLines(p, set.ToArray());
            }
            catch { }
        }

        private static string DoneKey(Game g) { return g.Id + "|" + g.InstallDirectory + "|" + (_settings != null ? _settings.GpuApplyMethod : 0); }

        /// <summary>
        /// Every installed game that is not opted out (plus the ones ticked one by one).
        /// force = false: skip games that were already handled (automatic runs); true: rescan everything (button, settings change).
        /// Returns how many programs were changed.
        /// </summary>
        public static Task<int> ApplyToAllInstalledAsync(OverlaySettings s, bool force = true)
        {
            return Task.Run(() =>
            {
                int total = 0;
                try
                {
                    if (_api == null) return 0;
                    var map = ReadMapSafe();
                    var games = _api.Database.Games.Where(g => g.IsInstalled).ToList();
                    lock (DoneGate)
                    {
                        var done = force ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : ReadDone();
                        var newDone = new HashSet<string>(done, StringComparer.OrdinalIgnoreCase);
                        foreach (var g in games)
                        {
                            bool explicitGame = map.ContainsKey(g.Id);
                            if (!explicitGame && !AppliesTo(s, g.Id)) continue;
                            string key = DoneKey(g);
                            if (!force && done.Contains(key)) continue;
                            total += ApplyToInstallDir(g, !explicitGame);
                            newDone.Add(key);
                        }
                        total += NvDrs.FlushNow();
                        WriteDone(newDone);
                    }
                    if (total > 0) Breadcrumb.Write("Discrete GPU applied to installed games: " + total + " program(s) changed");
                }
                catch { }
                return total;
            });
        }

        // ---- automatic apply -----------------------------------------------------------------
        /// <summary>Call once at startup: applies to games not handled yet (in the background) and watches the library for new installs.</summary>
        public static void StartAuto()
        {
            try
            {
                if (!GpuHardware.HasIntegratedAndNvidia) return;   // not iGPU + NVIDIA: nothing to choose, nothing is written
                Task.Delay(15000).ContinueWith(t =>
                {
                    try { if (_settings != null) ApplyToAllInstalledAsync(_settings, false).Wait(); } catch { }
                });
                if (_watching || _api == null) return;
                _watching = true;
                _api.Database.Games.ItemUpdated += (o, e) =>
                {
                    try
                    {
                        foreach (var u in e.UpdatedItems)
                        {
                            var n = u.NewData; var old = u.OldData;
                            if (n == null || !n.IsInstalled || string.IsNullOrWhiteSpace(n.InstallDirectory)) continue;
                            if (old == null || !old.IsInstalled || !string.Equals(old.InstallDirectory, n.InstallDirectory, StringComparison.OrdinalIgnoreCase))
                                QueueGame(n.Id);
                        }
                    }
                    catch { }
                };
                _api.Database.Games.ItemCollectionChanged += (o, e) =>
                {
                    try { foreach (var g in e.AddedItems) if (g != null && g.IsInstalled) QueueGame(g.Id); }
                    catch { }
                };
            }
            catch { }
        }

        private static void QueueGame(Guid id)
        {
            lock (Gate)
            {
                Pending.Add(id);
                if (_pendingScheduled) return;
                _pendingScheduled = true;
            }
            // give the installer a moment to finish writing the game's files
            Task.Delay(8000).ContinueWith(t =>
            {
                List<Guid> ids;
                lock (Gate) { ids = Pending.ToList(); Pending.Clear(); _pendingScheduled = false; }
                try
                {
                    var map = ReadMapSafe();
                    foreach (var gid in ids)
                    {
                        var g = _api.Database.Games.Get(gid);
                        if (g == null || !g.IsInstalled) continue;
                        bool explicitGame = map.ContainsKey(gid);
                        if (!explicitGame && !AppliesTo(_settings, gid)) continue;
                        int n = ApplyToInstallDir(g, !explicitGame);
                        lock (DoneGate) { var done = ReadDone(); done.Add(DoneKey(g)); WriteDone(done); }
                        if (n > 0) Breadcrumb.Write("GPU preference set to High performance for new game " + g.Name);
                    }
                    NvDrs.FlushNow();
                }
                catch { }
            });
        }

        private static string NormPath(string p)
        {
            return (p ?? "").Replace('/', '\\').TrimEnd('\\').ToLowerInvariant();
        }

        /// <summary>
        /// Goes by the Windows list itself: removes every "High performance" entry whose program lies inside one of the given
        /// folders (or is one of the given exes). Entries set to anything else, and programs elsewhere, stay.
        /// </summary>
        private static int ClearRegistryEntries(List<string> dirs, HashSet<string> exacts)
        {
            int n = 0;
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences", true))
                {
                    if (key == null) return 0;
                    foreach (var name in key.GetValueNames())
                    {
                        if (string.IsNullOrEmpty(name) || name.StartsWith("DirectXUserGlobalSettings", StringComparison.OrdinalIgnoreCase)) continue;
                        string val = key.GetValue(name) as string ?? "";
                        if (val.IndexOf("GpuPreference=2", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        string nn = NormPath(name);
                        bool hit = exacts.Contains(nn) || dirs.Any(d => nn.StartsWith(d + "\\", StringComparison.OrdinalIgnoreCase));
                        if (!hit) continue;
                        try { key.DeleteValue(name, false); n++; } catch { }
                    }
                }
            }
            catch { }
            return n;
        }

        private static void AddDir(List<string> dirs, string dir)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(dir)) return;
                string nd = NormPath(dir);
                string root = NormPath(Path.GetPathRoot(dir) ?? "");
                if (nd.Length == 0 || nd == root) return;                     // never a whole drive
                if (!dirs.Contains(nd, StringComparer.OrdinalIgnoreCase)) dirs.Add(nd);
            }
            catch { }
        }

        private static int ClearDirectoryWindows(string dir, int maxDepth)
        {
            int n = 0;
            try
            {
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return 0;
                string root = Path.GetPathRoot(dir) ?? "";
                if (string.Equals(dir.TrimEnd('\\', '/'), root.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)) return 0;
                var found = new List<string>();
                Scan(dir, 0, found, maxDepth);
                foreach (var exe in found) if (WindowHelper.ClearGpuPreference(exe)) n++;
            }
            catch { }
            return n;
        }

        /// <summary>
        /// Removes the Windows Graphics settings entries for the programs of your games (install folders, emulators, the
        /// ones ticked one by one and everything the extension tracked). The NVIDIA driver profiles are not touched.
        /// Entries for programs outside your games (Visual Studio, VLC...) are left alone.
        /// </summary>
        public static Task<int> ClearWindowsEntriesAsync()
        {
            return Task.Run(() =>
            {
                int n = 0;
                try
                {
                    lock (Gate)
                    {
                        foreach (var exe in ReadTracked()) if (WindowHelper.ClearGpuPreference(exe)) n++;
                        string p = TrackFile();
                        if (p != null && File.Exists(p)) File.Delete(p);
                    }
                    var explicitExes = ExplicitExes();
                    foreach (var exe in explicitExes) if (WindowHelper.ClearGpuPreference(exe)) n++;
                    var dirs = new List<string>();
                    if (_api != null)
                    {
                        foreach (var g in _api.Database.Games.ToList())
                        {
                            if (!IsEmulated(g))
                            {
                                string d = ExpandDir(g, g.InstallDirectory);
                                if (g.IsInstalled) n += ClearDirectoryWindows(d, MaxDepth);
                                AddDir(dirs, d);
                            }
                            foreach (var ed in EmulatorDirs(g))
                            {
                                if (g.IsInstalled) n += ClearDirectoryWindows(ed, 1);
                                AddDir(dirs, ed);
                            }
                        }
                    }
                    // whatever the scan above missed (deeper folders, helper-named exes, moved games): go by the registry list itself
                    n += ClearRegistryEntries(dirs, new HashSet<string>(explicitExes.Select(NormPath), StringComparer.OrdinalIgnoreCase));
                    Breadcrumb.Write("Windows GPU entries removed for games: " + n);
                }
                catch { }
                return n;
            });
        }

        private static void ClearTrackedWindows()
        {
            try
            {
                lock (Gate)
                {
                    foreach (var exe in ReadTracked()) WindowHelper.ClearGpuPreference(exe);
                    string p = TrackFile();
                    if (p != null && File.Exists(p)) File.Delete(p);
                }
            }
            catch { }
        }

        /// <summary>Called after the settings were saved: when the switch or the method changed, undo the old way and apply the new one.</summary>
        public static void OnSettingsSaved(OverlaySettings s)
        {
            try
            {
                if (s == null) return;
                _settings = s;
                int m = s.GpuApplyMethod;
                bool g = s.ForceDiscreteGpuAll;
                if (m == _lastMethod && g == _lastGlobal) return;
                bool prevGlobal = _lastGlobal;
                _lastMethod = m; _lastGlobal = g;
                Task.Run(() =>
                {
                    try
                    {
                        var explicitExes = ExplicitExes();
                        if (!UseWindows)
                        {
                            ClearTrackedWindows();
                            foreach (var e in explicitExes) WindowHelper.ClearGpuPreference(e);
                        }
                        if (!UseNvidia) NvDrs.Remove(null, null);
                        if (prevGlobal && !g) ClearTracked();
                        foreach (var e in explicitExes) ApplyExe(e, true);
                        ApplyToAllInstalledAsync(s, true).Wait();
                        Breadcrumb.Write("GPU preference method/switch changed, re-applied");
                    }
                    catch { }
                });
            }
            catch { }
        }
    }

    // ---- "Advanced" section of the settings page (the view is a partial class) ----------------
    public partial class OverlaySettingsView
    {
        private async void GpuDefaultClear_Click(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            try
            {
                if (btn != null) btn.IsEnabled = false;
                if (GpuDefaultStatus != null) GpuDefaultStatus.Text = "Working...";
                int n = await GpuDefault.ClearWindowsEntriesAsync();
                if (GpuDefaultStatus != null)
                    GpuDefaultStatus.Text = "Removed " + n + " Windows entr" + (n == 1 ? "y" : "ies") + "."
                        + (GpuDefault.UseWindows ? " The current setting writes them again when a game starts; choose \"NVIDIA Control Panel only\" to keep them away." : "");
            }
            catch { if (GpuDefaultStatus != null) GpuDefaultStatus.Text = "Something went wrong. See the activity log."; }
            finally { if (btn != null) btn.IsEnabled = true; }
        }

        private async void GpuDefaultApply_Click(object sender, RoutedEventArgs e)
        {
            var s = DataContext as OverlaySettings;
            var btn = sender as Button;
            if (s == null) return;
            try
            {
                if (btn != null) btn.IsEnabled = false;
                if (GpuDefaultStatus != null) GpuDefaultStatus.Text = "Working...";
                int n = await GpuDefault.ApplyToAllInstalledAsync(s, true);
                if (GpuDefaultStatus != null)
                {
                    string problem = NvDrs.LastProblem;
                    GpuDefaultStatus.Text = (n > 0 ? "Done. " + n + " program(s) set to High performance." : "Done. Everything was already set.")
                        + (string.IsNullOrEmpty(problem) ? "" : " " + problem);
                }
            }
            catch { if (GpuDefaultStatus != null) GpuDefaultStatus.Text = "Something went wrong. See the activity log."; }
            finally { if (btn != null) btn.IsEnabled = true; }
        }
    }
}
