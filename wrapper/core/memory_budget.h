// The arithmetic behind the phase-2 "memoryBudgetPercent" rule. Portable C++
// so it is unit-tested; the Windows side is common/memory_budget_win.cpp.
//
// Why: the Snapdragon 8cx Gen 3 has no video memory of its own. The GPU uses
// part of the PC's RAM, and Windows reports a "budget" for it. Engines that
// fill that budget completely (texture streaming, shader caches) push the rest
// of the PC into paging, which shows up as long stalls, GPU timeouts and
// "out of memory" device removals. Reporting a smaller budget to the game
// makes those engines keep less resident. Games that ignore the budget are
// unaffected.
#pragma once

#include <stdint.h>

namespace gw {

// percent of budget, rounded down without overflow. percent <= 0 or >= 100
// returns budget unchanged (rule off).
uint64_t ScaledBudget(uint64_t budget, int percent);

// Tracks when to log "the game is over the reduced budget", so the log gets
// one line per episode rather than one per query.
class BudgetWatch {
public:
    // Returns true when this query should be logged: the first time usage
    // goes over `budget`, and again only after it has come back under.
    bool OnQuery(uint64_t usage, uint64_t budget);
    int Episodes() const { return episodes_; }

private:
    bool over_ = false;
    int episodes_ = 0;
};

// The "memoryWatch" rule: while the game runs, video memory use is sampled
// about once a second and logged when it crosses 75% (high) or 90%
// (critical) of the budget the game was given. Running out of this shared
// memory is a common cause of the long stalls that end in GPU resets.
class MemoryAlarm {
public:
    static constexpr int kHighPercent = 75;
    static constexpr int kCriticalPercent = 90;
    static constexpr int kClearPercent = 70;  // must drop below this before warning again

    // Returns 1 (high) or 2 (critical) when the level rises to that for the
    // first time since use was last below kClearPercent; otherwise 0.
    int OnSample(uint64_t usage, uint64_t budget);
    int Level() const { return level_; }
    static int PercentOf(uint64_t usage, uint64_t budget);

private:
    int level_ = 0;
};

}  // namespace gw
