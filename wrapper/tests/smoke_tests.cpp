// End-to-end tests of the built proxy DLLs in real processes (Windows only).
// Uses WARP, Windows' software GPU, so it runs on CI machines without a GPU.
//
//   wrapper_smoke_tests.exe <folder with the built dxgi/d3d11/d3d12.dll> [scenario]
//
// Each scenario runs in its own child process with its own game folder,
// gpuwrap.json and %LOCALAPPDATA%, because the proxies read their settings
// once per process. The parent checks the exit code; the child checks the
// results (return codes, logs, markers) and prints what failed.
//
// [untested] Written against the Windows SDK; first run is in CI.
#include <windows.h>
#include <d3d11.h>
#include <d3d11on12.h>
#include <d3d12.h>
#include <dxgi1_6.h>

#include <climits>
#include <cstdio>
#include <ctime>
#include <cwctype>
#include <functional>
#include <map>
#include <string>
#include <vector>

namespace {

int g_failures = 0;
#define EXPECT(cond, ...)                                              \
    do {                                                               \
        if (!(cond)) {                                                 \
            ++g_failures;                                              \
            std::printf("    FAILED %s (line %d): ", #cond, __LINE__); \
            std::printf(__VA_ARGS__);                                  \
            std::printf("\n");                                         \
        }                                                              \
    } while (0)

std::wstring Env(const wchar_t* name) {
    wchar_t buf[MAX_PATH] = L"";
    DWORD n = GetEnvironmentVariableW(name, buf, MAX_PATH);
    return (n && n < MAX_PATH) ? buf : L"";
}

std::wstring ExeName() {
    wchar_t path[MAX_PATH];
    GetModuleFileNameW(nullptr, path, MAX_PATH);
    std::wstring s = path;
    s = s.substr(s.find_last_of(L'\\') + 1);
    return s.substr(0, s.find_last_of(L'.'));
}

std::wstring LogDir() { return Env(L"LOCALAPPDATA") + L"\\GameFixer\\logs\\" + ExeName() + L"\\"; }

std::string ReadAll(const std::wstring& path) {
    // FILE_SHARE_WRITE: the proxy may still have its log open.
    HANDLE f = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
                           OPEN_EXISTING, 0, nullptr);
    if (f == INVALID_HANDLE_VALUE) return "";
    std::string out;
    char buf[4096];
    DWORD got = 0;
    while (ReadFile(f, buf, sizeof(buf), &got, nullptr) && got) out.append(buf, got);
    CloseHandle(f);
    return out;
}

void WriteAll(const std::wstring& path, const std::string& text) {
    HANDLE f = CreateFileW(path.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, 0, nullptr);
    if (f == INVALID_HANDLE_VALUE) return;
    DWORD w = 0;
    WriteFile(f, text.data(), static_cast<DWORD>(text.size()), &w, nullptr);
    CloseHandle(f);
}

bool Exists(const std::wstring& path) { return GetFileAttributesW(path.c_str()) != INVALID_FILE_ATTRIBUTES; }

bool LogHas(const wchar_t* module, const char* text) {
    return ReadAll(LogDir() + module + L".log").find(text) != std::string::npos;
}

bool WaitForFile(const std::wstring& path, DWORD ms) {
    for (DWORD waited = 0; waited < ms; waited += 100) {
        if (Exists(path)) return true;
        Sleep(100);
    }
    return Exists(path);
}

// ------------------------------------------------------- proxy entry points --
struct Proxies {
    HMODULE dxgi = nullptr, d3d11 = nullptr, d3d12 = nullptr;
    bool Load(const std::wstring& dir) {
        dxgi = LoadLibraryW((dir + L"\\dxgi.dll").c_str());
        d3d11 = LoadLibraryW((dir + L"\\d3d11.dll").c_str());
        d3d12 = LoadLibraryW((dir + L"\\d3d12.dll").c_str());
        EXPECT(dxgi && d3d11 && d3d12, "could not load the proxies from %ls (error %lu)", dir.c_str(), GetLastError());
        return dxgi && d3d11 && d3d12;
    }
    template <typename T>
    T Get(HMODULE m, const char* name) {
        auto p = reinterpret_cast<T>(reinterpret_cast<void*>(GetProcAddress(m, name)));
        EXPECT(p != nullptr, "proxy does not export %s", name);
        return p;
    }
};

using PFN_CreateFactory2 = HRESULT(WINAPI*)(UINT, REFIID, void**);
using PFN_D3D12CreateDevice = HRESULT(WINAPI*)(IUnknown*, D3D_FEATURE_LEVEL, REFIID, void**);

IDXGIAdapter* WarpAdapter(Proxies& p) {
    auto create = p.Get<PFN_CreateFactory2>(p.dxgi, "CreateDXGIFactory2");
    IDXGIFactory4* f = nullptr;
    HRESULT hr = create ? create(0, __uuidof(IDXGIFactory4), reinterpret_cast<void**>(&f)) : E_FAIL;
    EXPECT(SUCCEEDED(hr) && f, "CreateDXGIFactory2 through the proxy failed: 0x%08lX", hr);
    if (!f) return nullptr;
    IDXGIAdapter* warp = nullptr;
    hr = f->EnumWarpAdapter(__uuidof(IDXGIAdapter), reinterpret_cast<void**>(&warp));
    EXPECT(SUCCEEDED(hr) && warp, "EnumWarpAdapter failed: 0x%08lX", hr);
    f->Release();
    return warp;
}

ID3D12Device* CreateD3D12(Proxies& p) {
    IDXGIAdapter* warp = WarpAdapter(p);
    auto create = p.Get<PFN_D3D12CreateDevice>(p.d3d12, "D3D12CreateDevice");
    if (!warp || !create) return nullptr;
    ID3D12Device* dev = nullptr;
    HRESULT hr = create(warp, D3D_FEATURE_LEVEL_11_0, __uuidof(ID3D12Device), reinterpret_cast<void**>(&dev));
    EXPECT(SUCCEEDED(hr) && dev, "D3D12CreateDevice(WARP) through the proxy failed: 0x%08lX", hr);
    warp->Release();
    return dev;
}

// Proves the device really works: submit an empty signal and wait for it.
void UseDevice(ID3D12Device* dev) {
    D3D12_COMMAND_QUEUE_DESC qd = {};
    ID3D12CommandQueue* q = nullptr;
    ID3D12Fence* fence = nullptr;
    EXPECT(SUCCEEDED(dev->CreateCommandQueue(&qd, __uuidof(ID3D12CommandQueue), reinterpret_cast<void**>(&q))), "CreateCommandQueue");
    EXPECT(SUCCEEDED(dev->CreateFence(0, D3D12_FENCE_FLAG_NONE, __uuidof(ID3D12Fence), reinterpret_cast<void**>(&fence))), "CreateFence");
    if (q && fence) {
        q->Signal(fence, 1);
        HANDLE ev = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        fence->SetEventOnCompletion(1, ev);
        EXPECT(WaitForSingleObject(ev, 10000) == WAIT_OBJECT_0, "GPU work did not finish");
        CloseHandle(ev);
    }
    if (fence) fence->Release();
    if (q) q->Release();
}

// A D3D12 swap chain on WARP, created through the proxy's factory (so the
// phase-2 present rules apply when gpuwrap.json turns them on).
struct SwapSetup {
    IDXGIFactory2* factory = nullptr;
    ID3D12Device* device = nullptr;
    ID3D12CommandQueue* queue = nullptr;
    IDXGISwapChain1* swapChain = nullptr;
    HWND window = nullptr;

    bool Create(Proxies& p) {
        device = CreateD3D12(p);
        if (!device) return false;
        D3D12_COMMAND_QUEUE_DESC qd = {};
        EXPECT(SUCCEEDED(device->CreateCommandQueue(&qd, __uuidof(ID3D12CommandQueue), reinterpret_cast<void**>(&queue))),
               "CreateCommandQueue");
        auto create = p.Get<PFN_CreateFactory2>(p.dxgi, "CreateDXGIFactory2");
        HRESULT hr = create ? create(0, __uuidof(IDXGIFactory2), reinterpret_cast<void**>(&factory)) : E_FAIL;
        EXPECT(SUCCEEDED(hr) && factory, "CreateDXGIFactory2: 0x%08lX", hr);
        window = CreateWindowExW(0, L"STATIC", L"volterra smoke", WS_OVERLAPPEDWINDOW, 0, 0, 160, 120, nullptr, nullptr,
                                 GetModuleHandleW(nullptr), nullptr);
        EXPECT(window != nullptr, "CreateWindowExW failed (%lu)", GetLastError());
        if (!queue || !factory || !window) return false;
        ShowWindow(window, SW_SHOWNOACTIVATE);
        DXGI_SWAP_CHAIN_DESC1 d = {};
        d.Width = 64;
        d.Height = 64;
        d.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
        d.SampleDesc.Count = 1;
        d.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
        d.BufferCount = 2;
        d.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
        hr = factory->CreateSwapChainForHwnd(queue, window, &d, nullptr, nullptr, &swapChain);
        EXPECT(SUCCEEDED(hr) && swapChain, "CreateSwapChainForHwnd: 0x%08lX", hr);
        return swapChain != nullptr;
    }

    ~SwapSetup() {
        if (swapChain) swapChain->Release();
        if (factory) factory->Release();
        if (queue) queue->Release();
        if (device) device->Release();
        if (window) DestroyWindow(window);
    }
};

// DXGI_STATUS_OCCLUDED and friends are success codes; a CI desktop may report them.
bool PresentOk(HRESULT hr) { return SUCCEEDED(hr); }

// ------------------------------------------------------------------ scenarios --
struct Scenario {
    const char* config;  // gpuwrap.json contents, nullptr = no file
    std::function<void(Proxies&, const std::wstring& gameDir)> run;
    const char* faultExport = nullptr;  // GW_TEST_FAULT
    bool unwritableLogs = false;
};

const char* kDefaultConfig = R"({ "writtenBy": "Game Fixer", "profile": "smoke", "level": 1 })";

std::map<std::string, Scenario> Scenarios() {
    std::map<std::string, Scenario> s;

    s["d3d12_passthrough"] = {kDefaultConfig, [](Proxies& p, const std::wstring&) {
        auto create = p.Get<PFN_D3D12CreateDevice>(p.d3d12, "D3D12CreateDevice");
        // Capability probe (ppDevice == nullptr) is passed straight through.
        HRESULT probe = create ? create(nullptr, D3D_FEATURE_LEVEL_11_0, __uuidof(ID3D12Device), nullptr) : E_FAIL;
        EXPECT(probe == S_FALSE || FAILED(probe), "probe returned 0x%08lX", probe);
        ID3D12Device* dev = CreateD3D12(p);
        if (dev) { UseDevice(dev); dev->Release(); }
        EXPECT(LogHas(L"d3d12", "phase 1 pass-through. profile=smoke level=1"), "startup line missing");
        EXPECT(LogHas(L"d3d12", "D3D12CreateDevice(minFL=0xB000, probe=0) -> 0x00000000 S_OK"), "create line missing");
        EXPECT(LogHas(L"d3d12", "DRED enabled"), "DRED was not enabled");
        EXPECT(LogHas(L"dxgi", "adapter 0:"), "adapter not logged");
        EXPECT(ReadAll(LogDir() + L"d3d12.breadcrumbs").substr(0, 8) == "GWCRUMB1", "breadcrumb file missing");
        EXPECT(!Exists(LogDir() + L"device-removed.marker"), "marker written without a removal");
    }};

    s["d3d12_device_removed"] = {kDefaultConfig, [](Proxies& p, const std::wstring&) {
        ID3D12Device* dev = CreateD3D12(p);
        if (!dev) return;
        ID3D12Device5* dev5 = nullptr;
        EXPECT(SUCCEEDED(dev->QueryInterface(__uuidof(ID3D12Device5), reinterpret_cast<void**>(&dev5))), "no ID3D12Device5");
        if (dev5) {
            dev5->RemoveDevice();  // simulated GPU reset
            EXPECT(WaitForFile(LogDir() + L"device-removed.marker", 10000), "no device-removed.marker after RemoveDevice");
            Sleep(500);  // let the callback finish writing the DRED lines
            std::string marker = ReadAll(LogDir() + L"device-removed.marker");
            EXPECT(marker.find("api=d3d12") != std::string::npos, "marker content: %s", marker.c_str());
            EXPECT(LogHas(L"d3d12", "DEVICE REMOVED: reason 0x"), "removal not logged");
            EXPECT(LogHas(L"d3d12", "DRED"), "no DRED output after removal");
            dev5->Release();
        }
        dev->Release();
    }};

    s["d3d11_passthrough"] = {kDefaultConfig, [](Proxies& p, const std::wstring&) {
        using PFN = HRESULT(WINAPI*)(IDXGIAdapter*, D3D_DRIVER_TYPE, HMODULE, UINT, const D3D_FEATURE_LEVEL*, UINT,
                                     UINT, ID3D11Device**, D3D_FEATURE_LEVEL*, ID3D11DeviceContext**);
        auto create = p.Get<PFN>(p.d3d11, "D3D11CreateDevice");
        ID3D11Device* dev = nullptr;
        ID3D11DeviceContext* ctx = nullptr;
        D3D_FEATURE_LEVEL fl = {};
        HRESULT hr = create ? create(nullptr, D3D_DRIVER_TYPE_WARP, nullptr, 0, nullptr, 0, D3D11_SDK_VERSION, &dev, &fl, &ctx) : E_FAIL;
        EXPECT(SUCCEEDED(hr) && dev && ctx, "D3D11CreateDevice(WARP) failed: 0x%08lX", hr);
        if (ctx) { ctx->Flush(); ctx->Release(); }
        if (dev) dev->Release();
        EXPECT(LogHas(L"d3d11", "D3D11CreateDevice(driverType=5"), "create not logged");
    }};

    s["noncritical_calls"] = {kDefaultConfig, [](Proxies& p, const std::wstring&) {
        using PFN_Void = HRESULT(WINAPI*)();
        using PFN_Exp = HRESULT(WINAPI*)(UINT, const IID*, void*, UINT*);
        using PFN_Dbg = HRESULT(WINAPI*)(REFIID, void**);
        auto declare = p.Get<PFN_Void>(p.dxgi, "DXGIDeclareAdapterRemovalSupport");
        HRESULT hr = declare ? declare() : E_FAIL;
        EXPECT(hr == S_OK || hr == static_cast<HRESULT>(0x887A0036) /* DXGI_ERROR_ALREADY_EXISTS */, "DeclareAdapterRemovalSupport 0x%08lX", hr);
        auto exp = p.Get<PFN_Exp>(p.d3d12, "D3D12EnableExperimentalFeatures");
        if (exp) exp(0, nullptr, nullptr, nullptr);  // any answer is fine; must not crash
        auto dbg = p.Get<PFN_Dbg>(p.d3d12, "D3D12GetDebugInterface");
        void* d = nullptr;
        hr = dbg ? dbg(__uuidof(ID3D12Debug), &d) : E_FAIL;
        // DXGI_ERROR_SDK_COMPONENT_MISSING: the debug layer (Graphics Tools) isn't
        // installed, as on CI runners. The proxy must pass that answer through.
        EXPECT(SUCCEEDED(hr) || hr == E_NOINTERFACE || hr == static_cast<HRESULT>(0x887A002D),
               "GetDebugInterface 0x%08lX", hr);
        if (d) static_cast<IUnknown*>(d)->Release();
        ID3D12Device* dev = CreateD3D12(p);  // still usable afterwards
        if (dev) dev->Release();
    }};

    s["fault_in_noncritical_call_keeps_game_running"] = {kDefaultConfig, [](Proxies& p, const std::wstring&) {
        using PFN_Exp = HRESULT(WINAPI*)(UINT, const IID*, void*, UINT*);
        auto exp = p.Get<PFN_Exp>(p.d3d12, "D3D12EnableExperimentalFeatures");
        HRESULT hr = exp ? exp(0, nullptr, nullptr, nullptr) : S_OK;
        EXPECT(hr == E_NOINTERFACE, "expected the policy fallback E_NOINTERFACE, got 0x%08lX", hr);
        EXPECT(LogHas(L"d3d12", "isn't needed to play, so the game got E_NOINTERFACE and keeps running"), "fault not logged");
        EXPECT(ReadAll(LogDir() + L"wrapper-caught.marker").find("critical=0") != std::string::npos, "no caught marker");
        ID3D12Device* dev = CreateD3D12(p);  // the process is still healthy
        if (dev) { UseDevice(dev); dev->Release(); }
    }, "D3D12EnableExperimentalFeatures"};

    s["fault_in_device_creation_returns_error"] = {kDefaultConfig, [](Proxies& p, const std::wstring&) {
        IDXGIAdapter* warp = WarpAdapter(p);
        auto create = p.Get<PFN_D3D12CreateDevice>(p.d3d12, "D3D12CreateDevice");
        void* dev = reinterpret_cast<void*>(0x1);  // must be cleared
        HRESULT hr = create ? create(warp, D3D_FEATURE_LEVEL_11_0, __uuidof(ID3D12Device), &dev) : S_OK;
        EXPECT(hr == static_cast<HRESULT>(0x887A0004), "expected DXGI_ERROR_UNSUPPORTED, got 0x%08lX", hr);
        EXPECT(dev == nullptr, "device pointer not cleared after a caught fault");
        EXPECT(LogHas(L"d3d12", "instead of letting it crash"), "fault not logged");
        EXPECT(ReadAll(LogDir() + L"wrapper-caught.marker").find("critical=1") != std::string::npos, "no caught marker");
        if (warp) warp->Release();
    }, "D3D12CreateDevice"};

    // Exports we don't implement are forwarders to System32. GetProcAddress on
    // one must land inside the real DLL, not in the proxy and not on nullptr.
    // These names come from the CI runner's own DLLs (see gen_exports.py).
    s["forwarded_exports_reach_system_dll"] = {kDefaultConfig, [](Proxies& p, const std::wstring&) {
        struct { HMODULE proxy; const char* dll; const char* name; } cases[] = {
            {p.dxgi, "dxgi.dll", "DXGID3D10CreateDevice"},
            {p.d3d11, "d3d11.dll", "D3D11CoreCreateDevice"},
            {p.d3d12, "d3d12.dll", "D3D12CoreRegisterLayers"},
        };
        for (auto& c : cases) {
            FARPROC fn = GetProcAddress(c.proxy, c.name);
            EXPECT(fn != nullptr, "%s!%s did not resolve (error %lu)", c.dll, c.name, GetLastError());
            if (!fn) continue;
            HMODULE owner = nullptr;
            GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                               reinterpret_cast<LPCWSTR>(reinterpret_cast<void*>(fn)), &owner);
            wchar_t path[MAX_PATH] = L"";
            if (owner) GetModuleFileNameW(owner, path, MAX_PATH);
            std::wstring lower = path;
            for (auto& ch : lower) ch = static_cast<wchar_t>(towlower(ch));
            EXPECT(owner != c.proxy, "%s!%s points back into the proxy", c.dll, c.name);
            EXPECT(lower.find(L"\\system32\\") != std::wstring::npos, "%s!%s resolved into %ls, expected System32",
                   c.dll, c.name, path);
        }
    }};

    // softwareGpu: a hardware request (with the video flag Unity uses for its
    // second device) comes back as a WARP device, even with d3d11On12 also on.
    s["software_gpu_gives_warp"] = {
        R"({"writtenBy": "Game Fixer", "profile": "smoke", "level": 5, "rules": {"softwareGpu": true, "d3d11On12": true}})",
        [](Proxies& p, const std::wstring&) {
            using PFN_Create = HRESULT(WINAPI*)(IDXGIAdapter*, D3D_DRIVER_TYPE, HMODULE, UINT, const D3D_FEATURE_LEVEL*,
                                                UINT, UINT, ID3D11Device**, D3D_FEATURE_LEVEL*, ID3D11DeviceContext**);
            auto create = p.Get<PFN_Create>(p.d3d11, "D3D11CreateDevice");
            if (!create) return;
            for (UINT flags : {static_cast<UINT>(D3D11_CREATE_DEVICE_BGRA_SUPPORT),
                               static_cast<UINT>(D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT)}) {
                ID3D11Device* dev = nullptr;
                D3D_FEATURE_LEVEL fl = (D3D_FEATURE_LEVEL)0;
                HRESULT hr = create(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, flags, nullptr, 0, D3D11_SDK_VERSION,
                                    &dev, &fl, nullptr);
                EXPECT(SUCCEEDED(hr) && dev, "D3D11CreateDevice flags=0x%X 0x%08lX", flags, hr);
                if (!dev) continue;
                IDXGIDevice* dxgi = nullptr;
                IDXGIAdapter* a = nullptr;
                DXGI_ADAPTER_DESC desc = {};
                if (SUCCEEDED(dev->QueryInterface(__uuidof(IDXGIDevice), reinterpret_cast<void**>(&dxgi))) &&
                    SUCCEEDED(dxgi->GetAdapter(&a)))
                    a->GetDesc(&desc);
                EXPECT(desc.VendorId == 0x1414, "adapter vendor 0x%X, expected Microsoft (WARP)", desc.VendorId);
                ID3D11On12Device* on12 = nullptr;
                EXPECT(FAILED(dev->QueryInterface(__uuidof(ID3D11On12Device), reinterpret_cast<void**>(&on12))),
                       "softwareGpu must win over d3d11On12");
                if (on12) on12->Release();
                if (a) a->Release();
                if (dxgi) dxgi->Release();
                dev->Release();
            }
            EXPECT(LogHas(L"d3d11", "software renderer (WARP)"), "softwareGpu not logged");
        }};

    // d3d11On12: a D3D11 game gets a D3D11On12 device (on the D3D12 driver),
    // both from D3D11CreateDevice and D3D11CreateDeviceAndSwapChain, and the
    // swap chain made on it presents and resizes.
    s["d3d11on12_device_and_swap_chain"] = {
        R"({"writtenBy": "Game Fixer", "profile": "smoke", "level": 4, "rules": {"d3d11On12": true, "presentFixes": true, "frameCap": 60}})",
        [](Proxies& p, const std::wstring&) {
            using PFN_Create = HRESULT(WINAPI*)(IDXGIAdapter*, D3D_DRIVER_TYPE, HMODULE, UINT, const D3D_FEATURE_LEVEL*,
                                                UINT, UINT, ID3D11Device**, D3D_FEATURE_LEVEL*, ID3D11DeviceContext**);
            using PFN_CreateSc = HRESULT(WINAPI*)(IDXGIAdapter*, D3D_DRIVER_TYPE, HMODULE, UINT, const D3D_FEATURE_LEVEL*,
                                                  UINT, UINT, const DXGI_SWAP_CHAIN_DESC*, IDXGISwapChain**,
                                                  ID3D11Device**, D3D_FEATURE_LEVEL*, ID3D11DeviceContext**);
            IDXGIAdapter* warp = WarpAdapter(p);
            auto create = p.Get<PFN_Create>(p.d3d11, "D3D11CreateDevice");
            auto createSc = p.Get<PFN_CreateSc>(p.d3d11, "D3D11CreateDeviceAndSwapChain");
            if (!warp || !create || !createSc) return;

            ID3D11Device* dev = nullptr;
            ID3D11DeviceContext* ctx = nullptr;
            D3D_FEATURE_LEVEL fl = (D3D_FEATURE_LEVEL)0;
            HRESULT hr = create(warp, D3D_DRIVER_TYPE_UNKNOWN, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT, nullptr, 0,
                                D3D11_SDK_VERSION, &dev, &fl, &ctx);
            EXPECT(SUCCEEDED(hr) && dev && ctx, "D3D11CreateDevice 0x%08lX", hr);
            if (dev) {
                ID3D11On12Device* on12 = nullptr;
                EXPECT(SUCCEEDED(dev->QueryInterface(__uuidof(ID3D11On12Device), reinterpret_cast<void**>(&on12))),
                       "the device is not a D3D11On12 device");
                if (on12) on12->Release();
                EXPECT(fl >= D3D_FEATURE_LEVEL_11_0, "feature level 0x%X", fl);
                dev->Release();
            }
            if (ctx) ctx->Release();

            HWND window = CreateWindowExW(0, L"STATIC", L"volterra 11on12", WS_OVERLAPPEDWINDOW, 0, 0, 160, 120, nullptr,
                                          nullptr, GetModuleHandleW(nullptr), nullptr);
            ShowWindow(window, SW_SHOWNOACTIVATE);
            DXGI_SWAP_CHAIN_DESC sd = {};
            sd.BufferCount = 2;
            sd.BufferDesc.Width = 64;
            sd.BufferDesc.Height = 64;
            sd.BufferDesc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
            sd.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
            sd.OutputWindow = window;
            sd.SampleDesc.Count = 1;
            sd.Windowed = TRUE;
            sd.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
            IDXGISwapChain* sc = nullptr;
            dev = nullptr;
            ctx = nullptr;
            hr = createSc(warp, D3D_DRIVER_TYPE_UNKNOWN, nullptr, 0, nullptr, 0, D3D11_SDK_VERSION, &sd, &sc, &dev,
                          nullptr, &ctx);
            EXPECT(SUCCEEDED(hr) && sc && dev, "D3D11CreateDeviceAndSwapChain 0x%08lX", hr);
            if (sc && dev && ctx) {
                ID3D11Texture2D* back = nullptr;
                ID3D11RenderTargetView* rtv = nullptr;
                if (SUCCEEDED(sc->GetBuffer(0, __uuidof(ID3D11Texture2D), reinterpret_cast<void**>(&back)))) {
                    dev->CreateRenderTargetView(back, nullptr, &rtv);
                    back->Release();
                }
                const float color[4] = {0.2f, 0.4f, 0.6f, 1.0f};
                for (int i = 0; i < 3; ++i) {
                    if (rtv) ctx->ClearRenderTargetView(rtv, color);
                    hr = sc->Present(0, 0);
                    EXPECT(PresentOk(hr), "Present %d 0x%08lX", i, hr);
                }
                if (rtv) rtv->Release();
                ctx->ClearState();
                ctx->Flush();
                hr = sc->ResizeBuffers(0, 128, 96, DXGI_FORMAT_UNKNOWN, 0);
                EXPECT(SUCCEEDED(hr), "ResizeBuffers 0x%08lX", hr);
                hr = sc->Present(0, 0);
                EXPECT(PresentOk(hr), "Present after resize 0x%08lX", hr);
            }
            if (sc) sc->Release();
            if (ctx) ctx->Release();
            if (dev) dev->Release();
            if (window) DestroyWindow(window);
            warp->Release();
            EXPECT(LogHas(L"d3d11", "runs on DirectX 12"), "d3d11On12 not logged");
            EXPECT(LogHas(L"d3d11", "D3D11CreateDeviceAndSwapChain (via D3D11On12)"), "swap chain path not taken");
        }};

    // Phase-2 rules. frameCap must space frames; maxFrameLatency adds a
    // frame-latency object, which ResizeBuffers must keep or it fails.
    s["frame_cap_paces_present"] = {
        R"({"writtenBy": "Game Fixer", "profile": "smoke", "rules": {"frameCap": 20, "maxFrameLatency": 1, "presentFixes": true}})",
        [](Proxies& p, const std::wstring&) {
            SwapSetup sw;
            if (!sw.Create(p)) return;
            HRESULT hr = sw.swapChain->Present(0, 0);
            EXPECT(PresentOk(hr), "first Present 0x%08lX", hr);
            LARGE_INTEGER f, a, b;
            QueryPerformanceFrequency(&f);
            QueryPerformanceCounter(&a);
            for (int i = 0; i < 20; ++i) {
                hr = sw.swapChain->Present(0, 0);
                EXPECT(PresentOk(hr), "Present %d: 0x%08lX", i, hr);
            }
            QueryPerformanceCounter(&b);
            const double secs = double(b.QuadPart - a.QuadPart) / double(f.QuadPart);
            // 20 frames at 20 FPS = 1 s. WARP at 64x64 is far faster than that unpaced.
            EXPECT(secs >= 0.9 && secs < 4.0, "20 frames took %.2f s at a 20 FPS cap", secs);
            hr = sw.swapChain->ResizeBuffers(0, 96, 96, DXGI_FORMAT_UNKNOWN, 0);
            EXPECT(SUCCEEDED(hr), "ResizeBuffers after adding the frame-latency flag: 0x%08lX", hr);
            EXPECT(LogHas(L"dxgi", "present rules: frameCap=20 maxFrameLatency=1 presentFixes=1"), "rules not logged");
            EXPECT(LogHas(L"dxgi", "+frame-latency object"), "frame-latency object not added");
            EXPECT(LogHas(L"dxgi", "hooked IDXGISwapChain"), "swap chain not hooked");
        }};

    s["present_fault_drops_frame_then_reports_removal"] = {
        R"({"writtenBy": "Game Fixer", "profile": "smoke", "rules": {"presentFixes": true}})",
        [](Proxies& p, const std::wstring&) {
            SwapSetup sw;
            if (!sw.Create(p)) return;
            HRESULT a = sw.swapChain->Present(0, 0), b = sw.swapChain->Present(0, 0), c = sw.swapChain->Present(0, 0);
            EXPECT(a == S_OK && b == S_OK, "faulting Presents should drop the frame (S_OK), got 0x%08lX 0x%08lX", a, b);
            EXPECT(c == static_cast<HRESULT>(0x887A0005), "third fault in a row should report DEVICE_REMOVED, got 0x%08lX", c);
            EXPECT(LogHas(L"dxgi", "dropped this frame and kept the game running"), "dropped frame not logged");
            EXPECT(ReadAll(LogDir() + L"wrapper-caught.marker").find("IDXGISwapChain::Present") != std::string::npos,
                   "no caught marker");
        },
        "IDXGISwapChain::Present"};

    s["rules_off_leaves_present_alone"] = {kDefaultConfig, [](Proxies& p, const std::wstring&) {
        SwapSetup sw;
        if (!sw.Create(p)) return;
        for (int i = 0; i < 3; ++i) EXPECT(PresentOk(sw.swapChain->Present(0, 0)), "Present");
        EXPECT(!LogHas(L"dxgi", "hooked"), "something was hooked although no rule is on");
    }};

    // copyQueueToDirect: every way of making a copy queue or list gives a
    // DIRECT one, consistently, so the game's own allocator/list pairs still
    // match and work runs to completion.
    s["copy_queue_becomes_direct"] = {
        R"({"writtenBy": "Game Fixer", "profile": "smoke", "rules": {"copyQueueToDirect": true}})",
        [](Proxies& p, const std::wstring&) {
            ID3D12Device* dev = CreateD3D12(p);
            if (!dev) return;
            D3D12_COMMAND_QUEUE_DESC qd = {};
            qd.Type = D3D12_COMMAND_LIST_TYPE_COPY;
            ID3D12CommandQueue* q = nullptr;
            ID3D12CommandAllocator* alloc = nullptr;
            ID3D12GraphicsCommandList* list = nullptr;
            ID3D12Fence* fence = nullptr;
            EXPECT(SUCCEEDED(dev->CreateCommandQueue(&qd, __uuidof(ID3D12CommandQueue), reinterpret_cast<void**>(&q))),
                   "CreateCommandQueue(COPY)");
            EXPECT(SUCCEEDED(dev->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_COPY, __uuidof(ID3D12CommandAllocator),
                                                         reinterpret_cast<void**>(&alloc))),
                   "CreateCommandAllocator(COPY)");
            if (alloc)
                EXPECT(SUCCEEDED(dev->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_COPY, alloc, nullptr,
                                                        __uuidof(ID3D12GraphicsCommandList),
                                                        reinterpret_cast<void**>(&list))),
                       "CreateCommandList(COPY)");
            if (q) EXPECT(q->GetDesc().Type == D3D12_COMMAND_LIST_TYPE_DIRECT, "queue type %d, expected DIRECT", (int)q->GetDesc().Type);
            if (list) EXPECT(list->GetType() == D3D12_COMMAND_LIST_TYPE_DIRECT, "list type %d, expected DIRECT", (int)list->GetType());

            // A copy between two buffers on the converted queue must finish.
            D3D12_HEAP_PROPERTIES heap = {};
            heap.Type = D3D12_HEAP_TYPE_DEFAULT;
            D3D12_RESOURCE_DESC rd = {};
            rd.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
            rd.Width = 4096;
            rd.Height = 1;
            rd.DepthOrArraySize = 1;
            rd.MipLevels = 1;
            rd.SampleDesc.Count = 1;
            rd.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
            ID3D12Resource* a = nullptr;
            ID3D12Resource* b = nullptr;
            dev->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &rd, D3D12_RESOURCE_STATE_COMMON, nullptr,
                                         __uuidof(ID3D12Resource), reinterpret_cast<void**>(&a));
            dev->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &rd, D3D12_RESOURCE_STATE_COMMON, nullptr,
                                         __uuidof(ID3D12Resource), reinterpret_cast<void**>(&b));
            EXPECT(a && b, "CreateCommittedResource");
            EXPECT(SUCCEEDED(dev->CreateFence(0, D3D12_FENCE_FLAG_NONE, __uuidof(ID3D12Fence), reinterpret_cast<void**>(&fence))),
                   "CreateFence");
            if (q && list && a && b && fence) {
                list->CopyBufferRegion(b, 0, a, 0, 4096);
                EXPECT(SUCCEEDED(list->Close()), "Close");
                ID3D12CommandList* lists[] = {list};
                q->ExecuteCommandLists(1, lists);
                q->Signal(fence, 1);
                HANDLE ev = CreateEventW(nullptr, FALSE, FALSE, nullptr);
                fence->SetEventOnCompletion(1, ev);
                EXPECT(WaitForSingleObject(ev, 10000) == WAIT_OBJECT_0, "copy on the converted queue did not finish");
                CloseHandle(ev);
                EXPECT(dev->GetDeviceRemovedReason() == S_OK, "device removed after the copy: 0x%08lX",
                       dev->GetDeviceRemovedReason());
            }

            ID3D12Device4* d4 = nullptr;
            if (SUCCEEDED(dev->QueryInterface(__uuidof(ID3D12Device4), reinterpret_cast<void**>(&d4))) && d4) {
                ID3D12GraphicsCommandList* l1 = nullptr;
                EXPECT(SUCCEEDED(d4->CreateCommandList1(0, D3D12_COMMAND_LIST_TYPE_COPY, D3D12_COMMAND_LIST_FLAG_NONE,
                                                         __uuidof(ID3D12GraphicsCommandList),
                                                         reinterpret_cast<void**>(&l1))),
                       "CreateCommandList1(COPY)");
                if (l1) {
                    EXPECT(l1->GetType() == D3D12_COMMAND_LIST_TYPE_DIRECT, "CreateCommandList1 type %d", (int)l1->GetType());
                    l1->Release();
                }
                d4->Release();
            }
            ID3D12Device9* d9 = nullptr;
            if (SUCCEEDED(dev->QueryInterface(__uuidof(ID3D12Device9), reinterpret_cast<void**>(&d9))) && d9) {
                ID3D12CommandQueue* q1 = nullptr;
                EXPECT(SUCCEEDED(d9->CreateCommandQueue1(&qd, __uuidof(ID3D12CommandQueue), __uuidof(ID3D12CommandQueue),
                                                         reinterpret_cast<void**>(&q1))),
                       "CreateCommandQueue1(COPY)");
                if (q1) {
                    EXPECT(q1->GetDesc().Type == D3D12_COMMAND_LIST_TYPE_DIRECT, "CreateCommandQueue1 type %d",
                           (int)q1->GetDesc().Type);
                    q1->Release();
                }
                d9->Release();
            }
            for (IUnknown* u : {static_cast<IUnknown*>(a), static_cast<IUnknown*>(b), static_cast<IUnknown*>(fence),
                                static_cast<IUnknown*>(list), static_cast<IUnknown*>(alloc), static_cast<IUnknown*>(q)})
                if (u) u->Release();
            dev->Release();
            EXPECT(LogHas(L"d3d12", "device rules: copyQueueToDirect=1"), "device rules not logged");
            EXPECT(LogHas(L"d3d12", "made a DIRECT command queue instead of a COPY one"), "conversion not logged");
        }};

    s["device_rules_off_keep_copy_queue"] = {kDefaultConfig, [](Proxies& p, const std::wstring&) {
        ID3D12Device* dev = CreateD3D12(p);
        if (!dev) return;
        D3D12_COMMAND_QUEUE_DESC qd = {};
        qd.Type = D3D12_COMMAND_LIST_TYPE_COPY;
        ID3D12CommandQueue* q = nullptr;
        EXPECT(SUCCEEDED(dev->CreateCommandQueue(&qd, __uuidof(ID3D12CommandQueue), reinterpret_cast<void**>(&q))),
               "CreateCommandQueue(COPY)");
        if (q) {
            EXPECT(q->GetDesc().Type == D3D12_COMMAND_LIST_TYPE_COPY, "queue changed although no rule is on");
            q->Release();
        }
        dev->Release();
        EXPECT(!LogHas(L"d3d12", "device rules"), "device hooked although no rule is on");
    }};

    // logPipelineErrors: a rejected pipeline state and a failed feature check
    // are logged with enough detail to investigate; the game gets the same
    // error it would have got without the wrapper.
    s["rejected_pipeline_is_logged"] = {
        R"({"writtenBy": "Game Fixer", "profile": "smoke", "rules": {"logPipelineErrors": true}})",
        [](Proxies& p, const std::wstring&) {
            ID3D12Device* dev = CreateD3D12(p);
            if (!dev) return;
            D3D12_GRAPHICS_PIPELINE_STATE_DESC gd = {};  // no shaders, no root signature: invalid
            gd.SampleDesc.Count = 1;
            gd.SampleMask = UINT_MAX;
            gd.PrimitiveTopologyType = D3D12_PRIMITIVE_TOPOLOGY_TYPE_TRIANGLE;
            ID3D12PipelineState* pso = nullptr;
            HRESULT hr = dev->CreateGraphicsPipelineState(&gd, __uuidof(ID3D12PipelineState), reinterpret_cast<void**>(&pso));
            EXPECT(FAILED(hr), "an empty pipeline description was accepted: 0x%08lX", hr);
            if (pso) pso->Release();

            D3D12_FEATURE_DATA_D3D12_OPTIONS opts = {};
            hr = dev->CheckFeatureSupport(D3D12_FEATURE_D3D12_OPTIONS, &opts, sizeof(opts));
            EXPECT(SUCCEEDED(hr), "CheckFeatureSupport(OPTIONS): 0x%08lX", hr);
            hr = dev->CheckFeatureSupport(D3D12_FEATURE_D3D12_OPTIONS, &opts, 3);  // wrong size
            EXPECT(FAILED(hr), "CheckFeatureSupport with a wrong size succeeded");
            dev->Release();
            EXPECT(LogHas(L"d3d12", "PIPELINE REJECTED: graphics"), "rejected pipeline not logged");
            EXPECT(LogHas(L"d3d12", "CheckFeatureSupport(feature 0, "), "feature check not logged");
            EXPECT(LogHas(L"d3d12", "may treat this GPU as unsupported"), "failed feature check not logged");
        }};

    // resetGuard: with 2 recent GPU resets on record, new hardware devices are
    // refused (the game sees DXGI_ERROR_UNSUPPORTED) until the 60 s window
    // passes. Probes and software (WARP) devices still work.
    s["reset_guard_refuses_devices_after_repeated_resets"] = {
        R"({"writtenBy": "Game Fixer", "profile": "smoke", "rules": {"resetGuard": 2}})",
        [](Proxies& p, const std::wstring&) {
            std::wstring dir = Env(L"LOCALAPPDATA");
            for (const wchar_t* part : {L"\\GameFixer", L"\\logs", L"\\"}) {
                dir += part;
                CreateDirectoryW(dir.c_str(), nullptr);
            }
            CreateDirectoryW(LogDir().c_str(), nullptr);
            const long long now = static_cast<long long>(std::time(nullptr));
            WriteAll(LogDir() + L"gpu-resets.txt",
                     std::to_string(now - 300) + "\r\n" + std::to_string(now - 20) + "\r\n" + std::to_string(now - 5) + "\r\n");

            IDXGIAdapter* warp = WarpAdapter(p);
            auto create12 = p.Get<PFN_D3D12CreateDevice>(p.d3d12, "D3D12CreateDevice");
            if (!warp || !create12) return;
            ID3D12Device* dev = reinterpret_cast<ID3D12Device*>(1);
            HRESULT hr = create12(warp, D3D_FEATURE_LEVEL_11_0, __uuidof(ID3D12Device), reinterpret_cast<void**>(&dev));
            EXPECT(hr == static_cast<HRESULT>(0x887A0004), "D3D12CreateDevice should be refused, got 0x%08lX", hr);
            EXPECT(dev == nullptr, "refused D3D12CreateDevice left a non-null device");
            hr = create12(warp, D3D_FEATURE_LEVEL_11_0, __uuidof(ID3D12Device), nullptr);
            EXPECT(SUCCEEDED(hr), "a capability probe should still work, got 0x%08lX", hr);

            using PFN_D3D11CreateDevice = HRESULT(WINAPI*)(IDXGIAdapter*, D3D_DRIVER_TYPE, HMODULE, UINT,
                                                           const D3D_FEATURE_LEVEL*, UINT, UINT, ID3D11Device**,
                                                           D3D_FEATURE_LEVEL*, ID3D11DeviceContext**);
            auto create11 = p.Get<PFN_D3D11CreateDevice>(p.d3d11, "D3D11CreateDevice");
            if (create11) {
                ID3D11Device* d11 = nullptr;
                hr = create11(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, 0, nullptr, 0, D3D11_SDK_VERSION, &d11, nullptr,
                              nullptr);
                EXPECT(hr == static_cast<HRESULT>(0x887A0004) && !d11, "hardware D3D11 device should be refused, got 0x%08lX", hr);
                if (d11) d11->Release();
                d11 = nullptr;
                hr = create11(nullptr, D3D_DRIVER_TYPE_WARP, nullptr, 0, nullptr, 0, D3D11_SDK_VERSION, &d11, nullptr,
                              nullptr);
                EXPECT(SUCCEEDED(hr) && d11, "a WARP D3D11 device should still work, got 0x%08lX", hr);
                if (d11) d11->Release();
            }
            warp->Release();
            EXPECT(LogHas(L"d3d12", "RESET GUARD: 2 GPU resets in the last 60 s (limit 2). Refused D3D12CreateDevice"),
                   "refusal not logged");
            const std::string marker = ReadAll(LogDir() + L"reset-guard.marker");
            EXPECT(marker.find("resets=2") != std::string::npos && marker.find("retryAfterSeconds=") != std::string::npos,
                   "reset-guard.marker missing or incomplete: '%s'", marker.c_str());
        }};

    s["reset_guard_allows_devices_after_the_window"] = {
        R"({"writtenBy": "Game Fixer", "profile": "smoke", "rules": {"resetGuard": 2}})",
        [](Proxies& p, const std::wstring&) {
            std::wstring dir = Env(L"LOCALAPPDATA");
            for (const wchar_t* part : {L"\\GameFixer", L"\\logs", L"\\"}) {
                dir += part;
                CreateDirectoryW(dir.c_str(), nullptr);
            }
            CreateDirectoryW(LogDir().c_str(), nullptr);
            const long long now = static_cast<long long>(std::time(nullptr));
            WriteAll(LogDir() + L"gpu-resets.txt", std::to_string(now - 200) + "\r\n" + std::to_string(now - 90) + "\r\n");
            ID3D12Device* dev = CreateD3D12(p);
            if (dev) { UseDevice(dev); dev->Release(); }
            EXPECT(!LogHas(L"d3d12", "RESET GUARD"), "old resets should not block");
        }};

    // A real device removal (ID3D12Device5::RemoveDevice on WARP) is recorded
    // in the shared history that resetGuard reads.
    s["device_removal_is_recorded"] = {kDefaultConfig, [](Proxies& p, const std::wstring&) {
        ID3D12Device* dev = CreateD3D12(p);
        if (!dev) return;
        ID3D12Device5* d5 = nullptr;
        if (FAILED(dev->QueryInterface(__uuidof(ID3D12Device5), reinterpret_cast<void**>(&d5))) || !d5) {
            std::printf("    (skipped: ID3D12Device5 not available)\n");
            dev->Release();
            return;
        }
        d5->RemoveDevice();
        bool recorded = false;
        for (int i = 0; i < 100 && !recorded; ++i) {
            recorded = LogHas(L"d3d12", "reset guard: GPU reset recorded (d3d12)");
            if (!recorded) Sleep(100);
        }
        EXPECT(recorded, "device removal was not recorded");
        EXPECT(ReadAll(LogDir() + L"gpu-resets.txt").size() >= 10, "gpu-resets.txt not written");
        EXPECT(LogHas(L"d3d12", "DEVICE REMOVED"), "removal not logged");
        d5->Release();
        dev->Release();
    }};

    // memoryBudgetPercent: the game sees that share of the real budget.
    s["memory_budget_is_scaled"] = {
        R"({"writtenBy": "Game Fixer", "profile": "smoke", "rules": {"memoryBudgetPercent": 50}})",
        [](Proxies& p, const std::wstring&) {
            IDXGIAdapter* warp = WarpAdapter(p);
            if (!warp) return;
            IDXGIAdapter3* a3 = nullptr;
            if (FAILED(warp->QueryInterface(__uuidof(IDXGIAdapter3), reinterpret_cast<void**>(&a3))) || !a3) {
                std::printf("    (skipped: IDXGIAdapter3 not available)\n");
                warp->Release();
                return;
            }
            DXGI_QUERY_VIDEO_MEMORY_INFO info = {};
            HRESULT hr = a3->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &info);
            EXPECT(SUCCEEDED(hr), "QueryVideoMemoryInfo: 0x%08lX", hr);
            a3->Release();
            warp->Release();
            // The log line carries both numbers: "reporting <scaled> of <real> bytes (50%)".
            const std::string log = ReadAll(LogDir() + L"dxgi.log");
            const size_t at = log.find("memory budget: reporting ");
            EXPECT(at != std::string::npos, "scaled budget not logged");
            if (at == std::string::npos) return;
            unsigned long long scaled = 0, realBudget = 0;
            EXPECT(std::sscanf(log.c_str() + at, "memory budget: reporting %llu of %llu", &scaled, &realBudget) == 2,
                   "could not read the budget line");
            EXPECT(info.Budget == scaled, "game saw %llu, log says %llu", (unsigned long long)info.Budget, scaled);
            EXPECT(realBudget == 0 || (scaled * 2 <= realBudget && scaled * 2 + 2 >= realBudget),
                   "budget %llu is not half of %llu", scaled, realBudget);
        }};

    // maxListsPerSubmit: a 5-list submission becomes 3 calls, and the work
    // still runs to completion in order.
    s["large_submission_is_split"] = {
        R"({"writtenBy": "Game Fixer", "profile": "smoke", "rules": {"maxListsPerSubmit": 2}})",
        [](Proxies& p, const std::wstring&) {
            ID3D12Device* dev = CreateD3D12(p);
            if (!dev) return;
            D3D12_COMMAND_QUEUE_DESC qd = {};
            ID3D12CommandQueue* q = nullptr;
            ID3D12CommandAllocator* alloc = nullptr;
            ID3D12Fence* fence = nullptr;
            dev->CreateCommandQueue(&qd, __uuidof(ID3D12CommandQueue), reinterpret_cast<void**>(&q));
            dev->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, __uuidof(ID3D12CommandAllocator),
                                        reinterpret_cast<void**>(&alloc));
            dev->CreateFence(0, D3D12_FENCE_FLAG_NONE, __uuidof(ID3D12Fence), reinterpret_cast<void**>(&fence));
            EXPECT(q && alloc && fence, "queue/allocator/fence");
            ID3D12GraphicsCommandList* lists[5] = {};
            for (auto& l : lists) {
                if (alloc)
                    dev->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, alloc, nullptr,
                                           __uuidof(ID3D12GraphicsCommandList), reinterpret_cast<void**>(&l));
                if (l) l->Close();
            }
            EXPECT(lists[4] != nullptr, "CreateCommandList");
            if (q && fence && lists[4]) {
                ID3D12CommandList* raw[5];
                for (int i = 0; i < 5; ++i) raw[i] = lists[i];
                q->ExecuteCommandLists(5, raw);
                q->Signal(fence, 1);
                HANDLE ev = CreateEventW(nullptr, FALSE, FALSE, nullptr);
                fence->SetEventOnCompletion(1, ev);
                EXPECT(WaitForSingleObject(ev, 10000) == WAIT_OBJECT_0, "split submission did not finish");
                CloseHandle(ev);
                EXPECT(dev->GetDeviceRemovedReason() == S_OK, "device removed after split submission");
            }
            for (auto* l : lists) if (l) l->Release();
            if (fence) fence->Release();
            if (alloc) alloc->Release();
            if (q) q->Release();
            dev->Release();
            EXPECT(LogHas(L"d3d12", "split a submission of 5 command lists into 3 (maxListsPerSubmit=2)"),
                   "split not logged");
        }};

    // Research rank 4: GPU capabilities are logged once, whatever the rules.
    s["capabilities_are_logged"] = {kDefaultConfig, [](Proxies& p, const std::wstring&) {
        ID3D12Device* dev = CreateD3D12(p);
        if (dev) dev->Release();
        EXPECT(LogHas(L"d3d12", "caps: UMA="), "architecture not logged");
        EXPECT(LogHas(L"d3d12", "caps: renderPassesTier="), "render pass tier not logged");
        EXPECT(LogHas(L"d3d12", "caps: adapter '"), "adapter not logged");
        EXPECT(LogHas(L"d3d12", "caps: video memory budget "), "budget not logged");
    }};

    // memoryWatch: polls the adapter from Present without disturbing it.
    s["memory_watch_runs_from_present"] = {
        R"({"writtenBy": "Game Fixer", "profile": "smoke", "rules": {"memoryWatch": true}})",
        [](Proxies& p, const std::wstring&) {
            SwapSetup sw;
            if (!sw.Create(p)) return;
            for (int i = 0; i < 3; ++i) {
                EXPECT(PresentOk(sw.swapChain->Present(0, 0)), "Present");
                Sleep(600);  // the watch samples about once a second
            }
            EXPECT(LogHas(L"dxgi", "memoryWatch=1"), "rule not logged");
            EXPECT(!LogHas(L"dxgi", "memory watch: no adapter found"), "no adapter for the swap chain");
            EXPECT(LogHas(L"dxgi", "memory watch: watching the adapter found through the "), "watch did not start");
            EXPECT(!LogHas(L"dxgi", "CAUGHT"), "memory watch faulted");
        }};

    s["bad_config_uses_defaults"] = {"{ \"level\": \"high\", \"dred\": maybe ", [](Proxies& p, const std::wstring&) {
        ID3D12Device* dev = CreateD3D12(p);
        if (dev) { UseDevice(dev); dev->Release(); }
        EXPECT(LogHas(L"d3d12", "config: 'level' should be a whole number"), "config warning not logged");
        EXPECT(LogHas(L"d3d12", "DRED enabled"), "default dred=true not applied");
    }};

    s["no_config_uses_defaults"] = {nullptr, [](Proxies& p, const std::wstring&) {
        ID3D12Device* dev = CreateD3D12(p);
        if (dev) dev->Release();
        EXPECT(LogHas(L"d3d12", "config: no gpuwrap.json"), "missing-config note not logged");
    }};

    s["logging_off"] = {R"({"log": false, "breadcrumbs": false})", [](Proxies& p, const std::wstring&) {
        ID3D12Device* dev = CreateD3D12(p);
        if (dev) dev->Release();
        EXPECT(!Exists(LogDir() + L"d3d12.log"), "log written although log=false");
        EXPECT(!Exists(LogDir() + L"d3d12.breadcrumbs"), "breadcrumbs written although breadcrumbs=false");
    }};

    s["unwritable_log_folder_is_harmless"] = {kDefaultConfig, [](Proxies& p, const std::wstring&) {
        ID3D12Device* dev = CreateD3D12(p);
        if (dev) { UseDevice(dev); dev->Release(); }
        // Nothing to check in the log: the point is that the game still got its device.
    }, nullptr, true};

    return s;
}

// ------------------------------------------------------------------- driver --
int RunChild(const std::string& name, const std::wstring& gameDir) {
    auto all = Scenarios();
    auto it = all.find(name);
    if (it == all.end()) {
        std::printf("unknown scenario %s\n", name.c_str());
        return 2;
    }
    Proxies p;
    if (p.Load(gameDir)) it->second.run(p, gameDir);
    return g_failures == 0 ? 0 : 1;
}

bool CopyProxies(const std::wstring& from, const std::wstring& to) {
    for (const wchar_t* dll : {L"dxgi.dll", L"d3d11.dll", L"d3d12.dll"})
        if (!CopyFileW((from + L"\\" + dll).c_str(), (to + L"\\" + dll).c_str(), FALSE)) {
            std::printf("could not copy %ls from %ls (error %lu)\n", dll, from.c_str(), GetLastError());
            return false;
        }
    return true;
}

int RunParent(const std::wstring& dllDir, const char* only) {
    wchar_t self[MAX_PATH];
    GetModuleFileNameW(nullptr, self, MAX_PATH);
    wchar_t tempBuf[MAX_PATH];
    GetTempPathW(MAX_PATH, tempBuf);
    int failed = 0, run = 0;
    for (auto& [name, sc] : Scenarios()) {
        if (only && name != only) continue;
        ++run;
        std::wstring wname(name.begin(), name.end());
        std::wstring root = std::wstring(tempBuf) + L"gw-smoke-" + wname + L"-" + std::to_wstring(GetCurrentProcessId());
        std::wstring game = root + L"\\game", appdata = root + L"\\appdata";
        CreateDirectoryW(root.c_str(), nullptr);
        CreateDirectoryW(game.c_str(), nullptr);
        CreateDirectoryW(appdata.c_str(), nullptr);
        if (!CopyProxies(dllDir, game)) return 1;
        if (sc.config) WriteAll(game + L"\\gpuwrap.json", sc.config);

        // Child environment: our own LOCALAPPDATA (and TEMP for the fallback path).
        std::wstring logRoot = appdata;
        if (sc.unwritableLogs) {
            logRoot = root + L"\\not-a-folder";
            WriteAll(logRoot, "x");  // a file where the log folder should go
        }
        SetEnvironmentVariableW(L"LOCALAPPDATA", logRoot.c_str());
        SetEnvironmentVariableW(L"TEMP", sc.unwritableLogs ? logRoot.c_str() : appdata.c_str());
        SetEnvironmentVariableW(L"TMP", sc.unwritableLogs ? logRoot.c_str() : appdata.c_str());
        SetEnvironmentVariableA("GW_TEST_FAULT", sc.faultExport);  // nullptr removes it

        std::wstring cmd = L"\"" + std::wstring(self) + L"\" --child " + wname + L" \"" + game + L"\"";
        STARTUPINFOW si = {};
        si.cb = sizeof(si);
        PROCESS_INFORMATION pi = {};
        std::printf("[%s]\n", name.c_str());
        std::fflush(stdout);
        DWORD code = 99;
        if (CreateProcessW(nullptr, &cmd[0], nullptr, nullptr, FALSE, 0, nullptr, nullptr, &si, &pi)) {
            if (WaitForSingleObject(pi.hProcess, 120000) == WAIT_TIMEOUT) {
                TerminateProcess(pi.hProcess, 98);
                std::printf("    FAILED: timed out\n");
            }
            GetExitCodeProcess(pi.hProcess, &code);
            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
        } else {
            std::printf("    FAILED: could not start child (error %lu)\n", GetLastError());
        }
        if (code != 0) {
            ++failed;
            std::printf("  FAIL %s (exit 0x%08lX)\n", name.c_str(), code);
            // Show the proxy logs to make the CI failure self-explaining.
            for (const wchar_t* m : {L"d3d12", L"d3d11", L"dxgi"}) {
                std::string log = ReadAll(appdata + L"\\GameFixer\\logs\\wrapper_smoke_tests\\" + m + L".log");
                if (!log.empty()) std::printf("  --- %ls.log ---\n%s\n", m, log.c_str());
            }
        } else {
            std::printf("  ok   %s\n", name.c_str());
        }
    }
    std::printf("%d scenario(s), %d failed\n", run, failed);
    return failed == 0 && run > 0 ? 0 : 1;
}

}  // namespace

int wmain(int argc, wchar_t** argv) {
    if (argc >= 4 && std::wstring(argv[1]) == L"--child") {
        std::wstring n = argv[2];
        return RunChild(std::string(n.begin(), n.end()), argv[3]);
    }
    if (argc < 2) {
        std::printf("usage: wrapper_smoke_tests <folder with built proxy DLLs> [scenario]\n");
        return 2;
    }
    std::string only;
    if (argc >= 3) { std::wstring o = argv[2]; only.assign(o.begin(), o.end()); }
    return RunParent(argv[1], only.empty() ? nullptr : only.c_str());
}
