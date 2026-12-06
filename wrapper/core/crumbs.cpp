#include "crumbs.h"

#include <cstring>

#if defined(_MSC_VER)
#include <intrin.h>
static int64_t AtomicFetchAdd(volatile int64_t* p) { return _InterlockedExchangeAdd64(reinterpret_cast<volatile long long*>(p), 1); }
#else
static int64_t AtomicFetchAdd(volatile int64_t* p) { return __atomic_fetch_add(p, 1, __ATOMIC_SEQ_CST); }
#endif

namespace gw {

CrumbHeader* CrumbInit(void* mem, size_t bytes, uint32_t capacity, int64_t qpcFrequency, uint32_t pid, const char* module) {
    if (!mem || capacity == 0 || bytes < CrumbBytes(capacity)) return nullptr;
    std::memset(mem, 0, CrumbBytes(capacity));
    auto* h = static_cast<CrumbHeader*>(mem);
    std::memcpy(h->magic, "GWCRUMB1", 8);
    h->entrySize = sizeof(CrumbEntry);
    h->capacity = capacity;
    h->qpcFrequency = qpcFrequency;
    h->next = 0;
    h->pid = pid;
    if (module) {
        std::strncpy(h->module, module, sizeof(h->module) - 1);
        h->module[sizeof(h->module) - 1] = 0;
    }
    return h;
}

void CrumbAppend(CrumbHeader* h, int64_t qpc, uint32_t threadId, uint32_t id, uint64_t a, uint64_t b, const char* text) {
    if (!h || h->capacity == 0) return;
    int64_t n = AtomicFetchAdd(&h->next);
    auto* e = reinterpret_cast<CrumbEntry*>(h + 1) + (static_cast<uint64_t>(n) % h->capacity);
    e->qpc = qpc;
    e->threadId = threadId;
    e->id = id;
    e->a = a;
    e->b = b;
    if (text) {
        std::strncpy(e->text, text, sizeof(e->text) - 1);
        e->text[sizeof(e->text) - 1] = 0;
    } else {
        e->text[0] = 0;
    }
}

uint64_t CrumbCount(const CrumbHeader* h) {
    if (!h) return 0;
    uint64_t n = static_cast<uint64_t>(h->next);
    return n < h->capacity ? n : h->capacity;
}

const CrumbEntry* CrumbAt(const CrumbHeader* h, uint64_t i) {
    if (!h || i >= CrumbCount(h)) return nullptr;
    uint64_t total = static_cast<uint64_t>(h->next);
    uint64_t first = total > h->capacity ? total - h->capacity : 0;
    return reinterpret_cast<const CrumbEntry*>(h + 1) + ((first + i) % h->capacity);
}

}  // namespace gw
