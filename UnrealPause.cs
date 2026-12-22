using System;

namespace PlayniteGameOverlay
{
    // Unreal-Pause: games that must not be suspended (Unreal Engine, Easy Anti-Cheat) are minimized while the
    // overlay is open, the same way exclusive-fullscreen games are, so they lose the foreground instead of
    // being frozen. No settings: it is automatic and only applies while "Suspend game while overlay open" is on.
    // Hook in OverlayWindow.xaml.cs is marked "// unreal-pause".

    public static class UnrealPause
    {
        // True when the overlay was opened with keyboard/mouse: the game then has no controller to ignore,
        // so it is left alone (no minimizing).
        public static volatile bool OpenedWithKeyboard;

        public static bool ShouldMinimizeInstead(OverlaySettings s, OverlayWindowViewModel vm)
        {
            try
            {
                if (s == null || vm == null || vm.ProcessId <= 0 || WindowHelper.IsParked) return false;
                if (OpenedWithKeyboard) return false;
                if (!s.PauseGameWhileOverlayOpen && !(s.PadGateEnabled && PadGate.GateFallbackNeeded)) return false; // pad-gate
                if (PadGate.GameIsGated) return false; // pad-gate: the game is not shown the pad, so it needn't be minimized

                // Same process the suspend would target: the one owning the game window.
                int pid = vm.ProcessId;
                int pgPid = PadGate.RunningGamePid(); // pad-gate: the real game, not a launcher stub
                if (pgPid > 0) pid = pgPid;
                IntPtr hwnd = WindowHelper.FindMainWindow(pid);
                int owner = WindowHelper.GetWindowOwnerPid(hwnd);
                if (owner > 0 && owner != pid && WindowHelper.IsRestorableGameProcess(owner)) pid = owner;
                return WindowHelper.IsSoftPauseUnsafe(pid);
            }
            catch { return false; }
        }
    }
}
