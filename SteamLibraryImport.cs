using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Win32;
using Playnite.SDK;
using Playnite.SDK.Models;

namespace PlayniteGameOverlay
{
    /// <summary>
    /// Imports Steam games without signing in, stored the way Playnite's Steam library add-on stores them
    /// (same library id and game id), so that add-on takes them over instead of adding them again.
    /// </summary>
    internal static class SteamLibraryImport
    {
        private static readonly Guid SteamLibraryPluginId = new Guid("CB91DFC9-B977-43BF-8E70-55F46E410FAB");
        private const string Title = "Import Steam games";

        /// <summary>Games added by this import; their metadata is queued here, not by the custom games store.</summary>
        public static readonly ConcurrentDictionary<Guid, byte> Imported = new ConcurrentDictionary<Guid, byte>();

        private static readonly object Gate = new object();

        public static bool HasSteamAddon(IPlayniteAPI api)
        {
            return api.Addons.Plugins.Any(p => p.Id == SteamLibraryPluginId && !(p is SteamStandInLibrary));
        }

        /// <summary>Startup and library refresh: add and update without asking.</summary>
        public static void RunAutomatic(IPlayniteAPI api, string dataPath, bool showProgress)
        {
            Task.Run(() =>
            {
                try
                {
                    var added = new List<Guid>();
                    var roots = SteamRoots();
                    if (roots.Count > 0)
                    {
                        lock (Gate)
                        {
                            int unnamed;
                            var found = SteamLocalLibrary.Scan(roots, out unnamed);
                            Update(api, found);
                            added = Add(api, NewGames(api, found));
                        }
                    }
                    // Also resumes a download that was cut off when Playnite closed.
                    SteamImportMetadata.Queue(api, dataPath, added.Union(SteamImportMetadata.Missing(api, dataPath)).ToList(), showProgress);
                }
                catch (Exception ex) { LogManager.GetLogger().Error(ex, "Steam import failed."); }
            });
        }

        public static void Run(IPlayniteAPI api, string dataPath, bool showProgress)
        {
            try
            {
                var roots = SteamRoots();
                if (roots.Count == 0)
                {
                    api.Dialogs.ShowMessage("Steam was not found on this PC.", Title);
                    return;
                }

                List<SteamLocalGame> found = null;
                List<SteamLocalGame> fresh = null;
                int unnamed = 0;
                api.Dialogs.ActivateGlobalProgress(_ =>
                {
                    lock (Gate)
                    {
                        found = SteamLocalLibrary.Scan(roots, out unnamed);
                        Update(api, found);
                        fresh = NewGames(api, found);
                    }
                }, new GlobalProgressOptions("Reading your Steam files...", false));

                if (found == null || fresh == null)
                {
                    api.Dialogs.ShowErrorMessage("Could not read the Steam files. See extensions.log.", Title);
                    return;
                }
                string reportPath = Path.Combine(Path.GetTempPath(), "steam-import-report.txt");
                try { File.WriteAllLines(reportPath, SteamLocalLibrary.Report); } catch { }

                string summary =
                    "Games found: " + found.Count + " (" + found.Count(g => g.Installed) + " installed, " +
                    found.Count(g => !g.Installed) + " not installed)\n" +
                    "Source: Steam's files on this PC (offline)" +
                    (unnamed > 0 ? "\nItems without saved details: " + unnamed : "") +
                    "\n\nReport file: " + reportPath;
                if (fresh.Count == 0)
                {
                    api.Dialogs.ShowMessage("Nothing new to add.\n\n" + summary, Title);
                    SteamImportMetadata.Queue(api, dataPath, SteamImportMetadata.Missing(api, dataPath), showProgress);
                    return;
                }

                int installed = fresh.Count(g => g.Installed);
                var answer = api.Dialogs.ShowMessage(
                    summary + "\n\nNew to Playnite: " + fresh.Count + "\nInstalled: " + installed +
                    "\nNot installed: " + (fresh.Count - installed) + "\n\nAdd them to Playnite?",
                    Title, MessageBoxButton.YesNo);
                if (answer != MessageBoxResult.Yes)
                {
                    // Games imported earlier still get their metadata.
                    SteamImportMetadata.Queue(api, dataPath, SteamImportMetadata.Missing(api, dataPath), showProgress);
                    return;
                }

                var added = new List<Guid>();
                api.Dialogs.ActivateGlobalProgress(_ =>
                {
                    // Checked again: an automatic run may have added some while the question was open.
                    lock (Gate) added = Add(api, NewGames(api, fresh));
                }, new GlobalProgressOptions("Adding Steam games...", false));
                api.Dialogs.ShowMessage("Added " + added.Count + " of " + fresh.Count + " games.", Title);
                SteamImportMetadata.Queue(api, dataPath, added.Union(SteamImportMetadata.Missing(api, dataPath)).ToList(), showProgress);
            }
            catch (Exception ex)
            {
                LogManager.GetLogger().Error(ex, "Steam import failed.");
                api.Dialogs.ShowErrorMessage("Steam import failed: " + ex.Message, Title);
            }
        }

        /// <summary>The installed game with this app id, or null.</summary>
        internal static SteamLocalGame FindInstalled(uint appId)
        {
            return SteamLocalLibrary.FindInstalled(SteamRoots(), appId);
        }

        private static List<string> SteamRoots()
        {
            var candidates = new List<string>
            {
                Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string,
                Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null) as string
            };
            return candidates
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => Path.GetFullPath(p.Replace('/', '\\')).TrimEnd('\\'))
                .Where(p => Directory.Exists(Path.Combine(p, "steamapps")))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        /// <summary>Like the add-on, only the Steam app id decides whether a game is already there.</summary>
        private static List<SteamLocalGame> NewGames(IPlayniteAPI api, List<SteamLocalGame> found)
        {
            var ids = new HashSet<string>(api.Database.Games
                .Where(g => g.PluginId == SteamLibraryPluginId).Select(g => g.GameId));
            // Games the user removed and told Playnite never to import again.
            var excluded = new HashSet<string>(api.Database.ImportExclusions
                .Where(x => x.LibraryId == SteamLibraryPluginId).Select(x => x.GameId));
            return found.Where(g =>
            {
                string id = g.AppId.ToString();
                return !ids.Contains(id) && !excluded.Contains(id);
            }).ToList();
        }

        /// <summary>
        /// Keeps install state, size, playtime and last played current. With the Steam add-on present
        /// that is its job, so nothing is touched.
        /// </summary>
        private static void Update(IPlayniteAPI api, List<SteamLocalGame> found)
        {
            // Before the add-on check: unconverted games would otherwise be added a second time.
            ConvertOldImports(api);
            if (HasSteamAddon(api)) return;
            var byId = found.ToDictionary(g => g.AppId.ToString());

            using (api.Database.BufferedUpdate())
            {
                foreach (var game in api.Database.Games.Where(g => g.PluginId == SteamLibraryPluginId).ToList())
                {
                    SteamLocalGame item;
                    byId.TryGetValue(game.GameId ?? "", out item);
                    bool changed = false;
                    bool installed = item != null && item.Installed;
                    // A library on an unplugged drive must not break anything, so only the state changes.
                    if (game.IsInstalled != installed) { game.IsInstalled = installed; changed = true; }
                    if (installed && game.InstallDirectory != item.InstallDir) { game.InstallDirectory = item.InstallDir; changed = true; }
                    if (item != null)
                    {
                        if (!(game.InstallSize > 0) && item.SizeOnDisk > 0) { game.InstallSize = item.SizeOnDisk; changed = true; }
                        if (item.PlaytimeMinutes * 60 > game.Playtime) { game.Playtime = item.PlaytimeMinutes * 60; changed = true; }
                        var last = LastPlayed(item);
                        if (last != null && (game.LastActivity == null || game.LastActivity < last)) { game.LastActivity = last; changed = true; }
                    }
                    if (!changed) continue;
                    game.Modified = DateTime.Now;
                    api.Database.Games.Update(game);
                }
            }
        }

        /// <summary>Earlier builds added games without the Steam library id and with their own URL actions.</summary>
        private static void ConvertOldImports(IPlayniteAPI api)
        {
            Func<GameAction, bool> ours = a => a != null && a.Type == GameActionType.URL && a.Path != null &&
                (a.Name == "Play on Steam" || a.Name == "Install on Steam") && a.Path.StartsWith("steam://");
            var taken = new HashSet<string>(api.Database.Games
                .Where(g => g.PluginId == SteamLibraryPluginId).Select(g => g.GameId));
            foreach (var game in api.Database.Games.Where(g => g.PluginId == Guid.Empty).ToList())
            {
                uint id;
                if (!uint.TryParse(game.GameId, out id)) continue;
                // Known by the old action, or (if it was renamed or removed) by source and store link together.
                bool imported = game.GameActions?.Any(a => ours(a) && a.Path.EndsWith("/" + game.GameId)) == true ||
                    (string.Equals(game.Source?.Name, "Steam", StringComparison.OrdinalIgnoreCase) &&
                     game.Links?.Any(l => l?.Url == "https://store.steampowered.com/app/" + game.GameId + "/") == true);
                if (!imported) continue;
                if (!taken.Add(game.GameId)) continue;   // the add-on already has this game: leave the old copy alone
                game.PluginId = SteamLibraryPluginId;
                if (game.GameActions != null)
                    game.GameActions = new System.Collections.ObjectModel.ObservableCollection<GameAction>(
                        game.GameActions.Where(a => !ours(a)));
                api.Database.Games.Update(game);
            }
        }

        private static DateTime? LastPlayed(SteamLocalGame item)
        {
            if (item.LastPlayed <= 86400) return null;
            return DateTimeOffset.FromUnixTimeSeconds(item.LastPlayed).LocalDateTime;
        }

        private static List<Guid> Add(IPlayniteAPI api, List<SteamLocalGame> games)
        {
            var added = new List<Guid>();
            if (games.Count == 0) return added;
            var source = api.Database.Sources.FirstOrDefault(s => string.Equals(s.Name, "Steam", StringComparison.OrdinalIgnoreCase))
                         ?? api.Database.Sources.Add("Steam");
            var platform = api.Database.Platforms.FirstOrDefault(p => p.SpecificationId == "pc_windows")
                           ?? api.Database.Platforms.Add("PC (Windows)");

            using (api.Database.BufferedUpdate())
            {
                foreach (var item in games)
                {
                    try
                    {
                        string id = item.AppId.ToString();
                        var game = new Game(item.Name)
                        {
                            GameId = id,
                            PluginId = SteamLibraryPluginId,
                            SourceId = source.Id,
                            PlatformIds = new List<Guid> { platform.Id },
                            IsInstalled = item.Installed,
                            InstallDirectory = item.InstallDir,
                            InstallSize = item.SizeOnDisk > 0 ? item.SizeOnDisk : (ulong?)null,
                            Playtime = item.PlaytimeMinutes * 60,
                            LastActivity = LastPlayed(item),
                            Added = DateTime.Now,
                            Links = new System.Collections.ObjectModel.ObservableCollection<Link>
                            {
                                new Link("Steam", "https://store.steampowered.com/app/" + id + "/")
                            }
                        };
                        if (item.CoverPath != null)
                        {
                            try { game.CoverImage = api.Database.AddFile(item.CoverPath, game.Id); }
                            catch { }
                        }
                        // Marked before the add, so the custom games store never sees it unmarked.
                        Imported[game.Id] = 0;
                        api.Database.Games.Add(game);
                        added.Add(game.Id);
                    }
                    catch (Exception ex)
                    {
                        LogManager.GetLogger().Warn(ex, "Could not add Steam game " + item.Name);
                    }
                }
            }
            return added;
        }
    }
}
