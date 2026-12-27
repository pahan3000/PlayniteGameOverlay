using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Playnite.SDK.Models;

namespace PlayniteGameOverlay
{
    // Optional VRAM guard and VRAM log (Settings > Advanced), for any GPU vendor.
    // Guard: asks Windows to reserve the game's VRAM from outside; nothing is injected. Log: numbers once a second.
    // Main files only carry hooks marked "// vram-log".
    public static class VramLog
    {
        public static string LogFolder;

        private static CancellationTokenSource _session;
        private static Guid _gameId;

        [StructLayout(LayoutKind.Sequential)]
        private struct AdapterInfo { public uint hAdapter; public uint LuidLow; public int LuidHigh; public uint Sources; public int Precise; }
        [StructLayout(LayoutKind.Sequential)]
        private struct EnumAdapters { public uint Count; public IntPtr List; }
        [StructLayout(LayoutKind.Sequential)]
        private struct QueryInfo
        {
            public IntPtr hProcess; public uint hAdapter; public uint Group;
            public ulong Budget; public ulong Usage; public ulong Reservation; public ulong Available;
            public uint PhysicalIndex;
        }

        [DllImport("gdi32.dll")] private static extern int D3DKMTEnumAdapters2(ref EnumAdapters e);
        [DllImport("gdi32.dll")] private static extern int D3DKMTQueryVideoMemoryInfo(ref QueryInfo q);
        [DllImport("gdi32.dll")] private static extern int D3DKMTCloseAdapter(ref uint hAdapter);
        [StructLayout(LayoutKind.Sequential)]
        private struct Reserve { public IntPtr hProcess; public uint hAdapter; public uint Group; public ulong Reservation; public uint PhysicalIndex; }

        [DllImport("gdi32.dll")] private static extern int D3DKMTChangeVideoMemoryReservation(ref Reserve r);
        [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);

        public static void Start(OverlaySettings s, Game game, int pid, Func<Game, int?, Process> finder)
        {
            if (s == null || game == null) return;
            bool guard = s.VramGuardFor(game.Id), log = s.VramLogFor(game.Id) && LogFolder != null;
            if (!guard && !log) return;
            Stop(null);
            var session = new CancellationTokenSource();
            _session = session;
            _gameId = game.Id;
            int mb;
            string label = "off";
            if (s.VramBudgetEnabled && s.VramBudgetGames.TryGetValue(game.Id.ToString(), out mb))
                label = "limit" + (mb > 0 ? mb : s.VramBudgetMb);
            if (guard) label += "-guard";
            var token = session.Token;
            Task.Factory.StartNew(() => Run(game, pid, finder, label, guard, log, token), token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        public static void OpenFolder()
        {
            try
            {
                if (LogFolder == null) return;
                Directory.CreateDirectory(LogFolder);
                Process.Start("explorer.exe", "\"" + LogFolder + "\"");
            }
            catch { }
        }

        /// <summary>Stops the log of this game; null stops whatever is running.</summary>
        public static void Stop(Guid? gameId)
        {
            if (gameId != null && gameId != _gameId) return;
            try { _session?.Cancel(); } catch { }
            _session = null;
        }

        // Every adapter, whatever the vendor; the game's own usage tells which one it runs on.
        private static List<uint> OpenAdapters()
        {
            var found = new List<uint>();
            var list = new EnumAdapters();
            if (D3DKMTEnumAdapters2(ref list) != 0 || list.Count == 0) return found;
            int size = Marshal.SizeOf(typeof(AdapterInfo));
            list.List = Marshal.AllocHGlobal(size * (int)list.Count);
            try
            {
                if (D3DKMTEnumAdapters2(ref list) != 0) return found;
                for (int i = 0; i < list.Count; i++)
                    found.Add(((AdapterInfo)Marshal.PtrToStructure(IntPtr.Add(list.List, i * size), typeof(AdapterInfo))).hAdapter);
                return found;
            }
            finally { Marshal.FreeHGlobal(list.List); }
        }

        private static int SetReserve(IntPtr process, uint adapter, ulong bytes)
        {
            var r = new Reserve { hProcess = process, hAdapter = adapter, Reservation = bytes };
            return D3DKMTChangeVideoMemoryReservation(ref r);
        }

        private static bool Query(IntPtr process, uint adapter, uint group, out QueryInfo q)
        {
            q = new QueryInfo { hProcess = process, hAdapter = adapter, Group = group };
            return D3DKMTQueryVideoMemoryInfo(ref q) == 0;
        }

        // The started process is often a launcher, so take the candidate that holds the most VRAM.
        private static Process PickProcess(Game game, int pid, Func<Game, int?, Process> finder, List<uint> adapters, out uint adapter)
        {
            var candidates = new List<Process>();
            try { var p = finder(game, pid > 0 ? (int?)pid : null); if (p != null) candidates.Add(p); } catch { }
            // by exe name: a 32-bit Playnite cannot read the path of a 64-bit process
            var root = game.InstallDirectory;
            if (!string.IsNullOrEmpty(root) && Directory.Exists(root) && (game.Roms == null || game.Roms.Count == 0))
            {
                try
                {
                    foreach (var name in Directory.EnumerateFiles(root, "*.exe", SearchOption.AllDirectories).Select(Path.GetFileNameWithoutExtension).Distinct(StringComparer.OrdinalIgnoreCase))
                        candidates.AddRange(Process.GetProcessesByName(name));
                }
                catch { } // the finder above still applies
            }

            Process best = null;
            ulong most = 0;
            adapter = 0;
            foreach (var p in candidates)
            {
                var h = OpenProcess(0x400, false, p.Id); // QUERY_INFORMATION
                if (h == IntPtr.Zero) continue;
                QueryInfo q;
                foreach (var a in adapters)
                    if (Query(h, a, 0, out q) && q.Usage > most) { most = q.Usage; best = p; adapter = a; }
                CloseHandle(h);
            }
            return best;
        }

        private static void Run(Game game, int pid, Func<Game, int?, Process> finder, string label, bool guard, bool log, CancellationToken token)
        {
            var adapters = new List<uint>();
            uint adapter = 0;
            IntPtr process = IntPtr.Zero;
            StreamWriter csv = null;
            int rows = 0, current = 0;
            bool reserving = false, reserved = false;
            double spillSum = 0, spillMax = 0;

            // hands the reservation back before moving to another process or stopping
            Action release = () =>
            {
                if (process == IntPtr.Zero) return;
                if (reserved) SetReserve(process, adapter, 0);
                reserved = false;
                CloseHandle(process);
                process = IntPtr.Zero;
            };
            try
            {
                var root = game.InstallDirectory;
                if (!string.IsNullOrEmpty(root) && (Directory.Exists(Path.Combine(root, "EasyAntiCheat")) || Directory.Exists(Path.Combine(root, "BattlEye"))))
                {
                    Breadcrumb.Write("VRAM guard/log skipped (anti-cheat): " + game.Name);
                    return;
                }
                adapters = OpenAdapters();
                if (adapters.Count == 0) { Breadcrumb.Write("VRAM guard/log: no display adapter found"); return; }

                var clock = Stopwatch.StartNew();
                long nextPick = 0;
                while (!token.IsCancellationRequested)
                {
                    // look again every 15 s: a splash or launcher can be replaced by the real game
                    if (clock.ElapsedMilliseconds >= nextPick)
                    {
                        uint found;
                        var p = PickProcess(game, pid, finder, adapters, out found);
                        nextPick = clock.ElapsedMilliseconds + (p == null ? 5000 : 15000);
                        if (p != null && (p.Id != current || found != adapter))
                        {
                            release();
                            current = p.Id;
                            adapter = found;
                            // QUERY_INFORMATION, plus SET_INFORMATION for the guard
                            process = guard ? OpenProcess(0x600, false, current) : IntPtr.Zero;
                            reserving = process != IntPtr.Zero;
                            if (process == IntPtr.Zero)
                            {
                                if (guard) Breadcrumb.Write("VRAM guard: access refused for " + game.Name);
                                process = OpenProcess(0x400, false, current);
                            }
                        }
                    }

                    QueryInfo local, shared;
                    if (process != IntPtr.Zero && Query(process, adapter, 0, out local) && local.Usage > 0)
                    {
                        if (reserving && local.Available > 0 && local.Reservation < (ulong)(local.Available * 0.95))
                        {
                            int status = SetReserve(process, adapter, local.Available);
                            if (status == 0)
                            {
                                if (!reserved) Breadcrumb.Write("VRAM guard ON for " + game.Name + ": reserved " + (local.Available >> 20) + " MB");
                                reserved = true;
                                Query(process, adapter, 0, out local);
                            }
                            else
                            {
                                reserving = false;
                                Breadcrumb.Write("VRAM guard: reservation refused (0x" + status.ToString("X8") + ") for " + game.Name);
                            }
                        }

                        if (log && Query(process, adapter, 1, out shared))
                        {
                            if (csv == null)
                            {
                                Directory.CreateDirectory(LogFolder);
                                var safe = string.Join("_", (game.Name ?? "game").Split(Path.GetInvalidFileNameChars()));
                                csv = new StreamWriter(Path.Combine(LogFolder, string.Format("{0}-{1}-{2:yyyyMMdd-HHmmss}.csv", safe, label, DateTime.Now))) { AutoFlush = true };
                                csv.WriteLine("second,pid,budget_mb,vram_mb,spill_mb,reserved_mb");
                            }
                            double spill = shared.Usage / 1048576.0;
                            rows++; spillSum += spill; spillMax = Math.Max(spillMax, spill);
                            csv.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0},{1},{2:F0},{3:F0},{4:F0},{5:F0}",
                                (int)clock.Elapsed.TotalSeconds, current, local.Budget / 1048576.0, local.Usage / 1048576.0, spill, local.Reservation / 1048576.0));
                        }
                    }
                    token.WaitHandle.WaitOne(1000);
                }
            }
            catch (Exception ex) { try { Breadcrumb.Write("VRAM guard/log failed: " + ex.Message); } catch { } }
            finally
            {
                csv?.Dispose();
                release();
                foreach (var a in adapters) { uint h = a; D3DKMTCloseAdapter(ref h); }
                if (rows > 0)
                    try { Breadcrumb.Write(string.Format(CultureInfo.InvariantCulture, "VRAM log {0} ({1}): {2} samples, average spill {3:F0} MB, worst {4:F0} MB", game.Name, label, rows, spillSum / rows, spillMax)); } catch { }
            }
        }
    }
}
