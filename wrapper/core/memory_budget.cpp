#include "memory_budget.h"

namespace gw {

uint64_t ScaledBudget(uint64_t budget, int percent) {
    if (percent <= 0 || percent >= 100) return budget;
    const uint64_t p = static_cast<uint64_t>(percent);
    return budget / 100 * p + (budget % 100) * p / 100;
}

bool BudgetWatch::OnQuery(uint64_t usage, uint64_t budget) {
    const bool over = budget > 0 && usage > budget;
    const bool report = over && !over_;
    if (report) ++episodes_;
    over_ = over;
    return report;
}

int MemoryAlarm::PercentOf(uint64_t usage, uint64_t budget) {
    if (budget == 0) return 0;
    const uint64_t pct = usage <= UINT64_MAX / 100 ? usage * 100 / budget : usage / (budget / 100 ? budget / 100 : 1);
    return pct > 1000 ? 1000 : static_cast<int>(pct);
}

int MemoryAlarm::OnSample(uint64_t usage, uint64_t budget) {
    if (budget == 0) return 0;
    const int pct = PercentOf(usage, budget);
    if (pct < kClearPercent) {  // cleared: the next rise is a new episode
        level_ = 0;
        return 0;
    }
    const int now = pct >= kCriticalPercent ? 2 : pct >= kHighPercent ? 1 : 0;
    if (now > level_) {
        level_ = now;
        return now;
    }
    return 0;  // same or lower level, but not cleared: stay quiet
}

}  // namespace gw
