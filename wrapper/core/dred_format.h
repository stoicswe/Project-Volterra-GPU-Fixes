// Turns D3D12 DRED auto-breadcrumbs into log lines. The d3d12 proxy copies
// DRED's linked list into these plain structs, so the formatting (which list
// was running, which op, bounds checks) is unit-tested without a GPU.
#pragma once

#include <stdint.h>
#include <string>
#include <vector>

namespace gw {

struct DredList {
    std::string commandList;   // debug name, "" if unnamed
    std::string commandQueue;  // debug name, "" if unnamed
    uint32_t count = 0;        // ops recorded in this list
    bool hasLastDone = false;  // false if DRED gave no completion counter
    uint32_t lastDone = 0;     // ops the GPU finished
    const int32_t* ops = nullptr;  // `count` op codes, may be null
};

// Name of a D3D12_AUTO_BREADCRUMB_OP value, "?" if unknown.
const char* DredOpName(int32_t op);

// Lines describing every list the GPU did not finish, with up to `window`
// ops either side of the one that was running. Lists that finished are
// skipped. Bad data (null ops, counters past the end) is reported, not trusted.
std::vector<std::string> SummarizeDred(const std::vector<DredList>& lists, uint32_t window = 8,
                                       size_t maxLists = 64);

}  // namespace gw
