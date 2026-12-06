#include "reset_guard_win.h"

#include <windows.h>
#include <stdio.h>

#include <string>

#include "../core/reset_guard.h"
#include "gw.h"

namespace gw {
namespace {

int64_t UnixNow() {
    FILETIME ft;
    GetSystemTimeAsFileTime(&ft);
    ULARGE_INTEGER u;
    u.LowPart = ft.dwLowDateTime;
    u.HighPart = ft.dwHighDateTime;
    return static_cast<int64_t>(u.QuadPart / 10000000ULL) - 11644473600LL;
}

std::wstring HistoryPath() { return std::wstring(LogDir()) + L"gpu-resets.txt"; }

// The history file is shared by the dxgi/d3d11/d3d12 proxies and by later
// runs of the game, so every read-modify-write holds this mutex.
class HistoryLock {
public:
    HistoryLock() {
        m_ = CreateMutexW(nullptr, FALSE, L"Local\\VolterraGpuResetHistory");
        if (m_) WaitForSingleObject(m_, 2000);  // WAIT_ABANDONED is fine: we rewrite the whole file
    }
    ~HistoryLock() {
        if (m_) {
            ReleaseMutex(m_);
            CloseHandle(m_);
        }
    }
    HistoryLock(const HistoryLock&) = delete;
    HistoryLock& operator=(const HistoryLock&) = delete;

private:
    HANDLE m_ = nullptr;
};

std::string ReadHistory() {
    HANDLE f = CreateFileW(HistoryPath().c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr,
                           OPEN_EXISTING, 0, nullptr);
    if (f == INVALID_HANDLE_VALUE) return std::string();
    char buf[1024];
    DWORD n = 0;
    if (!ReadFile(f, buf, sizeof(buf) - 1, &n, nullptr)) n = 0;
    CloseHandle(f);
    return std::string(buf, n);
}

void WriteHistory(const std::string& text) {
    HANDLE f = CreateFileW(HistoryPath().c_str(), GENERIC_WRITE, FILE_SHARE_READ, nullptr, CREATE_ALWAYS, 0, nullptr);
    if (f == INVALID_HANDLE_VALUE) {
        Log("reset guard: could not write the reset history (error %lu)", GetLastError());
        return;
    }
    DWORD w = 0;
    WriteFile(f, text.data(), static_cast<DWORD>(text.size()), &w, nullptr);
    CloseHandle(f);
}

}  // namespace

void RecordGpuReset(const char* api) {
    Guard("record GPU reset", [&] {
        HistoryLock lock;
        const int64_t now = UnixNow();
        auto times = PruneResetTimes(ParseResetTimes(ReadHistory()), now);
        if (!times.empty() && now - times.back() < 2) return;  // same reset, another device
        times.push_back(now);
        WriteHistory(FormatResetTimes(times));
        Log("reset guard: GPU reset recorded (%s); %zu in the last %lld s", api, times.size(),
            (long long)kResetWindowSeconds);
    });
}

bool DeviceCreationBlocked(const char* fn) {
    const int limit = GetConfig().resetGuard;
    if (limit <= 0) return false;
    bool blocked = false;
    Guard("reset guard check", [&] {
        std::vector<int64_t> times;
        {
            HistoryLock lock;
            times = ParseResetTimes(ReadHistory());
        }
        const int64_t now = UnixNow();
        if (!TooManyResets(times, now, limit)) return;
        blocked = true;
        const size_t recent = PruneResetTimes(times, now).size();
        const long long wait = (long long)SecondsUntilAllowed(times, now, limit);
        Log("RESET GUARD: %zu GPU resets in the last %lld s (limit %d). Refused %s so Windows doesn't crash; "
            "the game can start its graphics again in %lld s",
            recent, (long long)kResetWindowSeconds, limit, fn, wait);
        Breadcrumb(Crumb::RuleApplied, recent, static_cast<uint64_t>(wait), "resetGuard");
        char marker[160];
        _snprintf_s(marker, _TRUNCATE, "resets=%zu\r\nlimit=%d\r\nrefused=%s\r\nretryAfterSeconds=%lld\r\n", recent,
                    limit, fn, wait);
        WriteMarker(L"reset-guard.marker", marker);
    });
    return blocked;
}

}  // namespace gw
