#include "present_hooks.h"

#include <d3d12.h>
#include <dxgi1_6.h>

#include <atomic>

#include "../core/memory_budget.h"
#include "../core/pacing.h"
#include "gw.h"
#include "vtable_patch.h"

namespace gw {
namespace {

// IDXGIFactory / IDXGIFactory2 slots.
constexpr int kCreateSwapChain = 10;
constexpr int kCreateSwapChainForHwnd = 15;
constexpr int kCreateSwapChainForCoreWindow = 16;
constexpr int kCreateSwapChainForComposition = 24;
// IDXGISwapChain / 1 / 3 slots.
constexpr int kPresent = 8;
constexpr int kResizeBuffers = 13;
constexpr int kPresent1 = 22;
constexpr int kResizeBuffers1 = 39;

constexpr UINT kWaitableFlag = DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT;

// ---------------------------------------------------------- swap chain state --
struct Latency {
    void* swapChain;
    HANDLE waitable;  // frame-latency wait object, or nullptr
    bool addedFlag;   // we added kWaitableFlag, so ResizeBuffers must keep it
};
constexpr int kMaxSwapChains = 32;
Latency g_latency[kMaxSwapChains];
SRWLOCK g_latencyLock = SRWLOCK_INIT;

Latency Find(void* sc) {
    AcquireSRWLockShared(&g_latencyLock);
    Latency r = {};
    for (auto& l : g_latency)
        if (l.swapChain == sc) { r = l; break; }
    ReleaseSRWLockShared(&g_latencyLock);
    return r;
}

void Remember(void* sc, HANDLE waitable, bool added) {
    AcquireSRWLockExclusive(&g_latencyLock);
    Latency* slot = nullptr;
    for (auto& l : g_latency)
        if (l.swapChain == sc) { slot = &l; break; }   // address reused by a new swap chain
    if (!slot)
        for (auto& l : g_latency)
            if (!l.swapChain) { slot = &l; break; }
    if (!slot) slot = &g_latency[0];                    // full: oldest entry goes
    *slot = {sc, waitable, added};
    ReleaseSRWLockExclusive(&g_latencyLock);
}

// --------------------------------------------------------------- pacing ------
FramePacer g_pacer;
SRWLOCK g_pacerLock = SRWLOCK_INIT;
PresentFaults g_faults;
std::atomic<bool> g_loggedPresentError{false};

LONGLONG QpcFrequency() {
    static LONGLONG f = [] {
        LARGE_INTEGER q;
        QueryPerformanceFrequency(&q);
        return q.QuadPart;
    }();
    return f;
}

// Sleeps `ticks` of the QPC clock: a high-resolution timer for most of it,
// then a short spin, so a 60 FPS cap doesn't jitter by a whole scheduler tick.
void PreciseWait(LONGLONG ticks) {
    if (ticks <= 0) return;
    LARGE_INTEGER start, now;
    QueryPerformanceCounter(&start);
    const LONGLONG deadline = start.QuadPart + ticks;
    const LONGLONG spinTicks = QpcFrequency() / 1000;  // last ~1 ms
    if (ticks > spinTicks) {
        thread_local HANDLE timer = CreateWaitableTimerExW(nullptr, nullptr, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION,
                                                           TIMER_ALL_ACCESS);
        const LONGLONG sleep100ns = (ticks - spinTicks) * 10000000LL / QpcFrequency();
        LARGE_INTEGER due;
        due.QuadPart = -sleep100ns;
        if (timer && SetWaitableTimer(timer, &due, 0, nullptr, nullptr, FALSE))
            WaitForSingleObject(timer, INFINITE);
        else
            Sleep(static_cast<DWORD>(sleep100ns / 10000));
    }
    do {
        YieldProcessor();
        QueryPerformanceCounter(&now);
    } while (now.QuadPart < deadline);
}

void Pace() {
    if (GetConfig().frameCap <= 0) return;
    LARGE_INTEGER now;
    QueryPerformanceCounter(&now);
    AcquireSRWLockExclusive(&g_pacerLock);
    const LONGLONG wait = g_pacer.Delay(now.QuadPart);
    ReleaseSRWLockExclusive(&g_pacerLock);
    PreciseWait(wait);
}

// ---------------------------------------------------------- memory watch ----
// About once a second, from Present: how much of its video memory budget the
// game uses. One adapter query per second keeps the cost negligible.
SRWLOCK g_memLock = SRWLOCK_INIT;
IDXGIAdapter3* g_memAdapter = nullptr;  // kept for the life of the process
bool g_memAdapterTried = false;
ULONGLONG g_nextMemPoll = 0;
MemoryAlarm g_memAlarm;

IDXGIAdapter3* ByLuid(IDXGISwapChain* chain, ID3D12Device* dev) {
    IDXGIAdapter3* a3 = nullptr;
    IDXGIFactory4* f = nullptr;
    if (SUCCEEDED(chain->GetParent(__uuidof(IDXGIFactory4), reinterpret_cast<void**>(&f))) && f) {
        f->EnumAdapterByLuid(dev->GetAdapterLuid(), __uuidof(IDXGIAdapter3), reinterpret_cast<void**>(&a3));
        f->Release();
    }
    return a3;
}

// Finds the adapter a swap chain presents from. Tries, in order: its output,
// a D3D11 device, a D3D12 device or queue (by LUID), and last the factory's
// first adapter (the Dev Kit has a single GPU). `how` says which worked.
IDXGIAdapter3* AdapterOf(void* sc, const char** how) {
    IDXGIAdapter3* a3 = nullptr;
    auto* chain = static_cast<IDXGISwapChain*>(sc);
    IDXGIOutput* out = nullptr;
    if (SUCCEEDED(chain->GetContainingOutput(&out)) && out) {
        out->GetParent(__uuidof(IDXGIAdapter3), reinterpret_cast<void**>(&a3));
        out->Release();
        if (a3) { *how = "output"; return a3; }
    }
    IDXGIDevice* dxgiDev = nullptr;
    if (SUCCEEDED(chain->GetDevice(__uuidof(IDXGIDevice), reinterpret_cast<void**>(&dxgiDev))) && dxgiDev) {
        IDXGIAdapter* a = nullptr;
        if (SUCCEEDED(dxgiDev->GetAdapter(&a)) && a) {
            a->QueryInterface(__uuidof(IDXGIAdapter3), reinterpret_cast<void**>(&a3));
            a->Release();
        }
        dxgiDev->Release();
        if (a3) { *how = "D3D11 device"; return a3; }
    }
    ID3D12Device* dev = nullptr;
    if (SUCCEEDED(chain->GetDevice(__uuidof(ID3D12Device), reinterpret_cast<void**>(&dev))) && dev) {
        a3 = ByLuid(chain, dev);
        dev->Release();
        if (a3) { *how = "D3D12 device"; return a3; }
    }
    ID3D12CommandQueue* q = nullptr;
    if (SUCCEEDED(chain->GetDevice(__uuidof(ID3D12CommandQueue), reinterpret_cast<void**>(&q))) && q) {
        if (SUCCEEDED(q->GetDevice(__uuidof(ID3D12Device), reinterpret_cast<void**>(&dev))) && dev) {
            a3 = ByLuid(chain, dev);
            dev->Release();
        }
        q->Release();
        if (a3) { *how = "D3D12 queue"; return a3; }
    }
    IDXGIFactory1* f = nullptr;
    if (SUCCEEDED(chain->GetParent(__uuidof(IDXGIFactory1), reinterpret_cast<void**>(&f))) && f) {
        IDXGIAdapter1* a = nullptr;
        if (SUCCEEDED(f->EnumAdapters1(0, &a)) && a) {
            a->QueryInterface(__uuidof(IDXGIAdapter3), reinterpret_cast<void**>(&a3));
            a->Release();
        }
        f->Release();
        if (a3) { *how = "first adapter"; return a3; }
    }
    return nullptr;
}

void PollMemory(void* sc) {
    const ULONGLONG now = GetTickCount64();
    IDXGIAdapter3* a = nullptr;
    AcquireSRWLockExclusive(&g_memLock);
    if (now >= g_nextMemPoll) {
        g_nextMemPoll = now + 1000;
        if (!g_memAdapterTried) {
            g_memAdapterTried = true;
            const char* how = "";
            g_memAdapter = AdapterOf(sc, &how);
            if (g_memAdapter) Log("memory watch: watching the adapter found through the %s", how);
            else Log("memory watch: no adapter found for this swap chain; memory use is not watched");
        }
        a = g_memAdapter;
    }
    ReleaseSRWLockExclusive(&g_memLock);
    if (!a) return;
    DXGI_QUERY_VIDEO_MEMORY_INFO info = {};
    if (FAILED(a->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &info))) return;
    AcquireSRWLockExclusive(&g_memLock);
    const int level = g_memAlarm.OnSample(info.CurrentUsage, info.Budget);
    ReleaseSRWLockExclusive(&g_memLock);
    if (level > 0) {
        Log("MEMORY %s: the game uses %llu MB of its %llu MB video memory budget (%d%%)%s",
            level == 2 ? "CRITICAL" : "HIGH", (unsigned long long)(info.CurrentUsage >> 20),
            (unsigned long long)(info.Budget >> 20), MemoryAlarm::PercentOf(info.CurrentUsage, info.Budget),
            level == 2 ? "; stalls, GPU resets or an out-of-memory crash may follow" : "");
        Breadcrumb(Crumb::Note, info.CurrentUsage >> 20, info.Budget >> 20, level == 2 ? "memory critical" : "memory high");
    }
}

// Heartbeat: one log line every 30 s while the game presents frames. If the
// whole PC goes down (driver bugcheck), the last heartbeat shows how long the
// game ran and whether frames were getting slow before it happened.
constexpr ULONGLONG kHeartbeatMs = 30000;
SRWLOCK g_beatLock = SRWLOCK_INIT;
ULONGLONG g_beatStart = 0, g_lastFrame = 0, g_slowest = 0;
unsigned long long g_beatFrames = 0, g_totalFrames = 0;

void Heartbeat() {
    const ULONGLONG now = GetTickCount64();
    AcquireSRWLockExclusive(&g_beatLock);
    if (g_beatStart == 0) g_beatStart = now;
    if (g_lastFrame != 0 && now - g_lastFrame > g_slowest) g_slowest = now - g_lastFrame;
    g_lastFrame = now;
    ++g_beatFrames;
    ++g_totalFrames;
    const bool due = now - g_beatStart >= kHeartbeatMs;
    const ULONGLONG span = now - g_beatStart, slowest = g_slowest;
    const unsigned long long frames = g_beatFrames, total = g_totalFrames;
    if (due) { g_beatStart = now; g_beatFrames = 0; g_slowest = 0; }
    ReleaseSRWLockExclusive(&g_beatLock);
    if (due)
        Log("heartbeat: %llu frames in %llu s (%.1f fps), slowest frame %llu ms, %llu frames in total", frames,
            span / 1000, span ? frames * 1000.0 / static_cast<double>(span) : 0.0, slowest, total);
}

template <typename Call>
HRESULT GuardedPresent(void* sc, UINT flags, Call&& call) {
    const bool test = (flags & DXGI_PRESENT_TEST) != 0;
    if (!test) Pace();

    HRESULT hr = S_OK;
    if (GetConfig().presentFixes) {
        unsigned long code = 0;
        const bool ok = TestFaultRequested("IDXGISwapChain::Present")
                            ? Guard("IDXGISwapChain::Present", [] { RaiseTestFault(); }, &code)
                            : Guard("IDXGISwapChain::Present", [&] { hr = call(); }, &code);
        if (ok) {
            g_faults.OnSuccess();
        } else {
            hr = static_cast<HRESULT>(g_faults.OnFault());
            if (hr == S_OK)
                Log("Present crashed inside the graphics driver (fault 0x%08lX); dropped this frame and kept the game "
                    "running (%d in a row, %d in total)", code, g_faults.Consecutive(), g_faults.Total());
            else
                Log("Present crashed %d times in a row; telling the game the GPU was removed so it can recover "
                    "instead of crashing", g_faults.Consecutive());
            NoteCaughtFault("IDXGISwapChain::Present", code, hr != S_OK, hr);
        }
    } else {
        hr = call();
    }

    if (!test) {
        Heartbeat();
        if (FAILED(hr) && !g_loggedPresentError.exchange(true))
            Log("Present -> 0x%08lX %s: %s", hr, HrName(static_cast<uint32_t>(hr)), HrMeaning(static_cast<uint32_t>(hr)));
        if (GetConfig().memoryWatch) Guard("memory watch", [&] { PollMemory(sc); });
        const Latency l = Find(sc);
        if (l.waitable) {
            // Blocks until the GPU has room for another frame (maxFrameLatency).
            // Bounded, so a lost signal can never freeze the game.
            WaitForSingleObjectEx(l.waitable, 1000, TRUE);
        }
    }
    return hr;
}

// ------------------------------------------------------------ swap chain hooks --
using PFN_Present = HRESULT(STDMETHODCALLTYPE*)(IDXGISwapChain*, UINT, UINT);
using PFN_Present1 = HRESULT(STDMETHODCALLTYPE*)(IDXGISwapChain1*, UINT, UINT, const DXGI_PRESENT_PARAMETERS*);
using PFN_ResizeBuffers = HRESULT(STDMETHODCALLTYPE*)(IDXGISwapChain*, UINT, UINT, UINT, DXGI_FORMAT, UINT);
using PFN_ResizeBuffers1 = HRESULT(STDMETHODCALLTYPE*)(IDXGISwapChain3*, UINT, UINT, UINT, DXGI_FORMAT, UINT,
                                                       const UINT*, IUnknown* const*);

HRESULT STDMETHODCALLTYPE Hook_Present(IDXGISwapChain* sc, UINT sync, UINT flags) {
    auto real = reinterpret_cast<PFN_Present>(OriginalSlot(sc, kPresent));
    if (!real) return DXGI_ERROR_INVALID_CALL;
    return GuardedPresent(sc, flags, [&] { return real(sc, sync, flags); });
}

HRESULT STDMETHODCALLTYPE Hook_Present1(IDXGISwapChain1* sc, UINT sync, UINT flags, const DXGI_PRESENT_PARAMETERS* p) {
    auto real = reinterpret_cast<PFN_Present1>(OriginalSlot(sc, kPresent1));
    if (!real) return DXGI_ERROR_INVALID_CALL;
    return GuardedPresent(sc, flags, [&] { return real(sc, sync, flags, p); });
}

UINT KeepFlag(void* sc, UINT flags) {
    const Latency l = Find(sc);
    return l.addedFlag ? (flags | kWaitableFlag) : flags;
}

HRESULT STDMETHODCALLTYPE Hook_ResizeBuffers(IDXGISwapChain* sc, UINT n, UINT w, UINT h, DXGI_FORMAT f, UINT flags) {
    auto real = reinterpret_cast<PFN_ResizeBuffers>(OriginalSlot(sc, kResizeBuffers));
    if (!real) return DXGI_ERROR_INVALID_CALL;
    return real(sc, n, w, h, f, KeepFlag(sc, flags));
}

HRESULT STDMETHODCALLTYPE Hook_ResizeBuffers1(IDXGISwapChain3* sc, UINT n, UINT w, UINT h, DXGI_FORMAT f, UINT flags,
                                              const UINT* mask, IUnknown* const* queues) {
    auto real = reinterpret_cast<PFN_ResizeBuffers1>(OriginalSlot(sc, kResizeBuffers1));
    if (!real) return DXGI_ERROR_INVALID_CALL;
    return real(sc, n, w, h, f, KeepFlag(sc, flags), mask, queues);
}

void HookSwapChainVtables(IUnknown* sc) {
    PatchSlot(sc, kPresent, reinterpret_cast<void*>(&Hook_Present), "IDXGISwapChain::Present", "present rules");
    PatchSlot(sc, kResizeBuffers, reinterpret_cast<void*>(&Hook_ResizeBuffers), "IDXGISwapChain::ResizeBuffers", "present rules");
    IDXGISwapChain1* sc1 = nullptr;
    if (SUCCEEDED(sc->QueryInterface(__uuidof(IDXGISwapChain1), reinterpret_cast<void**>(&sc1)))) {
        PatchSlot(sc1, kPresent, reinterpret_cast<void*>(&Hook_Present), "IDXGISwapChain1::Present", "present rules");
        PatchSlot(sc1, kPresent1, reinterpret_cast<void*>(&Hook_Present1), "IDXGISwapChain1::Present1", "present rules");
        PatchSlot(sc1, kResizeBuffers, reinterpret_cast<void*>(&Hook_ResizeBuffers), "IDXGISwapChain1::ResizeBuffers", "present rules");
        sc1->Release();
    }
    IDXGISwapChain3* sc3 = nullptr;
    if (SUCCEEDED(sc->QueryInterface(__uuidof(IDXGISwapChain3), reinterpret_cast<void**>(&sc3)))) {
        PatchSlot(sc3, kResizeBuffers1, reinterpret_cast<void*>(&Hook_ResizeBuffers1), "IDXGISwapChain3::ResizeBuffers1", "present rules");
        sc3->Release();
    }
}

// After a swap chain is created through a hooked factory.
void AfterCreate(IUnknown* sc, bool addedFlag) {
    HookSwapChainVtables(sc);
    HANDLE waitable = nullptr;
    if (addedFlag) {
        IDXGISwapChain2* sc2 = nullptr;
        if (SUCCEEDED(sc->QueryInterface(__uuidof(IDXGISwapChain2), reinterpret_cast<void**>(&sc2)))) {
            const UINT n = static_cast<UINT>(GetConfig().maxFrameLatency);
            HRESULT hr = sc2->SetMaximumFrameLatency(n);
            waitable = SUCCEEDED(hr) ? sc2->GetFrameLatencyWaitableObject() : nullptr;
            Log("maxFrameLatency: swap chain limited to %u queued frame(s) (0x%08lX)", n, hr);
            sc2->Release();
        }
    }
    Remember(sc, waitable, addedFlag && waitable);
}

bool WantWaitable(DXGI_SWAP_EFFECT effect, UINT flags) {
    const bool flip = effect == DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL || effect == DXGI_SWAP_EFFECT_FLIP_DISCARD;
    return GetConfig().maxFrameLatency > 0 && flip && !(flags & kWaitableFlag);
}

void ApplyDeviceLatency(IUnknown* device) {
    const int n = GetConfig().maxFrameLatency;
    if (n <= 0 || !device) return;
    IDXGIDevice1* d1 = nullptr;
    // D3D12 swap chains get a command queue here, which has no IDXGIDevice1: nothing to do.
    if (SUCCEEDED(device->QueryInterface(__uuidof(IDXGIDevice1), reinterpret_cast<void**>(&d1)))) {
        HRESULT hr = d1->SetMaximumFrameLatency(static_cast<UINT>(n));
        static std::atomic<bool> logged{false};
        if (!logged.exchange(true)) Log("maxFrameLatency: D3D11 device limited to %d queued frame(s) (0x%08lX)", n, hr);
        d1->Release();
    }
}

// Creates with our flag first; if the driver refuses, once more exactly as the game asked.
template <typename Desc, typename Create>
HRESULT CreateWithLatency(const Desc* desc, DXGI_SWAP_EFFECT effect, UINT flags, Create&& create, bool* added) {
    *added = false;
    if (desc && WantWaitable(effect, flags)) {
        Desc copy = *desc;
        copy.Flags = flags | kWaitableFlag;
        HRESULT hr = create(&copy);
        if (SUCCEEDED(hr)) {
            *added = true;
            return hr;
        }
        Log("maxFrameLatency: swap chain with a frame-latency object failed (0x%08lX %s); creating it as the game asked",
            hr, HrName(static_cast<uint32_t>(hr)));
    }
    return create(desc);
}

// ---------------------------------------------------------------- factory hooks --
using PFN_CreateSwapChain = HRESULT(STDMETHODCALLTYPE*)(IDXGIFactory*, IUnknown*, DXGI_SWAP_CHAIN_DESC*, IDXGISwapChain**);
using PFN_ForHwnd = HRESULT(STDMETHODCALLTYPE*)(IDXGIFactory2*, IUnknown*, HWND, const DXGI_SWAP_CHAIN_DESC1*,
                                                const DXGI_SWAP_CHAIN_FULLSCREEN_DESC*, IDXGIOutput*, IDXGISwapChain1**);
using PFN_ForCoreWindow = HRESULT(STDMETHODCALLTYPE*)(IDXGIFactory2*, IUnknown*, IUnknown*, const DXGI_SWAP_CHAIN_DESC1*,
                                                      IDXGIOutput*, IDXGISwapChain1**);
using PFN_ForComposition = HRESULT(STDMETHODCALLTYPE*)(IDXGIFactory2*, IUnknown*, const DXGI_SWAP_CHAIN_DESC1*,
                                                       IDXGIOutput*, IDXGISwapChain1**);

void LogCreate(const char* fn, HRESULT hr, UINT w, UINT h, int effect, UINT flags, bool added) {
    Log("%s(%ux%u effect=%d flags=0x%X%s) -> 0x%08lX %s", fn, w, h, effect, flags,
        added ? " +frame-latency object" : "", hr, HrName(static_cast<uint32_t>(hr)));
}

HRESULT STDMETHODCALLTYPE Hook_CreateSwapChain(IDXGIFactory* f, IUnknown* dev, DXGI_SWAP_CHAIN_DESC* desc,
                                               IDXGISwapChain** out) {
    auto real = reinterpret_cast<PFN_CreateSwapChain>(OriginalSlot(f, kCreateSwapChain));
    if (!real) return DXGI_ERROR_INVALID_CALL;
    ApplyDeviceLatency(dev);
    bool added = false;
    HRESULT hr = CreateWithLatency(desc, desc ? desc->SwapEffect : DXGI_SWAP_EFFECT_DISCARD, desc ? desc->Flags : 0,
                                   [&](const DXGI_SWAP_CHAIN_DESC* d) {
                                       return real(f, dev, const_cast<DXGI_SWAP_CHAIN_DESC*>(d), out);
                                   }, &added);
    if (desc) LogCreate("CreateSwapChain", hr, desc->BufferDesc.Width, desc->BufferDesc.Height, desc->SwapEffect, desc->Flags, added);
    if (SUCCEEDED(hr) && out && *out) Guard("hook swap chain", [&] { AfterCreate(*out, added); });
    return hr;
}

HRESULT STDMETHODCALLTYPE Hook_ForHwnd(IDXGIFactory2* f, IUnknown* dev, HWND wnd, const DXGI_SWAP_CHAIN_DESC1* desc,
                                       const DXGI_SWAP_CHAIN_FULLSCREEN_DESC* fs, IDXGIOutput* output, IDXGISwapChain1** out) {
    auto real = reinterpret_cast<PFN_ForHwnd>(OriginalSlot(f, kCreateSwapChainForHwnd));
    if (!real) return DXGI_ERROR_INVALID_CALL;
    ApplyDeviceLatency(dev);
    bool added = false;
    HRESULT hr = CreateWithLatency(desc, desc ? desc->SwapEffect : DXGI_SWAP_EFFECT_DISCARD, desc ? desc->Flags : 0,
                                   [&](const DXGI_SWAP_CHAIN_DESC1* d) { return real(f, dev, wnd, d, fs, output, out); }, &added);
    if (desc) LogCreate("CreateSwapChainForHwnd", hr, desc->Width, desc->Height, desc->SwapEffect, desc->Flags, added);
    if (SUCCEEDED(hr) && out && *out) Guard("hook swap chain", [&] { AfterCreate(*out, added); });
    return hr;
}

HRESULT STDMETHODCALLTYPE Hook_ForCoreWindow(IDXGIFactory2* f, IUnknown* dev, IUnknown* window,
                                             const DXGI_SWAP_CHAIN_DESC1* desc, IDXGIOutput* output, IDXGISwapChain1** out) {
    auto real = reinterpret_cast<PFN_ForCoreWindow>(OriginalSlot(f, kCreateSwapChainForCoreWindow));
    if (!real) return DXGI_ERROR_INVALID_CALL;
    ApplyDeviceLatency(dev);
    bool added = false;
    HRESULT hr = CreateWithLatency(desc, desc ? desc->SwapEffect : DXGI_SWAP_EFFECT_DISCARD, desc ? desc->Flags : 0,
                                   [&](const DXGI_SWAP_CHAIN_DESC1* d) { return real(f, dev, window, d, output, out); }, &added);
    if (desc) LogCreate("CreateSwapChainForCoreWindow", hr, desc->Width, desc->Height, desc->SwapEffect, desc->Flags, added);
    if (SUCCEEDED(hr) && out && *out) Guard("hook swap chain", [&] { AfterCreate(*out, added); });
    return hr;
}

HRESULT STDMETHODCALLTYPE Hook_ForComposition(IDXGIFactory2* f, IUnknown* dev, const DXGI_SWAP_CHAIN_DESC1* desc,
                                              IDXGIOutput* output, IDXGISwapChain1** out) {
    auto real = reinterpret_cast<PFN_ForComposition>(OriginalSlot(f, kCreateSwapChainForComposition));
    if (!real) return DXGI_ERROR_INVALID_CALL;
    ApplyDeviceLatency(dev);
    bool added = false;
    HRESULT hr = CreateWithLatency(desc, desc ? desc->SwapEffect : DXGI_SWAP_EFFECT_DISCARD, desc ? desc->Flags : 0,
                                   [&](const DXGI_SWAP_CHAIN_DESC1* d) { return real(f, dev, d, output, out); }, &added);
    if (desc) LogCreate("CreateSwapChainForComposition", hr, desc->Width, desc->Height, desc->SwapEffect, desc->Flags, added);
    if (SUCCEEDED(hr) && out && *out) Guard("hook swap chain", [&] { AfterCreate(*out, added); });
    return hr;
}

INIT_ONCE g_rulesLogOnce = INIT_ONCE_STATIC_INIT;
BOOL CALLBACK LogRules(PINIT_ONCE, PVOID, PVOID*) {
    const Config& c = GetConfig();
    Log("present rules: frameCap=%d maxFrameLatency=%d presentFixes=%d memoryWatch=%d", c.frameCap, c.maxFrameLatency,
        c.presentFixes ? 1 : 0, c.memoryWatch ? 1 : 0);
    AcquireSRWLockExclusive(&g_pacerLock);
    g_pacer.SetCap(c.frameCap, QpcFrequency());
    ReleaseSRWLockExclusive(&g_pacerLock);
    return TRUE;
}

}  // namespace

bool PresentRulesActive() {
    const Config& c = GetConfig();
    return c.frameCap > 0 || c.maxFrameLatency > 0 || c.presentFixes || c.memoryWatch;
}

void HookFactory(IUnknown* factory) {
    if (!factory || !PresentRulesActive()) return;
    InitOnceExecuteOnce(&g_rulesLogOnce, LogRules, nullptr, nullptr);
    if (!Guard("hook factory", [&] {
            PatchSlot(factory, kCreateSwapChain, reinterpret_cast<void*>(&Hook_CreateSwapChain), "IDXGIFactory::CreateSwapChain", "present rules");
            IDXGIFactory2* f2 = nullptr;
            if (SUCCEEDED(factory->QueryInterface(__uuidof(IDXGIFactory2), reinterpret_cast<void**>(&f2)))) {
                PatchSlot(f2, kCreateSwapChain, reinterpret_cast<void*>(&Hook_CreateSwapChain), "IDXGIFactory2::CreateSwapChain", "present rules");
                PatchSlot(f2, kCreateSwapChainForHwnd, reinterpret_cast<void*>(&Hook_ForHwnd), "IDXGIFactory2::CreateSwapChainForHwnd", "present rules");
                PatchSlot(f2, kCreateSwapChainForCoreWindow, reinterpret_cast<void*>(&Hook_ForCoreWindow),
                          "IDXGIFactory2::CreateSwapChainForCoreWindow", "present rules");
                PatchSlot(f2, kCreateSwapChainForComposition, reinterpret_cast<void*>(&Hook_ForComposition),
                          "IDXGIFactory2::CreateSwapChainForComposition", "present rules");
                f2->Release();
            }
        }))
        Log("present rules: hooking the factory faulted; rules are off for this game, which is otherwise unaffected");
}

void HookSwapChain(IUnknown* swapChain) {
    if (!swapChain || !PresentRulesActive()) return;
    InitOnceExecuteOnce(&g_rulesLogOnce, LogRules, nullptr, nullptr);
    Guard("hook swap chain", [&] {
        HookSwapChainVtables(swapChain);
        if (!Find(swapChain).swapChain) Remember(swapChain, nullptr, false);
    });
}

void ApplyToD3D11Device(IUnknown* device) {
    if (!device || !PresentRulesActive()) return;
    InitOnceExecuteOnce(&g_rulesLogOnce, LogRules, nullptr, nullptr);
    Guard("apply rules to D3D11 device", [&] {
        ApplyDeviceLatency(device);
        IDXGIDevice* dxgi = nullptr;
        if (FAILED(device->QueryInterface(__uuidof(IDXGIDevice), reinterpret_cast<void**>(&dxgi)))) return;
        IDXGIAdapter* adapter = nullptr;
        if (SUCCEEDED(dxgi->GetAdapter(&adapter))) {
            IDXGIFactory* factory = nullptr;
            if (SUCCEEDED(adapter->GetParent(__uuidof(IDXGIFactory), reinterpret_cast<void**>(&factory)))) {
                HookFactory(factory);
                factory->Release();
            }
            adapter->Release();
        }
        dxgi->Release();
    });
}

}  // namespace gw
