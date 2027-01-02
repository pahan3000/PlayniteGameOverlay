// Proxy DLL (dxgi, version, winmm or winhttp, picked by file name): makes the game believe the NVIDIA card has less VRAM.
#include <windows.h>
#include <dxgi1_6.h>
#include <cstdio>
#include "forward.inc"
#include "vram_ask.h"

static HMODULE real; // system dxgi.dll
static UINT64 limitBytes = 4096ull << 20;
static char dir[MAX_PATH];
static bool dxvk; // the game folder has DXVK's dxgi.dll

// DXVK reports an NVIDIA card as AMD by default
static bool Ours(UINT vendor) { return vendor == 0x10DE || (dxvk && vendor == 0x1002); }

static void Log(const char* text, UINT64 a = 0, UINT64 b = 0) {
    char path[MAX_PATH + 32];
    snprintf(path, sizeof path, "%svramfix.log", dir);
    if (FILE* f = fopen(path, "a")) {
        fprintf(f, "%s %llu %llu\n", text, (unsigned long long)a, (unsigned long long)b);
        fclose(f);
    }
}

typedef HRESULT (STDMETHODCALLTYPE* DescFn)(void*, void*);
typedef HRESULT (STDMETHODCALLTYPE* MemFn)(void*, UINT, DXGI_MEMORY_SEGMENT_GROUP, DXGI_QUERY_VIDEO_MEMORY_INFO*);
static DescFn oDesc, oDesc1, oDesc2, oDesc3;
static MemFn oMem;

// All DXGI_ADAPTER_DESC versions start with the same fields
static void Shrink(void* out) {
    DXGI_ADAPTER_DESC* d = (DXGI_ADAPTER_DESC*)out;
    if (Ours(d->VendorId) && d->DedicatedVideoMemory > limitBytes)
        d->DedicatedVideoMemory = (SIZE_T)limitBytes;
}
#define DESC_HOOK(N) static HRESULT STDMETHODCALLTYPE hDesc##N(void* self, void* out) { \
    HRESULT hr = oDesc##N(self, out); if (SUCCEEDED(hr)) Shrink(out); return hr; }
DESC_HOOK() DESC_HOOK(1) DESC_HOOK(2) DESC_HOOK(3)

static HRESULT STDMETHODCALLTYPE hMem(void* self, UINT node, DXGI_MEMORY_SEGMENT_GROUP group, DXGI_QUERY_VIDEO_MEMORY_INFO* info) {
    HRESULT hr = oMem(self, node, group, info);
    DXGI_ADAPTER_DESC d;
    if (FAILED(hr) || group != DXGI_MEMORY_SEGMENT_GROUP_LOCAL) return hr;
    if (FAILED(oDesc(self, &d)) || !Ours(d.VendorId)) return hr;
    static LONG once = 0;
    if (!InterlockedExchange(&once, 1)) Log("game asked for budget: real, reported (MB)", info->Budget >> 20,
                                            (info->Budget < limitBytes ? info->Budget : limitBytes) >> 20);
    // a game that goes over the limit is asked for less until it is back under
    static VramAsk ask;
    static SRWLOCK lock = SRWLOCK_INIT;
    static UINT64 logged = 0;
    static int lines = 0;
    AcquireSRWLockExclusive(&lock);
    // the highest use seen, which the overlay reads after the game
    static UINT64 peak = 0;
    if (info->CurrentUsage >= peak + (128ull << 20)) {
        peak = info->CurrentUsage;
        Log("peak use, limit (MB)", peak >> 20, limitBytes >> 20);
    }
    UINT64 told = ask.told(limitBytes, info->Budget, info->CurrentUsage, GetTickCount64() / 1000.0);
    if ((told > logged ? told - logged : logged - told) >= (256ull << 20) && lines < 200) {
        logged = told;
        lines++;
        Log("game uses, told budget (MB)", info->CurrentUsage >> 20, told >> 20);
    }
    ReleaseSRWLockExclusive(&lock);
    info->Budget = told;
    if (info->AvailableForReservation > limitBytes / 2) info->AvailableForReservation = limitBytes / 2;
    return hr;
}

template <class T> static void Patch(void* object, int slot, T hook, T& original) {
    void** table = *(void***)object;
    if (table[slot] == (void*)hook) return;
    DWORD old;
    if (!VirtualProtect(&table[slot], sizeof(void*), PAGE_READWRITE, &old)) return;
    original = (T)table[slot];
    table[slot] = (void*)hook;
    VirtualProtect(&table[slot], sizeof(void*), old, &old);
}

static void HookAdapters(void* factory) {
    IDXGIFactory1* f = nullptr;
    if (FAILED(((IUnknown*)factory)->QueryInterface(__uuidof(IDXGIFactory1), (void**)&f))) return;
    IDXGIAdapter1* a = nullptr;
    for (UINT i = 0; f->EnumAdapters1(i, &a) == S_OK; i++) {
        Patch(a, 8, (DescFn)hDesc, oDesc);
        Patch(a, 10, (DescFn)hDesc1, oDesc1);
        IUnknown* x = nullptr;
        if (SUCCEEDED(a->QueryInterface(__uuidof(IDXGIAdapter2), (void**)&x))) { Patch(x, 11, (DescFn)hDesc2, oDesc2); x->Release(); }
        if (SUCCEEDED(a->QueryInterface(__uuidof(IDXGIAdapter3), (void**)&x))) { Patch(x, 14, (MemFn)hMem, oMem); x->Release(); }
        if (SUCCEEDED(a->QueryInterface(__uuidof(IDXGIAdapter4), (void**)&x))) { Patch(x, 18, (DescFn)hDesc3, oDesc3); x->Release(); }
        a->Release();
    }
    f->Release();
}

static HMODULE System32(const char* name) {
    char path[MAX_PATH + 64];
    GetSystemDirectoryA(path, MAX_PATH);
    strcat(path, "\\");
    strcat(path, name);
    return LoadLibraryA(path);
}

template <class... A> static HRESULT Create(const char* name, void** out, A... args) {
    if (!real) real = System32("dxgi.dll");
    typedef HRESULT (WINAPI* Fn)(A..., void**);
    Fn fn = (Fn)(void*)GetProcAddress(real, name);
    if (!fn) return E_FAIL;
    HRESULT hr = fn(args..., out);
    if (SUCCEEDED(hr) && out && *out) HookAdapters(*out);
    return hr;
}
extern "C" HRESULT WINAPI CreateDXGIFactory(REFIID id, void** out) { return Create<REFIID>("CreateDXGIFactory", out, id); }
extern "C" HRESULT WINAPI CreateDXGIFactory1(REFIID id, void** out) { return Create<REFIID>("CreateDXGIFactory1", out, id); }
extern "C" HRESULT WINAPI CreateDXGIFactory2(UINT flags, REFIID id, void** out) { return Create<UINT, REFIID>("CreateDXGIFactory2", out, flags, id); }

// Loaded under another name: the game never calls our DXGI exports,
// so patch the adapters ourselves. The vtables are shared with whatever factory the game makes.
static DWORD WINAPI HookNow(LPVOID) {
    // Hook the DXGI the game uses: with DXVK that is the one in its folder, not the system one.
    if (dxvk) {
        char path[MAX_PATH + 32];
        snprintf(path, sizeof path, "%sdxgi.dll", dir);
        real = LoadLibraryA(path);
    }
    void* factory = nullptr;
    if (SUCCEEDED(Create<REFIID>("CreateDXGIFactory1", &factory, __uuidof(IDXGIFactory1))) && factory) {
        ((IUnknown*)factory)->Release();
        Log("hooked the adapters");
    } else Log("could not hook the adapters");
    return 0;
}

BOOL WINAPI DllMain(HINSTANCE self, DWORD reason, LPVOID) {
    if (reason != DLL_PROCESS_ATTACH) return TRUE;
    DisableThreadLibraryCalls(self);
    GetModuleFileNameA(self, dir, MAX_PATH);
    char* slash = strrchr(dir, '\\');
    if (!slash) return FALSE;
    char name[MAX_PATH];
    strcpy(name, slash + 1);
    slash[1] = 0;
    // forward every call to the system DLL we are standing in for
    HMODULE own = System32(name);
    if (!own) return FALSE;
    ResolveForwards(own);
    bool isDxgi = _stricmp(name, "dxgi.dll") == 0;
    if (isDxgi) real = own;
    char path[MAX_PATH + 32];
    snprintf(path, sizeof path, "%svramfix.txt", dir);
    if (FILE* f = fopen(path, "r")) {
        unsigned mb = 0, local = 0;
        if (fscanf(f, "%u %u", &mb, &local) >= 1 && mb >= 1024) limitBytes = (UINT64)mb << 20;
        dxvk = local == 1;
        fclose(f);
    }
    Log("loaded, limit (MB)", limitBytes >> 20);
    if (!isDxgi)
        if (HANDLE t = CreateThread(nullptr, 0, HookNow, nullptr, 0, nullptr)) CloseHandle(t);
    return TRUE;
}
