// Shared helpers for the Volterra proxy DLLs (dxgi.dll, d3d11.dll, d3d12.dll).
//
// Phase 1 scope: pass every call through to the real system DLL, log what
// happens, keep crash breadcrumbs on disk, and turn on D3D12 DRED.
// Nothing here changes what the game asks the driver to do.
#pragma once

#include <windows.h>
#include <stdint.h>

namespace gw {

// ---------------------------------------------------------------------------
// Configuration (gpuwrap.json next to the proxy DLL, written by Game Fixer).
// ---------------------------------------------------------------------------
struct Config {
    bool log = true;                 // write a text log
    bool breadcrumbs = true;         // memory-mapped breadcrumb ring
    bool dred = true;                // D3D12 DRED auto-breadcrumbs + page faults
    bool watchDeviceRemoved = true;  // log GetDeviceRemovedReason + DRED on removal
    int  level = 1;                  // escalation level chosen by Game Fixer (1-4)
    char profile[64] = "default";    // profile name, for the log only
};

// Loads gpuwrap.json once (thread-safe) and returns it. Missing file = defaults.
const Config& GetConfig();

// ---------------------------------------------------------------------------
// Real system DLL.
// ---------------------------------------------------------------------------
// Loads the real DLL from System32 by full path. Never call from DllMain.
// `fileName` is e.g. L"d3d12.dll". Returns nullptr on failure (logged).
HMODULE LoadRealDll(const wchar_t* fileName);

// GetProcAddress on the real DLL, cached by the caller.
template <typename T>
T RealProc(const wchar_t* dll, const char* name) {
    HMODULE m = LoadRealDll(dll);
    return m ? reinterpret_cast<T>(GetProcAddress(m, name)) : nullptr;
}

// ---------------------------------------------------------------------------
// Logging. Files go to %LOCALAPPDATA%\GameFixer\logs\<game exe name>\.
// ---------------------------------------------------------------------------
void Log(const char* fmt, ...);
void LogW(const wchar_t* fmt, ...);

// Directory the logs for this game go to (with trailing backslash).
const wchar_t* LogDir();

// Writes a small marker file the Game Fixer crash watcher looks for.
void WriteMarker(const wchar_t* fileName, const char* text);

// ---------------------------------------------------------------------------
// Breadcrumbs: a ring buffer in a memory-mapped file, so the last events
// survive even if the game is killed hard. Decode with tools/read_breadcrumbs.py.
// ---------------------------------------------------------------------------
enum class Crumb : uint32_t {
    ProcessAttach   = 1,
    ExportCall      = 2,  // a = HRESULT (if known)
    DeviceCreated   = 3,  // a = API (11 or 12), b = feature level
    DeviceRemoved   = 4,  // a = removal reason HRESULT
    DredEnabled     = 5,
    AdapterInfo     = 6,  // a = vendor id, b = device id
    Note            = 7,
};
void Breadcrumb(Crumb id, uint64_t a = 0, uint64_t b = 0, const char* text = nullptr);

// Name of the proxy module this code is linked into, e.g. "d3d12".
const char* ModuleTag();

// Formats an HRESULT as a short name when it is a well-known DXGI/D3D code.
const char* HrName(HRESULT hr);

}  // namespace gw
