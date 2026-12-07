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

}  // namespace gw
