// Tiny test harness so the wrapper tests need no downloads (works with MSVC,
// GCC and Clang). TEST(name) { CHECK(...); CHECK_EQ(a, b); }
#pragma once

#include <cstdio>
#include <cstring>
#include <functional>
#include <sstream>
#include <string>
#include <vector>

namespace mini {

struct Test {
    const char* name;
    std::function<void()> fn;
};

inline std::vector<Test>& Registry() {
    static std::vector<Test> tests;
    return tests;
}
inline int& Failures() {
    static int n = 0;
    return n;
}
struct Register {
    Register(const char* name, std::function<void()> fn) { Registry().push_back({name, std::move(fn)}); }
};

template <typename T>
std::string Show(const T& v) {
    std::ostringstream os;
    os << v;
    return os.str();
}
inline std::string Show(const char* v) { return v ? std::string("\"") + v + "\"" : "null"; }
inline std::string Show(const std::string& v) { return "\"" + v + "\""; }

inline int RunAll(const char* filter) {
    int run = 0;
    for (auto& t : Registry()) {
        if (filter && !std::strstr(t.name, filter)) continue;
        int before = Failures();
        t.fn();
        ++run;
        std::printf("%s %s\n", Failures() == before ? "  ok  " : "  FAIL", t.name);
    }
    std::printf("%d test(s), %d failed check(s)\n", run, Failures());
    return Failures() == 0 && run > 0 ? 0 : 1;
}

}  // namespace mini

#define MINI_CAT2(a, b) a##b
#define MINI_CAT(a, b) MINI_CAT2(a, b)
#define TEST(name)                                                         \
    static void name();                                                    \
    static mini::Register MINI_CAT(reg_, name)(#name, &name);              \
    static void name()

#define CHECK(cond)                                                                  \
    do {                                                                             \
        if (!(cond)) {                                                               \
            ++mini::Failures();                                                      \
            std::printf("    %s:%d: CHECK(%s) failed\n", __FILE__, __LINE__, #cond); \
        }                                                                            \
    } while (0)

#define CHECK_EQ(a, b)                                                                         \
    do {                                                                                       \
        auto&& va_ = (a);                                                                      \
        auto&& vb_ = (b);                                                                      \
        if (!(va_ == vb_)) {                                                                   \
            ++mini::Failures();                                                                \
            std::printf("    %s:%d: %s == %s failed: %s vs %s\n", __FILE__, __LINE__, #a, #b, \
                        mini::Show(va_).c_str(), mini::Show(vb_).c_str());                     \
        }                                                                                      \
    } while (0)
