// The Downloads section: Cheat Engine for everyone, the ray tracing layer for GTX 16xx cards.
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PlayniteGameOverlay
{
    internal static class Downloads
    {
        public static FrameworkElement Create()
        {
            var panel = new StackPanel();
            panel.Children.Add(CheatEngineRow());
            if (RtLayer.Supported)
            {
                panel.Children.Add(new TextBlock { Text = "GTX 16 ray tracing", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 14, 0, 6) });
                panel.Children.Add(RtLayer.CreateDownloads());
            }
            return panel;
        }

        private static Border CheatEngineRow()
        {
            var status = new TextBlock { Opacity = 0.65, TextWrapping = TextWrapping.Wrap };
            var bar = new ProgressBar { Height = 3, Maximum = 100, Margin = new Thickness(0, 6, 0, 0), Visibility = Visibility.Collapsed };
            var get = new Button { MinWidth = 90 };
            var remove = new Button { Content = "Remove", MinWidth = 90, Margin = new Thickness(6, 0, 0, 0) };
            Action show = () =>
            {
                var installed = CheatEngine.Installed();
                bool older = installed != null && installed.Major > 0 && installed < CheatEngine.Latest;
                status.Text = installed == null ? "Not installed. Single player only; decline other programs the installer offers."
                    : "Installed " + installed + (older ? " (update available: " + CheatEngine.Latest + ")" : " (up to date)");
                get.Content = installed == null ? "Install" : older ? "Update" : "Reinstall";
                remove.Visibility = installed == null ? Visibility.Collapsed : Visibility.Visible;
            };
            Func<Func<System.Threading.Tasks.Task>, System.Threading.Tasks.Task> run = async work =>
            {
                get.IsEnabled = remove.IsEnabled = false;
                string error = null;
                try { await work(); }
                catch (Exception ex) { error = ex.Message; }
                bar.Visibility = Visibility.Collapsed;
                get.IsEnabled = remove.IsEnabled = true;
                show();
                if (error != null) status.Text = "Failed: " + error;
            };
            get.Click += async (s, e) => await run(() =>
            {
                status.Text = "Downloading, then the installer opens...";
                bar.Value = 0;
                bar.Visibility = Visibility.Visible;
                return CheatEngine.Install(percent => bar.Dispatcher.BeginInvoke(new Action(() => bar.Value = percent)));
            });
            remove.Click += async (s, e) => await run(CheatEngine.Remove);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            buttons.Children.Add(get);
            buttons.Children.Add(remove);
            var text = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
            text.Children.Add(new TextBlock { Text = "Cheat Engine" });
            text.Children.Add(status);
            text.Children.Add(bar);
            var dock = new DockPanel();
            DockPanel.SetDock(buttons, Dock.Right);
            dock.Children.Add(buttons);
            dock.Children.Add(text);
            var border = new Border { Child = dock };
            border.Loaded += (s, e) =>
            {
                show();
                var style = border.TryFindResource("SettingRow") as Style; // the settings page has it
                if (style != null) border.Style = style;
                else { border.Padding = new Thickness(12); border.BorderBrush = Brushes.DimGray; border.BorderThickness = new Thickness(0, 0, 0, 1); }
            };
            return border;
        }
    }
}
