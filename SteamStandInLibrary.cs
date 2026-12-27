using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Playnite.SDK;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;

namespace PlayniteGameOverlay
{
    /// <summary>
    /// Gives imported games the library name "Steam" when the Steam library add-on is not installed or is
    /// disabled. Turned off (abstract, so Playnite does not create it): in a GenericPlugin extension it crashes
    /// the Add-ons window (F9), which casts every plugin of the extension to GenericPlugin. It imports nothing: that
    /// is SteamLibraryImport's job.
    /// </summary>
    public abstract class SteamStandInLibrary : LibraryPlugin
    {
        private readonly Guid id;
        private readonly string name;

        public SteamStandInLibrary(IPlayniteAPI api) : base(api)
        {
            // Two plugins with one id would shut out whichever loads second, so step aside for the real one.
            bool real = RealAddonEnabled(api);
            id = real ? new Guid("5F0C2B7E-8A4D-4E57-9C1B-2D6A0F3E7B11") : SteamInstantPlay.SteamPluginId;
            name = real ? "Steam (stand-in, unused)" : "Steam";
            Properties = new LibraryPluginProperties();
        }

        public override Guid Id { get { return id; } }

        public override string Name { get { return name; } }

        public override LibraryMetadataProvider GetMetadataDownloader()
        {
            return new Metadata();
        }

        private sealed class Metadata : LibraryMetadataProvider
        {
            public override GameMetadata GetMetadata(Game game)
            {
                return SteamStoreMetadata.Get(game.GameId);
            }
        }

        private static bool RealAddonEnabled(IPlayniteAPI api)
        {
            try
            {
                var installed = new[] { api.Paths.ConfigurationPath, api.Paths.ApplicationPath }
                    .Any(root => File.Exists(Path.Combine(root, "Extensions", "SteamLibrary_Builtin", "extension.yaml")));
                if (!installed) return false;

                var config = Path.Combine(api.Paths.ConfigurationPath, "config.json");
                using (var doc = JsonDocument.Parse(File.ReadAllText(config)))
                {
                    JsonElement disabled;
                    return !(doc.RootElement.TryGetProperty("DisabledPlugins", out disabled) &&
                             disabled.ValueKind == JsonValueKind.Array &&
                             disabled.EnumerateArray().Any(a => a.GetString() == "SteamLibrary_Builtin"));
                }
            }
            catch (Exception ex)
            {
                LogManager.GetLogger().Warn(ex, "Could not check for the Steam library add-on.");
                return true;   // unsure: never risk shutting the real add-on out
            }
        }
    }
}
