// Cheat Engine: download and run the installer, show its window, close it when the game ends.
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Windows;

namespace PlayniteGameOverlay
{
    public static class CheatEngine
    {
        // Official 7.7 installer, address and hash as listed by the Chocolatey "cheatengine" package.
        private const string Url = "https://d1dj9aohuk02ls.cloudfront.net/f/CheatEngine/2129/CheatEngine77.exe";
        private const string Sha256 = "CF0F4B6002555677984233C95856683959BE83A5DEF3DC12175A8296EB22676B";

        private static bool _opened, _downloading;

        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);

        public static string ButtonText => Find() == null ? "Install Cheat Engine" : "Show Cheat Engine";

        /// <summary>Shows Cheat Engine, or installs it when it is missing.</summary>
        public static async void ShowOrInstall()
        {
            try
            {
                var exe = Find();
                if (exe != null) { Show(exe); return; }
                if (_downloading) return;
                _downloading = true;
                try
                {
                    var file = await Task.Run(() => Download());
                    Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
                }
                finally { _downloading = false; }
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "Cheat Engine"); }
        }

        private static string Find()
        {
            foreach (var root in new[] { Environment.GetEnvironmentVariable("ProgramW6432"), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
            {
                try
                {
                    if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
                    var exe = Directory.GetDirectories(root, "Cheat Engine*").OrderByDescending(d => d)
                        .Select(d => Path.Combine(d, "Cheat Engine.exe")).FirstOrDefault(File.Exists);
                    if (exe != null) return exe;
                }
                catch { }
            }
            return null;
        }

        private static string Download()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var file = Path.Combine(Path.GetTempPath(), "CheatEngine77.exe");
            using (var web = new WebClient()) web.DownloadFile(Url, file);
            using (var sha = SHA256.Create())
            using (var stream = File.OpenRead(file))
                if (BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "") != Sha256)
                    throw new InvalidOperationException("The downloaded installer does not match the expected file, so it was not started.");
            return file;
        }

        private static Process[] Running() => Process.GetProcesses().Where(p =>
            p.ProcessName.StartsWith("cheatengine", StringComparison.OrdinalIgnoreCase) ||
            p.ProcessName.Equals("Cheat Engine", StringComparison.OrdinalIgnoreCase)).ToArray();

        private static void Show(string exe)
        {
            _opened = true;
            foreach (var p in Running())
            {
                var window = p.MainWindowHandle;
                if (window == IntPtr.Zero) continue;
                if (IsIconic(window)) ShowWindow(window, 9); // restore
                SetForegroundWindow(window);
                return;
            }
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe) });
        }

        /// <summary>Only closes a Cheat Engine that was opened or shown from here.</summary>
        public static void GameStopped()
        {
            if (!_opened) return;
            _opened = false;
            foreach (var p in Running())
            {
                try { p.Kill(); }
                catch (Exception ex) { Breadcrumb.Write("Cheat Engine: could not close (Playnite may need to run as administrator): " + ex.Message); }
            }
        }
    }
}
