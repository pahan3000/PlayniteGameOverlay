using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Playnite.SDK.Models;

namespace PlayniteGameOverlay
{
    // Cpu-Affinity: limit a running game to the CPU cores picked in Settings > Advanced.
    // Everything lives in this file; the main files only carry one-line hooks marked "// cpu-affinity".

    // ---- settings ----------------------------------------------------------------------------
    public partial class OverlaySettings
    {
        private bool _cpuAffinityEnabled;
        private ulong _cpuAffinityMask;
        private bool _cpuAffinityEnabledBackup;
        private ulong _cpuAffinityMaskBackup;

        /// <summary>Restrict games to the selected CPU cores. Default OFF.</summary>
        public bool CpuAffinityEnabled
        {
            get => _cpuAffinityEnabled;
            set { SetValue(ref _cpuAffinityEnabled, value); try { LiveGameTuning.Reapply?.Invoke(); } catch { } }
        }

        /// <summary>Bit n = logical CPU n is allowed. 0 = all cores.</summary>
        public ulong CpuAffinityMask
        {
            get => _cpuAffinityMask;
            set => SetValue(ref _cpuAffinityMask, value);
        }

        private Dictionary<string, string> _cpuAffinityGames = new Dictionary<string, string>();

        /// <summary>
        /// Per-game override keyed by game id. Missing/empty = use the global setting,
        /// "all" = don't limit this game, otherwise the allowed-cores mask (decimal).
        /// </summary>
        public Dictionary<string, string> CpuAffinityGames
        {
            get => _cpuAffinityGames ?? (_cpuAffinityGames = new Dictionary<string, string>());
            set => SetValue(ref _cpuAffinityGames, value ?? new Dictionary<string, string>());
        }

        public string GetGameCpuAffinity(Guid gameId)
        {
            string v;
            return CpuAffinityGames.TryGetValue(gameId.ToString(), out v) ? (v ?? "") : "";
        }

        public void SetGameCpuAffinity(Guid gameId, string value)
        {
            if (gameId == Guid.Empty) return;
            value = (value ?? "").Trim();
            if (value.Length == 0) CpuAffinityGames.Remove(gameId.ToString());
            else CpuAffinityGames[gameId.ToString()] = value;
            OnPropertyChanged(nameof(CpuAffinityGames));
        }

        private void CpuAffinity_Load(OverlaySettings saved)
        {
            if (saved == null) return;
            CpuAffinityEnabled = saved.CpuAffinityEnabled;
            CpuAffinityMask = saved.CpuAffinityMask;
            if (saved.CpuAffinityGames != null)
                CpuAffinityGames = new Dictionary<string, string>(saved.CpuAffinityGames);
        }

        private void CpuAffinity_Backup()
        {
            _cpuAffinityEnabledBackup = CpuAffinityEnabled;
            _cpuAffinityMaskBackup = CpuAffinityMask;
        }

        private void CpuAffinity_Restore()
        {
            CpuAffinityEnabled = _cpuAffinityEnabledBackup;
            CpuAffinityMask = _cpuAffinityMaskBackup;
        }
    }

    /// <summary>Set by the plugin: re-applies power plan + CPU affinity to the game that is running right now.</summary>
    public static class LiveGameTuning
    {
        public static Action Reapply;
    }

    // ---- applying the mask -------------------------------------------------------------------
    public static class CpuAffinity
    {
        private static int _generation;
        private static readonly HashSet<int> LimitedPids = new HashSet<int>();   // processes we restricted (so we can lift it again)
        private static readonly int[] LivePassDelaysSeconds = { 0, 2, 6 };
        private static readonly int[] PassDelaysSeconds = { 1, 4, 10, 25, 60 };

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetLogicalProcessorInformation(IntPtr buffer, ref uint returnLength);

        /// <summary>Number of logical CPUs we can address (first processor group, max 64).</summary>
        public static int LogicalCount
        {
            get { return Math.Max(1, Math.Min(64, Environment.ProcessorCount)); }
        }

        public static ulong AllMask
        {
            get { return LogicalCount >= 64 ? ulong.MaxValue : ((1UL << LogicalCount) - 1UL); }
        }

        /// <summary>One logical CPU per physical core (drops the hyper-threading siblings).</summary>
        public static ulong PhysicalMask()
        {
            IntPtr buf = IntPtr.Zero;
            try
            {
                uint len = 0;
                GetLogicalProcessorInformation(IntPtr.Zero, ref len);
                if (len == 0) return AllMask;
                buf = Marshal.AllocHGlobal((int)len);
                if (!GetLogicalProcessorInformation(buf, ref len)) return AllMask;

                int entry = IntPtr.Size == 8 ? 32 : 24;   // SYSTEM_LOGICAL_PROCESSOR_INFORMATION
                ulong result = 0;
                for (int off = 0; off + entry <= len; off += entry)
                {
                    long mask = IntPtr.Size == 8 ? Marshal.ReadInt64(buf, off) : Marshal.ReadInt32(buf, off);
                    int relationship = Marshal.ReadInt32(buf, off + IntPtr.Size);
                    if (relationship != 0 || mask == 0) continue;   // 0 = RelationProcessorCore
                    ulong m = unchecked((ulong)mask);
                    result |= m & (~m + 1UL);                        // lowest set bit of this core
                }
                result &= AllMask;
                return result == 0 ? AllMask : result;
            }
            catch { return AllMask; }
            finally { if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf); }
        }

        /// <summary>Mask to apply, or 0 when the game should not be touched.</summary>
        public static ulong EffectiveMask(OverlaySettings s, Guid gameId)
        {
            if (s == null) return 0;
            string per = s.GetGameCpuAffinity(gameId);
            if (string.Equals(per, "all", StringComparison.OrdinalIgnoreCase)) return 0;
            ulong valid;
            if (per.Length > 0 && ulong.TryParse(per, out valid))
            {
                valid &= AllMask;
                return (valid == 0 || valid == AllMask) ? 0 : valid;
            }
            if (!s.CpuAffinityEnabled) return 0;
            valid = s.CpuAffinityMask & AllMask;
            return (valid == 0 || valid == AllMask) ? 0 : valid;
        }

        private static string Describe(ulong mask)
        {
            if (mask == 0) return "no limit";
            int n = 0;
            for (int i = 0; i < 64; i++) if ((mask & (1UL << i)) != 0) n++;
            return n + " of " + LogicalCount + " cores";
        }

        // ---- per-game settings window section ----
        public static void AddPerGameSection(Panel panel, List<Game> games, OverlaySettings settings, Window window,
            Func<string, string, FrameworkElement, Expander> makeSection,
            Func<FrameworkElement, Border> makeRow,
            Func<string, TextBlock> textBlock,
            Action save)
        {
            try
            {
                if (panel == null || games == null || games.Count == 0 || settings == null) return;
                if (LogicalCount < 2) return;   // nothing to choose on a single-core machine
                window.Resources["CpuIconGeometry"] = Geometry.Parse("M7,7 H17 V17 H7 Z M9,2 V5 M15,2 V5 M9,19 V22 M15,19 V22 M2,9 H5 M2,15 H5 M19,9 H22 M19,15 H22");

                // What the toggles show: the game's own choice, else the global limit, else every core on.
                Func<ulong> globalShown = () =>
                {
                    ulong g0 = EffectiveMask(settings, Guid.Empty);
                    return g0 == 0 ? AllMask : g0;
                };
                Func<Game, ulong> shownMask = g =>
                {
                    string per = settings.GetGameCpuAffinity(g.Id);
                    ulong m;
                    if (string.Equals(per, "all", StringComparison.OrdinalIgnoreCase)) return AllMask;
                    if (per.Length > 0 && ulong.TryParse(per, out m) && (m & AllMask) != 0) return m & AllMask;
                    return globalShown();
                };
                ulong start = shownMask(games[0]);

                bool loading = true;
                var boxes = new List<CheckBox>();
                var grid = new System.Windows.Controls.Primitives.UniformGrid { Columns = 4, Margin = new Thickness(0, 10, 0, 0) };
                for (int i = 0; i < LogicalCount; i++)
                {
                    var box = new CheckBox
                    {
                        Content = i.ToString(),
                        ToolTip = "CPU " + i,
                        Tag = i,
                        IsChecked = (start & (1UL << i)) != 0,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Margin = new Thickness(0, 3, 6, 3)
                    };
                    boxes.Add(box);
                    grid.Children.Add(box);
                }

                Func<ulong> readMask = () =>
                {
                    ulong m = 0;
                    foreach (var b in boxes) if (b.IsChecked == true) m |= 1UL << (int)b.Tag;
                    return m;
                };
                Action<ulong> setBoxes = m =>
                {
                    loading = true;
                    try { foreach (var b in boxes) b.IsChecked = (m & (1UL << (int)b.Tag)) != 0; }
                    finally { loading = false; }
                };
                Action<string> store = v =>
                {
                    foreach (var g in games) settings.SetGameCpuAffinity(g.Id, v);
                    try { save?.Invoke(); } catch { }
                    try { LiveGameTuning.Reapply?.Invoke(); } catch { }   // apply now if the game is running
                };
                Action<ulong> storeMask = m => store(m == AllMask ? "all" : m.ToString());

                foreach (var b in boxes)
                {
                    var box = b;
                    box.Click += (s, e) =>
                    {
                        if (loading) return;
                        ulong m = readMask();
                        if (m == 0) { box.IsChecked = true; m = readMask(); }   // at least one core stays on
                        storeMask(m);
                    };
                }

                Func<string, Button> mkButton = text => new Button
                {
                    Content = text,
                    Padding = new Thickness(10, 4, 10, 4),
                    Margin = new Thickness(0, 0, 8, 4)
                };
                var allBtn = mkButton("All cores");
                allBtn.Click += (s, e) => { setBoxes(AllMask); storeMask(AllMask); };
                var btnRow = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
                btnRow.Children.Add(allBtn);
                if (PhysicalMask() != AllMask)
                {
                    var physBtn = mkButton("Physical cores only");
                    physBtn.Click += (s, e) => { ulong m = PhysicalMask(); setBoxes(m); storeMask(m); };
                    btnRow.Children.Add(physBtn);
                }
                var globalBtn = mkButton("Use global setting");
                globalBtn.Click += (s, e) => { setBoxes(globalShown()); store(""); };
                btnRow.Children.Add(globalBtn);
                loading = false;

                var stack = new StackPanel();
                stack.Children.Add(textBlock(games.Count == 1 ? "CPU cores for this game" : "CPU cores for the selected games"));
                var note = textBlock("On = the game may use that core. Applied a few seconds after it starts, or right away if it is running.");
                note.FontSize = 12;
                note.TextWrapping = TextWrapping.Wrap;
                note.Margin = new Thickness(0, 3, 0, 0);
                note.SetResourceReference(TextBlock.ForegroundProperty, "ReShadeTextMuted");
                stack.Children.Add(note);
                stack.Children.Add(grid);
                stack.Children.Add(btnRow);

                panel.Children.Add(makeSection("CPU affinity", "CpuIconGeometry", makeRow(stack)));
            }
            catch (Exception ex) { try { Breadcrumb.Write("CPU affinity section failed: " + ex.Message); } catch { } }
        }

        /// <summary>
        /// Called when a game started. Launchers hand over to the real game process a little later,
        /// so the game process is looked up again a few times.
        /// </summary>
        public static void ApplyToRunningGame(OverlaySettings s, Game game, int startedPid, Func<Game, int?, Process> finder)
        {
            try
            {
                ulong want = EffectiveMask(s, game?.Id ?? Guid.Empty);
                if (want == 0 || game == null || finder == null) return;
                int gen = Interlocked.Increment(ref _generation);
                var done = new HashSet<int>();

                Task.Run(async () =>
                {
                    int waited = 0;
                    foreach (int at in PassDelaysSeconds)
                    {
                        await Task.Delay((at - waited) * 1000).ConfigureAwait(false);
                        waited = at;
                        if (gen != Volatile.Read(ref _generation)) return;
                        try
                        {
                            if (!game.IsRunning) return;
                            Process p = finder(game, startedPid > 0 ? (int?)startedPid : null);
                            if (p == null || p.HasExited || WindowHelper.IsProtectedProcess(p.Id)) continue;
                            if ((unchecked((ulong)(long)p.ProcessorAffinity) & AllMask) == want) { done.Add(p.Id); continue; }
                            p.ProcessorAffinity = (IntPtr)unchecked((long)want);
                            lock (LimitedPids) LimitedPids.Add(p.Id);
                            if (done.Add(p.Id))
                                Breadcrumb.Write("CPU affinity 0x" + want.ToString("X") + " set for " + game.Name + " (" + p.ProcessName + ")");
                        }
                        catch (Exception ex)
                        {
                            try { Breadcrumb.Write("CPU affinity failed for " + game.Name + ": " + ex.Message); } catch { }
                        }
                    }
                });
            }
            catch { }
        }

        /// <summary>
        /// Settings changed while the game is running: apply the new mask right away,
        /// or lift the limit again if the game should now use every core.
        /// </summary>
        public static void ApplyLive(OverlaySettings s, Game game, int startedPid, Func<Game, int?, Process> finder)
        {
            try
            {
                if (s == null || game == null || finder == null || !game.IsRunning) return;
                ulong want = EffectiveMask(s, game.Id);
                int gen = Interlocked.Increment(ref _generation);

                Task.Run(async () =>
                {
                    int waited = 0;
                    foreach (int at in LivePassDelaysSeconds)
                    {
                        if (at > waited) await Task.Delay((at - waited) * 1000).ConfigureAwait(false);
                        waited = at;
                        if (gen != Volatile.Read(ref _generation)) return;
                        try
                        {
                            if (!game.IsRunning) return;
                            Process p = finder(game, startedPid > 0 ? (int?)startedPid : null);
                            if (p == null || p.HasExited || WindowHelper.IsProtectedProcess(p.Id)) continue;
                            ulong target = want == 0 ? AllMask : want;
                            ulong current = unchecked((ulong)(long)p.ProcessorAffinity) & AllMask;
                            if (want == 0)
                            {
                                // only undo a limit that we (or a previous setting) put on it
                                bool ours; lock (LimitedPids) ours = LimitedPids.Remove(p.Id);
                                if (!ours || current == AllMask) continue;
                            }
                            else lock (LimitedPids) LimitedPids.Add(p.Id);
                            if (current == target) continue;
                            p.ProcessorAffinity = (IntPtr)unchecked((long)target);
                            Breadcrumb.Write("CPU affinity 0x" + target.ToString("X") + " set live for " + game.Name + " (" + p.ProcessName + ") - " + Describe(want));
                        }
                        catch (Exception ex)
                        {
                            try { Breadcrumb.Write("CPU affinity live apply failed for " + game.Name + ": " + ex.Message); } catch { }
                        }
                    }
                });
            }
            catch { }
        }
    }

    // ---- "Advanced" section of the settings page (the view is a partial class) ----------------
    public partial class OverlaySettingsView
    {
        private bool _cpuAffinityLoading;
        private readonly List<CheckBox> _cpuCoreBoxes = new List<CheckBox>();

        private void CpuAffinityCores_Loaded(object sender, RoutedEventArgs e)
        {
            var panel = sender as WrapPanel;
            var s = DataContext as OverlaySettings;
            if (panel == null || s == null) return;
            _cpuAffinityLoading = true;
            try
            {
                panel.Children.Clear();
                _cpuCoreBoxes.Clear();
                ulong mask = s.CpuAffinityMask & CpuAffinity.AllMask;
                if (mask == 0) mask = CpuAffinity.AllMask;   // 0 = all cores
                for (int i = 0; i < CpuAffinity.LogicalCount; i++)
                {
                    var box = new CheckBox
                    {
                        Content = "CPU " + i,
                        Tag = i,
                        IsChecked = (mask & (1UL << i)) != 0,
                        Margin = new Thickness(0, 2, 18, 2)
                    };
                    box.Click += CpuCore_Click;
                    _cpuCoreBoxes.Add(box);
                    panel.Children.Add(box);
                }
                if (CpuAffinityPhysicalButton != null)
                    CpuAffinityPhysicalButton.Visibility = CpuAffinity.PhysicalMask() == CpuAffinity.AllMask ? Visibility.Collapsed : Visibility.Visible;
            }
            catch { }
            finally { _cpuAffinityLoading = false; }
        }

        private void CpuCore_Click(object sender, RoutedEventArgs e)
        {
            if (_cpuAffinityLoading) return;
            var box = sender as CheckBox;
            // At least one core has to stay selected.
            if (box != null && !_cpuCoreBoxes.Any(b => b.IsChecked == true)) box.IsChecked = true;
            CommitCpuMask();
        }

        private void CommitCpuMask()
        {
            var s = DataContext as OverlaySettings;
            if (s == null) return;
            ulong mask = 0;
            foreach (var b in _cpuCoreBoxes)
                if (b.IsChecked == true) mask |= 1UL << (int)b.Tag;
            s.CpuAffinityMask = mask == CpuAffinity.AllMask ? 0UL : mask;
            try { LiveGameTuning.Reapply?.Invoke(); } catch { }
        }

        private void SetCpuCores(ulong mask)
        {
            _cpuAffinityLoading = true;
            try { foreach (var b in _cpuCoreBoxes) b.IsChecked = (mask & (1UL << (int)b.Tag)) != 0; }
            finally { _cpuAffinityLoading = false; }
            CommitCpuMask();
        }

        private void CpuAffinityAll_Click(object sender, RoutedEventArgs e) { SetCpuCores(CpuAffinity.AllMask); }

        private void CpuAffinityPhysical_Click(object sender, RoutedEventArgs e) { SetCpuCores(CpuAffinity.PhysicalMask()); }
    }
}
