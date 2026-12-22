using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Playnite.SDK.Models;

namespace PlayniteGameOverlay
{
    // Power-Plan: pick the Windows power plan used while a game runs.
    //   * Global choice in Settings > Advanced ("Power plan while a game runs").
    //   * Optional per-game choice in the per-game settings window (Use global / Don't change / any plan).
    // The plan is switched when the game starts and the previous plan is put back when the game stops.
    // Everything lives in this file; the main files only carry one-line hooks marked "// power-plan".

    public sealed class PowerPlanChoice
    {
        public string Id { get; set; }
        public string Name { get; set; }
    }

    // ---- settings ----------------------------------------------------------------------------
    public partial class OverlaySettings
    {
        private string _gamePowerPlan = "";
        private string _gamePowerPlanBackup = "";
        private Dictionary<string, string> _gamePowerPlans = new Dictionary<string, string>();

        /// <summary>Power plan GUID used while any game runs. Empty = leave the plan alone.</summary>
        public string GamePowerPlan
        {
            get => _gamePowerPlan;
            set => SetValue(ref _gamePowerPlan, PowerPlans.NormalizeId(value));
        }

        /// <summary>
        /// Per-game override, keyed by game id. Missing/empty = use the global setting,
        /// "none" = don't change the plan for that game, otherwise a plan GUID.
        /// </summary>
        public Dictionary<string, string> GamePowerPlans
        {
            get => _gamePowerPlans ?? (_gamePowerPlans = new Dictionary<string, string>());
            set => SetValue(ref _gamePowerPlans, value ?? new Dictionary<string, string>());
        }

        public string GetGamePowerPlan(Guid gameId)
        {
            string v;
            return GamePowerPlans.TryGetValue(gameId.ToString(), out v) ? (v ?? "") : "";
        }

        public void SetGamePowerPlan(Guid gameId, string value)
        {
            if (gameId == Guid.Empty) return;
            value = PowerPlans.NormalizeId(value, allowNone: true);
            if (value.Length == 0) GamePowerPlans.Remove(gameId.ToString());
            else GamePowerPlans[gameId.ToString()] = value;
            OnPropertyChanged(nameof(GamePowerPlans));
        }

        private void PowerPlan_Load(OverlaySettings saved)
        {
            if (saved == null) return;
            GamePowerPlan = saved.GamePowerPlan;
            if (saved.GamePowerPlans != null)
                GamePowerPlans = new Dictionary<string, string>(saved.GamePowerPlans);
        }

        private void PowerPlan_Backup() { _gamePowerPlanBackup = GamePowerPlan; }

        private void PowerPlan_Restore() { GamePowerPlan = _gamePowerPlanBackup; }
    }

    // ---- Windows power plans -----------------------------------------------------------------
    public static class PowerPlans
    {
        public const string NoChange = "none";

        private static readonly object Gate = new object();
        private static Guid _previous = Guid.Empty;   // plan that was active before we switched
        private static Guid _applied = Guid.Empty;    // plan we switched to (Empty = nothing to undo)

        private static readonly Dictionary<Guid, string> KnownNames = new Dictionary<Guid, string>
        {
            { new Guid("381b4222-f694-41f0-9685-ff5bb260df2e"), "Balanced" },
            { new Guid("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c"), "High performance" },
            { new Guid("a1841308-3541-4fab-bc81-f71556f20b4a"), "Power saver" },
            { new Guid("e9a42b02-d5df-448d-aa00-03f14749eb61"), "Ultimate Performance" }
        };

        // ---- native ----
        [DllImport("powrprof.dll")]
        private static extern uint PowerEnumerate(IntPtr rootKey, IntPtr schemeGuid, IntPtr subGroupGuid,
            uint accessFlags, uint index, IntPtr buffer, ref uint bufferSize);

        [DllImport("powrprof.dll")]
        private static extern uint PowerReadFriendlyName(IntPtr rootKey, ref Guid schemeGuid, IntPtr subGroupGuid,
            IntPtr settingGuid, IntPtr buffer, ref uint bufferSize);

        [DllImport("powrprof.dll")]
        private static extern uint PowerGetActiveScheme(IntPtr userRootKey, out IntPtr activePolicyGuid);

        [DllImport("powrprof.dll")]
        private static extern uint PowerSetActiveScheme(IntPtr userRootKey, ref Guid schemeGuid);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr hMem);

        private const uint AccessScheme = 16;
        private const uint ErrorSuccess = 0;

        // ---- helpers ----
        public static string NormalizeId(string value, bool allowNone = false)
        {
            value = (value ?? "").Trim();
            if (allowNone && string.Equals(value, NoChange, StringComparison.OrdinalIgnoreCase)) return NoChange;
            Guid g;
            return Guid.TryParse(value, out g) ? g.ToString() : "";
        }

        public static bool TryGetActive(out Guid active)
        {
            active = Guid.Empty;
            IntPtr p = IntPtr.Zero;
            try
            {
                if (PowerGetActiveScheme(IntPtr.Zero, out p) != ErrorSuccess || p == IntPtr.Zero) return false;
                active = (Guid)Marshal.PtrToStructure(p, typeof(Guid));
                return true;
            }
            catch { return false; }
            finally { if (p != IntPtr.Zero) { try { LocalFree(p); } catch { } } }
        }

        public static bool SetActive(Guid plan)
        {
            try { return PowerSetActiveScheme(IntPtr.Zero, ref plan) == ErrorSuccess; }
            catch { return false; }
        }

        private static string FriendlyName(Guid plan)
        {
            string name = null;
            try
            {
                uint size = 0;
                PowerReadFriendlyName(IntPtr.Zero, ref plan, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ref size);
                if (size > 2)
                {
                    IntPtr buf = Marshal.AllocHGlobal((int)size);
                    try
                    {
                        if (PowerReadFriendlyName(IntPtr.Zero, ref plan, IntPtr.Zero, IntPtr.Zero, buf, ref size) == ErrorSuccess)
                            name = Marshal.PtrToStringUni(buf);
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                }
            }
            catch { }
            // Some schemes come back as an unresolved resource string ("@%SystemRoot%\...").
            if (string.IsNullOrWhiteSpace(name) || name.StartsWith("@", StringComparison.Ordinal))
            {
                string known;
                name = KnownNames.TryGetValue(plan, out known) ? known : plan.ToString();
            }
            return name.Trim();
        }

        /// <summary>All power plans installed in Windows (plain list, no "don't change" entries).</summary>
        public static List<PowerPlanChoice> GetPlans()
        {
            var list = new List<PowerPlanChoice>();
            try
            {
                for (uint i = 0; i < 64; i++)
                {
                    uint size = 16;
                    IntPtr buf = Marshal.AllocHGlobal(16);
                    try
                    {
                        if (PowerEnumerate(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, AccessScheme, i, buf, ref size) != ErrorSuccess)
                            break;
                        var g = (Guid)Marshal.PtrToStructure(buf, typeof(Guid));
                        list.Add(new PowerPlanChoice { Id = g.ToString(), Name = FriendlyName(g) });
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                }
            }
            catch { }
            return list;
        }

        public static bool Exists(Guid plan)
        {
            return GetPlans().Any(p => string.Equals(p.Id, plan.ToString(), StringComparison.OrdinalIgnoreCase));
        }

        public static string NameOf(string id, List<PowerPlanChoice> plans = null)
        {
            Guid g;
            if (!Guid.TryParse(id ?? "", out g)) return null;
            var hit = (plans ?? GetPlans()).FirstOrDefault(p => string.Equals(p.Id, g.ToString(), StringComparison.OrdinalIgnoreCase));
            return hit != null ? hit.Name : "Unavailable plan";
        }

        // ---- which plan a game wants ----
        /// <summary>Plan GUID to use for this game, or Guid.Empty when the plan should not be touched.</summary>
        public static Guid EffectivePlan(OverlaySettings s, Guid gameId)
        {
            if (s == null) return Guid.Empty;
            string per = s.GetGamePowerPlan(gameId);
            if (string.Equals(per, NoChange, StringComparison.OrdinalIgnoreCase)) return Guid.Empty;
            Guid g;
            if (per.Length > 0 && Guid.TryParse(per, out g)) return g;
            return Guid.TryParse(s.GamePowerPlan ?? "", out g) ? g : Guid.Empty;
        }

        // ---- apply / restore (called from the plugin hooks) ----
        private static string BackupPath(string dataDir)
        {
            try { return string.IsNullOrEmpty(dataDir) ? null : Path.Combine(dataDir, "power_plan_backup.txt"); }
            catch { return null; }
        }

        public static void ApplyForGame(OverlaySettings s, Game game, string dataDir)
        {
            try
            {
                if (s == null || game == null) return;
                Guid want = EffectivePlan(s, game.Id);
                if (want == Guid.Empty) return;
                Guid current;
                if (!TryGetActive(out current) || current == want) return;
                if (!Exists(want))
                {
                    Breadcrumb.Write("Power plan " + want + " is not installed; leaving the plan alone for " + game.Name);
                    return;
                }
                lock (Gate)
                {
                    if (_applied == Guid.Empty)
                    {
                        _previous = current;
                        try
                        {
                            string p = BackupPath(dataDir);
                            if (p != null)
                            {
                                Directory.CreateDirectory(Path.GetDirectoryName(p));
                                File.WriteAllText(p, _previous + "|" + want);
                            }
                        }
                        catch { }
                    }
                    if (SetActive(want))
                    {
                        _applied = want;
                        Breadcrumb.Write("Power plan set to " + FriendlyName(want) + " for " + game.Name);
                    }
                    else if (_applied == Guid.Empty)
                    {
                        try { string p = BackupPath(dataDir); if (p != null && File.Exists(p)) File.Delete(p); } catch { }
                    }
                }
            }
            catch (Exception ex) { try { Breadcrumb.Write("Power plan apply failed: " + ex.Message); } catch { } }
        }

        /// <summary>
        /// Re-evaluate the plan for a game that is already running (settings changed mid-game).
        /// Switches to the newly chosen plan, or puts the original plan back when the game no longer wants one.
        /// </summary>
        public static void ApplyLive(OverlaySettings s, Game game, string dataDir)
        {
            try
            {
                if (s == null || game == null) return;
                Guid want = EffectivePlan(s, game.Id);
                if (want == Guid.Empty)
                {
                    bool hadApplied;
                    lock (Gate) { hadApplied = _applied != Guid.Empty; }
                    if (hadApplied) RestoreAfterGame(dataDir);
                    return;
                }
                ApplyForGame(s, game, dataDir);
            }
            catch (Exception ex) { try { Breadcrumb.Write("Power plan live apply failed: " + ex.Message); } catch { } }
        }

        /// <summary>Put the previous plan back (only if nobody changed the plan while the game ran).</summary>
        public static void RestoreAfterGame(string dataDir)
        {
            try
            {
                Guid applied, previous;
                lock (Gate)
                {
                    applied = _applied;
                    previous = _previous;
                    _applied = Guid.Empty;
                    _previous = Guid.Empty;
                }
                try { string p = BackupPath(dataDir); if (p != null && File.Exists(p)) File.Delete(p); } catch { }
                if (applied == Guid.Empty || previous == Guid.Empty) return;
                Guid current;
                if (TryGetActive(out current) && current == applied && Exists(previous) && SetActive(previous))
                    Breadcrumb.Write("Power plan restored to " + FriendlyName(previous));
            }
            catch (Exception ex) { try { Breadcrumb.Write("Power plan restore failed: " + ex.Message); } catch { } }
        }

        /// <summary>If Playnite died while a game ran, put the plan back at the next start.</summary>
        public static void RecoverAtStartup(string dataDir)
        {
            try
            {
                string p = BackupPath(dataDir);
                if (p == null || !File.Exists(p)) return;
                var parts = File.ReadAllText(p).Trim().Split('|');
                File.Delete(p);
                Guid previous, applied, current;
                if (parts.Length == 2 && Guid.TryParse(parts[0], out previous) && Guid.TryParse(parts[1], out applied)
                    && TryGetActive(out current) && current == applied && Exists(previous) && SetActive(previous))
                    Breadcrumb.Write("Power plan restored after an unclean exit: " + FriendlyName(previous));
            }
            catch { }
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
                window.Resources["PowerIconGeometry"] = Geometry.Parse("M12,3 L12,12 M7.5,6.5 A8,8 0 1 0 16.5,6.5");

                var plans = GetPlans();
                string globalId = NormalizeId(settings.GamePowerPlan);
                string globalName = globalId.Length == 0 ? "don't change" : NameOf(globalId, plans);

                var items = new List<PowerPlanChoice>
                {
                    new PowerPlanChoice { Id = "", Name = "Use global setting (" + globalName + ")" },
                    new PowerPlanChoice { Id = NoChange, Name = "Don't change the power plan" }
                };
                items.AddRange(plans);

                var values = games.Select(g => settings.GetGamePowerPlan(g.Id)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                string selected = values.Count == 1 ? values[0] : null;
                if (!string.IsNullOrEmpty(selected) && selected != NoChange
                    && !items.Any(i => string.Equals(i.Id, selected, StringComparison.OrdinalIgnoreCase)))
                    items.Add(new PowerPlanChoice { Id = selected, Name = "Unavailable plan" });

                var combo = new ComboBox
                {
                    ItemsSource = items,
                    DisplayMemberPath = "Name",
                    SelectedValuePath = "Id",
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Margin = new Thickness(0, 10, 0, 0)
                };
                if (selected != null) combo.SelectedValue = selected;   // mixed selection = blank
                combo.SelectionChanged += (s, e) =>
                {
                    var id = combo.SelectedValue as string;
                    if (id == null) return;
                    foreach (var g in games) settings.SetGamePowerPlan(g.Id, id);
                    try { save?.Invoke(); } catch { }
                    try { LiveGameTuning.Reapply?.Invoke(); } catch { }   // apply now if the game is running
                };

                var stack = new StackPanel();
                stack.Children.Add(textBlock(games.Count == 1 ? "Power plan for this game" : "Power plan for the selected games"));
                var note = textBlock("Switched when the game starts (or right away if it is running), put back when it closes.");
                note.FontSize = 12;
                note.Margin = new Thickness(0, 3, 0, 0);
                note.SetResourceReference(TextBlock.ForegroundProperty, "ReShadeTextMuted");
                stack.Children.Add(note);
                stack.Children.Add(combo);

                panel.Children.Add(makeSection("Power plan", "PowerIconGeometry", makeRow(stack)));
            }
            catch (Exception ex) { try { Breadcrumb.Write("Power plan section failed: " + ex.Message); } catch { } }
        }
    }

    // ---- "Advanced" section of the settings page (the view is a partial class) ----------------
    public partial class OverlaySettingsView
    {
        private bool _powerPlanLoading;

        private void GlobalPowerPlanCombo_Loaded(object sender, RoutedEventArgs e)
        {
            var combo = sender as ComboBox;
            var s = DataContext as OverlaySettings;
            if (combo == null || s == null) return;
            _powerPlanLoading = true;
            try
            {
                var plans = PowerPlans.GetPlans();
                string saved = PowerPlans.NormalizeId(s.GamePowerPlan);
                var items = new List<PowerPlanChoice> { new PowerPlanChoice { Id = "", Name = "Don't change" } };
                items.AddRange(plans);
                if (saved.Length > 0 && !items.Any(i => string.Equals(i.Id, saved, StringComparison.OrdinalIgnoreCase)))
                    items.Add(new PowerPlanChoice { Id = saved, Name = "Unavailable plan" });
                combo.ItemsSource = items;
                combo.SelectedValue = saved;
            }
            catch { }
            finally { _powerPlanLoading = false; }
        }

        private void GlobalPowerPlanCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_powerPlanLoading) return;
            var combo = sender as ComboBox;
            var s = DataContext as OverlaySettings;
            if (combo == null || s == null) return;
            var id = combo.SelectedValue as string;
            if (id != null) s.GamePowerPlan = id;
            try { LiveGameTuning.Reapply?.Invoke(); } catch { }
        }
    }
}
