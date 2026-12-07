// Windows side of the "memoryBudgetPercent" rule (see core/memory_budget.h).
#pragma once

#include <windows.h>
#include <unknwn.h>

namespace gw {

// Patches IDXGIAdapter3::QueryVideoMemoryInfo on the adapters this factory
// makes, so the game sees memoryBudgetPercent of the real budget. No-op when
// the rule is off.
void HookMemoryBudget(IUnknown* factory);

}  // namespace gw
