// dxgi.dll proxy, phase 1: pass-through. Logs the GPU and driver version once.
#include <windows.h>
#include <dxgi1_6.h>

#include "../common/gw.h"
#include "exports.h"

const char* gw::ModuleTag() { return "dxgi"; }

namespace {

template <typename T>
T Real(const char* name) {
    return gw::RealProc<T>(L"dxgi.dll", name);
}

INIT_ONCE g_adapterOnce = INIT_ONCE_STATIC_INIT;

BOOL CALLBACK LogAdapter(PINIT_ONCE, PVOID param, PVOID*) {
    auto* factory = static_cast<IDXGIFactory1*>(param);
    IDXGIAdapter1* adapter = nullptr;
    for (UINT i = 0; i < 4 && SUCCEEDED(factory->EnumAdapters1(i, &adapter)); ++i) {
        DXGI_ADAPTER_DESC1 d = {};
        adapter->GetDesc1(&d);
        LARGE_INTEGER umd = {};
        adapter->CheckInterfaceSupport(__uuidof(IDXGIDevice), &umd);
        gw::LogW(L"adapter %u: %s vendor=%04X device=%04X rev=%02X dedicated=%lluMB shared=%lluMB "
                 L"driver=%u.%u.%u.%u flags=0x%X",
                 i, d.Description, d.VendorId, d.DeviceId, d.Revision,
                 (unsigned long long)(d.DedicatedVideoMemory >> 20),
                 (unsigned long long)(d.SharedSystemMemory >> 20), HIWORD(umd.HighPart),
                 LOWORD(umd.HighPart), HIWORD(umd.LowPart), LOWORD(umd.LowPart), d.Flags);
        gw::Breadcrumb(gw::Crumb::AdapterInfo, d.VendorId, d.DeviceId, "adapter");
        adapter->Release();
    }
    return TRUE;
}

INIT_ONCE g_startOnce = INIT_ONCE_STATIC_INIT;
BOOL CALLBACK Startup(PINIT_ONCE, PVOID, PVOID*) {
    const gw::Config& c = gw::GetConfig();
    gw::Log("Volterra dxgi proxy, phase 1 pass-through. profile=%s level=%d", c.profile, c.level);
    gw::Breadcrumb(gw::Crumb::ProcessAttach, 0, 0, "dxgi");
    return TRUE;
}
void EnsureStarted() { InitOnceExecuteOnce(&g_startOnce, Startup, nullptr, nullptr); }

void AfterFactory(HRESULT hr, const char* fn, REFIID riid, void** out) {
    gw::Log("%s -> 0x%08lX %s", fn, hr, gw::HrName(hr));
    gw::Breadcrumb(gw::Crumb::ExportCall, (uint32_t)hr, 0, fn);
    if (FAILED(hr) || !out || !*out) return;
    IDXGIFactory1* f1 = nullptr;
    if (SUCCEEDED(static_cast<IUnknown*>(*out)->QueryInterface(__uuidof(IDXGIFactory1),
                                                               reinterpret_cast<void**>(&f1)))) {
        InitOnceExecuteOnce(&g_adapterOnce, LogAdapter, f1, nullptr);
        f1->Release();
    }
    (void)riid;
}

}  // namespace

extern "C" {

HRESULT WINAPI Proxy_CreateDXGIFactory(REFIID riid, void** out) {
    EnsureStarted();
    using PFN = HRESULT(WINAPI*)(REFIID, void**);
    static auto real = Real<PFN>("CreateDXGIFactory");
    HRESULT hr = real ? real(riid, out) : E_FAIL;
    AfterFactory(hr, "CreateDXGIFactory", riid, out);
    return hr;
}

HRESULT WINAPI Proxy_CreateDXGIFactory1(REFIID riid, void** out) {
    EnsureStarted();
    using PFN = HRESULT(WINAPI*)(REFIID, void**);
    static auto real = Real<PFN>("CreateDXGIFactory1");
    HRESULT hr = real ? real(riid, out) : E_FAIL;
    AfterFactory(hr, "CreateDXGIFactory1", riid, out);
    return hr;
}

HRESULT WINAPI Proxy_CreateDXGIFactory2(UINT flags, REFIID riid, void** out) {
    EnsureStarted();
    using PFN = HRESULT(WINAPI*)(UINT, REFIID, void**);
    static auto real = Real<PFN>("CreateDXGIFactory2");
    HRESULT hr = real ? real(flags, riid, out) : E_FAIL;
    AfterFactory(hr, "CreateDXGIFactory2", riid, out);
    return hr;
}

HRESULT WINAPI Proxy_DXGIGetDebugInterface1(UINT flags, REFIID riid, void** out) {
    using PFN = HRESULT(WINAPI*)(UINT, REFIID, void**);
    static auto real = Real<PFN>("DXGIGetDebugInterface1");
    return real ? real(flags, riid, out) : E_NOINTERFACE;
}

HRESULT WINAPI Proxy_DXGIDeclareAdapterRemovalSupport() {
    using PFN = HRESULT(WINAPI*)();
    static auto real = Real<PFN>("DXGIDeclareAdapterRemovalSupport");
    return real ? real() : S_OK;
}

HRESULT WINAPI Proxy_DXGIDisableVBlankVirtualization() {
    using PFN = HRESULT(WINAPI*)();
    static auto real = Real<PFN>("DXGIDisableVBlankVirtualization");
    return real ? real() : S_OK;
}

}  // extern "C"

BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID) {
    if (reason == DLL_PROCESS_ATTACH) DisableThreadLibraryCalls(instance);
    return TRUE;
}
