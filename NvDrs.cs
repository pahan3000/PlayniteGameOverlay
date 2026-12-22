using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace PlayniteGameOverlay
{
    // Nvidia-Drs: the NVIDIA Control Panel keeps its per-program "Preferred graphics processor" choice in the
    // NVIDIA driver profile database (nvdrsdb0.bin), NOT in the Windows Graphics settings. Some games only
    // listen to that one. This talks to the driver through NVAPI's "DRS" calls and sets
    // "Enable application for Optimus" (SHIM_RENDERING_MODE_ID 0x10F9DC81) = ENABLE (1) for the game's exe.
    // Everything fails soft: no NVIDIA driver / no permission = nothing happens, the reason goes to the activity log.
    // It copies what the NVIDIA Control Panel does itself (checked against a profile it exported):
    //   * a profile per program, named by the full path, holding the program's full lowercase path with "/" separators
    //   * exe already known to a driver profile (e.g. built-in game profiles) -> the setting is added there (previous value remembered)
    internal static class NvDrs
    {
        private const uint SHIM_RENDERING_MODE_ID = 0x10F9DC81;   // "Enable application for Optimus"
        private const uint ShimEnable = 1;                        // SHIM_RENDERING_MODE_ENABLE = High-performance NVIDIA processor
        private const string LegacySharedProfileName = "Playnite Overlay - High-performance GPU"; // earlier build, cleaned up on first run
        private const long MinExeBytes = 3L * 1024 * 1024;        // skip tiny helper/launcher stubs when scanning folders

        // NVAPI struct sizes (all strings are NvAPI_UnicodeString = 2048 UTF-16 chars = 4096 bytes)
        private const int Str = 4096;
        private const int AppV1Size = 8 + 3 * Str;                // version, isPredefined, name, friendly, launcher
        private const int AppV4Size = 8 + 4 * Str + 4 + Str;      // + fileInFolder, flags, commandLine
        private const int ProfileSize = 4 + Str + 16;             // version, name, gpuSupport, isPredefined, nApps, nSettings
        private const int SettingSize = 4 + Str + 20 + 2 * 4100;  // see SetSettingInt
        private const int SettingCurrentValueOffset = 4 + Str + 20 + 4100;

        private const int StatusOk = 0;
        private const int StatusIncompatibleVersion = -9;
        private const int StatusSettingNotFound = -160;
        private const int StatusProfileNameInUse = -164;
        private const int StatusExecutableAlreadyInUse = -167;
        private const int StatusExecutableNotFound = -166;
        private const int StatusInvalidUserPrivilege = -137;

        private static readonly object Gate = new object();
        private static string _dataDir;
        private static bool _tried, _ready;

        private static readonly HashSet<string> Queue = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static bool _flushScheduled;

        // ---- native plumbing -----------------------------------------------------------------
        [DllImport("nvapi64.dll", EntryPoint = "nvapi_QueryInterface", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr QueryInterface64(uint id);
        [DllImport("nvapi.dll", EntryPoint = "nvapi_QueryInterface", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr QueryInterface32(uint id);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnInit();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnCreateSession(out IntPtr session);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnSession(IntPtr session);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnFindApp(IntPtr session, IntPtr name, out IntPtr profile, IntPtr app);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnFindProfile(IntPtr session, IntPtr name, out IntPtr profile);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnCreateProfile(IntPtr session, IntPtr info, out IntPtr profile);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnProfilePtr(IntPtr session, IntPtr profile, IntPtr ptr);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnGetSetting(IntPtr session, IntPtr profile, uint id, IntPtr setting);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnSession2(IntPtr session, IntPtr profile);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnDeleteSetting(IntPtr session, IntPtr profile, uint id);

        private static FnInit _init;
        private static FnCreateSession _createSession;
        private static FnSession _loadSettings, _saveSettings, _destroySession;
        private static FnFindApp _findApp;
        private static FnFindProfile _findProfile;
        private static FnCreateProfile _createProfile;
        private static FnProfilePtr _createApp, _deleteApp, _setSetting;
        private static FnGetSetting _getSetting;
        private static FnDeleteSetting _deleteSetting;
        private static FnSession2 _deleteProfile;

        private static T Get<T>(uint id) where T : class
        {
            IntPtr p = IntPtr.Size == 8 ? QueryInterface64(id) : QueryInterface32(id);
            if (p == IntPtr.Zero) return null;
            return Marshal.GetDelegateForFunctionPointer(p, typeof(T)) as T;
        }

        private static bool Ready()
        {
            if (_tried) return _ready;
            _tried = true;
            try
            {
                _init = Get<FnInit>(0x0150E828);
                if (_init == null || _init() != StatusOk) return false;
                _createSession = Get<FnCreateSession>(0x0694D52E);
                _loadSettings = Get<FnSession>(0x375DBD6B);
                _saveSettings = Get<FnSession>(0xFCBC7E14);
                _destroySession = Get<FnSession>(0xDAD9CFF8);
                _findApp = Get<FnFindApp>(0xEEE566B2);
                _findProfile = Get<FnFindProfile>(0x7E4A9A0B);
                _createProfile = Get<FnCreateProfile>(0xCC176068);
                _createApp = Get<FnProfilePtr>(0x4347A9DE);
                _deleteApp = Get<FnProfilePtr>(0x2C694BC6);
                _setSetting = Get<FnProfilePtr>(0x577DD202);
                _getSetting = Get<FnGetSetting>(0x73BF8338);
                _deleteSetting = Get<FnDeleteSetting>(0xE4A26362);
                _deleteProfile = Get<FnSession2>(0x17093206);
                _ready = _createSession != null && _loadSettings != null && _saveSettings != null && _destroySession != null &&
                         _findApp != null && _findProfile != null && _createProfile != null && _createApp != null &&
                         _deleteApp != null && _setSetting != null && _getSetting != null && _deleteSetting != null && _deleteProfile != null;
            }
            catch (DllNotFoundException) { _ready = false; }   // no NVIDIA driver on this PC
            catch (EntryPointNotFoundException) { _ready = false; }
            catch (Exception ex) { _ready = false; Log("NVAPI init failed: " + ex.Message); }
            return _ready;
        }

        /// <summary>Why the last write did not happen (shown next to the "Apply" button), or empty.</summary>
        public static string LastProblem = "";

        private static void Log(string s) { try { Breadcrumb.Write("[nvdrs] " + s); } catch { } }

        public static void Init(string dataDir) { _dataDir = dataDir; }

        // ---- small marshalling helpers -------------------------------------------------------
        private static IntPtr Alloc(int size)
        {
            IntPtr p = Marshal.AllocHGlobal(size);
            byte[] zero = new byte[size];
            Marshal.Copy(zero, 0, p, size);
            return p;
        }

        private static void PutString(IntPtr buf, int offset, string s)
        {
            if (s == null) s = "";
            if (s.Length > 2047) s = s.Substring(0, 2047);
            for (int i = 0; i < s.Length; i++) Marshal.WriteInt16(buf, offset + i * 2, (short)s[i]);
        }

        private static IntPtr NameBuf(string s)
        {
            IntPtr p = Alloc(Str);
            PutString(p, 0, s);
            return p;
        }

        private static void SetVersion(IntPtr p, int size, int ver) { Marshal.WriteInt32(p, 0, size | (ver << 16)); }

        /// <summary>NVDRS_APPLICATION buffer; the driver wants the newest version it knows, so try V4 and fall back to V1.</summary>
        private static IntPtr NewApp(string name, bool v4)
        {
            IntPtr p = Alloc(v4 ? AppV4Size : AppV1Size);
            SetVersion(p, v4 ? AppV4Size : AppV1Size, v4 ? 4 : 1);
            PutString(p, 8, name);   // applicationName (friendly/launcher stay empty)
            return p;
        }

        private static int FindApp(IntPtr session, string name, out IntPtr profile)
        {
            profile = IntPtr.Zero;
            IntPtr nameBuf = NameBuf(name);
            try
            {
                foreach (bool v4 in new[] { true, false })
                {
                    IntPtr app = NewApp(name, v4);
                    try
                    {
                        int st = _findApp(session, nameBuf, out profile, app);
                        if (st != StatusIncompatibleVersion) return st;
                    }
                    finally { Marshal.FreeHGlobal(app); }
                }
                return StatusIncompatibleVersion;
            }
            finally { Marshal.FreeHGlobal(nameBuf); }
        }

        private static int CreateApp(IntPtr session, IntPtr profile, string name)
        {
            foreach (bool v4 in new[] { true, false })
            {
                IntPtr app = NewApp(name, v4);
                try
                {
                    int st = _createApp(session, profile, app);
                    if (st != StatusIncompatibleVersion) return st;
                }
                finally { Marshal.FreeHGlobal(app); }
            }
            return StatusIncompatibleVersion;
        }

        /// <summary>Current integer value of the setting in this profile, or null when the profile doesn't set it.</summary>
        private static uint? ReadSetting(IntPtr session, IntPtr profile, uint id)
        {
            IntPtr s = Alloc(SettingSize);
            try
            {
                SetVersion(s, SettingSize, 1);
                int st = _getSetting(session, profile, id, s);
                if (st != StatusOk) return null;
                return unchecked((uint)Marshal.ReadInt32(s, SettingCurrentValueOffset));
            }
            finally { Marshal.FreeHGlobal(s); }
        }

        private static int WriteSetting(IntPtr session, IntPtr profile, uint id, uint value)
        {
            IntPtr s = Alloc(SettingSize);
            try
            {
                SetVersion(s, SettingSize, 1);
                Marshal.WriteInt32(s, 4 + Str, unchecked((int)id));      // settingId
                Marshal.WriteInt32(s, 4 + Str + 4, 0);                   // settingType = integer
                Marshal.WriteInt32(s, 4 + Str + 8, 0);                   // location = current profile
                Marshal.WriteInt32(s, SettingCurrentValueOffset, unchecked((int)value));
                return _setSetting(session, profile, s);
            }
            finally { Marshal.FreeHGlobal(s); }
        }

        /// <summary>New profile named like the Control Panel names it (the program's path), or the existing one of that name.</summary>
        private static bool MakeProfile(IntPtr session, string name, out IntPtr profile)
        {
            profile = IntPtr.Zero;
            IntPtr nameBuf = NameBuf(name);
            IntPtr info = Alloc(ProfileSize);
            try
            {
                SetVersion(info, ProfileSize, 1);
                PutString(info, 4, name);
                Marshal.WriteInt32(info, 4 + Str, 7);                    // gpuSupport: GeForce + Quadro + NVS
                int st = _createProfile(session, info, out profile);
                if (st == StatusProfileNameInUse) st = _findProfile(session, nameBuf, out profile);
                if (st != StatusOk) { Log("create profile failed: " + StatusText(st)); return false; }
                return profile != IntPtr.Zero;
            }
            finally { Marshal.FreeHGlobal(info); Marshal.FreeHGlobal(nameBuf); }
        }

        /// <summary>Put the setting on a profile that already owns the exe, remembering the previous value.</summary>
        private static bool SetOnOwner(IntPtr session, IntPtr owner, string key, Dictionary<string, string> track)
        {
            uint? cur = ReadSetting(session, owner, SHIM_RENDERING_MODE_ID);
            if (cur.HasValue && cur.Value == ShimEnable) return false;      // already High-performance
            if (WriteSetting(session, owner, SHIM_RENDERING_MODE_ID, ShimEnable) != StatusOk) return false;
            if (!track.ContainsKey(key)) track[key] = "M|" + (cur.HasValue ? cur.Value.ToString() : "-");
            return true;
        }

        private static string Norm(string exe) { return (exe ?? "").Replace('\\', '/').ToLowerInvariant(); }

        /// <summary>Clean up what the first build wrote (filename entries in one shared profile).</summary>
        private static int DropLegacy(IntPtr session, Dictionary<string, string> track)
        {
            int n = 0;
            foreach (string key in track.Keys.Where(k => k.IndexOf('/') < 0).ToList())
            {
                try
                {
                    string how = track[key];
                    IntPtr owner;
                    if (FindApp(session, key, out owner) == StatusOk && owner != IntPtr.Zero)
                    {
                        if (how == "S")
                        {
                            IntPtr nb = NameBuf(key);
                            try { _deleteApp(session, owner, nb); } finally { Marshal.FreeHGlobal(nb); }
                        }
                        else if (how.StartsWith("M|"))
                        {
                            string prev = how.Substring(2); uint pv;
                            if (prev != "-" && uint.TryParse(prev, out pv)) WriteSetting(session, owner, SHIM_RENDERING_MODE_ID, pv);
                            else _deleteSetting(session, owner, SHIM_RENDERING_MODE_ID);
                        }
                        n++;
                    }
                }
                catch { }
                track.Remove(key);
            }
            if (n > 0)
            {
                IntPtr nameBuf = NameBuf(LegacySharedProfileName);
                try { IntPtr sp; if (_findProfile(session, nameBuf, out sp) == StatusOk && sp != IntPtr.Zero) _deleteProfile(session, sp); }
                finally { Marshal.FreeHGlobal(nameBuf); }
            }
            return n;
        }

        // ---- what we changed (so "off" can undo exactly that) --------------------------------
        // line: c:/path/game.exe|P            profile created by us (removed again on undo)
        //       c:/path/game.exe|M|<prev|->   setting added to a profile that already owned the exe (prev = value before, - = unset)
        //       game.exe|S / game.exe|M|...   entries of the first build (cleaned up by DropLegacy)
        private static string TrackFile()
        {
            try { return string.IsNullOrEmpty(_dataDir) ? null : Path.Combine(_dataDir, "nvdrs_changes.txt"); }
            catch { return null; }
        }

        private static Dictionary<string, string> ReadTrack()
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                string p = TrackFile();
                if (p == null || !File.Exists(p)) return d;
                foreach (var line in File.ReadAllLines(p))
                {
                    int i = line.IndexOf('|');
                    if (i > 0) d[line.Substring(0, i)] = line.Substring(i + 1);
                }
            }
            catch { }
            return d;
        }

        private static void WriteTrack(Dictionary<string, string> d)
        {
            try
            {
                string p = TrackFile();
                if (p == null) return;
                if (d.Count == 0) { if (File.Exists(p)) File.Delete(p); return; }
                Directory.CreateDirectory(Path.GetDirectoryName(p));
                File.WriteAllLines(p, d.Select(kv => kv.Key + "|" + kv.Value).ToArray());
            }
            catch { }
        }

        private static string StatusText(int st)
        {
            return st == StatusInvalidUserPrivilege
                ? "no permission to change the NVIDIA driver profiles (start Playnite as administrator once)"
                : "NVAPI status " + st;
        }

        // ---- public API ----------------------------------------------------------------------
        /// <summary>Queue a game exe; it is written a moment later in one batch (use FlushNow for "before launch").</summary>
        public static void Enqueue(string exe, bool always)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe)) return;
                if (!always && new FileInfo(exe).Length < MinExeBytes) return;
                string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows) ?? "";
                if (win.Length > 0 && exe.StartsWith(win, StringComparison.OrdinalIgnoreCase)) return;
                lock (Gate)
                {
                    Queue.Add(exe);
                    if (_flushScheduled) return;
                    _flushScheduled = true;
                }
                Task.Delay(500).ContinueWith(t => { try { FlushNow(); } catch { } });
            }
            catch { }
        }

        public static int FlushNow()
        {
            List<string> exes;
            lock (Gate)
            {
                exes = Queue.ToList();
                Queue.Clear();
                _flushScheduled = false;
            }
            return exes.Count == 0 ? 0 : Apply(exes);
        }

        public static int Apply(IEnumerable<string> exes)
        {
            int changed = 0;
            lock (Gate)
            {
                IntPtr session = IntPtr.Zero;
                try
                {
                    if (!Ready()) { LastProblem = "No NVIDIA driver found."; return 0; }
                    LastProblem = "";
                    int st = _createSession(out session);
                    if (st != StatusOk) { Log("session failed: " + st); return 0; }
                    st = _loadSettings(session);
                    if (st != StatusOk) { Log("load failed: " + st); return 0; }

                    var track = ReadTrack();
                    changed += DropLegacy(session, track);

                    foreach (string exe in exes.Where(e => !string.IsNullOrWhiteSpace(e)).Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        try
                        {
                            string full = exe.Replace('\\', '/');           // profile name, as typed
                            string key = Norm(exe);                           // program entry, like the Control Panel stores it
                            IntPtr owner;
                            st = FindApp(session, key, out owner);
                            if (st == StatusOk && owner != IntPtr.Zero)
                            {
                                if (SetOnOwner(session, owner, key, track)) changed++;
                            }
                            else if (st == StatusExecutableNotFound)
                            {
                                IntPtr prof;
                                if (!MakeProfile(session, full, out prof)) continue;
                                int cst = CreateApp(session, prof, key);
                                if (cst == StatusOk)
                                {
                                    if (WriteSetting(session, prof, SHIM_RENDERING_MODE_ID, ShimEnable) == StatusOk) { track[key] = "P"; changed++; }
                                }
                                else if (cst == StatusExecutableAlreadyInUse)
                                {
                                    // the driver already knows this exe by name (built-in game profile): use that profile instead
                                    try { _deleteProfile(session, prof); } catch { }
                                    IntPtr byName;
                                    if (FindApp(session, Path.GetFileName(exe), out byName) == StatusOk && byName != IntPtr.Zero)
                                        if (SetOnOwner(session, byName, key, track)) changed++;
                                }
                                else Log("add " + full + ": " + StatusText(cst));
                            }
                            else Log("find " + full + ": " + StatusText(st));
                        }
                        catch (Exception ex) { Log("apply " + exe + " failed: " + ex.Message); }
                    }

                    if (changed > 0)
                    {
                        st = _saveSettings(session);
                        if (st == StatusOk)
                        {
                            WriteTrack(track);
                            Log("driver profile: High-performance NVIDIA processor set for " + changed + " program(s)");
                        }
                        else { LastProblem = "NVIDIA driver profile: " + StatusText(st) + "."; Log("save failed: " + StatusText(st)); changed = 0; }
                    }
                }
                catch (Exception ex) { Log("apply failed: " + ex.Message); changed = 0; }
                finally { try { if (session != IntPtr.Zero) _destroySession(session); } catch { } }
            }
            return changed;
        }

        /// <summary>Undo what Apply did for these programs (only what we changed ourselves). exes == null: everything tracked.</summary>
        public static int Remove(IEnumerable<string> exes, HashSet<string> keepExes = null)
        {
            int changed = 0;
            lock (Gate)
            {
                IntPtr session = IntPtr.Zero;
                try
                {
                    var track = ReadTrack();
                    if (track.Count == 0 || !Ready()) return 0;
                    var keys = exes == null ? track.Keys.ToList()
                        : exes.Select(Norm).Where(k => k.Length > 0 && track.ContainsKey(k)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    if (keepExes != null)
                    {
                        var keep = new HashSet<string>(keepExes.Select(Norm), StringComparer.OrdinalIgnoreCase);
                        keys = keys.Where(k => !keep.Contains(k)).ToList();
                    }

                    if (_createSession(out session) != StatusOk) return 0;
                    if (_loadSettings(session) != StatusOk) return 0;

                    changed += DropLegacy(session, track);

                    foreach (string key in keys)
                    {
                        try
                        {
                            string how;
                            if (!track.TryGetValue(key, out how)) continue;      // legacy entry already handled
                            IntPtr owner;
                            if (FindApp(session, key, out owner) == StatusOk && owner != IntPtr.Zero)
                            {
                                if (how == "P") _deleteProfile(session, owner);
                                else if (how.StartsWith("M|"))
                                {
                                    string prev = how.Substring(2); uint pv;
                                    if (prev != "-" && uint.TryParse(prev, out pv)) WriteSetting(session, owner, SHIM_RENDERING_MODE_ID, pv);
                                    else _deleteSetting(session, owner, SHIM_RENDERING_MODE_ID);
                                }
                                changed++;
                            }
                            track.Remove(key);
                        }
                        catch (Exception ex) { Log("remove " + key + " failed: " + ex.Message); }
                    }

                    if (changed > 0)
                    {
                        int st = _saveSettings(session);
                        if (st != StatusOk) { LastProblem = "NVIDIA driver profile: " + StatusText(st) + "."; Log("save failed: " + StatusText(st)); return 0; }
                        Log("driver profile: reverted " + changed + " program(s)");
                    }
                    WriteTrack(track);
                }
                catch (Exception ex) { Log("remove failed: " + ex.Message); changed = 0; }
                finally { try { if (session != IntPtr.Zero) _destroySession(session); } catch { } }
            }
            return changed;
        }
    }
}
