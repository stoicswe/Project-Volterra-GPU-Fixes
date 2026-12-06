// The arithmetic behind the phase-2 "resetGuard" rule. Portable C++ so it is
// unit-tested; the Windows side (common/reset_guard_win.cpp) keeps the file.
//
// Why: Windows allows a few GPU resets (TDR) in a row, but by default the 5th
// within 60 seconds is treated as a broken driver and the PC crashes with a
// blue screen. A game whose GPU work keeps timing out on this driver will hit
// that if it recreates its device and carries on. resetGuard remembers recent
// resets (in a small file, so restarts of the game count too) and, once
// `limit` have happened within the window, refuses new hardware devices until
// the window has passed. The game then shows its own "couldn't start
// graphics" error or closes, instead of taking Windows down.
#pragma once

#include <stdint.h>

#include <string>
#include <vector>

namespace gw {

constexpr int64_t kResetWindowSeconds = 60;  // Windows' default TdrLimitTime

// Reads the reset history file: one Unix time (seconds) per line. Lines that
// aren't numbers are skipped. Never throws.
std::vector<int64_t> ParseResetTimes(const std::string& text);

// Keeps only the times within the window before `now` (newest last, at most 16).
std::vector<int64_t> PruneResetTimes(std::vector<int64_t> times, int64_t now);

std::string FormatResetTimes(const std::vector<int64_t>& times);

// True when `limit` or more resets happened within the window before `now`.
// limit <= 0 means the rule is off.
bool TooManyResets(const std::vector<int64_t>& times, int64_t now, int limit);

// Seconds until the oldest reset in the window falls out of it (0 if none).
int64_t SecondsUntilAllowed(const std::vector<int64_t>& times, int64_t now, int limit);

}  // namespace gw
