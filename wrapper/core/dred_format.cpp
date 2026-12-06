#include "dred_format.h"

#include <cstdio>

namespace gw {

const char* DredOpName(int32_t op) {
    // Matches D3D12_AUTO_BREADCRUMB_OP in d3d12.h (0..44). Newer ops print as "?".
    static const char* const names[] = {
        "SetMarker", "BeginEvent", "EndEvent", "DrawInstanced", "DrawIndexedInstanced",
        "ExecuteIndirect", "Dispatch", "CopyBufferRegion", "CopyTextureRegion", "CopyResource",
        "CopyTiles", "ResolveSubresource", "ClearRenderTargetView", "ClearUnorderedAccessView",
        "ClearDepthStencilView", "ResourceBarrier", "ExecuteBundle", "Present",
        "ResolveQueryData", "BeginSubmission", "EndSubmission", "DecodeFrame",
        "ProcessFrames", "AtomicCopyBufferUint", "AtomicCopyBufferUint64",
        "ResolveSubresourceRegion", "WriteBufferImmediate", "DecodeFrame1",
        "SetProtectedResourceSession", "DecodeFrame2", "ProcessFrames1",
        "BuildRaytracingAccelerationStructure", "EmitRaytracingAccelerationStructurePostbuildInfo",
        "CopyRaytracingAccelerationStructure", "DispatchRays", "InitializeMetaCommand",
        "ExecuteMetaCommand", "EstimateMotion", "ResolveMotionVectorHeap",
        "SetPipelineState1", "InitializeExtensionCommand", "ExecuteExtensionCommand",
        "DispatchMesh", "EncodeFrame", "ResolveEncoderOutputMetadata",
    };
    if (op < 0 || static_cast<size_t>(op) >= sizeof(names) / sizeof(names[0])) return "?";
    return names[op];
}

std::vector<std::string> SummarizeDred(const std::vector<DredList>& lists, uint32_t window, size_t maxLists) {
    std::vector<std::string> out;
    char buf[512];
    size_t shown = 0;
    for (size_t li = 0; li < lists.size(); ++li) {
        const DredList& l = lists[li];
        if (l.hasLastDone && l.lastDone >= l.count) continue;  // finished: not the culprit
        if (shown == maxLists) {
            out.push_back("DRED: more unfinished command lists not shown");
            break;
        }
        ++shown;
        const char* listName = l.commandList.empty() ? "(unnamed)" : l.commandList.c_str();
        const char* queueName = l.commandQueue.empty() ? "(unnamed)" : l.commandQueue.c_str();
        if (!l.hasLastDone) {
            std::snprintf(buf, sizeof(buf), "DRED: command list '%s' on queue '%s': %u ops, completion unknown",
                          listName, queueName, l.count);
            out.push_back(buf);
            continue;
        }
        std::snprintf(buf, sizeof(buf), "DRED: unfinished command list '%s' on queue '%s': %u of %u ops completed",
                      listName, queueName, l.lastDone, l.count);
        out.push_back(buf);
        if (!l.ops) {
            out.push_back("DRED:   (no op history recorded)");
            continue;
        }
        uint32_t done = l.lastDone;
        uint32_t from = done > window ? done - window : 0;
        uint32_t to = l.count < done + window ? l.count : done + window;
        for (uint32_t i = from; i < to; ++i) {
            const char* state = i < done ? "done   " : (i == done ? "RUNNING" : "pending");
            std::snprintf(buf, sizeof(buf), "DRED:   %s op %u: %s (%d)", state, i, DredOpName(l.ops[i]), l.ops[i]);
            out.push_back(buf);
        }
    }
    if (shown == 0 && !lists.empty()) out.push_back("DRED: every recorded command list finished; the fault was outside them");
    if (lists.empty()) out.push_back("DRED: no breadcrumbs recorded (DRED may not have been on before the device was created)");
    return out;
}

}  // namespace gw
