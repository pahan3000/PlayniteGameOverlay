using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using Playnite.SDK;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;

namespace PlayniteGameOverlay
{
    /// <summary>
    /// Downloads metadata for imported Steam games the way Playnite is set up: for every field, whether it is
    /// imported and which sources are tried, in order (Playnite settings, Metadata).
    /// </summary>
    internal static class SteamImportMetadata
    {
        private static readonly object Gate = new object();
        private static readonly List<Guid> Pending = new List<Guid>();
        private static bool running;
        private static string pendingFile;
        private static readonly HashSet<Guid> Tried = new HashSet<Guid>();

        /// <summary>Set by the plugin: runs after a download, with the games it handled.</summary>
        public static Action<List<Guid>> Finished;

        private static string doneFile;

        /// <summary>
        /// Every Steam game whose metadata has not been downloaded yet, whenever it was imported.
        /// Each is tried once per session, until a download succeeds.
        /// </summary>
        public static List<Guid> Missing(IPlayniteAPI api, string dataPath)
        {
            var steam = new Guid("CB91DFC9-B977-43BF-8E70-55F46E410FAB");
            var games = api.Database.Games.Where(g => g.PluginId == steam).Select(g => g.Id).ToList();
            lock (Gate)
            {
                doneFile = Path.Combine(dataPath, "steam-metadata-done.txt");
                var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                try { if (File.Exists(doneFile)) done.UnionWith(File.ReadAllLines(doneFile)); }
                catch { }
                return games.Where(id => !done.Contains(id.ToString()) && Tried.Add(id)).ToList();
            }
        }

        /// <summary>Queues games and starts the download. Unfinished games are picked up on the next start.</summary>
        public static void Queue(IPlayniteAPI api, string dataPath, IEnumerable<Guid> ids, bool showProgress)
        {
            lock (Gate)
            {
                if (pendingFile == null)
                {
                    pendingFile = Path.Combine(dataPath, "steam-metadata-pending.txt");
                    try
                    {
                        if (File.Exists(pendingFile))
                            foreach (var line in File.ReadAllLines(pendingFile))
                            {
                                Guid saved;
                                if (Guid.TryParse(line, out saved)) Pending.Add(saved);
                            }
                    }
                    catch { }
                }
                foreach (var id in ids) if (!Pending.Contains(id)) Pending.Add(id);
                Save();
                if (running || Pending.Count == 0) return;
                running = true;
            }

            Task.Run(() =>
            {
                try
                {
                    Action<GlobalProgressActionArgs> work = progress => Process(api, progress);
                    OverlayProgressDialog.Run(api, work,
                        new GlobalProgressOptions("Downloading metadata for Steam games", true), showProgress);
                }
                catch (Exception ex) { LogManager.GetLogger().Error(ex, "Steam metadata download failed."); }
                finally { lock (Gate) running = false; }
            });
        }

        private static void Save()
        {
            try { File.WriteAllLines(pendingFile, Pending.Select(i => i.ToString())); }
            catch { }
        }

        private static void Process(IPlayniteAPI api, GlobalProgressActionArgs progress)
        {
            int done = 0;
            var handled = new List<Guid>();
            while (true)
            {
                Guid id;
                int left;
                lock (Gate)
                {
                    if (progress != null && progress.CancelToken.IsCancellationRequested)
                    {
                        Pending.Clear();   // cancelled by the user: do not start again next time
                        Save();
                    }
                    if (Pending.Count == 0) break;
                    id = Pending[0];
                    left = Pending.Count;
                }

                var game = api.Database.Games.Get(id);
                if (progress != null)
                {
                    progress.IsIndeterminate = false;
                    progress.ProgressMaxValue = done + left;
                    progress.CurrentProgressValue = done;
                    progress.Text = "Metadata " + (done + 1) + " of " + (done + left) + (game == null ? "" : ": " + game.Name);
                }
                if (game != null)
                {
                    try
                    {
                        SteamStoreMetadata.Failed = false;
                        Download(api, game);
                        // Offline or refused: left unmarked, so it is tried again next time.
                        if (!SteamStoreMetadata.Failed && doneFile != null)
                            File.AppendAllLines(doneFile, new[] { id.ToString() });
                    }
                    catch (Exception ex) { LogManager.GetLogger().Warn(ex, "No metadata for " + game.Name); }
                    handled.Add(id);
                }
                done++;
                lock (Gate) { Pending.Remove(id); Save(); }
            }
            if (handled.Count > 0) Finished?.Invoke(handled);
        }

        private sealed class FieldSetting
        {
            public bool Import = true;
            public List<Guid> Sources = new List<Guid>();   // Guid.Empty = the game's store
        }

        private static FieldSetting ReadSetting(IPlayniteAPI api, string name)
        {
            var setting = new FieldSetting();
            try
            {
                using (var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(api.Paths.ConfigurationPath, "config.json"))))
                {
                    JsonElement all, field, import, sources;
                    if (doc.RootElement.TryGetProperty("MetadataSettings", out all) && all.TryGetProperty(name, out field))
                    {
                        if (field.TryGetProperty("Import", out import)) setting.Import = import.GetBoolean();
                        if (field.TryGetProperty("Sources", out sources))
                            foreach (var item in sources.EnumerateArray())
                            {
                                Guid id;
                                if (Guid.TryParse(item.GetString(), out id)) setting.Sources.Add(id);
                            }
                    }
                }
            }
            catch (Exception ex) { LogManager.GetLogger().Warn(ex, "Could not read Playnite's metadata settings."); }
            return setting;
        }

        private static void Download(IPlayniteAPI api, Game game)
        {
            var plugins = api.Addons.Plugins.OfType<MetadataPlugin>().ToList();
            var providers = new Dictionary<Guid, OnDemandMetadataProvider>();
            var store = api.Addons.Plugins.OfType<LibraryPlugin>().FirstOrDefault(p => p.Id == game.PluginId);
            GameMetadata storeData = null;
            bool storeAsked = false;
            var args = new GetMetadataFieldArgs();
            var changes = new List<Action<Game>>();
            // A game that never had metadata gets the chosen art; otherwise only missing art is added.
            bool fresh = string.IsNullOrWhiteSpace(game.Description);

            Func<GameMetadata> fromStore = () =>
            {
                if (!storeAsked && store == null)
                {
                    storeAsked = true;
                    storeData = SteamStoreMetadata.Get(game.GameId);
                }
                else if (!storeAsked)
                {
                    storeAsked = true;
                    try
                    {
                        using (var downloader = store.GetMetadataDownloader())
                            storeData = downloader?.GetMetadata(game);
                    }
                    catch (Exception ex) { LogManager.GetLogger().Warn(ex, "Store metadata failed for " + game.Name); }
                }
                return storeData;
            };

            // Returns the first value the configured sources give for one field.
            Func<string, MetadataField, Func<GameMetadata, object>, Func<OnDemandMetadataProvider, object>, object> first =
                (name, field, fromData, fromProvider) =>
            {
                var setting = ReadSetting(api, name);
                if (!setting.Import) return null;
                var sources = setting.Sources.Where(s => s == Guid.Empty || plugins.Any(p => p.Id == s)).ToList();
                if (sources.Count == 0) sources = new[] { Guid.Empty }.Concat(plugins.Select(p => p.Id)).ToList();
                foreach (var source in sources)
                {
                    try
                    {
                        object value = null;
                        if (source == Guid.Empty)
                        {
                            var data = fromStore();
                            if (data != null) value = fromData(data);
                        }
                        else
                        {
                            var plugin = plugins.First(p => p.Id == source);
                            if (plugin.SupportedFields?.Contains(field) != true) continue;
                            OnDemandMetadataProvider provider;
                            if (!providers.TryGetValue(source, out provider))
                                providers[source] = provider = plugin.GetMetadataProvider(new MetadataRequestOptions(game, true));
                            if (provider?.AvailableFields?.Contains(field) != true) continue;
                            value = fromProvider(provider);
                        }
                        var text = value as string;
                        var list = value as System.Collections.IEnumerable;
                        if (value == null || (text != null && text.Trim().Length == 0)) continue;
                        if (text == null && list != null && !list.GetEnumerator().MoveNext()) continue;
                        return value;
                    }
                    catch (Exception ex) { LogManager.GetLogger().Warn(ex, name + " failed for " + game.Name); }
                }
                return null;
            };

            var description = first("Description", MetadataField.Description, d => d.Description, p => p.GetDescription(args)) as string;
            if (description != null) changes.Add(g => { if (string.IsNullOrWhiteSpace(g.Description)) g.Description = description; });

            var date = first("ReleaseDate", MetadataField.ReleaseDate, d => d.ReleaseDate, p => p.GetReleaseDate(args));
            if (date != null) changes.Add(g => { if (g.ReleaseDate == null) g.ReleaseDate = (ReleaseDate)date; });

            var critic = first("CriticScore", MetadataField.CriticScore, d => d.CriticScore, p => p.GetCriticScore(args));
            if (critic != null) changes.Add(g => { if (g.CriticScore == null) g.CriticScore = (int)critic; });

            var community = first("CommunityScore", MetadataField.CommunityScore, d => d.CommunityScore, p => p.GetCommunityScore(args));
            if (community != null) changes.Add(g => { if (g.CommunityScore == null) g.CommunityScore = (int)community; });

            var size = first("InstallSize", MetadataField.InstallSize, d => d.InstallSize, p => p.GetInstallSize(args));
            if (size != null) changes.Add(g => { if (g.InstallSize == null) g.InstallSize = (ulong)size; });

            Func<string, MetadataField, Func<GameMetadata, IEnumerable<MetadataProperty>>,
                Func<OnDemandMetadataProvider, IEnumerable<MetadataProperty>>, List<MetadataProperty>> props =
                (name, field, fromData, fromProvider) =>
                    (first(name, field, d => fromData(d), p => fromProvider(p)) as IEnumerable<MetadataProperty>)?.ToList();

            var genres = props("Genre", MetadataField.Genres, d => d.Genres, p => p.GetGenres(args));
            if (genres != null) changes.Add(g => { if (Empty(g.GenreIds)) g.GenreIds = api.Database.Genres.Add(genres).Select(x => x.Id).ToList(); });

            var developers = props("Developer", MetadataField.Developers, d => d.Developers, p => p.GetDevelopers(args));
            if (developers != null) changes.Add(g => { if (Empty(g.DeveloperIds)) g.DeveloperIds = api.Database.Companies.Add(developers).Select(x => x.Id).ToList(); });

            var publishers = props("Publisher", MetadataField.Publishers, d => d.Publishers, p => p.GetPublishers(args));
            if (publishers != null) changes.Add(g => { if (Empty(g.PublisherIds)) g.PublisherIds = api.Database.Companies.Add(publishers).Select(x => x.Id).ToList(); });

            var tags = props("Tag", MetadataField.Tags, d => d.Tags, p => p.GetTags(args));
            if (tags != null) changes.Add(g => { if (Empty(g.TagIds)) g.TagIds = api.Database.Tags.Add(tags).Select(x => x.Id).ToList(); });

            var features = props("Feature", MetadataField.Features, d => d.Features, p => p.GetFeatures(args));
            if (features != null) changes.Add(g => { if (Empty(g.FeatureIds)) g.FeatureIds = api.Database.Features.Add(features).Select(x => x.Id).ToList(); });

            var series = props("Series", MetadataField.Series, d => d.Series, p => p.GetSeries(args));
            if (series != null) changes.Add(g => { if (Empty(g.SeriesIds)) g.SeriesIds = api.Database.Series.Add(series).Select(x => x.Id).ToList(); });

            var ages = props("AgeRating", MetadataField.AgeRating, d => d.AgeRatings, p => p.GetAgeRatings(args));
            if (ages != null) changes.Add(g => { if (Empty(g.AgeRatingIds)) g.AgeRatingIds = api.Database.AgeRatings.Add(ages).Select(x => x.Id).ToList(); });

            var regions = props("Region", MetadataField.Region, d => d.Regions, p => p.GetRegions(args));
            if (regions != null) changes.Add(g => { if (Empty(g.RegionIds)) g.RegionIds = api.Database.Regions.Add(regions).Select(x => x.Id).ToList(); });

            var links = (first("Links", MetadataField.Links, d => d.Links, p => p.GetLinks(args)) as IEnumerable<Link>)?.ToList();
            if (links != null) changes.Add(g =>
            {
                var all = g.Links == null ? new List<Link>() : g.Links.ToList();
                all.AddRange(links.Where(l => l?.Url != null && !all.Any(o =>
                    string.Equals(o.Url?.TrimEnd('/'), l.Url.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))));
                g.Links = new System.Collections.ObjectModel.ObservableCollection<Link>(all);
            });

            // Art from the configured source replaces the cover taken from Steam's cache.
            var cover = Store(api, game.Id, first("CoverImage", MetadataField.CoverImage, d => d.CoverImage, p => p.GetCoverImage(args)) as MetadataFile);
            if (cover != null) changes.Add(g => { if (fresh || string.IsNullOrEmpty(g.CoverImage)) g.CoverImage = cover; });

            var background = Store(api, game.Id, first("BackgroundImage", MetadataField.BackgroundImage, d => d.BackgroundImage, p => p.GetBackgroundImage(args)) as MetadataFile);
            if (background != null) changes.Add(g => { if (fresh || string.IsNullOrEmpty(g.BackgroundImage)) g.BackgroundImage = background; });

            var icon = Store(api, game.Id, first("Icon", MetadataField.Icon, d => d.Icon, p => p.GetIcon(args)) as MetadataFile);
            if (icon != null) changes.Add(g => { if (fresh || string.IsNullOrEmpty(g.Icon)) g.Icon = icon; });

            foreach (var provider in providers.Values)
            {
                try { provider?.Dispose(); } catch { }
            }
            if (changes.Count == 0) return;

            api.MainView.UIDispatcher.Invoke(new Action(() =>
            {
                var live = api.Database.Games.Get(game.Id);
                if (live == null) return;
                foreach (var change in changes) change(live);
                api.Database.Games.Update(live);
            }));
        }

        private static bool Empty<T>(ICollection<T> list)
        {
            return list == null || list.Count == 0;
        }

        private static string Store(IPlayniteAPI api, Guid gameId, MetadataFile file)
        {
            if (file == null) return null;
            string temp = null;
            try
            {
                var path = file.Path;
                bool web = path != null && path.StartsWith("http", StringComparison.OrdinalIgnoreCase);
                if (file.HasContent || web)
                {
                    var ext = Path.GetExtension(file.HasContent ? file.FileName ?? "" : new Uri(path).AbsolutePath);
                    temp = Path.Combine(Path.GetTempPath(), "pgo_" + Guid.NewGuid().ToString("N") + (ext.Length > 1 ? ext : ".jpg"));
                    if (file.HasContent) File.WriteAllBytes(temp, file.Content);
                    else
                    {
                        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                        using (var client = new WebClient()) client.DownloadFile(path, temp);
                    }
                    path = temp;
                }
                return string.IsNullOrEmpty(path) || !File.Exists(path) ? null : api.Database.AddFile(path, gameId);
            }
            catch (Exception ex)
            {
                LogManager.GetLogger().Warn(ex, "Could not download an image.");
                return null;
            }
            finally
            {
                if (temp != null) { try { File.Delete(temp); } catch { } }
            }
        }
    }
}
