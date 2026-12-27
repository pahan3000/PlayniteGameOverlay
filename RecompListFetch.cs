using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Playnite.SDK;

namespace PlayniteGameOverlay
{
    /// <summary>
    /// Downloads a RecompNite port's achievement list so RecompLauncher need not be opened. Asks without signing in
    /// first; if refused, uses the sign-in RecompLauncher saved on this PC. Only reads: the token goes to
    /// recompstore.com alone, is never logged or copied, and no unlocks are sent.
    /// </summary>
    internal static class RecompListFetch
    {
        private const string Api = "https://recompstore.com/api/ach.php?a=list&game=";

        /// <summary>The extension data folder; set when the plugin starts.</summary>
        public static string DataDir;

        private static string Folder(string dataDir)
        {
            return Path.Combine(dataDir, "PlayniteGameOverlay_recomp", "lists");
        }

        /// <summary>The downloaded list, or null.</summary>
        public static string Saved(string appId)
        {
            if (DataDir == null || !Safe(appId)) return null;
            string file = Path.Combine(Folder(DataDir), appId + ".json");
            return File.Exists(file) ? file : null;
        }

        private static bool Safe(string appId)
        {
            return !string.IsNullOrEmpty(appId) && appId.All(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.');
        }

        /// <summary>A list entry's picture as a full address; null for built-in names and formats WPF can't draw.</summary>
        public static string IconUrl(JsonElement achievement)
        {
            JsonElement value;
            if (achievement.ValueKind != JsonValueKind.Object || !achievement.TryGetProperty("icon", out value) ||
                value.ValueKind != JsonValueKind.String) return null;
            string icon = value.GetString().Trim();
            if (!icon.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) return null;
            if (icon.StartsWith("/media/ach/") && !icon.Contains("..")) return "https://recomplauncher.com" + icon;
            return icon.StartsWith("https://") ? icon : null;
        }

        /// <summary>Downloads at most once a day per game. Blocks, so call it off the UI thread. Never throws.</summary>
        public static void Ensure(string appId)
        {
            if (DataDir == null || !Safe(appId)) return;
            try
            {
                string file = Path.Combine(Folder(DataDir), appId + ".json");
                string tried = file + ".tried";
                if (Fresh(file) || Fresh(tried)) return;
                Directory.CreateDirectory(Folder(DataDir));

                int code;
                string body = Get(appId, null, out code);
                if (code == 401 || code == 403)
                {
                    string token = Token();
                    if (token != null) body = Get(appId, token, out code);
                    else LogManager.GetLogger().Info("Achievement list needs a RecompLauncher sign-in: " + appId);
                }

                if (code == 200 && body != null)
                    using (var doc = JsonDocument.Parse(body))
                    {
                        JsonElement list;
                        if (doc.RootElement.TryGetProperty("list", out list) && list.ValueKind == JsonValueKind.Object)
                        {
                            File.WriteAllText(file, list.GetRawText());
                            return;
                        }
                    }
                LogManager.GetLogger().Info("No achievement list for " + appId + " (HTTP " + code + ")");
                // no list, or no sign-in yet: ask again in a while, but sooner if it was the sign-in
                if (code == 404) File.WriteAllText(tried, "");
            }
            catch (Exception ex) { LogManager.GetLogger().Warn(ex, "Could not download the achievement list of " + appId); }
        }

        private static bool Fresh(string file)
        {
            return File.Exists(file) && DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < TimeSpan.FromDays(1);
        }

        private static string Get(string appId, string token, out int code)
        {
            code = 0;
            try { ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; } catch { }
            var request = (HttpWebRequest)WebRequest.Create(Api + Uri.EscapeDataString(appId));
            request.Timeout = 15000;
            request.AllowAutoRedirect = false; // the token must not follow anywhere else
            request.UserAgent = "PlayniteGameOverlay";
            if (token != null) request.Headers["X-RL-Token"] = token;
            try
            {
                using (var response = (HttpWebResponse)request.GetResponse())
                using (var reader = new StreamReader(response.GetResponseStream()))
                {
                    code = (int)response.StatusCode;
                    return reader.ReadToEnd();
                }
            }
            catch (WebException ex)
            {
                var response = ex.Response as HttpWebResponse;
                if (response != null) { code = (int)response.StatusCode; response.Close(); }
                return null;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Credential
        {
            public int Flags, Type;
            public IntPtr TargetName, Comment;
            public long LastWritten;
            public int BlobSize;
            public IntPtr Blob;
            public int Persist, AttributeCount;
            public IntPtr Attributes, TargetAlias, UserName;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern bool CredReadW(string target, int type, int flags, out IntPtr credential);

        [DllImport("advapi32.dll")]
        private static extern void CredFree(IntPtr buffer);

        /// <summary>RecompLauncher's saved sign-in (Windows Credential Manager), or null.</summary>
        private static string Token()
        {
            IntPtr pointer;
            if (!CredReadW("RecompLauncher/account", 1, 0, out pointer)) return null;
            try
            {
                var c = (Credential)Marshal.PtrToStructure(pointer, typeof(Credential));
                if (c.Blob == IntPtr.Zero || c.BlobSize <= 0) return null;
                var bytes = new byte[c.BlobSize];
                Marshal.Copy(c.Blob, bytes, 0, c.BlobSize);
                return Encoding.UTF8.GetString(bytes);
            }
            finally { CredFree(pointer); }
        }
    }
}
