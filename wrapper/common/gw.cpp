#include "gw.h"

#include <stdarg.h>
#include <stdio.h>
#include <string.h>
#include <wchar.h>

extern "C" IMAGE_DOS_HEADER __ImageBase;  // this proxy DLL

namespace gw {
namespace {

// ---------------------------------------------------------------- paths ----
wchar_t g_logDir[MAX_PATH] = L"";
wchar_t g_exeName[MAX_PATH] = L"unknown";
INIT_ONCE g_pathsOnce = INIT_ONCE_STATIC_INIT;

void CreateDirs(const wchar_t* path) {
    // Create every component of `path` (which ends with a backslash).
    wchar_t buf[MAX_PATH];
    wcsncpy_s(buf, path, _TRUNCATE);
    for (wchar_t* p = buf + 3; *p; ++p) {  // skip "C:\"
        if (*p == L'\\') {
            *p = 0;
            CreateDirectoryW(buf, nullptr);
            *p = L'\\';
        }
    }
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
    wchar_t local[MAX_PATH];
    DWORD n = GetEnvironmentVariableW(L"LOCALAPPDATA", local, MAX_PATH);
    if (n == 0 || n >= MAX_PATH) {
        GetTempPathW(MAX_PATH, local);
        size_t len = wcslen(local);
        if (len && local[len - 1] == L'\\') local[len - 1] = 0;
    }
    _snwprintf_s(g_logDir, _TRUNCATE, L"%s\\GameFixer\\logs\\%s\\", local, g_exeName);
    CreateDirs(g_logDir);
    return TRUE;
}

void EnsurePaths() { InitOnceExecuteOnce(&g_pathsOnce, InitPaths, nullptr, nullptr); }

// --------------------------------------------------------------- config ----
Config g_config;
INIT_ONCE g_configOnce = INIT_ONCE_STATIC_INIT;

// Tiny reader for the flat keys we need. It looks for "key" : value anywhere
// in the file, so nested sections written for later phases are ignored.
// [untested on real profiles beyond the bundled ones]
const char* FindValue(const char* json, const char* key) {
    char pat[80];
    _snprintf_s(pat, _TRUNCATE, "\"%s\"", key);
    const char* p = strstr(json, pat);
    if (!p) return nullptr;
    p += strlen(pat);
    while (*p == ' ' || *p == '\t' || *p == '\r' || *p == '\n') ++p;
    if (*p != ':') return nullptr;
    ++p;
    while (*p == ' ' || *p == '\t' || *p == '\r' || *p == '\n') ++p;
    return p;
}
void ReadBool(const char* json, const char* key, bool* out) {
    const char* v = FindValue(json, key);
    if (!v) return;
    if (!strncmp(v, "true", 4)) *out = true;
    else if (!strncmp(v, "false", 5)) *out = false;
}
void ReadInt(const char* json, const char* key, int* out) {
    const char* v = FindValue(json, key);
    if (v && (*v == '-' || (*v >= '0' && *v <= '9'))) *out = atoi(v);
}
void ReadString(const char* json, const char* key, char* out, size_t cap) {
    const char* v = FindValue(json, key);
    if (!v || *v != '"') return;
    ++v;
    size_t i = 0;
    while (*v && *v != '"' && i + 1 < cap) out[i++] = *v++;
    out[i] = 0;
}

BOOL CALLBACK InitConfig(PINIT_ONCE, PVOID, PVOID*) {
    wchar_t path[MAX_PATH];
    DWORD n = GetModuleFileNameW(reinterpret_cast<HMODULE>(&__ImageBase), path, MAX_PATH);
    if (!n || n >= MAX_PATH) return TRUE;
    wchar_t* slash = wcsrchr(path, L'\\');
    if (!slash) return TRUE;
    wcscpy_s(slash + 1, MAX_PATH - (slash + 1 - path), L"gpuwrap.json");

    HANDLE f = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, 0, nullptr);
    if (f == INVALID_HANDLE_VALUE) return TRUE;
    char buf[16 * 1024];
    DWORD got = 0;
    ReadFile(f, buf, sizeof(buf) - 1, &got, nullptr);
    CloseHandle(f);
    buf[got] = 0;

    ReadBool(buf, "log", &g_config.log);
    ReadBool(buf, "breadcrumbs", &g_config.breadcrumbs);
    ReadBool(buf, "dred", &g_config.dred);
    ReadBool(buf, "watchDeviceRemoved", &g_config.watchDeviceRemoved);
    ReadInt(buf, "level", &g_config.level);
    ReadString(buf, "profile", g_config.profile, sizeof(g_config.profile));
    return TRUE;
}

// ------------------------------------------------------------------ log ----
SRWLOCK g_logLock = SRWLOCK_INIT;
HANDLE g_logFile = INVALID_HANDLE_VALUE;
bool g_logOpened = false;

void OpenLogLocked() {
    if (g_logOpened) return;
    g_logOpened = true;
    EnsurePaths();
    wchar_t path[MAX_PATH], old[MAX_PATH];
    _snwprintf_s(path, _TRUNCATE, L"%s%S.log", g_logDir, ModuleTag());
    _snwprintf_s(old, _TRUNCATE, L"%s%S.previous.log", g_logDir, ModuleTag());
    // Keep the previous session's log: after a crash the user relaunches,
    // and that relaunch must not wipe the log we need.
    MoveFileExW(path, old, MOVEFILE_REPLACE_EXISTING);
    g_logFile = CreateFileW(path, GENERIC_WRITE, FILE_SHARE_READ, nullptr, CREATE_ALWAYS,
                            FILE_ATTRIBUTE_NORMAL, nullptr);
}

void WriteLine(const char* text) {
    AcquireSRWLockExclusive(&g_logLock);
    OpenLogLocked();
    if (g_logFile != INVALID_HANDLE_VALUE) {
        SYSTEMTIME st;
        GetLocalTime(&st);
        char prefix[64];
        int n = _snprintf_s(prefix, _TRUNCATE, "%02u:%02u:%02u.%03u [%5lu] ", st.wHour, st.wMinute,
                            st.wSecond, st.wMilliseconds, GetCurrentThreadId());
        DWORD w;
        WriteFile(g_logFile, prefix, (DWORD)n, &w, nullptr);
        WriteFile(g_logFile, text, (DWORD)strlen(text), &w, nullptr);
        WriteFile(g_logFile, "\r\n", 2, &w, nullptr);
        // No FlushFileBuffers: WriteFile already reaches the OS cache, which
        // survives a game crash. Only a full OS crash loses the tail.
    }
    ReleaseSRWLockExclusive(&g_logLock);
}

// ----------------------------------------------------------- breadcrumbs ---
#pragma pack(push, 8)
struct CrumbEntry {         // 64 bytes
    int64_t  qpc;
    uint32_t threadId;
    uint32_t id;
    uint64_t a;
    uint64_t b;
    char     text[32];
};
struct CrumbHeader {        // 64 bytes
    char     magic[8];      // "GWCRUMB1"
    uint32_t entrySize;
    uint32_t capacity;
    int64_t  qpcFrequency;
    volatile LONG64 next;   // total entries written; slot = next % capacity
    uint32_t pid;
    char     module[28];
};
#pragma pack(pop)
static_assert(sizeof(CrumbEntry) == 64, "breadcrumb entry layout");
static_assert(sizeof(CrumbHeader) == 64, "breadcrumb header layout");

constexpr uint32_t kCrumbCapacity = 4096;
CrumbHeader* g_crumbs = nullptr;
INIT_ONCE g_crumbOnce = INIT_ONCE_STATIC_INIT;

BOOL CALLBACK InitCrumbs(PINIT_ONCE, PVOID, PVOID*) {
    if (!GetConfig().breadcrumbs) return TRUE;
    EnsurePaths();
    wchar_t path[MAX_PATH];
    _snwprintf_s(path, _TRUNCATE, L"%s%S.breadcrumbs", g_logDir, ModuleTag());
    const DWORD size = sizeof(CrumbHeader) + kCrumbCapacity * sizeof(CrumbEntry);
    HANDLE f = CreateFileW(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ, nullptr,
                           CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (f == INVALID_HANDLE_VALUE) return TRUE;
    HANDLE map = CreateFileMappingW(f, nullptr, PAGE_READWRITE, 0, size, nullptr);
    CloseHandle(f);
    if (!map) return TRUE;
    void* view = MapViewOfFile(map, FILE_MAP_WRITE, 0, 0, size);
    CloseHandle(map);
    if (!view) return TRUE;
    auto* h = static_cast<CrumbHeader*>(view);
    memcpy(h->magic, "GWCRUMB1", 8);
    h->entrySize = sizeof(CrumbEntry);
    h->capacity = kCrumbCapacity;
    LARGE_INTEGER fq;
    QueryPerformanceFrequency(&fq);
    h->qpcFrequency = fq.QuadPart;
    h->next = 0;
    h->pid = GetCurrentProcessId();
    strncpy_s(h->module, ModuleTag(), _TRUNCATE);
    g_crumbs = h;
    return TRUE;
}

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
    _snwprintf_s(path, _TRUNCATE, L"\\\\.\\GLOBALROOT\\SystemRoot\\System32\\%s", fileName);
    HMODULE m = LoadLibraryExW(path, nullptr, 0);
    if (!m) {
        // Fallback: plain System32 path. [untested which one Windows on ARM
        // prefers inside an emulated x64 process; both should resolve to the
        // ARM64X system binary]
        wchar_t sys[MAX_PATH];
        UINT n = GetSystemDirectoryW(sys, MAX_PATH);
        if (n && n < MAX_PATH) {
            _snwprintf_s(path, _TRUNCATE, L"%s\\%s", sys, fileName);
            m = LoadLibraryExW(path, nullptr, 0);
        }
    }
    if (!m) LogW(L"FATAL: could not load real %s (error %lu)", fileName, GetLastError());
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
    LONG64 n = InterlockedIncrement64(&g_crumbs->next) - 1;
    auto* e = reinterpret_cast<CrumbEntry*>(g_crumbs + 1) + (n % kCrumbCapacity);
    LARGE_INTEGER t;
    QueryPerformanceCounter(&t);
    e->qpc = t.QuadPart;
    e->threadId = GetCurrentThreadId();
    e->id = static_cast<uint32_t>(id);
    e->a = a;
    e->b = b;
    if (text) strncpy_s(e->text, text, _TRUNCATE);
    else e->text[0] = 0;
}

const char* HrName(HRESULT hr) {
    switch ((uint32_t)hr) {
        case 0x00000000: return "S_OK";
        case 0x00000001: return "S_FALSE";
        case 0x80004002: return "E_NOINTERFACE";
        case 0x80004005: return "E_FAIL";
        case 0x80070057: return "E_INVALIDARG";
        case 0x8007000E: return "E_OUTOFMEMORY";
        case 0x887A0001: return "DXGI_ERROR_INVALID_CALL";
        case 0x887A0002: return "DXGI_ERROR_NOT_FOUND";
        case 0x887A0004: return "DXGI_ERROR_UNSUPPORTED";
        case 0x887A0005: return "DXGI_ERROR_DEVICE_REMOVED";
        case 0x887A0006: return "DXGI_ERROR_DEVICE_HUNG";
        case 0x887A0007: return "DXGI_ERROR_DEVICE_RESET";
        case 0x887A0020: return "DXGI_ERROR_DRIVER_INTERNAL_ERROR";
        case 0x887A002B: return "DXGI_ERROR_SDK_COMPONENT_MISSING";
        default: return "";
    }
}

}  // namespace gw
