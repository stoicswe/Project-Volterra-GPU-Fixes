// Windows side of the "resetGuard" rule (see core/reset_guard.h for why).
#pragma once

namespace gw {

// Called when a device watched by a proxy is removed. Always records the
// reset (the history also helps Game Fixer explain what happened); a second
// call within 2 s is treated as the same reset seen through another device.
void RecordGpuReset(const char* api);

// True when resetGuard is on and too many resets happened recently. Logs the
// reason and writes reset-guard.marker for Game Fixer. `fn` is for the log.
bool DeviceCreationBlocked(const char* fn);

}  // namespace gw
