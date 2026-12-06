// d3d11.dll proxy, phase 1: pass-through + device-removed logging.
#include <windows.h>
#include <stdio.h>
#include <d3d11_4.h>

#include "../common/gw.h"
#include "exports.h"

const char* gw::ModuleTag() { return "d3d11"; }

namespace {

template <typename T>
T Real(const char* name) {
    return gw::RealProc<T>(L"d3d11.dll", name);
}

INIT_ONCE g_startOnce = INIT_ONCE_STATIC_INIT;
BOOL CALLBACK Startup(PINIT_ONCE, PVOID, PVOID*) {
    const gw::Config& c = gw::GetConfig();
    gw::Log("Volterra d3d11 proxy, phase 1 pass-through. profile=%s level=%d", c.profile, c.level);
    gw::Breadcrumb(gw::Crumb::ProcessAttach, 0, 0, "d3d11");
    return TRUE;
}
void EnsureStarted() { InitOnceExecuteOnce(&g_startOnce, Startup, nullptr, nullptr); }

// Same trade-off as the d3d12 proxy: the watch keeps a reference to the
// device so the callback can query it safely. [phase 1, untested]
struct RemovalWatch {
    ID3D11Device4* device;
    HANDLE event;
    HANDLE wait;
    DWORD cookie;
};

VOID CALLBACK OnDeviceRemoved(PVOID ctx, BOOLEAN) {
    auto* w = static_cast<RemovalWatch*>(ctx);
    HRESULT reason = w->device->GetDeviceRemovedReason();
    gw::Log("DEVICE REMOVED: reason 0x%08lX %s", reason, gw::HrName(reason));
    gw::Breadcrumb(gw::Crumb::DeviceRemoved, (uint32_t)reason, 11, "d3d11");
    char marker[128];
    _snprintf_s(marker, _TRUNCATE, "api=d3d11\r\nreason=0x%08lX\r\n", reason);
    gw::WriteMarker(L"device-removed.marker", marker);
}

void AfterDevice(HRESULT hr, const char* fn, D3D_DRIVER_TYPE type, UINT flags, ID3D11Device** device,
                 D3D_FEATURE_LEVEL* gotLevel) {
    D3D_FEATURE_LEVEL fl = gotLevel ? *gotLevel : (D3D_FEATURE_LEVEL)0;
    gw::Log("%s(driverType=%d, flags=0x%X) -> 0x%08lX %s, FL=0x%X", fn, type, flags, hr,
            gw::HrName(hr), fl);
    gw::Breadcrumb(gw::Crumb::DeviceCreated, (uint32_t)hr, fl, fn);
    if (FAILED(hr) || !device || !*device || !gw::GetConfig().watchDeviceRemoved) return;

    ID3D11Device4* d4 = nullptr;
    if (FAILED((*device)->QueryInterface(__uuidof(ID3D11Device4), reinterpret_cast<void**>(&d4)))) {
        gw::Log("removal watch: ID3D11Device4 not available");
        return;
    }
    auto* w = new RemovalWatch{d4, CreateEventW(nullptr, FALSE, FALSE, nullptr), nullptr, 0};
    if (!w->event || FAILED(d4->RegisterDeviceRemovedEvent(w->event, &w->cookie)) ||
        !RegisterWaitForSingleObject(&w->wait, w->event, OnDeviceRemoved, w, INFINITE,
                                     WT_EXECUTEONLYONCE | WT_EXECUTELONGFUNCTION)) {
        gw::Log("removal watch: could not register");
    }
}

}  // namespace

extern "C" {

HRESULT WINAPI Proxy_D3D11CreateDevice(IDXGIAdapter* adapter, D3D_DRIVER_TYPE type, HMODULE software,
                                       UINT flags, const D3D_FEATURE_LEVEL* levels, UINT numLevels,
                                       UINT sdk, ID3D11Device** device, D3D_FEATURE_LEVEL* gotLevel,
                                       ID3D11DeviceContext** context) {
    EnsureStarted();
    using PFN = HRESULT(WINAPI*)(IDXGIAdapter*, D3D_DRIVER_TYPE, HMODULE, UINT, const D3D_FEATURE_LEVEL*,
                                 UINT, UINT, ID3D11Device**, D3D_FEATURE_LEVEL*, ID3D11DeviceContext**);
    static auto real = Real<PFN>("D3D11CreateDevice");
    if (!real) return E_FAIL;
    HRESULT hr = real(adapter, type, software, flags, levels, numLevels, sdk, device, gotLevel, context);
    AfterDevice(hr, "D3D11CreateDevice", type, flags, device, gotLevel);
    return hr;
}

HRESULT WINAPI Proxy_D3D11CreateDeviceAndSwapChain(
    IDXGIAdapter* adapter, D3D_DRIVER_TYPE type, HMODULE software, UINT flags,
    const D3D_FEATURE_LEVEL* levels, UINT numLevels, UINT sdk, const DXGI_SWAP_CHAIN_DESC* scDesc,
    IDXGISwapChain** swapChain, ID3D11Device** device, D3D_FEATURE_LEVEL* gotLevel,
    ID3D11DeviceContext** context) {
    EnsureStarted();
    using PFN = HRESULT(WINAPI*)(IDXGIAdapter*, D3D_DRIVER_TYPE, HMODULE, UINT, const D3D_FEATURE_LEVEL*,
                                 UINT, UINT, const DXGI_SWAP_CHAIN_DESC*, IDXGISwapChain**,
                                 ID3D11Device**, D3D_FEATURE_LEVEL*, ID3D11DeviceContext**);
    static auto real = Real<PFN>("D3D11CreateDeviceAndSwapChain");
    if (!real) return E_FAIL;
    HRESULT hr = real(adapter, type, software, flags, levels, numLevels, sdk, scDesc, swapChain, device,
                      gotLevel, context);
    if (scDesc)
        gw::Log("swapchain: %ux%u fmt=%d buffers=%u windowed=%d swapEffect=%d", scDesc->BufferDesc.Width,
                scDesc->BufferDesc.Height, scDesc->BufferDesc.Format, scDesc->BufferCount,
                scDesc->Windowed, scDesc->SwapEffect);
    AfterDevice(hr, "D3D11CreateDeviceAndSwapChain", type, flags, device, gotLevel);
    return hr;
}

HRESULT WINAPI Proxy_D3D11On12CreateDevice(IUnknown* d3d12Device, UINT flags,
                                           const D3D_FEATURE_LEVEL* levels, UINT numLevels,
                                           IUnknown* const* queues, UINT numQueues, UINT nodeMask,
                                           ID3D11Device** device, ID3D11DeviceContext** context,
                                           D3D_FEATURE_LEVEL* gotLevel) {
    EnsureStarted();
    using PFN = HRESULT(WINAPI*)(IUnknown*, UINT, const D3D_FEATURE_LEVEL*, UINT, IUnknown* const*, UINT,
                                 UINT, ID3D11Device**, ID3D11DeviceContext**, D3D_FEATURE_LEVEL*);
    static auto real = Real<PFN>("D3D11On12CreateDevice");
    if (!real) return E_FAIL;
    HRESULT hr = real(d3d12Device, flags, levels, numLevels, queues, numQueues, nodeMask, device, context,
                      gotLevel);
    gw::Log("D3D11On12CreateDevice -> 0x%08lX %s", hr, gw::HrName(hr));
    return hr;
}

}  // extern "C"

BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID) {
    if (reason == DLL_PROCESS_ATTACH) DisableThreadLibraryCalls(instance);
    return TRUE;
}
