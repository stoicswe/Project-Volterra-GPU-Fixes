// gpuwrap.json reader. Portable C++ (no Windows headers) so it is unit-tested
// on every platform. Top-level keys hold diagnostics settings; the "rules"
// object holds the compatibility rules (phase 2). Each section only reads its
// own keys, so a rule can't change a diagnostics setting by reusing a name.
#pragma once

#include <string>
#include <vector>

namespace gw {

struct Config {
    bool log = true;                 // write a text log
    bool breadcrumbs = true;         // memory-mapped breadcrumb ring
    bool dred = true;                // D3D12 DRED auto-breadcrumbs + page faults
    bool watchDeviceRemoved = true;  // log GetDeviceRemovedReason + DRED on removal
    int  level = 1;                  // escalation level chosen by Game Fixer (1-4)
    char profile[64] = "default";    // profile name, for the log only

    // "rules": general compatibility fixes, applied by failure class rather
    // than per game. All off by default: without rules the wrapper only observes.
    int  frameCap = 0;               // max frames per second, 0 = no cap (1-1000)
    int  maxFrameLatency = 0;        // max frames queued on the GPU, 0 = game's choice (1-16)
    bool presentFixes = false;       // a crash inside Present drops the frame instead of the game
    bool copyQueueToDirect = false;  // D3D12 copy queues/lists become direct ones (driver copy-queue crashes)
    int  maxListsPerSubmit = 0;      // D3D12: split ExecuteCommandLists into calls of at most N lists (0 = off, 1-64)
    bool memoryWatch = false;        // log when video memory use passes 75% / 90% of the budget
    int  memoryBudgetPercent = 0;    // report this % of the video memory budget to the game (0 = off, 10-100)
    int  resetGuard = 0;             // after N GPU resets within 60 s, refuse new devices (0 = off, 1-4)
    bool logPipelineErrors = false;  // D3D12: log rejected pipeline states and feature checks
    bool d3d11On12 = false;          // D3D11 games get a D3D11On12 device (runs on the D3D12 driver)
    bool softwareGpu = false;        // D3D11 games draw with WARP (CPU) instead of the GPU: slow, but can't crash the driver
};

// Largest gpuwrap.json we read. Bigger files are read up to this size and a warning is added.
constexpr size_t kMaxConfigBytes = 64 * 1024;

// Parses `text` into `out`. Anything missing or invalid keeps its default and
// adds a human-readable line to `warnings`. Never throws on bad input.
void ParseConfig(const std::string& text, Config* out, std::vector<std::string>* warnings);

}  // namespace gw
