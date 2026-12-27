// dxgi.dll proxy: makes the game believe the NVIDIA card has less VRAM.
#include <windows.h>
#include <dxgi1_6.h>
#include <cstdio>
#include "forward.inc"

static HMODULE real;
static UINT64 limitBytes = 4096ull << 20;
static char dir[MAX_PATH];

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
    if (d->VendorId == 0x10DE && d->DedicatedVideoMemory > limitBytes)
        d->DedicatedVideoMemory = (SIZE_T)limitBytes;
}
#define DESC_HOOK(N) static HRESULT STDMETHODCALLTYPE hDesc##N(void* self, void* out) { \
    HRESULT hr = oDesc##N(self, out); if (SUCCEEDED(hr)) Shrink(out); return hr; }
DESC_HOOK() DESC_HOOK(1) DESC_HOOK(2) DESC_HOOK(3)

static HRESULT STDMETHODCALLTYPE hMem(void* self, UINT node, DXGI_MEMORY_SEGMENT_GROUP group, DXGI_QUERY_VIDEO_MEMORY_INFO* info) {
    HRESULT hr = oMem(self, node, group, info);
    DXGI_ADAPTER_DESC d;
    if (FAILED(hr) || group != DXGI_MEMORY_SEGMENT_GROUP_LOCAL) return hr;
    if (FAILED(oDesc(self, &d)) || d.VendorId != 0x10DE) return hr;
    static LONG once = 0;
    if (!InterlockedExchange(&once, 1)) Log("game asked for budget: real, reported (MB)", info->Budget >> 20,
                                            (info->Budget < limitBytes ? info->Budget : limitBytes) >> 20);
    if (info->Budget > limitBytes) info->Budget = limitBytes;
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

template <class... A> static HRESULT Create(const char* name, void** out, A... args) {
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

// Loaded under another name (OptiScaler .asi, ReShade .addon64): nothing calls our exports,
// so patch the adapters ourselves. The vtables are shared with whatever factory the game makes.
static DWORD WINAPI HookNow(LPVOID) {
    void* factory = nullptr;
    if (SUCCEEDED(Create<REFIID>("CreateDXGIFactory1", &factory, __uuidof(IDXGIFactory1))) && factory)
        ((IUnknown*)factory)->Release();
    return 0;
}

BOOL WINAPI DllMain(HINSTANCE self, DWORD reason, LPVOID) {
    if (reason != DLL_PROCESS_ATTACH) return TRUE;
    DisableThreadLibraryCalls(self);
    GetModuleFileNameA(self, dir, MAX_PATH);
    if (char* slash = strrchr(dir, '\\')) slash[1] = 0;
    char path[MAX_PATH + 32];
    GetSystemDirectoryA(path, MAX_PATH);
    strcat(path, "\\dxgi.dll");
    real = LoadLibraryA(path);
    if (!real) return FALSE;
    ResolveForwards(real);
    snprintf(path, sizeof path, "%svramfix.txt", dir);
    if (FILE* f = fopen(path, "r")) {
        unsigned mb = 0;
        if (fscanf(f, "%u", &mb) == 1 && mb >= 1024) limitBytes = (UINT64)mb << 20;
        fclose(f);
    }
    Log("loaded, limit (MB)", limitBytes >> 20);
    char self_path[MAX_PATH];
    GetModuleFileNameA(self, self_path, MAX_PATH);
    const char* name = strrchr(self_path, '\\');
    if (name && _stricmp(name + 1, "dxgi.dll") != 0) {
        HMODULE pinned; // ReShade unloads add-ons that do not register
        GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_PIN | GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, (LPCSTR)&HookNow, &pinned);
        if (HANDLE t = CreateThread(nullptr, 0, HookNow, nullptr, 0, nullptr)) CloseHandle(t);
    }
    return TRUE;
}
