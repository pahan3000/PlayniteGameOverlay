# Writes forward.inc and dxgi.def: every export the game may need from the real dxgi.dll
import re, subprocess
own = ["CreateDXGIFactory", "CreateDXGIFactory1", "CreateDXGIFactory2"]
fwd = """ApplyCompatResolutionQuirking CompatString CompatValue DXGIDumpJournal PIXBeginCapture
PIXEndCapture PIXGetCaptureState SetAppCompatStringPointer UpdateHMDEmulationStatus
DXGID3D10CreateDevice DXGID3D10CreateLayeredDevice DXGID3D10GetLayeredDeviceSize
DXGID3D10RegisterLayers DXGIDeclareAdapterRemovalSupport DXGIDisableVBlankVirtualization
DXGIGetDebugInterface1 DXGIReportAdapterConfiguration""".split()
# version.dll, winmm.dll and winhttp.dll exports, read from the mingw-w64 import libraries
for lib in ("version", "winmm", "winhttp"):
    path = subprocess.check_output(["x86_64-w64-mingw32-gcc", f"-print-file-name=lib{lib}.a"], text=True).strip()
    out = subprocess.check_output(["x86_64-w64-mingw32-nm", path], text=True)
    fwd += sorted(set(re.findall(r" T ([A-Za-z]\w*)$", out, re.M)) - set(fwd) - set(own))
with open("forward.inc", "w") as f:
    for n in fwd:
        f.write(f'extern "C" void* p_{n} = nullptr;\n')
        f.write(f'__asm__(".globl {n}\\n{n}:\\n jmp *p_{n}(%rip)\\n");\n')
    f.write("static void ResolveForwards(HMODULE m) {\n")
    for n in fwd:
        f.write(f'    p_{n} = (void*)GetProcAddress(m, "{n}");\n')
    f.write("}\n")
with open("dxgi.def", "w") as f:
    f.write("LIBRARY vramfix.dll\nEXPORTS\n" + "".join(f"    {n}\n" for n in own + fwd))
