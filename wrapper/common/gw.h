// Shared helpers for the Volterra proxy DLLs (dxgi.dll, d3d11.dll, d3d12.dll).
//
// Phase 1 scope: pass every call through to the real system DLL, log what
// happens, keep crash breadcrumbs on disk, and turn on D3D12 DRED.
//
// Ground rules for this code, because it runs inside someone else's game:
//  * Our own logging/diagnostics must never crash or stall the game. Each
//    diagnostic step runs under Guard(); a fault there is logged and skipped.
//  * When a real DirectX call faults, the proxy follows core/policy.h:
//    non-critical calls get a harmless "not supported" answer and the game
//    keeps running; critical calls return an error instead of crashing, so
//    the engine can report it or fall back to another API.
//  * Every problem is written to the log with what happened and what we did.
#pragma once

#include <windows.h>
#include <stdint.h>

#include <initializer_list>
#include <type_traits>

#include "../core/config.h"
#include "../core/policy.h"

namespace gw {

// gpuwrap.json next to the proxy DLL, loaded once. Missing file = defaults.
const Config& GetConfig();

// ---------------------------------------------------------------------------
// Real system DLL.
// ---------------------------------------------------------------------------
// Loads the real DLL from System32 by full path. Never call from DllMain.
// On failure logs a "FATAL:" line (Game Fixer looks for it) and returns nullptr.
HMODULE LoadRealDll(const wchar_t* fileName);

template <typename T>
T RealProc(const wchar_t* dll, const char* name) {
    HMODULE m = LoadRealDll(dll);
    return m ? reinterpret_cast<T>(reinterpret_cast<void*>(GetProcAddress(m, name))) : nullptr;
}

// ---------------------------------------------------------------------------
// Logging. Files go to %LOCALAPPDATA%\GameFixer\logs\<game exe name>
// (or %TEMP%\GameFixer\logs\... if that can't be created).
// ---------------------------------------------------------------------------
void Log(const char* fmt, ...);
void LogW(const wchar_t* fmt, ...);
const wchar_t* LogDir();
void WriteMarker(const wchar_t* fileName, const char* text);

// ---------------------------------------------------------------------------
// Breadcrumbs (see core/crumbs.h). Decode with tools/read_breadcrumbs.py.
// ---------------------------------------------------------------------------
enum class Crumb : uint32_t {
    ProcessAttach   = 1,
    ExportCall      = 2,  // a = HRESULT (if known)
    DeviceCreated   = 3,  // a = HRESULT, b = feature level
    DeviceRemoved   = 4,  // a = removal reason HRESULT
    DredEnabled     = 5,
    AdapterInfo     = 6,  // a = vendor id, b = device id
    Note            = 7,
    CaughtFault     = 8,  // a = exception code
    RuleApplied     = 9,  // text = what a phase-2 rule changed
};
void Breadcrumb(Crumb id, uint64_t a = 0, uint64_t b = 0, const char* text = nullptr);

// Name of the proxy module this code is linked into, e.g. "d3d12".
const char* ModuleTag();

// ---------------------------------------------------------------------------
// Fault guards.
// ---------------------------------------------------------------------------
using GuardFn = void (*)(void* ctx);

// Runs fn(ctx). If it raises a hardware fault (access violation, illegal
// instruction, ...) logs `what` and returns false with the code. C++
// exceptions and stack overflows are not caught.
bool Guarded(const char* what, GuardFn fn, void* ctx, unsigned long* exceptionCode);

template <typename F>
bool Guard(const char* what, F&& f, unsigned long* exceptionCode = nullptr) {
    using Fn = typename std::remove_reference<F>::type;
    return Guarded(what, [](void* c) { (*static_cast<Fn*>(c))(); }, &f, exceptionCode);
}

// Test hook for wrapper/tests/smoke_tests.cpp: when the environment variable
// GW_TEST_FAULT names an export, that export raises an access violation
// instead of calling the real function, to prove the guard works in a real
// process. Never set by Game Fixer.
bool TestFaultRequested(const char* exportName);
void RaiseTestFault();

// Logs a fault caught in a real call and leaves wrapper-caught.marker.
void NoteCaughtFault(const char* name, unsigned long code, bool critical, HRESULT returned);

// Calls a real export under the policy for `name`:
//  * real == false (export missing on this Windows build): returns the policy's
//    fallback and logs why;
//  * the call faults: clears `outs`, returns the fallback, logs and leaves a
//    wrapper-caught.marker for Game Fixer.
template <typename F>
HRESULT CallReal(const char* name, bool haveReal, F&& call, std::initializer_list<void**> outs = {}) {
    const ExportPolicy* p = FindPolicy(name);
    const HRESULT fallback = static_cast<HRESULT>(p ? p->fallbackHr : kE_FAIL);
    if (!haveReal) {
        Log("%s: not available in this Windows version's DirectX; answering %s (%s)", name,
            HrName(static_cast<uint32_t>(fallback)), p ? p->why : "no policy");
        return fallback;
    }
    HRESULT hr = fallback;
    unsigned long code = 0;
    const bool ok = TestFaultRequested(name) ? Guard(name, [] { RaiseTestFault(); }, &code)
                                             : Guard(name, [&] { hr = call(); }, &code);
    if (!ok) {
        for (void** o : outs)
            if (o) *o = nullptr;
        hr = fallback;
        NoteCaughtFault(name, code, p ? p->critical : true, hr);
    }
    return hr;
}

}  // namespace gw
