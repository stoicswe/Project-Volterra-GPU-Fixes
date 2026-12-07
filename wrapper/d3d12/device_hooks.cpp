#include "device_hooks.h"

#include <d3d12.h>
#include <stdio.h>

#include <atomic>

#include "../common/gw.h"
#include "../common/vtable_patch.h"
#include "../core/submit_split.h"

namespace gw {
namespace {

// ID3D12Device slots (IUnknown 0-2, ID3D12Object 3-6, then the device methods
// in d3d12.h order). Each later interface appends to the previous one.
constexpr int kCreateCommandQueue = 8;
constexpr int kCreateCommandAllocator = 9;
constexpr int kCreateGraphicsPipelineState = 10;
constexpr int kCreateComputePipelineState = 11;
constexpr int kCreateCommandList = 12;
constexpr int kCheckFeatureSupport = 13;
constexpr int kCreatePipelineState = 47;   // ID3D12Device2
constexpr int kCreateCommandList1 = 51;    // ID3D12Device4
constexpr int kCreateCommandQueue1 = 75;   // ID3D12Device9

constexpr const char* kArea = "device rules";

bool CopyToDirect() { return GetConfig().copyQueueToDirect; }
int MaxListsPerSubmit() { return GetConfig().maxListsPerSubmit; }

// ------------------------------------------------------- split submissions --
constexpr int kExecuteCommandLists = 10;  // ID3D12CommandQueue (checked in tests/vtable_slots.c)
using PFN_Execute = void(STDMETHODCALLTYPE*)(ID3D12CommandQueue*, UINT, ID3D12CommandList* const*);
std::atomic<int> g_splitLogs{0};

// One ExecuteCommandLists call with many lists becomes several calls of at
// most maxListsPerSubmit lists, in the same order on the same queue (D3D12
// runs them in order either way). Each call is a point where Windows can
// switch to other GPU work, so one huge frame doesn't hold the GPU long
// enough to time out.
void STDMETHODCALLTYPE Hook_ExecuteCommandLists(ID3D12CommandQueue* q, UINT count, ID3D12CommandList* const* lists) {
    auto real = reinterpret_cast<PFN_Execute>(OriginalSlot(q, kExecuteCommandLists));
    if (!real) return;
    const int max = MaxListsPerSubmit();
    if (max <= 0 || count <= static_cast<UINT>(max) || !lists) {
        real(q, count, lists);
        return;
    }
    if (g_splitLogs.fetch_add(1) < 4)
        Log("%s: split a submission of %u command lists into %d (maxListsPerSubmit=%d)", "device rules", count,
            SubmitChunks(static_cast<int>(count), max), max);
    for (UINT at = 0; at < count; at += static_cast<UINT>(max)) {
        const UINT n = (count - at < static_cast<UINT>(max)) ? count - at : static_cast<UINT>(max);
        real(q, n, lists + at);
    }
}

void HookQueue(void* queue) {
    if (!queue || MaxListsPerSubmit() <= 0) return;
    ID3D12CommandQueue* q = nullptr;
    if (FAILED(static_cast<IUnknown*>(queue)->QueryInterface(__uuidof(ID3D12CommandQueue), reinterpret_cast<void**>(&q))) || !q)
        return;
    PatchSlot(q, kExecuteCommandLists, reinterpret_cast<void*>(&Hook_ExecuteCommandLists),
              "ID3D12CommandQueue::ExecuteCommandLists", "device rules");
    q->Release();
}
bool LogPipelines() { return GetConfig().logPipelineErrors; }

// Logs "<what>: copy -> direct" the first few times, so a log shows the rule
// was used without one line per upload.
std::atomic<int> g_convertedLogs{0};
D3D12_COMMAND_LIST_TYPE Convert(D3D12_COMMAND_LIST_TYPE t, const char* what) {
    if (t != D3D12_COMMAND_LIST_TYPE_COPY || !CopyToDirect()) return t;
    if (g_convertedLogs.fetch_add(1) < 8) {
        Log("%s: made a DIRECT %s instead of a COPY one (copyQueueToDirect)", kArea, what);
        Breadcrumb(Crumb::RuleApplied, 0, 0, what);
    }
    return D3D12_COMMAND_LIST_TYPE_DIRECT;
}

// ------------------------------------------------------------ queues/lists --
using PFN_CreateQueue = HRESULT(STDMETHODCALLTYPE*)(ID3D12Device*, const D3D12_COMMAND_QUEUE_DESC*, REFIID, void**);
using PFN_CreateQueue1 = HRESULT(STDMETHODCALLTYPE*)(ID3D12Device*, const D3D12_COMMAND_QUEUE_DESC*, REFIID, REFIID,
                                                      void**);
using PFN_CreateAllocator = HRESULT(STDMETHODCALLTYPE*)(ID3D12Device*, D3D12_COMMAND_LIST_TYPE, REFIID, void**);
using PFN_CreateList = HRESULT(STDMETHODCALLTYPE*)(ID3D12Device*, UINT, D3D12_COMMAND_LIST_TYPE, ID3D12CommandAllocator*,
                                                    ID3D12PipelineState*, REFIID, void**);
using PFN_CreateList1 = HRESULT(STDMETHODCALLTYPE*)(ID3D12Device*, UINT, D3D12_COMMAND_LIST_TYPE,
                                                     D3D12_COMMAND_LIST_FLAGS, REFIID, void**);

HRESULT STDMETHODCALLTYPE Hook_CreateCommandQueue(ID3D12Device* d, const D3D12_COMMAND_QUEUE_DESC* desc, REFIID riid,
                                                  void** out) {
    auto real = reinterpret_cast<PFN_CreateQueue>(OriginalSlot(d, kCreateCommandQueue));
    if (!real) return E_FAIL;
    if (!desc) return real(d, desc, riid, out);
    D3D12_COMMAND_QUEUE_DESC copy = *desc;
    copy.Type = Convert(copy.Type, "command queue");
    HRESULT hr = real(d, &copy, riid, out);
    if (SUCCEEDED(hr) && out && *out) Guard("hook queue", [&] { HookQueue(*out); });
    return hr;
}

HRESULT STDMETHODCALLTYPE Hook_CreateCommandQueue1(ID3D12Device* d, const D3D12_COMMAND_QUEUE_DESC* desc,
                                                   REFIID creator, REFIID riid, void** out) {
    auto real = reinterpret_cast<PFN_CreateQueue1>(OriginalSlot(d, kCreateCommandQueue1));
    if (!real) return E_FAIL;
    if (!desc) return real(d, desc, creator, riid, out);
    D3D12_COMMAND_QUEUE_DESC copy = *desc;
    copy.Type = Convert(copy.Type, "command queue");
    HRESULT hr = real(d, &copy, creator, riid, out);
    if (SUCCEEDED(hr) && out && *out) Guard("hook queue", [&] { HookQueue(*out); });
    return hr;
}

HRESULT STDMETHODCALLTYPE Hook_CreateCommandAllocator(ID3D12Device* d, D3D12_COMMAND_LIST_TYPE type, REFIID riid,
                                                      void** out) {
    auto real = reinterpret_cast<PFN_CreateAllocator>(OriginalSlot(d, kCreateCommandAllocator));
    if (!real) return E_FAIL;
    return real(d, Convert(type, "command allocator"), riid, out);
}

HRESULT STDMETHODCALLTYPE Hook_CreateCommandList(ID3D12Device* d, UINT node, D3D12_COMMAND_LIST_TYPE type,
                                                 ID3D12CommandAllocator* alloc, ID3D12PipelineState* pso, REFIID riid,
                                                 void** out) {
    auto real = reinterpret_cast<PFN_CreateList>(OriginalSlot(d, kCreateCommandList));
    if (!real) return E_FAIL;
    return real(d, node, Convert(type, "command list"), alloc, pso, riid, out);
}

HRESULT STDMETHODCALLTYPE Hook_CreateCommandList1(ID3D12Device* d, UINT node, D3D12_COMMAND_LIST_TYPE type,
                                                  D3D12_COMMAND_LIST_FLAGS flags, REFIID riid, void** out) {
    auto real = reinterpret_cast<PFN_CreateList1>(OriginalSlot(d, kCreateCommandList1));
    if (!real) return E_FAIL;
    return real(d, node, Convert(type, "command list"), flags, riid, out);
}

// ------------------------------------------------------------ pipeline log --
constexpr int kMaxPipelineLogs = 32;
std::atomic<int> g_pipelineLogs{0};

bool TakePipelineLogSlot() {
    const int n = g_pipelineLogs.fetch_add(1);
    if (n == kMaxPipelineLogs) Log("%s: more pipeline states were rejected; not logging the rest", kArea);
    return n < kMaxPipelineLogs;
}

void LogGraphicsPso(HRESULT hr, const D3D12_GRAPHICS_PIPELINE_STATE_DESC* d) {
    if (!TakePipelineLogSlot()) return;
    const uint32_t h = static_cast<uint32_t>(hr);
    if (!d) {
        Log("PIPELINE REJECTED: graphics, no description -> 0x%08lX %s", hr, HrName(h));
        return;
    }
    char rtv[96] = "";
    int at = 0;
    for (UINT i = 0; i < d->NumRenderTargets && i < 8 && at < 80; ++i)
        at += _snprintf_s(rtv + at, sizeof(rtv) - at, _TRUNCATE, "%s%d", i ? "," : "", (int)d->RTVFormats[i]);
    Log("PIPELINE REJECTED: graphics -> 0x%08lX %s: %s. VS=%zuB PS=%zuB DS=%zuB HS=%zuB GS=%zuB inputs=%u "
        "targets=%u [%s] depth=%d samples=%u/%u topology=%d rootSig=%s streamOut=%u",
        hr, HrName(h), HrMeaning(h), d->VS.BytecodeLength, d->PS.BytecodeLength, d->DS.BytecodeLength,
        d->HS.BytecodeLength, d->GS.BytecodeLength, d->InputLayout.NumElements, d->NumRenderTargets, rtv,
        (int)d->DSVFormat, d->SampleDesc.Count, d->SampleDesc.Quality, (int)d->PrimitiveTopologyType,
        d->pRootSignature ? "set" : "from shader", d->StreamOutput.NumEntries);
}

void LogComputePso(HRESULT hr, const D3D12_COMPUTE_PIPELINE_STATE_DESC* d) {
    if (!TakePipelineLogSlot()) return;
    const uint32_t h = static_cast<uint32_t>(hr);
    Log("PIPELINE REJECTED: compute -> 0x%08lX %s: %s. CS=%zuB rootSig=%s", hr, HrName(h), HrMeaning(h),
        d ? d->CS.BytecodeLength : 0, (d && d->pRootSignature) ? "set" : "from shader");
}

using PFN_GraphicsPso = HRESULT(STDMETHODCALLTYPE*)(ID3D12Device*, const D3D12_GRAPHICS_PIPELINE_STATE_DESC*, REFIID,
                                                     void**);
using PFN_ComputePso = HRESULT(STDMETHODCALLTYPE*)(ID3D12Device*, const D3D12_COMPUTE_PIPELINE_STATE_DESC*, REFIID,
                                                    void**);
using PFN_StreamPso = HRESULT(STDMETHODCALLTYPE*)(ID3D12Device*, const D3D12_PIPELINE_STATE_STREAM_DESC*, REFIID,
                                                   void**);
using PFN_CheckFeature = HRESULT(STDMETHODCALLTYPE*)(ID3D12Device*, D3D12_FEATURE, void*, UINT);

HRESULT STDMETHODCALLTYPE Hook_CreateGraphicsPipelineState(ID3D12Device* d, const D3D12_GRAPHICS_PIPELINE_STATE_DESC* desc,
                                                           REFIID riid, void** out) {
    auto real = reinterpret_cast<PFN_GraphicsPso>(OriginalSlot(d, kCreateGraphicsPipelineState));
    if (!real) return E_FAIL;
    HRESULT hr = real(d, desc, riid, out);
    // A null `out` is the documented "would this work?" probe; S_FALSE is its success.
    if (FAILED(hr) && LogPipelines()) Guard("pipeline log", [&] { LogGraphicsPso(hr, desc); });
    return hr;
}

HRESULT STDMETHODCALLTYPE Hook_CreateComputePipelineState(ID3D12Device* d, const D3D12_COMPUTE_PIPELINE_STATE_DESC* desc,
                                                          REFIID riid, void** out) {
    auto real = reinterpret_cast<PFN_ComputePso>(OriginalSlot(d, kCreateComputePipelineState));
    if (!real) return E_FAIL;
    HRESULT hr = real(d, desc, riid, out);
    if (FAILED(hr) && LogPipelines()) Guard("pipeline log", [&] { LogComputePso(hr, desc); });
    return hr;
}

HRESULT STDMETHODCALLTYPE Hook_CreatePipelineState(ID3D12Device* d, const D3D12_PIPELINE_STATE_STREAM_DESC* desc,
                                                   REFIID riid, void** out) {
    auto real = reinterpret_cast<PFN_StreamPso>(OriginalSlot(d, kCreatePipelineState));
    if (!real) return E_FAIL;
    HRESULT hr = real(d, desc, riid, out);
    if (FAILED(hr) && LogPipelines() && TakePipelineLogSlot()) {
        const uint32_t h = static_cast<uint32_t>(hr);
        Log("PIPELINE REJECTED: stream (Device2::CreatePipelineState, %zu bytes) -> 0x%08lX %s: %s",
            desc ? desc->SizeInBytes : 0, hr, HrName(h), HrMeaning(h));
    }
    return hr;
}

// ------------------------------------------------------------- feature log --
// D3D12_FEATURE values are small (0-60ish today); anything larger shares the last bit.
constexpr int kFeatureBits = 128;
std::atomic<uint32_t> g_featureSeen[kFeatureBits / 32];
std::atomic<int> g_featureFailLogs{0};

HRESULT STDMETHODCALLTYPE Hook_CheckFeatureSupport(ID3D12Device* d, D3D12_FEATURE feature, void* data, UINT size) {
    auto real = reinterpret_cast<PFN_CheckFeature>(OriginalSlot(d, kCheckFeatureSupport));
    if (!real) return E_FAIL;
    HRESULT hr = real(d, feature, data, size);
    if (!LogPipelines()) return hr;
    const int f = static_cast<int>(feature);
    const int bit = (f >= 0 && f < kFeatureBits) ? f : kFeatureBits - 1;
    const uint32_t mask = 1u << (bit % 32);
    const bool first = (g_featureSeen[bit / 32].fetch_or(mask) & mask) == 0;
    if (FAILED(hr) ? g_featureFailLogs.fetch_add(1) < 32 : first) {
        const uint32_t h = static_cast<uint32_t>(hr);
        Log("CheckFeatureSupport(feature %d, %u bytes) -> 0x%08lX %s%s", f, size, hr, HrName(h),
            FAILED(hr) ? " (the game may treat this GPU as unsupported)" : "");
    }
    return hr;
}

template <typename T>
T* As(IUnknown* obj) {
    T* p = nullptr;
    if (FAILED(obj->QueryInterface(__uuidof(T), reinterpret_cast<void**>(&p)))) return nullptr;
    return p;
}

}  // namespace

bool DeviceRulesActive() {
    const Config& c = GetConfig();
    return c.copyQueueToDirect || c.logPipelineErrors || c.maxListsPerSubmit > 0;
}

void HookD3D12Device(IUnknown* device) {
    if (!device || !DeviceRulesActive()) return;
    static std::atomic<bool> logged{false};
    if (!logged.exchange(true))
        Log("%s: copyQueueToDirect=%d logPipelineErrors=%d maxListsPerSubmit=%d", kArea, GetConfig().copyQueueToDirect,
            GetConfig().logPipelineErrors, GetConfig().maxListsPerSubmit);
    if (!Guard("hook D3D12 device", [&] {
            ID3D12Device* d = As<ID3D12Device>(device);
            if (!d) return;
            if (CopyToDirect() || MaxListsPerSubmit() > 0) {
                PatchSlot(d, kCreateCommandQueue, reinterpret_cast<void*>(&Hook_CreateCommandQueue),
                          "ID3D12Device::CreateCommandQueue", kArea);
                if (auto* d9 = As<ID3D12Device9>(d)) {
                    PatchSlot(d9, kCreateCommandQueue1, reinterpret_cast<void*>(&Hook_CreateCommandQueue1),
                              "ID3D12Device9::CreateCommandQueue1", kArea);
                    d9->Release();
                }
            }
            if (CopyToDirect()) {
                PatchSlot(d, kCreateCommandAllocator, reinterpret_cast<void*>(&Hook_CreateCommandAllocator),
                          "ID3D12Device::CreateCommandAllocator", kArea);
                PatchSlot(d, kCreateCommandList, reinterpret_cast<void*>(&Hook_CreateCommandList),
                          "ID3D12Device::CreateCommandList", kArea);
                if (auto* d4 = As<ID3D12Device4>(d)) {
                    PatchSlot(d4, kCreateCommandList1, reinterpret_cast<void*>(&Hook_CreateCommandList1),
                              "ID3D12Device4::CreateCommandList1", kArea);
                    d4->Release();
                }
            }
            if (LogPipelines()) {
                PatchSlot(d, kCreateGraphicsPipelineState, reinterpret_cast<void*>(&Hook_CreateGraphicsPipelineState),
                          "ID3D12Device::CreateGraphicsPipelineState", kArea);
                PatchSlot(d, kCreateComputePipelineState, reinterpret_cast<void*>(&Hook_CreateComputePipelineState),
                          "ID3D12Device::CreateComputePipelineState", kArea);
                PatchSlot(d, kCheckFeatureSupport, reinterpret_cast<void*>(&Hook_CheckFeatureSupport),
                          "ID3D12Device::CheckFeatureSupport", kArea);
                if (auto* d2 = As<ID3D12Device2>(d)) {
                    PatchSlot(d2, kCreatePipelineState, reinterpret_cast<void*>(&Hook_CreatePipelineState),
                              "ID3D12Device2::CreatePipelineState", kArea);
                    d2->Release();
                }
            }
            d->Release();
        }))
        Log("%s: hooking the device faulted; rules not applied, the game is unaffected", kArea);
}

}  // namespace gw
