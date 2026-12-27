namespace PlayniteGameOverlay
{
    // Games that must not be suspended (Unreal Engine, Easy Anti-Cheat) keep running behind the overlay.
    // They are not minimized: only true exclusive-fullscreen games step aside.

    public static class UnrealPause
    {
        // True when the overlay was opened with keyboard/mouse.
        public static volatile bool OpenedWithKeyboard;
    }
}
