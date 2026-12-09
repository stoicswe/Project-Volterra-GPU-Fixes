// d3d11.dll proxy, phase 1: pass-through + device-removed logging.
// Same rules as the d3d12 proxy: real calls go through gw::CallReal, our own
// diagnostics through gw::Guard.
#include <windows.h>
#include <stdio.h>
#include <d3d11_4.h>
#include <d3d11on12.h>
#include <d3d12.h>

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

// softwareGpu rule: a hardware device request gets a WARP device instead, so
// the game draws on the CPU and never touches the Qualcomm driver. For games
// that take the whole PC down on every GPU path (PEAK, Dec 2026). Much slower;
// only light games stay playable. D3D11 video decoding isn't available on
// WARP, so that flag is dropped rather than failing the device.
bool UseSoftware(IDXGIAdapter*& adapter, D3D_DRIVER_TYPE& type, HMODULE& software, UINT& flags, const char* fn) {
    if (!gw::GetConfig().softwareGpu || (type != D3D_DRIVER_TYPE_HARDWARE && type != D3D_DRIVER_TYPE_UNKNOWN))
        return false;
    gw::Log("softwareGpu: %s(driverType=%d, flags=0x%X) gets Windows' software renderer (WARP) instead of the "
            "graphics chip", fn, type, flags);
    adapter = nullptr;
    type = D3D_DRIVER_TYPE_WARP;
    software = nullptr;
    flags &= ~static_cast<UINT>(D3D11_CREATE_DEVICE_VIDEO_SUPPORT);
    return true;
}

// d3d11On12 rule: a hardware D3D11 device is created as D3D11On12 on top of a
// D3D12 device and direct queue, so the game's D3D11 work runs on the D3D12
// driver instead of the D3D11 one (a different, often better maintained code
// path on Qualcomm). Returns false when it couldn't (then the caller makes a
// normal device, so the rule can never stop a game from starting).
bool CreateVia12(IDXGIAdapter* adapter, D3D_DRIVER_TYPE type, UINT flags, const D3D_FEATURE_LEVEL* levels,
                 UINT numLevels, ID3D11Device** device, D3D_FEATURE_LEVEL* gotLevel, ID3D11DeviceContext** context,
                 HRESULT* result) {
    if (!gw::GetConfig().d3d11On12 || (type != D3D_DRIVER_TYPE_HARDWARE && type != D3D_DRIVER_TYPE_UNKNOWN))
        return false;
    if (!device && !context && !gotLevel) return false;  // a feature-level probe: answer it the normal way
    using PFN12 = HRESULT(WINAPI*)(IUnknown*, D3D_FEATURE_LEVEL, REFIID, void**);
    using PFN11on12 = HRESULT(WINAPI*)(IUnknown*, UINT, const D3D_FEATURE_LEVEL*, UINT, IUnknown* const*, UINT, UINT,
                                       ID3D11Device**, ID3D11DeviceContext**, D3D_FEATURE_LEVEL*);
    static auto create12 = gw::RealProc<PFN12>(L"d3d12.dll", "D3D12CreateDevice");
    static auto create11on12 = Real<PFN11on12>("D3D11On12CreateDevice");
    if (!create12 || !create11on12) {
        gw::Log("d3d11On12: D3D12 or D3D11On12 not available; using a normal D3D11 device");
        return false;
    }
    bool ok = false;
    gw::Guard("d3d11On12", [&] {
        ID3D12Device* d12 = nullptr;
        HRESULT hr = create12(adapter, D3D_FEATURE_LEVEL_11_0, __uuidof(ID3D12Device), reinterpret_cast<void**>(&d12));
        if (FAILED(hr) || !d12) {
            gw::Log("d3d11On12: D3D12CreateDevice -> 0x%08lX %s; using a normal D3D11 device", hr,
                    gw::HrName(static_cast<uint32_t>(hr)));
            return;
        }
        D3D12_COMMAND_QUEUE_DESC qd = {};
        qd.Type = D3D12_COMMAND_LIST_TYPE_DIRECT;
        ID3D12CommandQueue* queue = nullptr;
        hr = d12->CreateCommandQueue(&qd, __uuidof(ID3D12CommandQueue), reinterpret_cast<void**>(&queue));
        if (FAILED(hr) || !queue) {
            gw::Log("d3d11On12: CreateCommandQueue -> 0x%08lX; using a normal D3D11 device", hr);
            d12->Release();
            return;
        }
        ID3D11Device* dev = nullptr;
        ID3D11DeviceContext* ctx = nullptr;
        D3D_FEATURE_LEVEL fl = (D3D_FEATURE_LEVEL)0;
        IUnknown* queues[] = {queue};
        // The debug flag would need the D3D12 debug layer; drop it rather than fail.
        UINT f = flags & ~static_cast<UINT>(D3D11_CREATE_DEVICE_DEBUG);
        hr = create11on12(d12, f, levels, numLevels, queues, 1, 0, &dev, &ctx, &fl);
        queue->Release();  // D3D11On12 keeps its own references to the queue and device
        d12->Release();
        if (FAILED(hr) || !dev) {
            gw::Log("d3d11On12: D3D11On12CreateDevice -> 0x%08lX %s; using a normal D3D11 device", hr,
                    gw::HrName(static_cast<uint32_t>(hr)));
            if (ctx) ctx->Release();
            if (dev) dev->Release();
            return;
        }
        gw::Log("d3d11On12: the game's DirectX 11 device runs on DirectX 12 (FL=0x%X)", fl);
        if (gotLevel) *gotLevel = fl;
        if (device) *device = dev; else dev->Release();
        if (context) *context = ctx; else if (ctx) ctx->Release();
        *result = S_OK;
        ok = true;
    });
    return ok;
}

// Swap chain for a device made by CreateVia12, through the device's own factory.
HRESULT SwapChainFor(ID3D11Device* device, const DXGI_SWAP_CHAIN_DESC* desc, IDXGISwapChain** swapChain) {
    HRESULT hr = E_FAIL;
    IDXGIDevice* dxgi = nullptr;
    if (FAILED(device->QueryInterface(__uuidof(IDXGIDevice), reinterpret_cast<void**>(&dxgi)))) return E_NOINTERFACE;
    IDXGIAdapter* adapter = nullptr;
    if (SUCCEEDED(dxgi->GetAdapter(&adapter))) {
        IDXGIFactory* factory = nullptr;
        if (SUCCEEDED(adapter->GetParent(__uuidof(IDXGIFactory), reinterpret_cast<void**>(&factory)))) {
            DXGI_SWAP_CHAIN_DESC d = *desc;
            hr = factory->CreateSwapChain(device, &d, swapChain);
            factory->Release();
        }
        adapter->Release();
    }
    dxgi->Release();
    return hr;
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
    UseSoftware(adapter, type, software, flags, "D3D11CreateDevice");
    if (Refuse(type, "D3D11CreateDevice")) {
        if (device) *device = nullptr;
        if (context) *context = nullptr;
        return static_cast<HRESULT>(0x887A0004);  // DXGI_ERROR_UNSUPPORTED
    }
    HRESULT hr = E_FAIL;
    if (CreateVia12(adapter, type, flags, levels, numLevels, device, gotLevel, context, &hr)) {
        AfterDevice(hr, "D3D11CreateDevice (via D3D11On12)", type, flags, device, gotLevel);
        return hr;
    }
    hr = gw::CallReal(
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
    UseSoftware(adapter, type, software, flags, "D3D11CreateDeviceAndSwapChain");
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
    // d3d11On12 with a swap chain: device first, then the swap chain on it.
    // If the swap chain fails, drop the device and make both the normal way.
    if (scDesc && swapChain) {
        ID3D11Device* dev = nullptr;
        ID3D11DeviceContext* ctx = nullptr;
        D3D_FEATURE_LEVEL fl = (D3D_FEATURE_LEVEL)0;
        HRESULT hr12 = E_FAIL;
        if (CreateVia12(adapter, type, flags, levels, numLevels, &dev, &fl, &ctx, &hr12)) {
            IDXGISwapChain* sc = nullptr;
            HRESULT shr = E_FAIL;
            gw::Guard("d3d11On12 swap chain", [&] { shr = SwapChainFor(dev, scDesc, &sc); });
            if (SUCCEEDED(shr) && sc) {
                *swapChain = sc;
                if (device) *device = dev; else dev->Release();
                if (context) *context = ctx; else ctx->Release();
                if (gotLevel) *gotLevel = fl;
                AfterDevice(S_OK, "D3D11CreateDeviceAndSwapChain (via D3D11On12)", type, flags, device, gotLevel);
                gw::HookSwapChain(sc);
                return S_OK;
            }
            gw::Log("d3d11On12: swap chain -> 0x%08lX %s; using a normal D3D11 device", shr,
                    gw::HrName(static_cast<uint32_t>(shr)));
            ctx->Release();
            dev->Release();
        }
    }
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
