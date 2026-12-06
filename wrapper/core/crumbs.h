// Breadcrumb ring buffer layout. The proxies place it in a memory-mapped file
// so the last events survive a hard kill; tools/read_breadcrumbs.py decodes it.
// Portable so the ring logic (wrap-around, concurrent writers) is unit-tested.
#pragma once

#include <stddef.h>
#include <stdint.h>

namespace gw {

#pragma pack(push, 8)
struct CrumbEntry {        // 64 bytes
    int64_t  qpc;
    uint32_t threadId;
    uint32_t id;
    uint64_t a;
    uint64_t b;
    char     text[32];
};
struct CrumbHeader {       // 64 bytes
    char     magic[8];     // "GWCRUMB1"
    uint32_t entrySize;
    uint32_t capacity;
    int64_t  qpcFrequency;
    volatile int64_t next; // total entries written; slot = next % capacity
    uint32_t pid;
    char     module[28];
};
#pragma pack(pop)
static_assert(sizeof(CrumbEntry) == 64, "breadcrumb entry layout");
static_assert(sizeof(CrumbHeader) == 64, "breadcrumb header layout");

constexpr size_t CrumbBytes(uint32_t capacity) { return sizeof(CrumbHeader) + size_t(capacity) * sizeof(CrumbEntry); }

// Formats `mem` (CrumbBytes(capacity) bytes). Returns nullptr if too small or capacity is 0.
CrumbHeader* CrumbInit(void* mem, size_t bytes, uint32_t capacity, int64_t qpcFrequency, uint32_t pid, const char* module);

// Thread-safe append. `text` may be null; longer text is cut to 31 chars.
void CrumbAppend(CrumbHeader* h, int64_t qpc, uint32_t threadId, uint32_t id, uint64_t a, uint64_t b, const char* text);

// i-th oldest entry still in the ring (0 = oldest). Returns nullptr past the end.
const CrumbEntry* CrumbAt(const CrumbHeader* h, uint64_t i);
uint64_t CrumbCount(const CrumbHeader* h);

}  // namespace gw
