/* Pad-Gate XInput proxy. Dropped into a game's folder as xinput1_4.dll / xinput1_3.dll / xinput9_1_0.dll.
 * Forwards everything to the real DLL in the system folder, except that while the overlay is open (shared mapping
 * written by PlayniteGameOverlay) it reports a controller with nothing pressed and, if asked, stops rumble.
 * Mapping "Local\PlayniteGameOverlay.PadGate.v1" (int64 slots): [0] 1 = overlay open, [1] heartbeat (GetTickCount64),
 * [2] bit 0 = also block rumble while open, bit 1 = block rumble for the whole game (overlay open or not), UTF-16 log folder at byte 64. A stale heartbeat (Playnite gone) means "not gated".
 * The proxy reports back (when the mapping is writable): [3] pid of the process that loaded it, [4] GetTickCount64 of its last
 * XInputGetState, [5] XInputGetState calls so far, [6] GetTickCount64 of the first call seen. Playnite resets [3]..[6] at game start. This
 * is how Playnite learns the proxy is really in use even when it cannot read the game's module list (elevated game, 32/64-bit mismatch).
 * Logging: padgate-proxy.log in that folder (the system temp folder until the mapping is found), appended from inside the
 * game process: what loaded, the first call of each API, gate / rumble changes, and a call-count line every 10 s.
 * Build: see build.sh. */
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdio.h>
#include <stdarg.h>
#include <psapi.h>

#define MAP_NAME L"Local\\PlayniteGameOverlay.PadGate.v1"
#define FRESH_MS 2000
#define ERR_EMPTY 0x10D2

typedef DWORD (WINAPI *F_GetState)(DWORD, void *);
typedef DWORD (WINAPI *F_SetState)(DWORD, void *);
typedef DWORD (WINAPI *F_GetCaps)(DWORD, DWORD, void *);
typedef void  (WINAPI *F_Enable)(BOOL);
typedef DWORD (WINAPI *F_AudioIds)(DWORD, LPWSTR, UINT *, LPWSTR, UINT *);
typedef DWORD (WINAPI *F_Battery)(DWORD, BYTE, void *);
typedef DWORD (WINAPI *F_Keystroke)(DWORD, DWORD, void *);
typedef DWORD (WINAPI *F_DSound)(DWORD, GUID *, GUID *);
typedef DWORD (WINAPI *F_Wait)(DWORD, DWORD, void *);
typedef DWORD (WINAPI *F_Cancel)(DWORD);
typedef DWORD (WINAPI *F_Power)(DWORD);

static HMODULE g_self;
static HMODULE g_real;
static volatile LONGLONG *g_map;
static int g_mapW;
static ULONGLONG g_lastReport;
static ULONGLONG g_lastTry;
static volatile LONG g_bias;
static volatile LONG g_lastGated;
static volatile LONG g_rumbleBlocked[4];
static volatile LONG g_have[4];
static WORD g_vl[4], g_vr[4];

/* ---- logging ---- */
static WCHAR g_logDir[MAX_PATH];
static volatile LONG g_logOff, g_hello, g_idxSeen[4], g_firstOther[12], g_missing, g_mapFailLogged, g_staleLogged;
static volatile LONG g_cGet, g_cSet, g_cGated, g_cKeys, g_cSetBlocked;
static LONG g_lastTotals;
static ULONGLONG g_lastStat;
static char g_tag[40] = "?";
static ULONGLONG g_t0;
static volatile LONG g_modsLogged;

static void LogPath(WCHAR *out)
{
    UINT n = 0; const WCHAR *f = L"padgate-proxy.log"; int i;
    if (!g_logDir[0] && g_map) {
        const WCHAR *p = (const WCHAR *)((const volatile BYTE *)g_map + 64);
        for (i = 0; i < MAX_PATH - 1 && p[i]; i++) g_logDir[i] = p[i];
        g_logDir[i] = 0;
        if (i == MAX_PATH - 1) g_logDir[0] = 0;
    }
    if (g_logDir[0]) {
        for (n = 0; g_logDir[n] && n < MAX_PATH - 1; n++) out[n] = g_logDir[n];
        if (n && out[n - 1] != L'\\') out[n++] = L'\\';
    } else {
        n = GetTempPathW(MAX_PATH, out);
        if (n == 0 || n >= MAX_PATH) { n = 0; }
    }
    for (i = 0; f[i] && n < MAX_PATH + 30; i++) out[n++] = f[i];
    out[n] = 0;
}

static void Log(const char *fmt, ...)
{
    char buf[700], line[800]; WCHAR path[MAX_PATH + 40]; SYSTEMTIME t; va_list ap; int n, m; HANDLE h; DWORD wr; LARGE_INTEGER sz;
    if (g_logOff) return;
    va_start(ap, fmt); n = _vsnprintf(buf, sizeof buf - 1, fmt, ap); va_end(ap);
    if (n < 0 || n > (int)sizeof buf - 1) n = (int)sizeof buf - 1;
    buf[n] = 0;
    GetLocalTime(&t);
    m = _snprintf(line, sizeof line - 3, "%02u:%02u:%02u.%03u [pid %lu %s] %s", t.wHour, t.wMinute, t.wSecond, t.wMilliseconds, (unsigned long)GetCurrentProcessId(), g_tag, buf);
    if (m < 0 || m > (int)sizeof line - 3) m = (int)sizeof line - 3;
    line[m++] = '\r'; line[m++] = '\n';
    LogPath(path);
    h = CreateFileW(path, FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, NULL, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
    if (h == INVALID_HANDLE_VALUE) return;
    if (GetFileSizeEx(h, &sz) && sz.QuadPart > 2 * 1024 * 1024) { g_logOff = 1; CloseHandle(h); return; }
    WriteFile(h, line, (DWORD)m, &wr, NULL);
    CloseHandle(h);
}

#define FIRST(c, ...) do { if (InterlockedIncrement(&(c)) == 1) Log(__VA_ARGS__); } while (0)

static const volatile LONGLONG *Map(void);

static void Hello(void)
{
    WCHAR me[MAX_PATH], exe[MAX_PATH]; const WCHAR *base; DWORD i, n; int k = 0;
    if (InterlockedCompareExchange(&g_hello, 1, 0) != 0) return;
    g_t0 = GetTickCount64();
    n = GetModuleFileNameW(g_self, me, MAX_PATH); if (n >= MAX_PATH) n = 0; me[n] = 0;
    n = GetModuleFileNameW(NULL, exe, MAX_PATH); if (n >= MAX_PATH) n = 0; exe[n] = 0;
    base = me; for (i = 0; me[i]; i++) if (me[i] == L'\\') base = me + i + 1;
    for (i = 0; base[i] && k < (int)sizeof g_tag - 1; i++) g_tag[k++] = base[i] < 128 ? (char)base[i] : '?';
    g_tag[k] = 0;
    Map();   /* open the shared mapping first: it tells where the log goes (before, lines land in %TEMP%) and lets Playnite see this process even if the game never gets a pad */
    Log("proxy v5 loaded by the game: %ls (game exe %ls, %d-bit process)", me, exe, (int)(sizeof(void *) * 8));
}

/* One line, a few seconds after the first call: which input-related modules this game process has loaded. Tells whether the game
 * also reads the pad another way (SDL's HID / raw input drivers, Windows.Gaming.Input, DirectInput, Steam...), which this proxy cannot block. */
static void LogModules(void)
{
    static const char *hints[] = { "sdl", "hid", "dinput", "gaming", "gameinput", "steam", "rawinput", "openvr", "openxr", "xinput", "joy", "pad", "ds4", "dualsense", "libusb", "glfw", "input", "rewired", "xusb", "bthprops", NULL };
    HMODULE mods[1024]; DWORD need = 0, i, n; char line[620], low[96]; int len = 0, h, k, any = 0; WCHAR nm[MAX_PATH];
    if (InterlockedCompareExchange(&g_modsLogged, 1, 0) != 0) return;
    if (!EnumProcessModules(GetCurrentProcess(), mods, sizeof mods, &need)) { Log("could not list this process's modules (error %lu)", (unsigned long)GetLastError()); return; }
    n = need / sizeof(HMODULE); if (n > 1024) n = 1024;
    len = _snprintf(line, sizeof line - 1, "input-related modules loaded in this game (%lu modules in total): ", (unsigned long)n);
    for (i = 0; i < n; i++) {
        DWORD r = GetModuleBaseNameW(GetCurrentProcess(), mods[i], nm, MAX_PATH);
        if (r == 0) continue;
        for (k = 0; k < (int)r && k < 95; k++) low[k] = (nm[k] < 128) ? (char)((nm[k] >= 'A' && nm[k] <= 'Z') ? nm[k] + 32 : nm[k]) : '?';
        low[k] = 0;
        for (h = 0; hints[h]; h++) if (strstr(low, hints[h])) break;
        if (!hints[h]) continue;
        if (len + k + 3 >= (int)sizeof line - 1) { len += _snprintf(line + len, sizeof line - 1 - len, "..."); break; }
        len += _snprintf(line + len, sizeof line - 1 - len, "%s%s", any ? "; " : "", low); any = 1;
    }
    line[len < (int)sizeof line ? len : (int)sizeof line - 1] = 0;
    Log("%s", line);
}

static void Stats(int force)
{
    ULONGLONG now = GetTickCount64(); LONG total;
    if (!g_modsLogged && g_t0 && now - g_t0 > 6000) LogModules();
    if (!force && now - g_lastStat < 10000) return;
    g_lastStat = now;
    total = g_cGet + g_cSet + g_cKeys;
    if (total == g_lastTotals) return;
    g_lastTotals = total;
    Log("calls so far: GetState=%ld (of which %ld returned neutral), SetState=%ld (%ld suppressed), GetKeystroke=%ld", (long)g_cGet, (long)g_cGated, (long)g_cSet, (long)g_cSetBlocked, (long)g_cKeys);
}

static HMODULE Real(void)
{
    WCHAR self[MAX_PATH], path[MAX_PATH + 40];
    const WCHAR *name; DWORD n, i; UINT d;
    if (g_real) return g_real;
    n = GetModuleFileNameW(g_self, self, MAX_PATH);
    if (n == 0 || n >= MAX_PATH) return NULL;
    name = self;
    for (i = 0; i < n; i++) if (self[i] == L'\\' || self[i] == L'/') name = self + i + 1;
    d = GetSystemDirectoryW(path, MAX_PATH);
    if (d == 0 || d >= MAX_PATH) return NULL;
    path[d++] = L'\\';
    for (i = 0; name[i] && d < MAX_PATH + 39; i++) path[d++] = name[i];
    path[d] = 0;
    g_real = LoadLibraryW(path);
    if (g_real) Log("real XInput DLL loaded: %ls", path);
    else Log("FAILED to load the real XInput DLL %ls (error %lu): every call fails until this is fixed", path, (unsigned long)GetLastError());
    return g_real;
}

static FARPROC Fn(const char *name, WORD ordinal)
{
    HMODULE r = Real();
    if (!r) return NULL;
    if (name) { FARPROC p = GetProcAddress(r, name); if (p) return p; }
    if (ordinal) { FARPROC p = GetProcAddress(r, (LPCSTR)(ULONG_PTR)ordinal); if (p) return p; }
    if (g_missing < 12) { InterlockedIncrement(&g_missing); Log("the real DLL has no %s (ordinal %u)", name ? name : "(by ordinal)", (unsigned)ordinal); }
    return NULL;
}

static const volatile LONGLONG *Map(void)
{
    ULONGLONG now; HANDLE h; void *v;
    if (g_map) return g_map;
    now = GetTickCount64();
    if (g_lastTry && now - g_lastTry < 1000) return NULL;
    g_lastTry = now;
    g_mapW = 1;
    h = OpenFileMappingW(FILE_MAP_READ | FILE_MAP_WRITE, FALSE, MAP_NAME);
    if (!h) { g_mapW = 0; h = OpenFileMappingW(FILE_MAP_READ, FALSE, MAP_NAME); }
    if (!h) {
        if (InterlockedCompareExchange(&g_mapFailLogged, 1, 0) == 0)
            Log("shared flag mapping not found (error %lu): Playnite has not created it (pad gate off in settings, or Playnite not running). Input is not gated until it appears; retrying every second", (unsigned long)GetLastError());
        return NULL;
    }
    v = MapViewOfFile(h, g_mapW ? (FILE_MAP_READ | FILE_MAP_WRITE) : FILE_MAP_READ, 0, 0, 0);
    if (!v && g_mapW) { g_mapW = 0; v = MapViewOfFile(h, FILE_MAP_READ, 0, 0, 0); }
    CloseHandle(h);
    g_map = (volatile LONGLONG *)v;
    if (g_map) {
        Log("shared flag mapping opened (overlay flag %ld, rumble flag %ld, %s)", (long)g_map[0], (long)g_map[2], g_mapW ? "writable: reporting to Playnite" : "read-only: cannot report to Playnite");
        if (g_mapW) { g_map[3] = (LONGLONG)GetCurrentProcessId(); InterlockedCompareExchange64((volatile LONGLONG *)&g_map[6], (LONGLONG)GetTickCount64(), 0); }
    }
    else Log("MapViewOfFile on the shared flag mapping failed (error %lu)", (unsigned long)GetLastError());
    return g_map;
}

/* tells Playnite this process polls the pad through the proxy (called on every XInputGetState, throttled) */
static void ReportState(void)
{
    ULONGLONG now;
    if (!g_map || !g_mapW) return;
    now = GetTickCount64();
    if (now - g_lastReport < 250) return;
    g_lastReport = now;
    g_map[3] = (LONGLONG)GetCurrentProcessId();
    g_map[5] = (LONGLONG)g_cGet;
    g_map[4] = (LONGLONG)now;
}

static BOOL Gated(BOOL *rumble)
{
    const volatile LONGLONG *m = Map();
    LONGLONG age; BOOL g;
    *rumble = FALSE;
    if (!m) return FALSE;
    age = (LONGLONG)(GetTickCount64() - (ULONGLONG)m[1]);
    g = (m[0] == 1) && age <= FRESH_MS;
    if (m[0] == 1 && age > FRESH_MS) {
        if (InterlockedCompareExchange(&g_staleLogged, 1, 0) == 0)
            Log("overlay flag is set but Playnite's heartbeat is %ld ms old: treating the overlay as closed", (long)age);
    } else g_staleLogged = 0;
    if (g && (m[2] & 1)) *rumble = TRUE;
    return g;
}

/* bit 1 of slot [2]: the user wants rumble off for the whole game, not just while the overlay is open. Needs a live Playnite (fresh heartbeat). */
static BOOL RumbleAlways(void)
{
    const volatile LONGLONG *m = Map();
    if (!m) return FALSE;
    if ((LONGLONG)(GetTickCount64() - (ULONGLONG)m[1]) > FRESH_MS) return FALSE;
    return (m[2] & 2) != 0;
}

static DWORD DoGetState(DWORD idx, void *st, int ex)
{
    F_GetState f = NULL; DWORD r; BOOL rum, gated; LONG prev; BYTE *b; int i;
    Hello();
    if (ex) f = (F_GetState)Fn(NULL, 100);
    if (!f) f = (F_GetState)Fn("XInputGetState", 0);
    if (!f) return ERROR_DEVICE_NOT_CONNECTED;
    r = f(idx, st);
    InterlockedIncrement(&g_cGet);
    if (idx < 4 && InterlockedIncrement(&g_idxSeen[idx]) == 1)
        Log("first %s for pad %lu -> %s (%lu)", ex ? "XInputGetStateEx" : "XInputGetState", (unsigned long)idx, r == ERROR_SUCCESS ? "connected" : "not connected / error", (unsigned long)r);
    Stats(0);
    Map(); ReportState();   /* report in even when no pad answers */
    if (r != ERROR_SUCCESS) return r;
    gated = Gated(&rum);
    if (gated) InterlockedIncrement(&g_cGated);
    prev = InterlockedExchange(&g_lastGated, gated ? 1 : 0);
    if (prev != (gated ? 1 : 0)) {
        InterlockedIncrement(&g_bias);
        Log("gate %s (overlay flag %ld, rumble block %d)", gated ? "ON: reporting a neutral pad" : "OFF: reporting the real pad", g_map ? (long)g_map[0] : -1L, (int)rum);
    }
    if (st) {
        b = (BYTE *)st;
        if (gated) for (i = 4; i < 16; i++) b[i] = 0;
        *(DWORD *)st += (DWORD)g_bias;   /* a changed packet number makes games re-read the (now neutral / restored) state */
    }
    if (idx < 4) {
        LONG want = ((gated && rum) || RumbleAlways()) ? 1 : 0;
        if (InterlockedExchange(&g_rumbleBlocked[idx], want) != want) {
            F_SetState sf = (F_SetState)Fn("XInputSetState", 0);
            if (sf) {
                WORD v[2] = {0, 0};
                if (want) Log("rumble blocked on pad %lu (motors stopped)", (unsigned long)idx);
                else if (g_have[idx]) Log("rumble restored on pad %lu (left %u, right %u)", (unsigned long)idx, (unsigned)g_vl[idx], (unsigned)g_vr[idx]);
                else Log("rumble block ended on pad %lu (the game had not set any rumble)", (unsigned long)idx);
                if (!want && g_have[idx]) { v[0] = g_vl[idx]; v[1] = g_vr[idx]; }
                sf(idx, v);   /* stop the motors now / give the game's last rumble back */
            }
        }
    }
    return r;
}

DWORD WINAPI XInputGetState(DWORD idx, void *st) { return DoGetState(idx, st, 0); }
DWORD WINAPI XInputGetStateEx(DWORD idx, void *st) { return DoGetState(idx, st, 1); }

DWORD WINAPI XInputSetState(DWORD idx, void *vib)
{
    F_SetState f; BOOL rum, gated;
    Hello();
    f = (F_SetState)Fn("XInputSetState", 0);
    if (!f) return ERROR_DEVICE_NOT_CONNECTED;
    InterlockedIncrement(&g_cSet);
    if (!vib) return f(idx, vib);
    if (idx < 4) { g_vl[idx] = ((WORD *)vib)[0]; g_vr[idx] = ((WORD *)vib)[1]; g_have[idx] = 1; }
    FIRST(g_firstOther[0], "first XInputSetState (pad %lu, left %u, right %u): the game uses XInput rumble", (unsigned long)idx, (unsigned)((WORD *)vib)[0], (unsigned)((WORD *)vib)[1]);
    Stats(0);
    gated = Gated(&rum);
    if ((gated && rum) || RumbleAlways()) {
        WORD z[2] = {0, 0};
        if (InterlockedIncrement(&g_cSetBlocked) == 1) Log("XInputSetState suppressed (rumble disabled; overlay %s) (pad %lu asked for left %u, right %u)", gated ? "open" : "closed", (unsigned long)idx, (unsigned)((WORD *)vib)[0], (unsigned)((WORD *)vib)[1]);
        return f(idx, z);
    }
    return f(idx, vib);
}

DWORD WINAPI XInputGetKeystroke(DWORD idx, DWORD res, void *ks)
{
    F_Keystroke f; BOOL rum; DWORD r;
    Hello();
    f = (F_Keystroke)Fn("XInputGetKeystroke", 0);
    if (!f) return ERROR_DEVICE_NOT_CONNECTED;
    InterlockedIncrement(&g_cKeys);
    FIRST(g_firstOther[1], "first XInputGetKeystroke (pad %lu): the game reads button events", (unsigned long)idx);
    r = f(idx, res, ks);
    if (r == ERROR_SUCCESS && Gated(&rum)) return ERR_EMPTY;   /* drained, not delivered */
    return r;
}

DWORD WINAPI XInputGetCapabilities(DWORD idx, DWORD flags, void *caps)
{ F_GetCaps f; Hello(); FIRST(g_firstOther[2], "first XInputGetCapabilities (pad %lu)", (unsigned long)idx); f = (F_GetCaps)Fn("XInputGetCapabilities", 0); return f ? f(idx, flags, caps) : ERROR_DEVICE_NOT_CONNECTED; }

void WINAPI XInputEnable(BOOL enable)
{ F_Enable f; Hello(); FIRST(g_firstOther[3], "first XInputEnable(%d)", (int)enable); f = (F_Enable)Fn("XInputEnable", 0); if (f) f(enable); }

DWORD WINAPI XInputGetAudioDeviceIds(DWORD idx, LPWSTR a, UINT *an, LPWSTR b, UINT *bn)
{ F_AudioIds f = (F_AudioIds)Fn("XInputGetAudioDeviceIds", 0); return f ? f(idx, a, an, b, bn) : ERROR_CALL_NOT_IMPLEMENTED; }

DWORD WINAPI XInputGetBatteryInformation(DWORD idx, BYTE type, void *info)
{ F_Battery f; Hello(); FIRST(g_firstOther[4], "first XInputGetBatteryInformation (pad %lu)", (unsigned long)idx); f = (F_Battery)Fn("XInputGetBatteryInformation", 0); return f ? f(idx, type, info) : ERROR_DEVICE_NOT_CONNECTED; }

DWORD WINAPI XInputGetDSoundAudioDeviceGuids(DWORD idx, GUID *r, GUID *c)
{ F_DSound f = (F_DSound)Fn("XInputGetDSoundAudioDeviceGuids", 0); return f ? f(idx, r, c) : ERROR_CALL_NOT_IMPLEMENTED; }

DWORD WINAPI XInputWaitForGuideButton(DWORD idx, DWORD flags, void *x)
{ F_Wait f = (F_Wait)Fn(NULL, 101); return f ? f(idx, flags, x) : ERROR_CALL_NOT_IMPLEMENTED; }

DWORD WINAPI XInputCancelGuideButtonWait(DWORD idx)
{ F_Cancel f = (F_Cancel)Fn(NULL, 102); return f ? f(idx) : ERROR_CALL_NOT_IMPLEMENTED; }

DWORD WINAPI XInputPowerOffController(DWORD idx)
{ F_Power f = (F_Power)Fn(NULL, 103); return f ? f(idx) : ERROR_CALL_NOT_IMPLEMENTED; }

BOOL WINAPI DllMain(HINSTANCE h, DWORD reason, LPVOID reserved)
{
    (void)reserved;
    if (reason == DLL_PROCESS_ATTACH) { g_self = (HMODULE)h; DisableThreadLibraryCalls(h); }
    else if (reason == DLL_PROCESS_DETACH && g_hello) { Stats(1); Log("proxy unloaded"); }
    return TRUE;
}
