#include "pacing.h"

#include "policy.h"

namespace gw {

void FramePacer::SetCap(int fps, int64_t ticksPerSecond) {
    interval_ = (fps > 0 && ticksPerSecond > 0) ? ticksPerSecond / fps : 0;
    next_ = 0;
}

int64_t FramePacer::Delay(int64_t now) {
    if (interval_ <= 0) return 0;
    if (next_ == 0) {  // first frame
        next_ = now + interval_;
        return 0;
    }
    if (now >= next_) {
        // Late. Slightly late: keep the rhythm. Very late (loading, alt-tab): restart.
        next_ = (now - next_ > interval_) ? now + interval_ : next_ + interval_;
        return 0;
    }
    const int64_t wait = next_ - now;
    next_ += interval_;
    return wait;
}

uint32_t PresentFaults::OnFault() {
    ++total_;
    ++consecutive_;
    return consecutive_ >= kMaxConsecutive ? kDXGI_ERROR_DEVICE_REMOVED : kS_OK;
}

}  // namespace gw
