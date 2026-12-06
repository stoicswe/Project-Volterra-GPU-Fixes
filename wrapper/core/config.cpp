#include "config.h"

#include <cstdlib>
#include <cstring>

namespace gw {
namespace {

// Minimal scanner over JSON text: finds top-level "key": value pairs.
struct Scanner {
    const std::string& s;
    size_t i = 0;

    explicit Scanner(const std::string& text) : s(text) {}

    void SkipWs() {
        while (i < s.size() && (s[i] == ' ' || s[i] == '\t' || s[i] == '\r' || s[i] == '\n')) ++i;
    }

    // Reads a JSON string starting at s[i] == '"'. Returns false if unterminated.
    bool ReadString(std::string* out) {
        ++i;  // opening quote
        out->clear();
        while (i < s.size()) {
            char c = s[i++];
            if (c == '"') return true;
            if (c == '\\' && i < s.size()) {
                char e = s[i++];
                switch (e) {
                    case 'n': out->push_back('\n'); break;
                    case 't': out->push_back('\t'); break;
                    case 'u': out->push_back('?'); i += (i + 4 <= s.size()) ? 4 : s.size() - i; break;
                    default: out->push_back(e); break;
                }
            } else {
                out->push_back(c);
            }
        }
        return false;
    }

    // Skips any JSON value (object, array, string, literal). Returns false on malformed input.
    bool SkipValue() {
        SkipWs();
        if (i >= s.size()) return false;
        char c = s[i];
        if (c == '"') {
            std::string tmp;
            return ReadString(&tmp);
        }
        if (c == '{' || c == '[') {
            int depth = 0;
            while (i < s.size()) {
                char d = s[i];
                if (d == '"') {
                    std::string tmp;
                    if (!ReadString(&tmp)) return false;
                    continue;
                }
                if (d == '{' || d == '[') ++depth;
                if (d == '}' || d == ']') {
                    --depth;
                    ++i;
                    if (depth == 0) return true;
                    continue;
                }
                ++i;
            }
            return false;
        }
        while (i < s.size() && s[i] != ',' && s[i] != '}' && s[i] != ']' && s[i] != ' ' && s[i] != '\r' &&
               s[i] != '\n' && s[i] != '\t')
            ++i;
        return true;
    }

    // Reads a literal (true/false/number) at s[i] into `out` without consuming.
    std::string PeekLiteral() const {
        size_t j = i;
        while (j < s.size() && s[j] != ',' && s[j] != '}' && s[j] != ' ' && s[j] != '\r' && s[j] != '\n' && s[j] != '\t')
            ++j;
        return s.substr(i, j - i);
    }
};

void SetBool(const std::string& key, const std::string& lit, bool* field, std::vector<std::string>* w) {
    if (lit == "true") *field = true;
    else if (lit == "false") *field = false;
    else w->push_back("'" + key + "' should be true or false, got '" + lit + "'; using " + (*field ? "true" : "false"));
}

}  // namespace

void ParseConfig(const std::string& text, Config* out, std::vector<std::string>* w) {
    Scanner sc(text);
    sc.SkipWs();
    if (sc.i >= text.size()) {
        w->push_back("gpuwrap.json is empty; using defaults");
        return;
    }
    if (text[sc.i] != '{') {
        w->push_back("gpuwrap.json does not start with '{'; using defaults");
        return;
    }
    ++sc.i;
    while (true) {
        sc.SkipWs();
        if (sc.i >= text.size()) {
            w->push_back("gpuwrap.json ends early (missing '}'); settings read so far are used");
            return;
        }
        if (text[sc.i] == '}') return;
        if (text[sc.i] == ',') { ++sc.i; continue; }
        if (text[sc.i] != '"') {
            w->push_back("gpuwrap.json has unexpected text at byte " + std::to_string(sc.i) +
                         "; settings read so far are used");
            return;
        }
        std::string key;
        if (!sc.ReadString(&key)) {
            w->push_back("gpuwrap.json has an unterminated string; settings read so far are used");
            return;
        }
        sc.SkipWs();
        if (sc.i >= text.size() || text[sc.i] != ':') {
            w->push_back("gpuwrap.json: no ':' after '" + key + "'; settings read so far are used");
            return;
        }
        ++sc.i;
        sc.SkipWs();
        if (sc.i >= text.size()) {
            w->push_back("gpuwrap.json: no value for '" + key + "'");
            return;
        }

        const size_t valueStart = sc.i;
        const char first = text[sc.i];
        if (key == "log" || key == "breadcrumbs" || key == "dred" || key == "watchDeviceRemoved") {
            bool* field = key == "log" ? &out->log
                        : key == "breadcrumbs" ? &out->breadcrumbs
                        : key == "dred" ? &out->dred : &out->watchDeviceRemoved;
            SetBool(key, first == '"' || first == '{' || first == '[' ? text.substr(valueStart, 1) + "..." : sc.PeekLiteral(), field, w);
        } else if (key == "level") {
            std::string lit = sc.PeekLiteral();
            char* end = nullptr;
            long v = std::strtol(lit.c_str(), &end, 10);
            if (lit.empty() || (end && *end) || v < 1 || v > 16)
                w->push_back("'level' should be a whole number from 1 to 16, got '" + lit + "'; using " + std::to_string(out->level));
            else
                out->level = static_cast<int>(v);
        } else if (key == "profile") {
            if (first != '"') {
                w->push_back("'profile' should be text; ignored");
            } else {
                size_t save = sc.i;
                std::string v;
                if (sc.ReadString(&v)) {
                    if (v.size() >= sizeof(out->profile)) {
                        w->push_back("'profile' is longer than " + std::to_string(sizeof(out->profile) - 1) + " characters; shortened");
                        v.resize(sizeof(out->profile) - 1);
                    }
                    std::memcpy(out->profile, v.c_str(), v.size() + 1);
                }
                sc.i = save;
            }
        }
        // Other keys (writtenBy, game, rules, ...) are fine to ignore.
        sc.i = valueStart;
        if (!sc.SkipValue()) {
            w->push_back("gpuwrap.json: value of '" + key + "' is malformed; settings read so far are used");
            return;
        }
    }
}

}  // namespace gw
