#include "vtable_patch.h"

#include <atomic>

#include "gw.h"

// Every Volterra proxy exports this. A vtable slot that already points into a
// module exporting it was patched by one of our other proxies (dxgi and d3d11
// share the swap chain classes), so it is left alone instead of hooked twice.
extern "C" __declspec(dllexport) const int GwHookTag = 1;

namespace gw {
namespace {

struct Patch {
    void** vtbl;
    int slot;
    void* original;
};
constexpr int kMaxPatches = 96;
Patch g_patches[kMaxPatches];
std::atomic<int> g_patchCount{0};
SRWLOCK g_patchLock = SRWLOCK_INIT;

bool InOtherVolterraProxy(void* fn) {
    HMODULE m = nullptr;
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                            static_cast<LPCWSTR>(fn), &m))
        return false;
    return GetProcAddress(m, "GwHookTag") != nullptr;
}

}  // namespace

void* OriginalSlot(void* obj, int slot) {
    void** vt = *static_cast<void***>(obj);
    const int n = g_patchCount.load(std::memory_order_acquire);
    for (int i = 0; i < n; ++i)
        if (g_patches[i].vtbl == vt && g_patches[i].slot == slot) return g_patches[i].original;
    return nullptr;
}

void PatchSlot(void* obj, int slot, void* hook, const char* what, const char* area) {
    void** vt = *static_cast<void***>(obj);
    AcquireSRWLockExclusive(&g_patchLock);
    const int n = g_patchCount.load(std::memory_order_relaxed);
    bool done = false;
    for (int i = 0; i < n && !done; ++i) done = g_patches[i].vtbl == vt && g_patches[i].slot == slot;
    if (!done) {
        void* current = vt[slot];
        if (current == hook || InOtherVolterraProxy(current)) {
            // Already ours (this or another proxy). Nothing to do.
        } else if (n >= kMaxPatches) {
            Log("%s: too many classes to hook; %s left unhooked", area, what);
        } else {
            DWORD old = 0;
            if (VirtualProtect(&vt[slot], sizeof(void*), PAGE_READWRITE, &old)) {
                g_patches[n] = {vt, slot, current};
                g_patchCount.store(n + 1, std::memory_order_release);  // visible before the hook can run
                InterlockedExchangePointer(&vt[slot], hook);
                VirtualProtect(&vt[slot], sizeof(void*), old, &old);
                Log("%s: hooked %s", area, what);
            } else {
                Log("%s: could not unprotect the vtable for %s (error %lu); left unhooked", area, what, GetLastError());
            }
        }
    }
    ReleaseSRWLockExclusive(&g_patchLock);
}

}  // namespace gw
