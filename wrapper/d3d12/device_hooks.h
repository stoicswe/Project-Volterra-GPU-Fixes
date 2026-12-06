// Phase-2 rules on the D3D12 device, chosen by failure class:
//
//   copyQueueToDirect  Copy queues, allocators and command lists are created
//                      as DIRECT ones instead. A direct queue can do every
//                      copy a copy queue can, and goes through the driver's
//                      main (most tested) path. Targets texture-upload crashes
//                      on copy queues (Unity UUM-115028 and similar reports on
//                      Adreno). Cost: uploads no longer overlap rendering.
//   logPipelineErrors  Logs each rejected pipeline state with a short summary
//                      of what it asked for, and each feature the game checks
//                      (first time per feature, and every failure). Only
//                      observes; nothing the game passes is changed.
//
// The hooks patch the device class's vtable (shared by every device of that
// class), so they also apply to devices made by the same runtime later.
// [untested on the Dev Kit; covered by smoke tests on WARP in CI]
#pragma once

#include <windows.h>
#include <unknwn.h>

namespace gw {

// True when gpuwrap.json turns on any D3D12 device rule.
bool DeviceRulesActive();

// Applies the device rules to a newly created device (any ID3D12Device*).
void HookD3D12Device(IUnknown* device);

}  // namespace gw
