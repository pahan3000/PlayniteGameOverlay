using Playnite.SDK;
using System;
using System.IO;
using System.Linq;

namespace PlayniteGameOverlay
{
    /// <summary>
    /// Hands the seconds removed from playtime to the GameActivity add-on. GameActivity reads them
    /// from ExtensionsData\PlayState.txt (game id, then seconds) when its option
    /// "Substract PlayState pause time from the session duration" is on.
    /// </summary>
    internal static class GameActivityBridge
    {
        private static readonly ILogger logger = LogManager.GetLogger();

        /// <summary>
        /// Writes the file. Call with 0 seconds at game start so the file already exists when the game
        /// stops (GameActivity checks for it in a background task) and holds no stale value.
        /// </summary>
        public static void Write(IPlayniteAPI api, Guid gameId, long seconds)
        {
            try
            {
                var plugins = api.Addons.Plugins;
                // PlayState owns this file when it is installed: leave it alone.
                if (plugins.Any(p => p.GetType().Name == "PlayState")) return;
                if (!plugins.Any(p => p.GetType().Name == "GameActivity")) return;

                string path = Path.Combine(api.Paths.ExtensionsDataPath, "PlayState.txt");
                File.WriteAllLines(path, seconds > 0
                    ? new[] { gameId.ToString(), seconds.ToString() }
                    : new[] { " ", " " });
            }
            catch (Exception ex)
            {
                logger.Warn($"GameActivity bridge failed: {ex.Message}");
            }
        }
    }
}
