// Keeps the FLiNG trainer out of the way: muted, minimised, and never left in front.
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace PlayniteGameOverlay
{
    public static class TrainerQuiet
    {
        private static int _running;

        /// <summary>Watches until the trainer is gone. Safe to call again while it already runs.</summary>
        public static void Watch(Action<int> mute, Action<IntPtr> bringToFront, Action<string> log)
        {
            if (Interlocked.Exchange(ref _running, 1) == 1) return;
            var previous = GetForegroundWindow();
            Task.Run(() =>
            {
                try
                {
                    var started = DateTime.UtcNow;
                    DateTime? seen = null;
                    bool told = false;
                    int tries = 0;
                    while (true)
                    {
                        var trainers = Process.GetProcesses();
                        bool found = false;
                        // the first 20 s after it appears are when it opens its window and grabs focus
                        bool opening = seen == null || (DateTime.UtcNow - seen.Value).TotalSeconds < 20;
                        foreach (var p in trainers)
                        {
                            using (p)
                            {
                                if (!IsTrainer(p)) continue;
                                found = true;
                                try { mute(p.Id); } catch { }
                                if (!opening) continue;
                                IntPtr window;
                                try { window = p.MainWindowHandle; } catch { continue; }
                                if (window == IntPtr.Zero || IsIconic(window)) continue;
                                ShowWindowAsync(window, 7); // minimise without activating
                                if (++tries == 15 && !told)
                                {
                                    told = true;
                                    log("Windows does not let Playnite minimise the trainer (it runs as administrator). Running Playnite as administrator fixes that");
                                }
                            }
                        }
                        if (found && seen == null) seen = DateTime.UtcNow;
                        // gone again, or it never came (the administrator prompt was refused)
                        if (!found && (seen != null || (DateTime.UtcNow - started).TotalSeconds > 60)) break;

                        if (opening)
                        {
                            var front = GetForegroundWindow();
                            if (front != IntPtr.Zero)
                            {
                                if (!IsTrainerWindow(front)) previous = front;
                                else if (previous != IntPtr.Zero && IsWindowVisible(previous)) bringToFront(previous);
                            }
                        }
                        // fast while it opens, so that its first sound is caught
                        Thread.Sleep(opening ? 200 : 2000);
                    }
                }
                catch (Exception ex) { try { log("Could not keep the trainer quiet: " + ex.Message); } catch { } }
                finally { Interlocked.Exchange(ref _running, 0); }
            });
        }

        private static bool IsTrainer(Process p)
        {
            try { return p.ProcessName.IndexOf("trainer", StringComparison.OrdinalIgnoreCase) >= 0; }
            catch { return false; }
        }

        private static bool IsTrainerWindow(IntPtr window)
        {
            uint pid;
            GetWindowThreadProcessId(window, out pid);
            try { using (var p = Process.GetProcessById((int)pid)) return IsTrainer(p); }
            catch { return false; }
        }

        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
        [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr window, int command);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    }
}
