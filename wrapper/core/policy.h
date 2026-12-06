// What the proxies do when something goes wrong in a call, per export.
// Portable C++ so the table is unit-tested.
//
// Critical calls (device/factory creation): the game can't run without them.
// If the real call faults, the proxy returns an error code instead, so the
// engine can show its own error or fall back to another graphics API.
//
// Non-critical calls (debug interfaces, opt-in features, hints): the game
// works without them. If the real export is missing on this Windows build, or
// the call faults, the proxy returns the "not supported" answer the game
// already has to handle on other PCs, and the game keeps running.
#pragma once

#include <stdint.h>

namespace gw {

struct ExportPolicy {
    const char* name;
    bool critical;
    uint32_t fallbackHr;  // returned when the real export is missing or faults
    const char* why;      // for the log
};

// Returns the policy for an export we implement, or nullptr.
const ExportPolicy* FindPolicy(const char* exportName);

// Every policy entry, for tests and docs.
const ExportPolicy* AllPolicies(int* count);

// Short name for well-known HRESULTs ("DXGI_ERROR_DEVICE_HUNG"); "" if unknown.
const char* HrName(uint32_t hr);

// Plain-English meaning for the log ("the GPU took too long and Windows reset it").
const char* HrMeaning(uint32_t hr);

constexpr uint32_t kS_OK = 0x00000000;
constexpr uint32_t kE_FAIL = 0x80004005;
constexpr uint32_t kE_NOINTERFACE = 0x80004002;
constexpr uint32_t kDXGI_ERROR_UNSUPPORTED = 0x887A0004;

}  // namespace gw
