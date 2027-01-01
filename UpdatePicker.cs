// Updates section: pick any published version, including the nightly build, and install it.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace PlayniteGameOverlay
{
    public partial class OverlaySettingsView
    {
        private const string ReleaseList = "https://api.github.com/repos/pahan3000/PlayniteGameOverlay/releases?per_page=30";
        private bool _versionsLoaded;

        private async void VersionBox_Loaded(object sender, RoutedEventArgs e)
        {
            if (_versionsLoaded) return;
            _versionsLoaded = true;
            try
            {
                var found = await Task.Run(() =>
                {
                    ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                    var list = new List<KeyValuePair<string, string>>();
                    using (var web = new WebClient())
                    {
                        web.Headers[HttpRequestHeader.UserAgent] = "PlayniteOverlay3000";
                        using (var json = JsonDocument.Parse(web.DownloadString(ReleaseList)))
                            foreach (var release in json.RootElement.EnumerateArray())
                                foreach (var asset in release.GetProperty("assets").EnumerateArray())
                                {
                                    if (!asset.GetProperty("name").GetString().EndsWith(".pext", StringComparison.OrdinalIgnoreCase)) continue;
                                    var tag = release.GetProperty("tag_name").GetString();
                                    list.Add(new KeyValuePair<string, string>(tag == "nightly" ? "Nightly build" : tag, asset.GetProperty("browser_download_url").GetString()));
                                    break;
                                }
                    }
                    return list;
                });
                VersionBox.Items.Clear();
                foreach (var version in found) VersionBox.Items.Add(new ComboBoxItem { Content = version.Key, Tag = version.Value });
                if (found.Count > 0) VersionBox.SelectedIndex = 0;
                else ShowUpdateStatus("No downloadable versions are published yet.");
            }
            catch (Exception ex) { _versionsLoaded = false; ShowUpdateStatus("Could not load the versions: " + ex.Message); }
        }

        private async void InstallVersionButton_Click(object sender, RoutedEventArgs e)
        {
            var item = VersionBox.SelectedItem as ComboBoxItem;
            var button = (Button)sender;
            if (item == null) return;
            button.IsEnabled = false;
            ShowUpdateStatus("Downloading...");
            try
            {
                var file = Path.Combine(Path.GetTempPath(), "PlayniteOverlay3000.pext");
                using (var web = new WebClient()) await web.DownloadFileTaskAsync((string)item.Tag, file);
                Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
                ShowUpdateStatus("Downloaded. Confirm the install in Playnite and restart it.");
            }
            catch (Exception ex) { ShowUpdateStatus("Download failed: " + ex.Message); }
            finally { button.IsEnabled = true; }
        }

        private void ShowUpdateStatus(string text)
        {
            UpdateStatusText.Visibility = Visibility.Visible;
            UpdateStatusText.Text = text;
        }
    }
}
