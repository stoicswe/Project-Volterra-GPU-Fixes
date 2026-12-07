// d3d11.dll proxy, phase 1: pass-through + device-removed logging.
// Same rules as the d3d12 proxy: real calls go through gw::CallReal, our own
// diagnostics through gw::Guard.
#include <windows.h>
#include <stdio.h>
#include <d3d11_4.h>

#include "../common/gw.h"
#include "../common/reset_guard_win.h"
#include "../common/memory_budget_win.h"
#include "../common/present_hooks.h"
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

// The watch keeps a reference to the device so the callback can query it
// safely; the device then lives until the game exits. [phase 1, untested]
struct RemovalWatch {
    ID3D11Device4* device;
    HANDLE event;
    HANDLE wait;
    DWORD cookie;
};

VOID CALLBACK OnDeviceRemoved(PVOID ctx, BOOLEAN) {
    auto* w = static_cast<RemovalWatch*>(ctx);
    HRESULT reason = E_FAIL;
    gw::Guard("GetDeviceRemovedReason", [&] { reason = w->device->GetDeviceRemovedReason(); });
    uint32_t r = static_cast<uint32_t>(reason);
    gw::Log("DEVICE REMOVED: reason 0x%08lX %s: %s", reason, gw::HrName(r), gw::HrMeaning(r));
    gw::Breadcrumb(gw::Crumb::DeviceRemoved, r, 11, "d3d11");
    char marker[128];
    _snprintf_s(marker, _TRUNCATE, "api=d3d11\r\nreason=0x%08lX\r\n", reason);
    gw::WriteMarker(L"device-removed.marker", marker);
    gw::RecordGpuReset("d3d11");
}

// resetGuard: after repeated GPU resets, hardware devices are refused for a
// while. WARP and other software devices still work (they don't use the GPU).
bool Refuse(D3D_DRIVER_TYPE type, const char* fn) {
    if (type != D3D_DRIVER_TYPE_HARDWARE && type != D3D_DRIVER_TYPE_UNKNOWN) return false;
    return gw::DeviceCreationBlocked(fn);
}

void WatchForRemoval(ID3D11Device* device) {
    ID3D11Device4* d4 = nullptr;
    if (FAILED(device->QueryInterface(__uuidof(ID3D11Device4), reinterpret_cast<void**>(&d4)))) {
        gw::Log("removal watch: ID3D11Device4 not available; GPU resets will only show in Windows' event log");
        return;
    }
    auto* w = new RemovalWatch{d4, CreateEventW(nullptr, FALSE, FALSE, nullptr), nullptr, 0};
    if (!w->event || FAILED(d4->RegisterDeviceRemovedEvent(w->event, &w->cookie)) ||
        !RegisterWaitForSingleObject(&w->wait, w->event, OnDeviceRemoved, w, INFINITE,
                                     WT_EXECUTEONLYONCE | WT_EXECUTELONGFUNCTION)) {
        gw::Log("removal watch: could not register (error %lu); the game is unaffected", GetLastError());
    }
}

void AfterDevice(HRESULT hr, const char* fn, D3D_DRIVER_TYPE type, UINT flags, ID3D11Device** device,
                 D3D_FEATURE_LEVEL* gotLevel) {
    D3D_FEATURE_LEVEL fl = (SUCCEEDED(hr) && gotLevel) ? *gotLevel : (D3D_FEATURE_LEVEL)0;
    gw::Log("%s(driverType=%d, flags=0x%X) -> 0x%08lX %s, FL=0x%X", fn, type, flags, hr,
            gw::HrName(static_cast<uint32_t>(hr)), fl);
    gw::Breadcrumb(gw::Crumb::DeviceCreated, (uint32_t)hr, fl, fn);
    if (SUCCEEDED(hr) && device && *device) gw::ApplyToD3D11Device(*device);  // phase-2 present rules (if on)
    if (SUCCEEDED(hr) && device && *device && gw::GetConfig().memoryBudgetPercent > 0) {
        // D3D11CreateDevice(nullptr adapter) makes its own factory, not through our dxgi proxy.
        ID3D11Device* dev = *device;
        gw::Guard("memory budget (d3d11)", [&] {
            IDXGIDevice* dxgi = nullptr;
            if (FAILED(dev->QueryInterface(__uuidof(IDXGIDevice), reinterpret_cast<void**>(&dxgi)))) return;
            IDXGIAdapter* adapter = nullptr;
            if (SUCCEEDED(dxgi->GetAdapter(&adapter))) {
                IDXGIFactory* factory = nullptr;
                if (SUCCEEDED(adapter->GetParent(__uuidof(IDXGIFactory), reinterpret_cast<void**>(&factory)))) {
                    gw::HookMemoryBudget(factory);
                    factory->Release();
                }
                adapter->Release();
            }
            dxgi->Release();
        });
    }
    if (FAILED(hr) || !device || !*device || !gw::GetConfig().watchDeviceRemoved) return;
    ID3D11Device* d = *device;
    if (!gw::Guard("device-removed watch", [&] { WatchForRemoval(d); }))
        gw::Log("device-removed watch skipped; the game is unaffected");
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
    if (Refuse(type, "D3D11CreateDevice")) {
        if (device) *device = nullptr;
        if (context) *context = nullptr;
        return static_cast<HRESULT>(0x887A0004);  // DXGI_ERROR_UNSUPPORTED
    }
    HRESULT hr = gw::CallReal(
        "D3D11CreateDevice", real != nullptr,
        [&] { return real(adapter, type, software, flags, levels, numLevels, sdk, device, gotLevel, context); },
        {reinterpret_cast<void**>(device), reinterpret_cast<void**>(context)});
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
    if (Refuse(type, "D3D11CreateDeviceAndSwapChain")) {
        if (device) *device = nullptr;
        if (context) *context = nullptr;
        if (swapChain) *swapChain = nullptr;
        return static_cast<HRESULT>(0x887A0004);  // DXGI_ERROR_UNSUPPORTED
    }
    if (scDesc)
        gw::Guard("log swapchain", [&] {
            gw::Log("swapchain: %ux%u fmt=%d buffers=%u windowed=%d swapEffect=%d", scDesc->BufferDesc.Width,
                    scDesc->BufferDesc.Height, scDesc->BufferDesc.Format, scDesc->BufferCount, scDesc->Windowed,
                    scDesc->SwapEffect);
        });
    HRESULT hr = gw::CallReal(
        "D3D11CreateDeviceAndSwapChain", real != nullptr,
        [&] {
            return real(adapter, type, software, flags, levels, numLevels, sdk, scDesc, swapChain, device,
                        gotLevel, context);
        },
        {reinterpret_cast<void**>(swapChain), reinterpret_cast<void**>(device), reinterpret_cast<void**>(context)});
    AfterDevice(hr, "D3D11CreateDeviceAndSwapChain", type, flags, device, gotLevel);
    if (SUCCEEDED(hr) && swapChain && *swapChain) gw::HookSwapChain(*swapChain);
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
    HRESULT hr = gw::CallReal(
        "D3D11On12CreateDevice", real != nullptr,
        [&] { return real(d3d12Device, flags, levels, numLevels, queues, numQueues, nodeMask, device, context, gotLevel); },
        {reinterpret_cast<void**>(device), reinterpret_cast<void**>(context)});
    gw::Log("D3D11On12CreateDevice -> 0x%08lX %s", hr, gw::HrName(static_cast<uint32_t>(hr)));
    return hr;
}

}  // extern "C"

BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID) {
    // Nothing that loads other DLLs may run here (loader lock).
    if (reason == DLL_PROCESS_ATTACH) DisableThreadLibraryCalls(instance);
    return TRUE;
}
