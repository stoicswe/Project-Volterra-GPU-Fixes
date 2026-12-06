#include "reset_guard.h"

#include <algorithm>

namespace gw {

std::vector<int64_t> ParseResetTimes(const std::string& text) {
    std::vector<int64_t> out;
    size_t i = 0;
    while (i < text.size()) {
        size_t end = text.find('\n', i);
        if (end == std::string::npos) end = text.size();
        int64_t v = 0;
        bool digits = false, ok = true;
        for (size_t k = i; k < end; ++k) {
            char c = text[k];
            if (c >= '0' && c <= '9') {
                if (v > (INT64_MAX - 9) / 10) { ok = false; break; }
                v = v * 10 + (c - '0');
                digits = true;
            } else if (c == '\r' || c == ' ' || c == '\t') {
                continue;
            } else {
                ok = false;
                break;
            }
        }
        if (ok && digits) out.push_back(v);
        i = end + 1;
    }
    return out;
}

std::vector<int64_t> PruneResetTimes(std::vector<int64_t> times, int64_t now) {
    std::vector<int64_t> keep;
    for (int64_t t : times)
        if (t <= now && now - t < kResetWindowSeconds) keep.push_back(t);
    std::sort(keep.begin(), keep.end());
    if (keep.size() > 16) keep.erase(keep.begin(), keep.end() - 16);
    return keep;
}

std::string FormatResetTimes(const std::vector<int64_t>& times) {
    std::string s;
    for (int64_t t : times) s += std::to_string(t) + "\r\n";
    return s;
}

bool TooManyResets(const std::vector<int64_t>& times, int64_t now, int limit) {
    if (limit <= 0) return false;
    return PruneResetTimes(times, now).size() >= static_cast<size_t>(limit);
}

int64_t SecondsUntilAllowed(const std::vector<int64_t>& times, int64_t now, int limit) {
    if (!TooManyResets(times, now, limit)) return 0;
    auto recent = PruneResetTimes(times, now);
    // Allowed again once fewer than `limit` remain: when the (n-limit)th oldest leaves.
    int64_t t = recent[recent.size() - static_cast<size_t>(limit)];
    return t + kResetWindowSeconds - now;
}

}  // namespace gw
