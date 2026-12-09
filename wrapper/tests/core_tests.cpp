// Unit tests for the wrapper's portable core (config, policy, DRED formatting,
// breadcrumb ring). Run on Windows in CI and on macOS/Linux locally:
//   cmake -S . -B build-tests && cmake --build build-tests && ctest --test-dir build-tests
#include <algorithm>
#include <atomic>
#include <set>
#include <string>
#include <thread>
#include <vector>

#include "../core/config.h"
#include "../core/crumbs.h"
#include "../core/dred_format.h"
#include "../core/pacing.h"
#include "../core/policy.h"
#include "../core/reset_guard.h"
#include "../core/memory_budget.h"
#include "../core/submit_split.h"
#include "mini_test.h"

using namespace gw;

static bool AnyContains(const std::vector<std::string>& v, const char* needle) {
    return std::any_of(v.begin(), v.end(), [&](const std::string& s) { return s.find(needle) != std::string::npos; });
}

// ======================================================================= config

TEST(config_defaults_when_empty) {
    Config c;
    std::vector<std::string> w;
    ParseConfig("", &c, &w);
    CHECK(c.log && c.breadcrumbs && c.dred && c.watchDeviceRemoved);
    CHECK_EQ(c.level, 1);
    CHECK_EQ(std::string(c.profile), std::string("default"));
    CHECK(AnyContains(w, "empty"));
}

TEST(config_reads_file_written_by_game_fixer) {
    // Same shape GameFixService.WrapperConfig writes.
    const char* text = R"({
  "log": true,
  "breadcrumbs": false,
  "dred": false,
  "watchDeviceRemoved": false,
  "rules": { "featureMasking": true, "frameCap": 60 },
  "writtenBy": "Game Fixer",
  "profile": "peak",
  "level": 3,
  "game": "PEAK"
})";
    Config c;
    std::vector<std::string> w;
    ParseConfig(text, &c, &w);
    CHECK(c.log);
    CHECK(!c.breadcrumbs);
    CHECK(!c.dred);
    CHECK(!c.watchDeviceRemoved);
    CHECK_EQ(c.level, 3);
    CHECK_EQ(std::string(c.profile), std::string("peak"));
    CHECK_EQ(w.size(), size_t(0));
}

TEST(config_ignores_nested_keys_with_same_name) {
    // A later-phase "rules" block reusing "log"/"level" must not change top-level settings.
    Config c;
    std::vector<std::string> w;
    ParseConfig(R"({"rules": {"log": false, "level": 9, "dred": false}, "level": 2})", &c, &w);
    CHECK(c.log);
    CHECK(c.dred);
    CHECK_EQ(c.level, 2);
    CHECK_EQ(w.size(), size_t(0));
}

TEST(config_bad_types_keep_defaults_and_warn) {
    Config c;
    std::vector<std::string> w;
    ParseConfig(R"({"log": "yes", "dred": 1, "level": "two", "profile": 5})", &c, &w);
    CHECK(c.log);
    CHECK(c.dred);
    CHECK_EQ(c.level, 1);
    CHECK_EQ(std::string(c.profile), std::string("default"));
    CHECK(AnyContains(w, "'log' should be true or false"));
    CHECK(AnyContains(w, "'dred' should be true or false"));
    CHECK(AnyContains(w, "'level' should be a whole number"));
    CHECK(AnyContains(w, "'profile' should be text"));
}

TEST(config_level_out_of_range_rejected) {
    for (const char* bad : {R"({"level": 0})", R"({"level": -3})", R"({"level": 17})", R"({"level": 2.5})"}) {
        Config c;
        std::vector<std::string> w;
        ParseConfig(bad, &c, &w);
        CHECK_EQ(c.level, 1);
        CHECK(AnyContains(w, "level"));
    }
}

TEST(config_truncated_file_keeps_what_was_read) {
    Config c;
    std::vector<std::string> w;
    ParseConfig(R"({"dred": false, "level": 4, "profile": "pe)", &c, &w);
    CHECK(!c.dred);
    CHECK_EQ(c.level, 4);
    CHECK(!w.empty());
}

TEST(config_garbage_is_ignored_safely) {
    const char* inputs[] = {"not json at all", "[1,2,3]", "{", "{\"", "{\"log\"", "{\"log\":", "{\"log\" true}",
                            "{\"a\": {\"b\": [1, {\"c\": \"}\"}]}, \"level\": 2}", "\xff\xfe{\"level\":2}"};
    for (const char* in : inputs) {
        Config c;
        std::vector<std::string> w;
        ParseConfig(in, &c, &w);  // must not crash or loop
        CHECK(c.level >= 1 && c.level <= 16);
    }
    // Braces inside strings don't confuse nesting.
    Config c;
    std::vector<std::string> w;
    ParseConfig("{\"a\": {\"b\": [1, {\"c\": \"}\"}]}, \"level\": 2}", &c, &w);
    CHECK_EQ(c.level, 2);
}

TEST(config_long_profile_is_shortened) {
    Config c;
    std::vector<std::string> w;
    std::string longName(200, 'x');
    ParseConfig("{\"profile\": \"" + longName + "\"}", &c, &w);
    CHECK_EQ(std::string(c.profile).size(), sizeof(c.profile) - 1);
    CHECK(AnyContains(w, "shortened"));
}

TEST(config_escaped_strings) {
    Config c;
    std::vector<std::string> w;
    ParseConfig(R"({"game": "Say \"hi\" {}", "profile": "a\"b", "level": 2})", &c, &w);
    CHECK_EQ(std::string(c.profile), std::string("a\"b"));
    CHECK_EQ(c.level, 2);
}

TEST(config_whitespace_variants) {
    Config c;
    std::vector<std::string> w;
    ParseConfig("\r\n\t{ \"level\"\t:\r\n 2 , \"log\":false}\r\n", &c, &w);
    CHECK_EQ(c.level, 2);
    CHECK(!c.log);
    CHECK_EQ(w.size(), size_t(0));
}

TEST(config_random_input_never_crashes_or_hangs) {
    // Deterministic fuzz: JSON-ish noise, including truncations of a valid file.
    const char alphabet[] = "{}[]\":,\\ \t\nabcdeglortuv0123456789-.";
    uint32_t seed = 12345;
    auto next = [&] { seed = seed * 1103515245u + 12345u; return (seed >> 16) & 0x7fff; };
    const std::string valid = R"({"log": false, "rules": {"x": [1, {"y": "}"}]}, "level": 3, "profile": "peak"})";
    for (int i = 0; i < 20000; ++i) {
        std::string s;
        if (i % 4 == 0) {
            s = valid.substr(0, next() % (valid.size() + 1));
        } else {
            size_t len = next() % 64;
            for (size_t k = 0; k < len; ++k) s.push_back(alphabet[next() % (sizeof(alphabet) - 1)]);
        }
        Config c;
        std::vector<std::string> w;
        ParseConfig(s, &c, &w);
        CHECK(c.level >= 1 && c.level <= 16);
    }
}

// ======================================================================= policy

TEST(policy_covers_every_implemented_export) {
    // Must match tools/gen_exports.py IMPLEMENTED.
    const char* exports[] = {
        "CreateDXGIFactory", "CreateDXGIFactory1", "CreateDXGIFactory2", "DXGIGetDebugInterface1",
        "DXGIDeclareAdapterRemovalSupport", "DXGIDisableVBlankVirtualization", "D3D11CreateDevice",
        "D3D11CreateDeviceAndSwapChain", "D3D11On12CreateDevice", "D3D12CreateDevice", "D3D12GetDebugInterface",
        "D3D12SerializeRootSignature", "D3D12SerializeVersionedRootSignature",
        "D3D12CreateRootSignatureDeserializer", "D3D12CreateVersionedRootSignatureDeserializer",
        "D3D12EnableExperimentalFeatures", "D3D12GetInterface"};
    for (const char* e : exports) {
        const ExportPolicy* p = FindPolicy(e);
        CHECK(p != nullptr);
        if (p) CHECK(std::string(p->why).size() > 0);
    }
    int n = 0;
    AllPolicies(&n);
    CHECK_EQ(n, int(sizeof(exports) / sizeof(exports[0])));
}

TEST(policy_device_creation_is_critical_and_fails_cleanly) {
    for (const char* e : {"D3D12CreateDevice", "D3D11CreateDevice", "CreateDXGIFactory1"}) {
        const ExportPolicy* p = FindPolicy(e);
        CHECK(p && p->critical);
        // A failure code, so the engine sees an error instead of a null device it trusts.
        CHECK(p && (p->fallbackHr & 0x80000000u) != 0);
    }
}

TEST(policy_noncritical_calls_get_answers_games_already_handle) {
    CHECK_EQ(FindPolicy("DXGIDeclareAdapterRemovalSupport")->fallbackHr, kS_OK);
    CHECK_EQ(FindPolicy("DXGIDisableVBlankVirtualization")->fallbackHr, kS_OK);
    CHECK_EQ(FindPolicy("D3D12GetDebugInterface")->fallbackHr, kE_NOINTERFACE);
    CHECK_EQ(FindPolicy("D3D12EnableExperimentalFeatures")->fallbackHr, kE_NOINTERFACE);
    CHECK(!FindPolicy("D3D12GetDebugInterface")->critical);
}

TEST(policy_unknown_export) {
    CHECK(FindPolicy("NoSuchExport") == nullptr);
    CHECK(FindPolicy(nullptr) == nullptr);
}

TEST(hr_names_and_meanings) {
    CHECK_EQ(std::string(HrName(0x887A0006)), std::string("DXGI_ERROR_DEVICE_HUNG"));
    CHECK_EQ(std::string(HrName(0x12345678)), std::string(""));
    // Values from winerror.h; 0x887A002B was once mislabelled here.
    CHECK_EQ(std::string(HrName(0x887A002D)), std::string("DXGI_ERROR_SDK_COMPONENT_MISSING"));
    CHECK_EQ(std::string(HrName(0x887A002B)), std::string("DXGI_ERROR_ACCESS_DENIED"));
    CHECK(std::string(HrMeaning(0x887A0006)).find("too long") != std::string::npos);
    CHECK_EQ(std::string(HrMeaning(0)), std::string(""));
}

// ========================================================================= DRED

TEST(dred_finished_lists_are_skipped) {
    int32_t ops[] = {3, 3, 17};
    DredList done;
    done.commandList = "Frame";
    done.count = 3;
    done.hasLastDone = true;
    done.lastDone = 3;
    done.ops = ops;
    auto lines = SummarizeDred({done});
    CHECK_EQ(lines.size(), size_t(1));
    CHECK(AnyContains(lines, "every recorded command list finished"));
}

TEST(dred_marks_running_op) {
    int32_t ops[] = {15, 8, 8, 6, 17};  // barrier, copy, copy, dispatch, present
    DredList l;
    l.commandList = "Upload";
    l.commandQueue = "Copy";
    l.count = 5;
    l.hasLastDone = true;
    l.lastDone = 2;
    l.ops = ops;
    auto lines = SummarizeDred({l});
    CHECK(AnyContains(lines, "unfinished command list 'Upload' on queue 'Copy': 2 of 5"));
    CHECK(AnyContains(lines, "RUNNING op 2: CopyTextureRegion (8)"));
    CHECK(AnyContains(lines, "done    op 0: ResourceBarrier"));
    CHECK(AnyContains(lines, "pending op 4: Present"));
}

TEST(dred_window_is_bounded) {
    std::vector<int32_t> ops(1000, 3);
    DredList l;
    l.count = 1000;
    l.hasLastDone = true;
    l.lastDone = 500;
    l.ops = ops.data();
    auto lines = SummarizeDred({l}, 4);
    CHECK_EQ(lines.size(), size_t(1 + 8));  // header + 4 before + running + 3 after
    CHECK(AnyContains(lines, "op 496:"));
    CHECK(AnyContains(lines, "RUNNING op 500:"));
    CHECK(!AnyContains(lines, "op 504:"));
}

TEST(dred_bad_data_is_reported_not_trusted) {
    DredList noOps;
    noOps.count = 10;
    noOps.hasLastDone = true;
    noOps.lastDone = 1;
    DredList noCounter;
    noCounter.count = 4;
    auto lines = SummarizeDred({noOps, noCounter});
    CHECK(AnyContains(lines, "(unnamed)"));
    CHECK(AnyContains(lines, "no op history recorded"));
    CHECK(AnyContains(lines, "completion unknown"));
    CHECK(SummarizeDred({}).size() == 1);
    CHECK(AnyContains(SummarizeDred({}), "no breadcrumbs recorded"));
}

TEST(dred_op_names_bounds) {
    CHECK_EQ(std::string(DredOpName(0)), std::string("SetMarker"));
    CHECK_EQ(std::string(DredOpName(44)), std::string("ResolveEncoderOutputMetadata"));
    CHECK_EQ(std::string(DredOpName(45)), std::string("?"));
    CHECK_EQ(std::string(DredOpName(-1)), std::string("?"));
}

TEST(dred_many_lists_are_capped) {
    int32_t ops[] = {3};
    std::vector<DredList> lists(100);
    for (auto& l : lists) {
        l.count = 1;
        l.hasLastDone = true;
        l.lastDone = 0;
        l.ops = ops;
    }
    auto lines = SummarizeDred(lists, 8, 10);
    CHECK(AnyContains(lines, "more unfinished command lists not shown"));
}

// ================================================================== breadcrumbs

TEST(crumbs_init_rejects_bad_buffers) {
    std::vector<char> small(10);
    CHECK(CrumbInit(small.data(), small.size(), 4, 1, 1, "x") == nullptr);
    std::vector<char> ok(CrumbBytes(4));
    CHECK(CrumbInit(ok.data(), ok.size(), 0, 1, 1, "x") == nullptr);
    CHECK(CrumbInit(nullptr, 1000, 4, 1, 1, "x") == nullptr);
    CrumbAppend(nullptr, 0, 0, 0, 0, 0, "safe");  // no crash
    CHECK(CrumbAt(nullptr, 0) == nullptr);
}

TEST(crumbs_header_matches_reader_tool) {
    std::vector<char> mem(CrumbBytes(8));
    CrumbHeader* h = CrumbInit(mem.data(), mem.size(), 8, 10000000, 1234, "a-very-long-module-name-that-is-cut");
    CHECK(h != nullptr);
    CHECK(std::memcmp(h->magic, "GWCRUMB1", 8) == 0);
    CHECK_EQ(h->entrySize, uint32_t(64));
    CHECK_EQ(h->capacity, uint32_t(8));
    CHECK_EQ(h->pid, uint32_t(1234));
    CHECK_EQ(std::strlen(h->module), sizeof(h->module) - 1);
}

TEST(crumbs_wrap_keeps_newest) {
    std::vector<char> mem(CrumbBytes(4));
    CrumbHeader* h = CrumbInit(mem.data(), mem.size(), 4, 1, 1, "t");
    for (int i = 0; i < 10; ++i) CrumbAppend(h, i, 7, 2, uint64_t(i), 0, "e");
    CHECK_EQ(CrumbCount(h), uint64_t(4));
    CHECK_EQ(CrumbAt(h, 0)->a, uint64_t(6));
    CHECK_EQ(CrumbAt(h, 3)->a, uint64_t(9));
    CHECK(CrumbAt(h, 4) == nullptr);
}

TEST(crumbs_text_is_cut_and_terminated) {
    std::vector<char> mem(CrumbBytes(2));
    CrumbHeader* h = CrumbInit(mem.data(), mem.size(), 2, 1, 1, "t");
    CrumbAppend(h, 0, 0, 1, 0, 0, "0123456789012345678901234567890123456789");
    CrumbAppend(h, 0, 0, 1, 0, 0, nullptr);
    CHECK_EQ(std::strlen(CrumbAt(h, 0)->text), size_t(31));
    CHECK_EQ(std::string(CrumbAt(h, 1)->text), std::string(""));
}

TEST(crumbs_concurrent_writers_lose_nothing) {
    const int threads = 8, each = 5000;
    std::vector<char> mem(CrumbBytes(threads * each));
    CrumbHeader* h = CrumbInit(mem.data(), mem.size(), threads * each, 1, 1, "t");
    std::vector<std::thread> pool;
    for (int t = 0; t < threads; ++t)
        pool.emplace_back([=] {
            for (int i = 0; i < each; ++i) CrumbAppend(h, 0, uint32_t(t), 2, uint64_t(t) * each + i, 0, nullptr);
        });
    for (auto& th : pool) th.join();
    CHECK_EQ(CrumbCount(h), uint64_t(threads * each));
    std::set<uint64_t> seen;
    for (uint64_t i = 0; i < CrumbCount(h); ++i) seen.insert(CrumbAt(h, i)->a);
    CHECK_EQ(seen.size(), size_t(threads * each));
}

// ======================================================================== rules

TEST(rules_off_by_default) {
    Config c;
    std::vector<std::string> w;
    ParseConfig(R"({"level": 2})", &c, &w);
    CHECK_EQ(c.frameCap, 0);
    CHECK_EQ(c.maxFrameLatency, 0);
    CHECK(!c.presentFixes);
    CHECK(!c.copyQueueToDirect);
    CHECK(!c.logPipelineErrors);
}

TEST(d3d12_device_rules_are_read) {
    Config c;
    std::vector<std::string> w;
    ParseConfig(R"({"rules": {"copyQueueToDirect": true, "logPipelineErrors": true}})", &c, &w);
    CHECK(c.copyQueueToDirect);
    CHECK(c.logPipelineErrors);
    CHECK(w.empty());
}

TEST(d3d11on12_rule_is_read) {
    Config c;
    std::vector<std::string> w;
    ParseConfig(R"({"level": 2})", &c, &w);
    CHECK(!c.d3d11On12);
    ParseConfig(R"({"rules": {"d3d11On12": true}})", &c, &w);
    CHECK(c.d3d11On12);
    CHECK(w.empty());
}

TEST(software_gpu_rule) {
    Config c;
    std::vector<std::string> w;
    ParseConfig(R"({"level": 5})", &c, &w);
    CHECK(!c.softwareGpu);
    ParseConfig(R"({"rules": {"softwareGpu": true}})", &c, &w);
    CHECK(c.softwareGpu);
    CHECK(w.empty());
}

TEST(d3d12_device_rules_bad_values_warn) {
    Config c;
    std::vector<std::string> w;
    ParseConfig(R"({"rules": {"copyQueueToDirect": 1, "logPipelineErrors": "on"}, "copyQueueToDirect": true})", &c, &w);
    CHECK(!c.copyQueueToDirect);
    CHECK(!c.logPipelineErrors);
    CHECK(AnyContains(w, "'copyQueueToDirect' should be true or false"));
    CHECK(AnyContains(w, "'logPipelineErrors' should be true or false"));
}

TEST(rules_are_read_from_the_rules_object) {
    Config c;
    std::vector<std::string> w;
    ParseConfig(R"({"rules": {"frameCap": 60, "maxFrameLatency": 2, "presentFixes": true, "featureMasking": true}})", &c, &w);
    CHECK_EQ(c.frameCap, 60);
    CHECK_EQ(c.maxFrameLatency, 2);
    CHECK(c.presentFixes);
    CHECK(w.empty());
}

TEST(rules_at_top_level_are_ignored) {
    Config c;
    std::vector<std::string> w;
    ParseConfig(R"({"frameCap": 30, "presentFixes": true})", &c, &w);
    CHECK_EQ(c.frameCap, 0);
    CHECK(!c.presentFixes);
}

TEST(rules_bad_values_keep_defaults_and_warn) {
    Config c;
    std::vector<std::string> w;
    ParseConfig(R"({"rules": {"frameCap": -5, "maxFrameLatency": 99, "presentFixes": "yes"}, "level": 3})", &c, &w);
    CHECK_EQ(c.frameCap, 0);
    CHECK_EQ(c.maxFrameLatency, 0);
    CHECK(!c.presentFixes);
    CHECK_EQ(c.level, 3);  // parsing continued after the rules object
    CHECK(AnyContains(w, "'frameCap' should be a whole number from 0 to 1000"));
    CHECK(AnyContains(w, "'maxFrameLatency'"));
    CHECK(AnyContains(w, "'presentFixes' should be true or false"));
}

TEST(rules_not_an_object_is_reported) {
    Config c;
    std::vector<std::string> w;
    ParseConfig(R"({"rules": [1, 2], "level": 2})", &c, &w);
    CHECK(AnyContains(w, "'rules' should be an object"));
    CHECK_EQ(c.level, 2);
}

TEST(rules_truncated_object_keeps_what_was_read) {
    Config c;
    std::vector<std::string> w;
    ParseConfig(R"({"rules": {"frameCap": 45, "maxFrame)", &c, &w);
    CHECK_EQ(c.frameCap, 45);
    CHECK(!w.empty());
}

// ====================================================================== pacing

TEST(pacer_off_never_waits) {
    FramePacer p;
    p.SetCap(0, 1000);
    for (int i = 0; i < 10; ++i) CHECK_EQ(p.Delay(i), 0);
}

TEST(pacer_spaces_fast_frames) {
    FramePacer p;
    p.SetCap(50, 1000);  // 20 ticks per frame
    CHECK_EQ(p.Delay(0), 0);   // first frame goes out
    CHECK_EQ(p.Delay(5), 15);  // next one waits until t=20
    CHECK_EQ(p.Delay(20), 20); // game rendered instantly again: wait until t=40
}

TEST(pacer_slow_frames_never_wait) {
    FramePacer p;
    p.SetCap(50, 1000);
    p.Delay(0);
    CHECK_EQ(p.Delay(25), 0);  // a bit late: no wait, rhythm kept (next at 40)
    CHECK_EQ(p.Delay(30), 10);
}

TEST(pacer_restarts_after_a_stall) {
    FramePacer p;
    p.SetCap(50, 1000);
    p.Delay(0);
    CHECK_EQ(p.Delay(5000), 0);    // loading screen
    CHECK_EQ(p.Delay(5001), 19);   // schedule restarted from 5000, not a burst to catch up
}

TEST(pacer_average_rate_matches_cap) {
    FramePacer p;
    p.SetCap(60, 600000);  // 10000 ticks per frame
    int64_t t = 0;
    for (int i = 0; i < 600; ++i) t += p.Delay(t) + 1234;  // the game takes 1234 ticks per frame
    // 600 frames at 60 fps = 10 s = 6,000,000 ticks, within one frame.
    CHECK(t >= 5990000 && t <= 6010000);
}

TEST(present_faults_drop_frames_then_report_removal) {
    PresentFaults f;
    CHECK_EQ(f.OnFault(), kS_OK);
    CHECK_EQ(f.OnFault(), kS_OK);
    CHECK_EQ(f.OnFault(), kDXGI_ERROR_DEVICE_REMOVED);
    CHECK_EQ(f.Total(), 3);
}

TEST(present_faults_reset_after_a_good_frame) {
    PresentFaults f;
    f.OnFault();
    f.OnFault();
    f.OnSuccess();
    CHECK_EQ(f.OnFault(), kS_OK);
    CHECK_EQ(f.Consecutive(), 1);
    CHECK_EQ(f.Total(), 3);
}

int main(int argc, char** argv) { return mini::RunAll(argc > 1 ? argv[1] : nullptr); }

// ------------------------------------------------------------- reset guard --
TEST(reset_guard_parses_history_and_skips_junk) {
    auto t = ParseResetTimes("1700000000\r\n  1700000030 \nnot a time\n-5\n\n99999999999999999999999\n1700000045");
    CHECK_EQ(t.size(), size_t(3));
    CHECK_EQ(t[0], int64_t(1700000000));
    CHECK_EQ(t[2], int64_t(1700000045));
    CHECK(ParseResetTimes("").empty());
}

TEST(reset_guard_prunes_old_and_future_times) {
    auto t = PruneResetTimes({100, 150, 159, 200, 500}, 200);
    CHECK_EQ(t.size(), size_t(3));  // 100 is 100 s old; 500 is in the future (clock change)
    CHECK_EQ(t[0], int64_t(150));
    CHECK_EQ(FormatResetTimes(t), std::string("150\r\n159\r\n200\r\n"));
    CHECK(ParseResetTimes(FormatResetTimes(t)) == t);
}

TEST(reset_guard_trips_at_the_limit) {
    const int64_t now = 1000;
    CHECK(!TooManyResets({990}, now, 2));
    CHECK(TooManyResets({950, 990}, now, 2));
    CHECK(!TooManyResets({900, 990}, now, 2));  // the first is outside the 60 s window
    CHECK(!TooManyResets({950, 990}, now, 0));  // rule off
    CHECK(TooManyResets({990}, now, 1));
}

TEST(reset_guard_says_when_devices_are_allowed_again) {
    CHECK_EQ(SecondsUntilAllowed({950, 990}, 1000, 2), int64_t(10));   // 950 leaves the window at 1010
    CHECK_EQ(SecondsUntilAllowed({950, 970, 990}, 1000, 2), int64_t(30));  // need 2 to leave: 970 at 1030
    CHECK_EQ(SecondsUntilAllowed({990}, 1000, 2), int64_t(0));
}

TEST(reset_guard_rule_is_read) {
    Config c;
    std::vector<std::string> w;
    ParseConfig(R"({"rules": {"resetGuard": 2}})", &c, &w);
    CHECK_EQ(c.resetGuard, 2);
    Config bad;
    ParseConfig(R"({"rules": {"resetGuard": 9}})", &bad, &w);
    CHECK_EQ(bad.resetGuard, 0);
    CHECK(AnyContains(w, "'resetGuard'"));
}

// ------------------------------------------------------------ memory budget --
TEST(memory_budget_scales_without_overflow) {
    CHECK_EQ(ScaledBudget(1000, 70), uint64_t(700));
    CHECK_EQ(ScaledBudget(999, 50), uint64_t(499));
    CHECK_EQ(ScaledBudget(UINT64_MAX, 50), UINT64_MAX / 2);
    CHECK_EQ(ScaledBudget(8ull << 30, 0), 8ull << 30);    // off
    CHECK_EQ(ScaledBudget(8ull << 30, 100), 8ull << 30);  // off
    CHECK_EQ(ScaledBudget(0, 70), uint64_t(0));
}

TEST(memory_budget_logs_once_per_episode) {
    BudgetWatch w;
    CHECK(!w.OnQuery(100, 200));
    CHECK(w.OnQuery(250, 200));   // went over
    CHECK(!w.OnQuery(260, 200));  // still over: no new line
    CHECK(!w.OnQuery(150, 200));  // back under
    CHECK(w.OnQuery(300, 200));   // over again
    CHECK_EQ(w.Episodes(), 2);
    CHECK(!w.OnQuery(300, 0));    // no budget reported: never "over"
}

TEST(memory_budget_rule_is_read_and_clamped) {
    Config c;
    std::vector<std::string> w;
    ParseConfig(R"({"rules": {"memoryBudgetPercent": 70}})", &c, &w);
    CHECK_EQ(c.memoryBudgetPercent, 70);
    Config low;
    ParseConfig(R"({"rules": {"memoryBudgetPercent": 3}})", &low, &w);
    CHECK_EQ(low.memoryBudgetPercent, 10);
    CHECK(AnyContains(w, "would starve the game"));
    Config bad;
    ParseConfig(R"({"rules": {"memoryBudgetPercent": 150}})", &bad, &w);
    CHECK_EQ(bad.memoryBudgetPercent, 0);
}

// ------------------------------------------------------- split submissions --
TEST(submit_split_counts_calls) {
    CHECK_EQ(SubmitChunks(10, 4), 3);
    CHECK_EQ(SubmitChunks(8, 4), 2);
    CHECK_EQ(SubmitChunks(3, 4), 1);
    CHECK_EQ(SubmitChunks(10, 0), 1);
    CHECK_EQ(SubmitChunks(0, 4), 0);
    CHECK_EQ(SubmitChunks(64, 1), 64);
}

TEST(submit_split_rule_is_read) {
    Config c;
    std::vector<std::string> w;
    ParseConfig(R"({"rules": {"maxListsPerSubmit": 4}})", &c, &w);
    CHECK_EQ(c.maxListsPerSubmit, 4);
    Config bad;
    ParseConfig(R"({"rules": {"maxListsPerSubmit": 500}})", &bad, &w);
    CHECK_EQ(bad.maxListsPerSubmit, 0);
    CHECK(AnyContains(w, "'maxListsPerSubmit'"));
}

TEST(memory_alarm_warns_on_rising_levels_with_hysteresis) {
    MemoryAlarm a;
    const uint64_t b = 1000;
    CHECK_EQ(a.OnSample(500, b), 0);
    CHECK_EQ(a.OnSample(760, b), 1);   // high
    CHECK_EQ(a.OnSample(800, b), 0);   // still high: no repeat
    CHECK_EQ(a.OnSample(720, b), 0);   // 72%: between clear and high, keep quiet
    CHECK_EQ(a.OnSample(905, b), 2);   // critical
    CHECK_EQ(a.OnSample(950, b), 0);
    CHECK_EQ(a.OnSample(740, b), 0);   // dropped, but not below 70%
    CHECK_EQ(a.OnSample(780, b), 0);   // so high again is not a new warning
    CHECK_EQ(a.OnSample(600, b), 0);   // cleared
    CHECK_EQ(a.OnSample(770, b), 1);   // new episode
    CHECK_EQ(a.OnSample(10, 0), 0);    // no budget: nothing
    CHECK_EQ(MemoryAlarm::PercentOf(8ull << 30, 8ull << 30), 100);
    CHECK_EQ(MemoryAlarm::PercentOf(5, 10), 50);
}

TEST(memory_watch_rule_is_read) {
    Config c;
    std::vector<std::string> w;
    ParseConfig(R"({"rules": {"memoryWatch": true}})", &c, &w);
    CHECK(c.memoryWatch);
}
