// Arithmetic for the phase-2 "maxListsPerSubmit" rule (d3d12/device_hooks.cpp).
#pragma once

namespace gw {

// How many ExecuteCommandLists calls `count` lists become with at most
// `maxPerCall` per call. maxPerCall <= 0 means no splitting (1 call).
inline int SubmitChunks(int count, int maxPerCall) {
    if (count <= 0) return 0;
    if (maxPerCall <= 0) return 1;
    return (count + maxPerCall - 1) / maxPerCall;
}

}  // namespace gw
