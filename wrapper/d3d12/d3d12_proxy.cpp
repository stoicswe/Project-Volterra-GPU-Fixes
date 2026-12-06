// d3d12.dll proxy, phase 1: pass-through + DRED + device-removed logging.
//
// The game loads this file from its own folder instead of System32. Every
// export forwards to the real System32 d3d12.dll. Only D3D12CreateDevice and
// D3D12GetDebugInterface have extra logic, and that logic only observes:
// it never changes the arguments the game passes.
#include <windows.h>
#include <stdio.h>

#include <string>
#include <vector>
#include <d3d12.h>

#include "../common/gw.h"
#include "../common/reset_guard_win.h"
#include "../core/dred_format.h"
#include "device_hooks.h"
#include "exports.h"  // export table (generated at build time, see tools/gen_exports.py)

const char* gw::ModuleTag() { return "d3d12"; }

namespace {

using PFN_CreateDevice = HRESULT(WINAPI*)(IUnknown*, D3D_FEATURE_LEVEL, REFIID, void**);
using PFN_GetDebugInterface = HRESULT(WINAPI*)(REFIID, void**);
using PFN_SerializeRS = HRESULT(WINAPI*)(const void*, UINT, ID3DBlob**, ID3DBlob**);
using PFN_CreateRSDeserializer = HRESULT(WINAPI*)(const void*, SIZE_T, REFIID, void**);
using PFN_EnableExperimental = HRESULT(WINAPI*)(UINT, const IID*, void*, UINT*);
using PFN_GetInterface = HRESULT(WINAPI*)(REFCLSID, REFIID, void**);

template <typename T>
T Real(const char* name) {
    return gw::RealProc<T>(L"d3d12.dll", name);
}

std::string Narrow(const wchar_t* w) {
    if (!w || !*w) return std::string();
    char buf[256];
    int n = WideCharToMultiByte(CP_UTF8, 0, w, -1, buf, sizeof(buf), nullptr, nullptr);
    return n > 0 ? std::string(buf) : std::string("?");
}

// ------------------------------------------------------------------ DRED ---
INIT_ONCE g_dredOnce = INIT_ONCE_STATIC_INIT;

BOOL CALLBACK EnableDred(PINIT_ONCE, PVOID, PVOID*) {
    // DRED settings must be applied before the first device is created.
    // DRED is part of the D3D12 runtime itself; it does not need the
    // "Graphics Tools" optional feature (only the debug layer does).
    auto getDebug = Real<PFN_GetDebugInterface>("D3D12GetDebugInterface");
    if (!getDebug) return TRUE;
    ID3D12DeviceRemovedExtendedDataSettings* dred = nullptr;
    HRESULT hr = getDebug(__uuidof(ID3D12DeviceRemovedExtendedDataSettings),
                          reinterpret_cast<void**>(&dred));
    if (SUCCEEDED(hr) && dred) {
        dred->SetAutoBreadcrumbsEnablement(D3D12_DRED_ENABLEMENT_FORCED_ON);
        dred->SetPageFaultEnablement(D3D12_DRED_ENABLEMENT_FORCED_ON);
        dred->SetWatsonDumpEnablement(D3D12_DRED_ENABLEMENT_FORCED_ON);
        dred->Release();
        gw::Log("DRED enabled (auto-breadcrumbs, page faults, Watson dumps)");
        gw::Breadcrumb(gw::Crumb::DredEnabled);
    } else {
        gw::Log("DRED settings interface unavailable: 0x%08lX %s (crash details will be less complete)", hr, gw::HrName(static_cast<uint32_t>(hr)));
    }
    return TRUE;
}

void DumpDred(ID3D12Device* device) {
    ID3D12DeviceRemovedExtendedData1* dred = nullptr;
    if (FAILED(device->QueryInterface(__uuidof(ID3D12DeviceRemovedExtendedData1),
                                      reinterpret_cast<void**>(&dred))) || !dred) {
        gw::Log("DRED: ID3D12DeviceRemovedExtendedData1 not available");
        return;
    }

    D3D12_DRED_AUTO_BREADCRUMBS_OUTPUT1 crumbs = {};
    if (SUCCEEDED(dred->GetAutoBreadcrumbsOutput1(&crumbs))) {
        std::vector<gw::DredList> lists;
        for (auto* n = crumbs.pHeadAutoBreadcrumbNode; n && lists.size() < 256; n = n->pNext) {
            gw::DredList l;
            l.commandList = Narrow(n->pCommandListDebugNameW);
            l.commandQueue = Narrow(n->pCommandQueueDebugNameW);
            l.count = n->BreadcrumbCount;
            l.hasLastDone = n->pLastBreadcrumbValue != nullptr;
            l.lastDone = l.hasLastDone ? *n->pLastBreadcrumbValue : 0;
            l.ops = reinterpret_cast<const int32_t*>(n->pCommandHistory);
            lists.push_back(l);
        }
        for (const auto& line : gw::SummarizeDred(lists)) gw::Log("%s", line.c_str());
    } else {
        gw::Log("DRED: no breadcrumb output (DRED was probably not on when the device was created)");
    }

    D3D12_DRED_PAGE_FAULT_OUTPUT1 pf = {};
    if (SUCCEEDED(dred->GetPageFaultAllocationOutput1(&pf)) && pf.PageFaultVA) {
        gw::Log("DRED: GPU page fault at VA 0x%016llX", (unsigned long long)pf.PageFaultVA);
        int k = 0;
        for (auto* a = pf.pHeadExistingAllocationNode; a && k < 16; a = a->pNext, ++k)
            gw::LogW(L"DRED:   live allocation near fault: '%s' type %d",
                     a->ObjectNameW ? a->ObjectNameW : L"(unnamed)", (int)a->AllocationType);
        k = 0;
        for (auto* a = pf.pHeadRecentFreedAllocationNode; a && k < 16; a = a->pNext, ++k)
            gw::LogW(L"DRED:   recently FREED allocation near fault: '%s' type %d",
                     a->ObjectNameW ? a->ObjectNameW : L"(unnamed)", (int)a->AllocationType);
    }
    dred->Release();
}

// ------------------------------------------------------ device removed ---
// Microsoft's documented trick: a fence on a removed device reports
// UINT64_MAX, so waiting for that value tells us when removal happens.
//
// Trade-off [phase 1, untested]: the fence holds a reference to the device,
// so the device is not destroyed until the process exits. Fine for games
// that create one device (Unity does); set "watchDeviceRemoved": false in
// gpuwrap.json for games that recreate devices.
struct RemovalWatch {
    ID3D12Device* device;
    ID3D12Fence* fence;
    HANDLE event;
    HANDLE wait;
};

VOID CALLBACK OnDeviceRemoved(PVOID ctx, BOOLEAN /*timedOut*/) {
    auto* w = static_cast<RemovalWatch*>(ctx);
    HRESULT reason = E_FAIL;
    gw::Guard("GetDeviceRemovedReason", [&] { reason = w->device->GetDeviceRemovedReason(); });
    uint32_t r = static_cast<uint32_t>(reason);
    gw::Log("DEVICE REMOVED: reason 0x%08lX %s: %s", reason, gw::HrName(r), gw::HrMeaning(r));
    gw::Breadcrumb(gw::Crumb::DeviceRemoved, r, 12, "d3d12");
    // Write the marker first: if reading DRED faults, Game Fixer still learns about the reset.
    char marker[128];
    _snprintf_s(marker, _TRUNCATE, "api=d3d12\r\nreason=0x%08lX\r\n", reason);
    gw::WriteMarker(L"device-removed.marker", marker);
    gw::RecordGpuReset("d3d12");
    if (!gw::Guard("DRED dump", [&] { DumpDred(w->device); }))
        gw::Log("DRED: reading the crash data faulted; skipped");
    // Leave the watch allocated: the thread pool may still reference it.
}

void WatchForRemoval(ID3D12Device* device) {
    ID3D12Fence* fence = nullptr;
    if (FAILED(device->CreateFence(0, D3D12_FENCE_FLAG_NONE, __uuidof(ID3D12Fence),
                                   reinterpret_cast<void**>(&fence)))) {
        gw::Log("removal watch: CreateFence failed");
        return;
    }
    HANDLE ev = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    if (!ev || FAILED(fence->SetEventOnCompletion(UINT64_MAX, ev))) {
        gw::Log("removal watch: SetEventOnCompletion failed");
        if (ev) CloseHandle(ev);
        fence->Release();
        return;
    }
    auto* w = new RemovalWatch{device, fence, ev, nullptr};
    device->AddRef();
    if (!RegisterWaitForSingleObject(&w->wait, ev, OnDeviceRemoved, w, INFINITE,
                                     WT_EXECUTEONLYONCE | WT_EXECUTELONGFUNCTION)) {
        gw::Log("removal watch: RegisterWaitForSingleObject failed (%lu)", GetLastError());
    }
}

void LogAgilitySdk() {
    // Games that ship the D3D12 Agility SDK export D3D12SDKVersion/D3D12SDKPath
    // from their exe; the system d3d12.dll then loads their D3D12Core.dll.
    HMODULE exe = GetModuleHandleW(nullptr);
    auto* ver = reinterpret_cast<const UINT*>(GetProcAddress(exe, "D3D12SDKVersion"));
    auto* path = reinterpret_cast<const char* const*>(GetProcAddress(exe, "D3D12SDKPath"));
    if (ver)
        gw::Log("game bundles Agility SDK version %u at '%s'", *ver, (path && *path) ? *path : "?");
    else
        gw::Log("game uses the OS D3D12 runtime (no Agility SDK exports)");
}

INIT_ONCE g_startOnce = INIT_ONCE_STATIC_INIT;
BOOL CALLBACK Startup(PINIT_ONCE, PVOID, PVOID*) {
    const gw::Config& c = gw::GetConfig();
    gw::Log("Volterra d3d12 proxy, phase 1 pass-through. profile=%s level=%d", c.profile, c.level);
    gw::Breadcrumb(gw::Crumb::ProcessAttach, 0, 0, "d3d12");
    LogAgilitySdk();
    return TRUE;
}
void EnsureStarted() { InitOnceExecuteOnce(&g_startOnce, Startup, nullptr, nullptr); }

}  // namespace

// ------------------------------------------------------------- exports ---
// Each export: the real call runs under gw::CallReal (core/policy.h decides
// what the game gets if the real export is missing or faults). Our own
// diagnostics run under gw::Guard, so they can never take the game down.
extern "C" {

HRESULT WINAPI Proxy_D3D12CreateDevice(IUnknown* adapter, D3D_FEATURE_LEVEL minLevel, REFIID riid,
                                       void** device) {
    EnsureStarted();
    static auto real = Real<PFN_CreateDevice>("D3D12CreateDevice");

    // After repeated GPU resets, refuse new devices for a while (resetGuard).
    // A capability probe (ppDevice == nullptr) still answers normally.
    if (device && gw::DeviceCreationBlocked("D3D12CreateDevice")) {
        *device = nullptr;
        return static_cast<HRESULT>(0x887A0004);  // DXGI_ERROR_UNSUPPORTED
    }

    // ppDevice == nullptr is a capability probe; don't set anything up for it.
    if (device && real && gw::GetConfig().dred)
        gw::Guard("DRED setup", [] { InitOnceExecuteOnce(&g_dredOnce, EnableDred, nullptr, nullptr); });

    HRESULT hr = gw::CallReal("D3D12CreateDevice", real != nullptr,
                              [&] { return real(adapter, minLevel, riid, device); }, {device});
    gw::Log("D3D12CreateDevice(minFL=0x%X, probe=%d) -> 0x%08lX %s", minLevel, device == nullptr, hr,
            gw::HrName(static_cast<uint32_t>(hr)));
    gw::Breadcrumb(gw::Crumb::DeviceCreated, (uint32_t)hr, minLevel, "D3D12CreateDevice");

    if (SUCCEEDED(hr) && device && *device && gw::DeviceRulesActive())
        gw::HookD3D12Device(static_cast<IUnknown*>(*device));

    if (SUCCEEDED(hr) && device && *device && gw::GetConfig().watchDeviceRemoved) {
        void* created = *device;
        if (!gw::Guard("device-removed watch", [&] {
                ID3D12Device* d = nullptr;
                if (SUCCEEDED(static_cast<IUnknown*>(created)->QueryInterface(__uuidof(ID3D12Device),
                                                                              reinterpret_cast<void**>(&d)))) {
                    WatchForRemoval(d);
                    d->Release();
                }
            }))
            gw::Log("device-removed watch skipped; the game is unaffected");
    }
    return hr;
}

HRESULT WINAPI Proxy_D3D12GetDebugInterface(REFIID riid, void** debug) {
    EnsureStarted();
    static auto real = Real<PFN_GetDebugInterface>("D3D12GetDebugInterface");
    HRESULT hr = gw::CallReal("D3D12GetDebugInterface", real != nullptr, [&] { return real(riid, debug); }, {debug});
    gw::Log("D3D12GetDebugInterface -> 0x%08lX %s", hr, gw::HrName(static_cast<uint32_t>(hr)));
    return hr;
}

HRESULT WINAPI Proxy_D3D12SerializeRootSignature(const void* desc, UINT version, ID3DBlob** blob,
                                                 ID3DBlob** error) {
    static auto real = Real<PFN_SerializeRS>("D3D12SerializeRootSignature");
    return gw::CallReal("D3D12SerializeRootSignature", real != nullptr,
                        [&] { return real(desc, version, blob, error); },
                        {reinterpret_cast<void**>(blob), reinterpret_cast<void**>(error)});
}

HRESULT WINAPI Proxy_D3D12SerializeVersionedRootSignature(const void* desc, ID3DBlob** blob,
                                                          ID3DBlob** error) {
    using PFN = HRESULT(WINAPI*)(const void*, ID3DBlob**, ID3DBlob**);
    static auto real = Real<PFN>("D3D12SerializeVersionedRootSignature");
    return gw::CallReal("D3D12SerializeVersionedRootSignature", real != nullptr,
                        [&] { return real(desc, blob, error); },
                        {reinterpret_cast<void**>(blob), reinterpret_cast<void**>(error)});
}

HRESULT WINAPI Proxy_D3D12CreateRootSignatureDeserializer(const void* data, SIZE_T size, REFIID riid,
                                                          void** out) {
    static auto real = Real<PFN_CreateRSDeserializer>("D3D12CreateRootSignatureDeserializer");
    return gw::CallReal("D3D12CreateRootSignatureDeserializer", real != nullptr,
                        [&] { return real(data, size, riid, out); }, {out});
}

HRESULT WINAPI Proxy_D3D12CreateVersionedRootSignatureDeserializer(const void* data, SIZE_T size,
                                                                   REFIID riid, void** out) {
    static auto real = Real<PFN_CreateRSDeserializer>("D3D12CreateVersionedRootSignatureDeserializer");
    return gw::CallReal("D3D12CreateVersionedRootSignatureDeserializer", real != nullptr,
                        [&] { return real(data, size, riid, out); }, {out});
}

HRESULT WINAPI Proxy_D3D12EnableExperimentalFeatures(UINT count, const IID* iids, void* configs,
                                                     UINT* sizes) {
    EnsureStarted();
    static auto real = Real<PFN_EnableExperimental>("D3D12EnableExperimentalFeatures");
    HRESULT hr = gw::CallReal("D3D12EnableExperimentalFeatures", real != nullptr,
                              [&] { return real(count, iids, configs, sizes); });
    gw::Log("D3D12EnableExperimentalFeatures(%u) -> 0x%08lX %s", count, hr, gw::HrName(static_cast<uint32_t>(hr)));
    return hr;
}

HRESULT WINAPI Proxy_D3D12GetInterface(REFCLSID clsid, REFIID riid, void** out) {
    EnsureStarted();
    static auto real = Real<PFN_GetInterface>("D3D12GetInterface");
    HRESULT hr = gw::CallReal("D3D12GetInterface", real != nullptr, [&] { return real(clsid, riid, out); }, {out});
    gw::Log("D3D12GetInterface -> 0x%08lX %s", hr, gw::HrName(static_cast<uint32_t>(hr)));
    return hr;
}

}  // extern "C"

BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID) {
    // Nothing that loads other DLLs may run here (loader lock).
    if (reason == DLL_PROCESS_ATTACH) DisableThreadLibraryCalls(instance);
    return TRUE;
}
