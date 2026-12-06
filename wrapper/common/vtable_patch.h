// Shared COM vtable patching for the phase-2 rules. A patch replaces one slot
// of a class's vtable, so it applies to every object of that class. Patches
// are never undone: the proxies stay loaded for the life of the process.
#pragma once

#include <windows.h>

namespace gw {

// The function that was in `slot` of obj's vtable before we patched it, or
// nullptr if this module didn't patch it.
void* OriginalSlot(void* obj, int slot);

// Points `slot` of obj's vtable at `hook`. Skips slots already patched by this
// or another Volterra proxy. `what` and `area` are only used for the log
// ("<area>: hooked <what>").
void PatchSlot(void* obj, int slot, void* hook, const char* what, const char* area);

}  // namespace gw
