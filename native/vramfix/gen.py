# Writes forward.inc and dxgi.def: every export the game may need from the real dxgi.dll
own = ["CreateDXGIFactory", "CreateDXGIFactory1", "CreateDXGIFactory2"]
fwd = """ApplyCompatResolutionQuirking CompatString CompatValue DXGIDumpJournal PIXBeginCapture
PIXEndCapture PIXGetCaptureState SetAppCompatStringPointer UpdateHMDEmulationStatus
DXGID3D10CreateDevice DXGID3D10CreateLayeredDevice DXGID3D10GetLayeredDeviceSize
DXGID3D10RegisterLayers DXGIDeclareAdapterRemovalSupport DXGIDisableVBlankVirtualization
DXGIGetDebugInterface1 DXGIReportAdapterConfiguration""".split()
with open("forward.inc", "w") as f:
    for n in fwd:
        f.write(f'extern "C" void* p_{n} = nullptr;\n')
        f.write(f'__asm__(".globl {n}\\n{n}:\\n jmp *p_{n}(%rip)\\n");\n')
    f.write("static void ResolveForwards(HMODULE m) {\n")
    for n in fwd:
        f.write(f'    p_{n} = (void*)GetProcAddress(m, "{n}");\n')
    f.write("}\n")
with open("dxgi.def", "w") as f:
    f.write("LIBRARY dxgi.dll\nEXPORTS\n" + "".join(f"    {n}\n" for n in own + fwd))
