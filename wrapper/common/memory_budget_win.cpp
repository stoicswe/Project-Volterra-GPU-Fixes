#include "memory_budget_win.h"

#include <dxgi1_6.h>

#include "../core/memory_budget.h"
#include "gw.h"
#include "vtable_patch.h"

namespace gw {
namespace {

constexpr int kQueryVideoMemoryInfo = 14;  // IDXGIAdapter3 (checked in tests/vtable_slots.c)
constexpr const char* kArea = "memory budget";

using PFN_Query = HRESULT(STDMETHODCALLTYPE*)(IDXGIAdapter3*, UINT, DXGI_MEMORY_SEGMENT_GROUP,
                                              DXGI_QUERY_VIDEO_MEMORY_INFO*);

SRWLOCK g_lock = SRWLOCK_INIT;
BudgetWatch g_watch;
bool g_loggedFirst = false;

HRESULT STDMETHODCALLTYPE Hook_QueryVideoMemoryInfo(IDXGIAdapter3* a, UINT node, DXGI_MEMORY_SEGMENT_GROUP group,
                                                    DXGI_QUERY_VIDEO_MEMORY_INFO* info) {
    auto real = reinterpret_cast<PFN_Query>(OriginalSlot(a, kQueryVideoMemoryInfo));
    if (!real) return E_FAIL;
    HRESULT hr = real(a, node, group, info);
    // Only the local group: on this chip it is the shared RAM the GPU uses.
    if (FAILED(hr) || !info || group != DXGI_MEMORY_SEGMENT_GROUP_LOCAL) return hr;
    const int pct = GetConfig().memoryBudgetPercent;
    const UINT64 real_budget = info->Budget;
    info->Budget = ScaledBudget(real_budget, pct);
    AcquireSRWLockExclusive(&g_lock);
    const bool first = !g_loggedFirst;
    g_loggedFirst = true;
    const bool over = g_watch.OnQuery(info->CurrentUsage, info->Budget);
    const int episodes = g_watch.Episodes();
    ReleaseSRWLockExclusive(&g_lock);
    if (first)
        Log("%s: reporting %llu of %llu bytes (%d%%) to the game", kArea, (unsigned long long)info->Budget,
            (unsigned long long)real_budget, pct);
    if (over && episodes <= 20)
        Log("%s: the game is using %llu MB, over the %llu MB it was given (real budget %llu MB)", kArea,
            (unsigned long long)(info->CurrentUsage >> 20), (unsigned long long)(info->Budget >> 20),
            (unsigned long long)(real_budget >> 20));
    return hr;
}

void HookAdapter(IUnknown* adapter, const char* what) {
    IDXGIAdapter3* a3 = nullptr;
    if (FAILED(adapter->QueryInterface(__uuidof(IDXGIAdapter3), reinterpret_cast<void**>(&a3))) || !a3) return;
    PatchSlot(a3, kQueryVideoMemoryInfo, reinterpret_cast<void*>(&Hook_QueryVideoMemoryInfo), what, kArea);
    a3->Release();
}

}  // namespace

void HookMemoryBudget(IUnknown* factory) {
    if (!factory || GetConfig().memoryBudgetPercent <= 0 || GetConfig().memoryBudgetPercent >= 100) return;
    if (!Guard("hook memory budget", [&] {
            IDXGIFactory1* f1 = nullptr;
            if (SUCCEEDED(factory->QueryInterface(__uuidof(IDXGIFactory1), reinterpret_cast<void**>(&f1))) && f1) {
                IDXGIAdapter1* a = nullptr;
                if (SUCCEEDED(f1->EnumAdapters1(0, &a)) && a) {
                    HookAdapter(a, "IDXGIAdapter3::QueryVideoMemoryInfo");
                    a->Release();
                }
                f1->Release();
            }
            // WARP (software) adapters can be a different class.
            IDXGIFactory4* f4 = nullptr;
            if (SUCCEEDED(factory->QueryInterface(__uuidof(IDXGIFactory4), reinterpret_cast<void**>(&f4))) && f4) {
                IDXGIAdapter* warp = nullptr;
                if (SUCCEEDED(f4->EnumWarpAdapter(__uuidof(IDXGIAdapter), reinterpret_cast<void**>(&warp))) && warp) {
                    HookAdapter(warp, "IDXGIAdapter3::QueryVideoMemoryInfo (WARP)");
                    warp->Release();
                }
                f4->Release();
            }
        }))
        Log("%s: hooking faulted; rule off, the game is unaffected", kArea);
}

}  // namespace gw
