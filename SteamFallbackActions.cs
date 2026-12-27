using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Playnite.SDK;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;

namespace PlayniteGameOverlay
{
    /// <summary>Stands in for the Steam library add-on's actions when it is not installed.</summary>
    internal static class SteamFallbackActions
    {
        public static PlayController Play(Game game)
        {
            return new AutomaticPlayController(game)
            {
                Name = "Play on Steam",
                Type = AutomaticPlayActionType.Url,
                Path = "steam://rungameid/" + game.GameId,
                // Steam starts the game, so playtime is tracked through the processes in its folder.
                TrackingMode = TrackingMode.Directory,
                TrackingPath = game.InstallDirectory
            };
        }

        /// <summary>Checks Steam's files every 10 seconds until the game reaches the wanted state.</summary>
        internal static void Watch(string appId, bool installed, CancellationToken token, Action<SteamLocalGame> done)
        {
            Task.Run(async () =>
            {
                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        await Task.Delay(10000, token);
                        uint id;
                        if (!uint.TryParse(appId, out id)) return;
                        var game = SteamLibraryImport.FindInstalled(id);
                        if ((game != null) != installed) continue;
                        done(game);
                        return;
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { LogManager.GetLogger().Warn(ex, "Steam install watch failed."); }
            });
        }
    }

    internal sealed class SteamFallbackInstall : InstallController
    {
        private readonly CancellationTokenSource stop = new CancellationTokenSource();

        public SteamFallbackInstall(Game game) : base(game) { Name = "Install using Steam"; }

        public override void Install(InstallActionArgs args)
        {
            System.Diagnostics.Process.Start("steam://install/" + Game.GameId);
            SteamFallbackActions.Watch(Game.GameId, true, stop.Token, g => InvokeOnInstalled(
                new GameInstalledEventArgs(new GameInstallationData { InstallDirectory = g.InstallDir })));
        }

        public override void Dispose() { stop.Cancel(); }
    }

    internal sealed class SteamFallbackUninstall : UninstallController
    {
        private readonly CancellationTokenSource stop = new CancellationTokenSource();

        public SteamFallbackUninstall(Game game) : base(game) { Name = "Uninstall using Steam"; }

        public override void Uninstall(UninstallActionArgs args)
        {
            System.Diagnostics.Process.Start("steam://uninstall/" + Game.GameId);
            SteamFallbackActions.Watch(Game.GameId, false, stop.Token,
                g => InvokeOnUninstalled(new GameUninstalledEventArgs()));
        }

        public override void Dispose() { stop.Cancel(); }
    }
}
