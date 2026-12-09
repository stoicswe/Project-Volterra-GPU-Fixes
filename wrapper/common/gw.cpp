#include "gw.h"

#include <stdarg.h>
#include <stdio.h>
#include <string.h>
#include <wchar.h>

#include <string>
#include <vector>

#include "../core/crumbs.h"

extern "C" IMAGE_DOS_HEADER __ImageBase;  // this proxy DLL

namespace gw {
namespace {

// ---------------------------------------------------------------- paths ----
wchar_t g_logDir[MAX_PATH] = L"";
wchar_t g_exeName[MAX_PATH] = L"unknown";
bool g_logDirOk = false;
INIT_ONCE g_pathsOnce = INIT_ONCE_STATIC_INIT;

// Creates every component of `path` (ending with a backslash). Returns true if it exists afterwards.
bool CreateDirs(const wchar_t* path) {
    wchar_t buf[MAX_PATH];
    wcsncpy_s(buf, path, _TRUNCATE);
    for (wchar_t* p = buf + 3; *p; ++p) {  // skip "C:\"
        if (*p == L'\\') {
            *p = 0;
            CreateDirectoryW(buf, nullptr);
            *p = L'\\';
        }
    }
    DWORD attr = GetFileAttributesW(path);
    return attr != INVALID_FILE_ATTRIBUTES && (attr & FILE_ATTRIBUTE_DIRECTORY);
}

bool TryLogRoot(const wchar_t* root) {
    if (!root || !*root) return false;
    _snwprintf_s(g_logDir, _TRUNCATE, L"%s\\GameFixer\\logs\\%s\\", root, g_exeName);
    return CreateDirs(g_logDir);
}

BOOL CALLBACK InitPaths(PINIT_ONCE, PVOID, PVOID*) {
    wchar_t exe[MAX_PATH];
    if (GetModuleFileNameW(nullptr, exe, MAX_PATH)) {
        const wchar_t* base = wcsrchr(exe, L'\\');
        base = base ? base + 1 : exe;
        wcsncpy_s(g_exeName, base, _TRUNCATE);
        wchar_t* dot = wcsrchr(g_exeName, L'.');
        if (dot) *dot = 0;
    }
    wchar_t local[MAX_PATH] = L"";
    DWORD n = GetEnvironmentVariableW(L"LOCALAPPDATA", local, MAX_PATH);
    if (n == 0 || n >= MAX_PATH) local[0] = 0;
    g_logDirOk = TryLogRoot(local);
    if (!g_logDirOk) {
        // %LOCALAPPDATA% missing or not writable: fall back to %TEMP%, so we still
        // have a log. If that fails too, logging is simply off; the game is unaffected.
        wchar_t temp[MAX_PATH] = L"";
        DWORD t = GetTempPathW(MAX_PATH, temp);
        if (t && t < MAX_PATH && temp[t - 1] == L'\\') temp[t - 1] = 0;
        g_logDirOk = TryLogRoot(temp);
    }
    return TRUE;
}

void EnsurePaths() { InitOnceExecuteOnce(&g_pathsOnce, InitPaths, nullptr, nullptr); }

// --------------------------------------------------------------- config ----
Config g_config;
std::vector<std::string>* g_configNotes = nullptr;  // logged once logging is up
INIT_ONCE g_configOnce = INIT_ONCE_STATIC_INIT;

BOOL CALLBACK InitConfig(PINIT_ONCE, PVOID, PVOID*) {
    g_configNotes = new std::vector<std::string>();
    wchar_t path[MAX_PATH];
    DWORD n = GetModuleFileNameW(reinterpret_cast<HMODULE>(&__ImageBase), path, MAX_PATH);
    wchar_t* slash = (n && n < MAX_PATH) ? wcsrchr(path, L'\\') : nullptr;
    if (!slash) {
        g_configNotes->push_back("could not find the proxy's own folder; using default settings");
        return TRUE;
    }
    wcscpy_s(slash + 1, MAX_PATH - (slash + 1 - path), L"gpuwrap.json");

    HANDLE f = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING, 0, nullptr);
    if (f == INVALID_HANDLE_VALUE) {
        DWORD err = GetLastError();
        g_configNotes->push_back(err == ERROR_FILE_NOT_FOUND
                                     ? "no gpuwrap.json next to the proxy; using default settings"
                                     : "gpuwrap.json could not be opened (error " + std::to_string(err) + "); using default settings");
        return TRUE;
    }
    LARGE_INTEGER size = {};
    GetFileSizeEx(f, &size);
    std::string text(static_cast<size_t>(size.QuadPart < (LONGLONG)kMaxConfigBytes ? size.QuadPart : kMaxConfigBytes), '\0');
    DWORD got = 0;
    if (!text.empty()) ReadFile(f, &text[0], static_cast<DWORD>(text.size()), &got, nullptr);
    CloseHandle(f);
    text.resize(got);
    if (size.QuadPart > (LONGLONG)kMaxConfigBytes)
        g_configNotes->push_back("gpuwrap.json is larger than " + std::to_string(kMaxConfigBytes) + " bytes; only the start was read");
    ParseConfig(text, &g_config, g_configNotes);
    return TRUE;
}

// ------------------------------------------------------------------ log ----
SRWLOCK g_logLock = SRWLOCK_INIT;
HANDLE g_logFile = INVALID_HANDLE_VALUE;
bool g_logOpened = false;

void WriteRaw(const char* text);

void OpenLogLocked() {
    if (g_logOpened) return;
    g_logOpened = true;
    EnsurePaths();
    if (!g_logDirOk) return;
    wchar_t path[MAX_PATH], old[MAX_PATH];
    _snwprintf_s(path, _TRUNCATE, L"%s%S.log", g_logDir, ModuleTag());
    _snwprintf_s(old, _TRUNCATE, L"%s%S.previous.log", g_logDir, ModuleTag());
    // Keep the previous session's log: after a crash the player relaunches,
    // and that relaunch must not wipe the log we need.
    MoveFileExW(path, old, MOVEFILE_REPLACE_EXISTING);
    g_logFile = CreateFileW(path, GENERIC_WRITE, FILE_SHARE_READ, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
}

void WriteLine(const char* text) {
    AcquireSRWLockExclusive(&g_logLock);
    bool first = !g_logOpened;
    OpenLogLocked();
    if (g_logFile != INVALID_HANDLE_VALUE) {
        if (first && g_configNotes) {
            // Config problems found before the log existed.
            for (const auto& note : *g_configNotes) {
                std::string line = "config: " + note;
                WriteRaw(line.c_str());
            }
        }
        WriteRaw(text);
    }
    ReleaseSRWLockExclusive(&g_logLock);
}

void WriteRaw(const char* text) {
    SYSTEMTIME st;
    GetLocalTime(&st);
    char prefix[64];
    int n = _snprintf_s(prefix, _TRUNCATE, "%02u:%02u:%02u.%03u [%5lu] ", st.wHour, st.wMinute, st.wSecond,
                        st.wMilliseconds, GetCurrentThreadId());
    DWORD w;
    WriteFile(g_logFile, prefix, (DWORD)(n > 0 ? n : 0), &w, nullptr);
    WriteFile(g_logFile, text, (DWORD)strlen(text), &w, nullptr);
    WriteFile(g_logFile, "\r\n", 2, &w, nullptr);
    // No FlushFileBuffers: WriteFile already reaches the OS cache, which
    // survives a game crash. Only a full OS crash loses the tail.
}

// ----------------------------------------------------------- breadcrumbs ---
constexpr uint32_t kCrumbCapacity = 4096;
CrumbHeader* g_crumbs = nullptr;
size_t g_crumbBytes = 0;
INIT_ONCE g_crumbOnce = INIT_ONCE_STATIC_INIT;

BOOL CALLBACK InitCrumbs(PINIT_ONCE, PVOID, PVOID*) {
    if (!GetConfig().breadcrumbs) return TRUE;
    EnsurePaths();
    if (!g_logDirOk) return TRUE;
    wchar_t path[MAX_PATH];
    _snwprintf_s(path, _TRUNCATE, L"%s%S.breadcrumbs", g_logDir, ModuleTag());
    const DWORD size = static_cast<DWORD>(CrumbBytes(kCrumbCapacity));
    HANDLE f = CreateFileW(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ, nullptr, CREATE_ALWAYS,
                           FILE_ATTRIBUTE_NORMAL, nullptr);
    if (f == INVALID_HANDLE_VALUE) {
        Log("breadcrumbs off: could not create %S (error %lu)", path, GetLastError());
        return TRUE;
    }
    HANDLE map = CreateFileMappingW(f, nullptr, PAGE_READWRITE, 0, size, nullptr);
    CloseHandle(f);
    void* view = map ? MapViewOfFile(map, FILE_MAP_WRITE, 0, 0, size) : nullptr;
    if (map) CloseHandle(map);
    if (!view) {
        Log("breadcrumbs off: could not map the file (error %lu)", GetLastError());
        return TRUE;
    }
    LARGE_INTEGER fq;
    QueryPerformanceFrequency(&fq);
    g_crumbs = CrumbInit(view, size, kCrumbCapacity, fq.QuadPart, GetCurrentProcessId(), ModuleTag());
    g_crumbBytes = size;
    return TRUE;
}

#if defined(_MSC_VER)
// Only hardware faults. C++ exceptions belong to the game's own handlers, and
// a caught stack overflow leaves the thread without a guard page.
int FaultFilter(unsigned long code, unsigned long* out) {
    switch (code) {
        case EXCEPTION_ACCESS_VIOLATION:
        case EXCEPTION_IN_PAGE_ERROR:
        case EXCEPTION_ILLEGAL_INSTRUCTION:
        case EXCEPTION_PRIV_INSTRUCTION:
        case EXCEPTION_INT_DIVIDE_BY_ZERO:
        case EXCEPTION_DATATYPE_MISALIGNMENT:
        case EXCEPTION_ARRAY_BOUNDS_EXCEEDED:
            *out = code;
            return EXCEPTION_EXECUTE_HANDLER;
        default:
            return EXCEPTION_CONTINUE_SEARCH;
    }
}

// No C++ objects with destructors in this function (required for __try).
bool RunGuarded(GuardFn fn, void* ctx, unsigned long* code) {
    __try {
        fn(ctx);
        return true;
    } __except (FaultFilter(GetExceptionCode(), code)) {
        return false;
    }
}
#endif

}  // namespace

const Config& GetConfig() {
    InitOnceExecuteOnce(&g_configOnce, InitConfig, nullptr, nullptr);
    return g_config;
}

const wchar_t* LogDir() {
    EnsurePaths();
    return g_logDir;
}

HMODULE LoadRealDll(const wchar_t* fileName) {
    // Must be the same path string the generated export forwarders use, so the
    // loader maps the real DLL once instead of twice.
    wchar_t path[MAX_PATH];
    _snwprintf_s(path, _TRUNCATE, L"\\\\?\\GLOBALROOT\\SystemRoot\\System32\\%s", fileName);
    HMODULE m = LoadLibraryExW(path, nullptr, 0);
    DWORD firstError = m ? 0 : GetLastError();
    if (!m) {
        // [untested which path Windows on ARM prefers inside an emulated x64
        // process; both should resolve to the ARM64X system binary]
        wchar_t sys[MAX_PATH];
        UINT n = GetSystemDirectoryW(sys, MAX_PATH);
        if (n && n < MAX_PATH) {
            _snwprintf_s(path, _TRUNCATE, L"%s\\%s", sys, fileName);
            m = LoadLibraryExW(path, nullptr, 0);
            if (m) Log("loaded real %S through the System32 path (GLOBALROOT path failed with error %lu)", fileName, firstError);
        }
    }
    if (!m)
        LogW(L"FATAL: could not load the real %s (errors %lu, %lu). DirectX calls through this proxy will fail; "
             L"Game Fixer will turn the wrapper off for this game.", fileName, firstError, GetLastError());
    return m;
}

void Log(const char* fmt, ...) {
    if (!GetConfig().log) return;
    char buf[2048];
    va_list ap;
    va_start(ap, fmt);
    _vsnprintf_s(buf, _TRUNCATE, fmt, ap);
    va_end(ap);
    WriteLine(buf);
}

void LogW(const wchar_t* fmt, ...) {
    if (!GetConfig().log) return;
    wchar_t wbuf[2048];
    va_list ap;
    va_start(ap, fmt);
    _vsnwprintf_s(wbuf, _TRUNCATE, fmt, ap);
    va_end(ap);
    char buf[4096];
    if (!WideCharToMultiByte(CP_UTF8, 0, wbuf, -1, buf, sizeof(buf), nullptr, nullptr))
        strcpy_s(buf, "(unconvertible log line)");
    WriteLine(buf);
}

void WriteMarker(const wchar_t* fileName, const char* text) {
    EnsurePaths();
    if (!g_logDirOk) return;
    wchar_t path[MAX_PATH];
    _snwprintf_s(path, _TRUNCATE, L"%s%s", g_logDir, fileName);
    HANDLE f = CreateFileW(path, GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, 0, nullptr);
    if (f == INVALID_HANDLE_VALUE) return;
    DWORD w;
    WriteFile(f, text, (DWORD)strlen(text), &w, nullptr);
    CloseHandle(f);
}

void Breadcrumb(Crumb id, uint64_t a, uint64_t b, const char* text) {
    InitOnceExecuteOnce(&g_crumbOnce, InitCrumbs, nullptr, nullptr);
    if (!g_crumbs) return;
    LARGE_INTEGER t;
    QueryPerformanceCounter(&t);
    CrumbAppend(g_crumbs, t.QuadPart, GetCurrentThreadId(), static_cast<uint32_t>(id), a, b, text);
    // Breadcrumbs are rare (device creation, exports, warnings), so push each one
    // to disk now. Without this a whole-PC crash (bugcheck, power-off) loses the
    // mapped pages and the file comes back as all zeros: seen with PEAK, Dec 8.
    FlushViewOfFile(g_crumbs, g_crumbBytes);
}

bool Guarded(const char* what, GuardFn fn, void* ctx, unsigned long* exceptionCode) {
#if defined(_MSC_VER)
    unsigned long code = 0;
    if (RunGuarded(fn, ctx, &code)) return true;
    if (exceptionCode) *exceptionCode = code;
    Log("CAUGHT hardware fault 0x%08lX in %s", code, what);
    Breadcrumb(Crumb::CaughtFault, code, 0, what);
    return false;
#else
    // Syntax-check builds (MinGW) have no SEH; run unguarded.
    (void)what;
    (void)exceptionCode;
    fn(ctx);
    return true;
#endif
}

bool TestFaultRequested(const char* exportName) {
    static char wanted[128] = "";
    static INIT_ONCE once = INIT_ONCE_STATIC_INIT;
    InitOnceExecuteOnce(&once, [](PINIT_ONCE, PVOID, PVOID*) -> BOOL {
        DWORD n = GetEnvironmentVariableA("GW_TEST_FAULT", wanted, sizeof(wanted));
        if (n == 0 || n >= sizeof(wanted)) wanted[0] = 0;
        return TRUE;
    }, nullptr, nullptr);
    return wanted[0] && exportName && strcmp(wanted, exportName) == 0;
}

void RaiseTestFault() { RaiseException(EXCEPTION_ACCESS_VIOLATION, 0, 0, nullptr); }

void NoteCaughtFault(const char* name, unsigned long code, bool critical, HRESULT returned) {
    if (critical)
        Log("%s crashed inside the graphics driver (fault 0x%08lX). Returned %s to the game instead of letting it "
            "crash, so it can show an error or fall back to another graphics API. [untested: driver state may be "
            "damaged after this]", name, code, HrName(static_cast<uint32_t>(returned)));
    else
        Log("%s crashed inside the graphics driver (fault 0x%08lX). This call isn't needed to play, so the game "
            "got %s and keeps running.", name, code, HrName(static_cast<uint32_t>(returned)));
    char marker[256];
    _snprintf_s(marker, _TRUNCATE, "call=%s\r\nfault=0x%08lX\r\ncritical=%d\r\nreturned=0x%08lX\r\n", name, code,
                critical ? 1 : 0, static_cast<unsigned long>(returned));
    WriteMarker(L"wrapper-caught.marker", marker);
}

}  // namespace gw
