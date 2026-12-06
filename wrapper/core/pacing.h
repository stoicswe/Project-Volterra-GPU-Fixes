// Frame pacing and Present-fault handling: the arithmetic behind the phase-2
// "frameCap" and "presentFixes" rules. Portable C++ so it is unit-tested; the
// Windows side (common/present_hooks.cpp) only sleeps and counts.
//
// Why these rules exist (failing-games research, Dec 2026): GPU hangs (TDR),
// "device removed" on Present and whole-system freezes on Adreno are most
// often reported under heavy, unpaced GPU load. Capping the frame rate and
// the number of frames queued on the GPU keeps each burst of GPU work short.
#pragma once

#include <stdint.h>

namespace gw {

// Spaces frames at least 1/cap seconds apart. Times are in ticks of any clock.
class FramePacer {
public:
    // fps <= 0 turns pacing off.
    void SetCap(int fps, int64_t ticksPerSecond);
    int64_t IntervalTicks() const { return interval_; }

    // Call once per presented frame with the current time. Returns how many
    // ticks to wait before presenting. A frame that is already late waits 0;
    // after a long stall (more than one interval late) the schedule restarts
    // from now instead of rushing to catch up.
    int64_t Delay(int64_t now);

private:
    int64_t interval_ = 0;
    int64_t next_ = 0;
};

// What to do when the real Present faults (crash inside the driver).
// A few dropped frames are invisible; endless faults are not, so after
// kMaxConsecutive in a row the game is told the device was removed, which
// sends well-behaved engines down their recovery path instead of a crash.
class PresentFaults {
public:
    static constexpr int kMaxConsecutive = 3;

    // Returns the HRESULT to give the game for this faulting Present.
    uint32_t OnFault();
    void OnSuccess() { consecutive_ = 0; }
    int Consecutive() const { return consecutive_; }
    int Total() const { return total_; }

private:
    int consecutive_ = 0;
    int total_ = 0;
};

constexpr uint32_t kDXGI_ERROR_DEVICE_REMOVED = 0x887A0005;

}  // namespace gw
