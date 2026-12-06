// gpuwrap.json reader. Portable C++ (no Windows headers) so it is unit-tested
// on every platform. Only top-level keys are read; nested sections such as
// "rules" belong to later phases and are skipped, even if they reuse a name.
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
};

// Largest gpuwrap.json we read. Bigger files are read up to this size and a warning is added.
constexpr size_t kMaxConfigBytes = 64 * 1024;

// Parses `text` into `out`. Anything missing or invalid keeps its default and
// adds a human-readable line to `warnings`. Never throws on bad input.
void ParseConfig(const std::string& text, Config* out, std::vector<std::string>* warnings);

}  // namespace gw
