// Loads the proxies the way a game does: as load-time imports of the exe,
// found in the exe's own folder. Built twice in CI: as ARM64EC, and as x64
// (run under Windows' x64 emulation on the ARM64 runner, which is what every
// x64 game on the Dev Kit is). The x64 build is the important one: it is the
// only test where an emulated x64 process binds to the ARM64EC proxies.
//
//   import_host.exe <folder with the built dxgi/d3d11/d3d12.dll>
//
// The parent copies itself and the proxies into a temp "game" folder and runs
// the copy with --run. A loader failure (missing forwarder target, bad image)
// shows up as the child's exit code, e.g. 0xC0000139, without a dialog.
#include <windows.h>
#include <d3d11.h>
#include <d3d12.h>
#include <dxgi1_6.h>
#include <psapi.h>

#include <cstdio>
#include <string>
#include <vector>

#pragma comment(lib, "d3d11.lib")
#pragma comment(lib, "d3d12.lib")
#pragma comment(lib, "dxgi.lib")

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

const char* Arch() {
#if defined(_M_ARM64EC)
    return "ARM64EC";
#elif defined(_M_X64)
    return "x64";
#elif defined(_M_ARM64)
    return "ARM64";
#else
    return "other";
#endif
}

std::wstring Lower(std::wstring s) {
    for (auto& c : s) c = static_cast<wchar_t>(towlower(c));
    return s;
}

std::wstring ModulePath(HMODULE m) {
    wchar_t p[MAX_PATH] = L"";
    GetModuleFileNameW(m, p, MAX_PATH);  // nullptr: the exe
    return p;
}

std::wstring Folder(const std::wstring& path) { return path.substr(0, path.find_last_of(L'\\')); }

// The module called `name` that was loaded from `dir`. The proxies load the
// System32 DLL of the same name too, so GetModuleHandle(name) could return either.
HMODULE LoadedFrom(const wchar_t* name, const std::wstring& dir) {
    HMODULE mods[1024];
    DWORD bytes = 0;
    if (!K32EnumProcessModules(GetCurrentProcess(), mods, sizeof(mods), &bytes)) return nullptr;
    for (DWORD i = 0; i < bytes / sizeof(HMODULE); ++i) {
        std::wstring path = Lower(ModulePath(mods[i]));
        if (Folder(path) == dir && path.substr(path.find_last_of(L'\\') + 1) == Lower(name)) return mods[i];
    }
    return nullptr;
}

std::string ReadAll(const std::wstring& path) {
    HANDLE f = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
                           OPEN_EXISTING, 0, nullptr);
    if (f == INVALID_HANDLE_VALUE) return {};
    std::string out;
    char buf[4096];
    DWORD got = 0;
    while (ReadFile(f, buf, sizeof(buf), &got, nullptr) && got) out.append(buf, got);
    CloseHandle(f);
    return out;
}

void WriteAll(const std::wstring& path, const char* text) {
    HANDLE f = CreateFileW(path.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, 0, nullptr);
    if (f == INVALID_HANDLE_VALUE) return;
    DWORD w = 0;
    WriteFile(f, text, static_cast<DWORD>(strlen(text)), &w, nullptr);
    CloseHandle(f);
}

// GetProcAddress on every export of a loaded proxy. Forwarded exports make
// the loader open the System32 DLL from inside this (possibly emulated)
// process, which is the part an ARM64EC-only test can't prove.
void ResolveAllExports(HMODULE m, const char* dll) {
    auto base = reinterpret_cast<const BYTE*>(m);
    auto dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
    auto nt = reinterpret_cast<const IMAGE_NT_HEADERS*>(base + dos->e_lfanew);
    const auto& dir = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_EXPORT];
    EXPECT(dir.VirtualAddress != 0, "%s has no export table", dll);
    if (!dir.VirtualAddress) return;
    auto exp = reinterpret_cast<const IMAGE_EXPORT_DIRECTORY*>(base + dir.VirtualAddress);
    auto names = reinterpret_cast<const DWORD*>(base + exp->AddressOfNames);
    int ok = 0, bad = 0;
    for (DWORD i = 0; i < exp->NumberOfNames; ++i) {
        const char* name = reinterpret_cast<const char*>(base + names[i]);
        if (GetProcAddress(m, name)) {
            ++ok;
        } else {
            ++bad;
            std::printf("    %s!%s did not resolve (error %lu)\n", dll, name, GetLastError());
        }
    }
    std::printf("  %s: %d of %lu exports resolve\n", dll, ok, exp->NumberOfNames);
    EXPECT(bad == 0, "%d export(s) of %s did not resolve", bad, dll);
}

LRESULT CALLBACK WndProc(HWND h, UINT m, WPARAM w, LPARAM l) { return DefWindowProcW(h, m, w, l); }

int RunChild() {
    std::wstring exe = ModulePath(nullptr);
    std::wstring dir = Lower(Folder(exe));
    std::printf("  host is %s\n", Arch());
    USHORT process = 0, native = 0;
    if (IsWow64Process2(GetCurrentProcess(), &process, &native))
        std::printf("  native machine 0x%04X\n", native);

    // The loader must have bound our imports to the proxies next to the exe.
    for (const wchar_t* name : {L"dxgi.dll", L"d3d11.dll", L"d3d12.dll"})
        EXPECT(LoadedFrom(name, dir) != nullptr, "%ls was not loaded from the game folder", name);

    // What a Unity D3D11 game does first: factory, device, swap chain, Present.
    IDXGIFactory1* factory = nullptr;
    HRESULT hr = CreateDXGIFactory1(__uuidof(IDXGIFactory1), reinterpret_cast<void**>(&factory));
    EXPECT(SUCCEEDED(hr), "CreateDXGIFactory1 0x%08lX", hr);
    if (factory) factory->Release();

    WNDCLASSW wc = {};
    wc.lpfnWndProc = WndProc;
    wc.hInstance = GetModuleHandleW(nullptr);
    wc.lpszClassName = L"GwImportHost";
    RegisterClassW(&wc);
    HWND wnd = CreateWindowW(wc.lpszClassName, L"import host", WS_OVERLAPPEDWINDOW, 0, 0, 320, 240, nullptr, nullptr,
                             wc.hInstance, nullptr);
    DXGI_SWAP_CHAIN_DESC sd = {};
    sd.BufferCount = 2;
    sd.BufferDesc.Width = 320;
    sd.BufferDesc.Height = 240;
    sd.BufferDesc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
    sd.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
    sd.OutputWindow = wnd;
    sd.SampleDesc.Count = 1;
    sd.Windowed = TRUE;
    sd.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
    IDXGISwapChain* sc = nullptr;
    ID3D11Device* dev = nullptr;
    ID3D11DeviceContext* ctx = nullptr;
    hr = D3D11CreateDeviceAndSwapChain(nullptr, D3D_DRIVER_TYPE_WARP, nullptr, 0, nullptr, 0, D3D11_SDK_VERSION, &sd,
                                       &sc, &dev, nullptr, &ctx);
    EXPECT(SUCCEEDED(hr) && sc && dev, "D3D11CreateDeviceAndSwapChain(WARP) 0x%08lX", hr);
    if (sc) {
        for (int i = 0; i < 3; ++i) {
            hr = sc->Present(0, 0);
            EXPECT(SUCCEEDED(hr), "Present %d 0x%08lX", i, hr);
        }
        hr = sc->ResizeBuffers(0, 640, 480, DXGI_FORMAT_UNKNOWN, 0);
        EXPECT(SUCCEEDED(hr), "ResizeBuffers 0x%08lX", hr);
        hr = sc->Present(0, 0);
        EXPECT(SUCCEEDED(hr), "Present after resize 0x%08lX", hr);
        sc->Release();
    }
    if (ctx) ctx->Release();
    if (dev) dev->Release();

    // D3D12 on WARP, through the imported D3D12CreateDevice.
    IDXGIFactory4* f4 = nullptr;
    IDXGIAdapter* warp = nullptr;
    if (SUCCEEDED(CreateDXGIFactory2(0, __uuidof(IDXGIFactory4), reinterpret_cast<void**>(&f4))) && f4) {
        f4->EnumWarpAdapter(__uuidof(IDXGIAdapter), reinterpret_cast<void**>(&warp));
        f4->Release();
    }
    ID3D12Device* d12 = nullptr;
    hr = D3D12CreateDevice(warp, D3D_FEATURE_LEVEL_11_0, __uuidof(ID3D12Device), reinterpret_cast<void**>(&d12));
    EXPECT(SUCCEEDED(hr) && d12, "D3D12CreateDevice(WARP) 0x%08lX", hr);
    if (d12) {
        D3D12_COMMAND_QUEUE_DESC qd = {};
        ID3D12CommandQueue* q = nullptr;
        hr = d12->CreateCommandQueue(&qd, __uuidof(ID3D12CommandQueue), reinterpret_cast<void**>(&q));
        EXPECT(SUCCEEDED(hr), "CreateCommandQueue 0x%08lX", hr);
        if (q) q->Release();
        d12->Release();
    }
    if (warp) warp->Release();
    if (wnd) DestroyWindow(wnd);

    for (const wchar_t* name : {L"dxgi.dll", L"d3d11.dll", L"d3d12.dll"}) {
        HMODULE m = LoadedFrom(name, dir);
        std::string n(name, name + wcslen(name));
        if (m) ResolveAllExports(m, n.c_str());
    }
    return g_failures == 0 ? 0 : 1;
}

const char* StatusName(DWORD code) {
    switch (code) {
    case 0xC0000135: return "STATUS_DLL_NOT_FOUND";
    case 0xC0000139: return "STATUS_ENTRYPOINT_NOT_FOUND";
    case 0xC000007B: return "STATUS_INVALID_IMAGE_FORMAT";
    case 0xC0000142: return "STATUS_DLL_INIT_FAILED";
    case 0xC0000005: return "STATUS_ACCESS_VIOLATION";
    case 0xC0000409: return "STATUS_STACK_BUFFER_OVERRUN";
    default: return "";
    }
}

int RunParent(const std::wstring& dllDir) {
    std::printf("import host (%s)\n", Arch());
    wchar_t temp[MAX_PATH];
    GetTempPathW(MAX_PATH, temp);
    std::wstring root = std::wstring(temp) + L"gw-import-" + std::to_wstring(GetCurrentProcessId());
    std::wstring game = root + L"\\game", appdata = root + L"\\appdata";
    for (const std::wstring& d : {root, game, appdata})
        if (!CreateDirectoryW(d.c_str(), nullptr) && GetLastError() != ERROR_ALREADY_EXISTS) {
            std::printf("could not create %ls (error %lu)\n", d.c_str(), GetLastError());
            return 1;
        }
    std::wstring self = ModulePath(nullptr), hostExe = game + L"\\GameHost.exe";
    if (!CopyFileW(self.c_str(), hostExe.c_str(), FALSE)) {
        std::printf("could not copy %ls to %ls (error %lu)\n", self.c_str(), hostExe.c_str(), GetLastError());
        return 1;
    }
    for (const wchar_t* dll : {L"dxgi.dll", L"d3d11.dll", L"d3d12.dll"})
        if (!CopyFileW((dllDir + L"\\" + dll).c_str(), (game + L"\\" + dll).c_str(), FALSE)) {
            std::printf("could not copy %ls from %ls (error %lu)\n", dll, dllDir.c_str(), GetLastError());
            return 1;
        }
    // The rules every level turns on, so their hooks run in this process too.
    WriteAll(game + L"\\gpuwrap.json",
             R"({"writtenBy": "Game Fixer", "profile": "import-host", "level": 1, "rules": {)"
             R"("frameCap": 60, "maxFrameLatency": 1, "presentFixes": true, "logPipelineErrors": true,)"
             R"("resetGuard": 2, "memoryWatch": true, "copyQueueToDirect": true}})");
    SetEnvironmentVariableW(L"LOCALAPPDATA", appdata.c_str());
    // No "entry point not found" dialog: the child inherits this and fails with a code instead.
    SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX | SEM_NOOPENFILEERRORBOX);

    std::wstring cmd = L"\"" + hostExe + L"\" --run";
    STARTUPINFOW si = {};
    si.cb = sizeof(si);
    PROCESS_INFORMATION pi = {};
    DWORD code = 99;
    if (!CreateProcessW(nullptr, &cmd[0], nullptr, nullptr, FALSE, 0, nullptr, game.c_str(), &si, &pi)) {
        std::printf("could not start the host copy (error %lu)\n", GetLastError());
        return 1;
    }
    if (WaitForSingleObject(pi.hProcess, 120000) == WAIT_TIMEOUT) {
        TerminateProcess(pi.hProcess, 98);
        std::printf("  FAILED: timed out\n");
    }
    GetExitCodeProcess(pi.hProcess, &code);
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);

    std::wstring logs = appdata + L"\\GameFixer\\logs\\GameHost\\";
    bool logged = !ReadAll(logs + L"d3d11.log").empty();
    for (const wchar_t* m : {L"dxgi", L"d3d11", L"d3d12"}) {
        std::string log = ReadAll(logs + m + L".log");
        if (code != 0 || log.empty()) std::printf("  --- %ls.log ---\n%s\n", m, log.empty() ? "(none)" : log.c_str());
    }
    if (code != 0) {
        std::printf("FAIL: the %s host exited with 0x%08lX %s\n", Arch(), code, StatusName(code));
        return 1;
    }
    if (!logged) {
        std::printf("FAIL: the host ran but the d3d11 proxy wrote no log\n");
        return 1;
    }
    std::printf("ok: a %s program imported and used the proxies\n", Arch());
    return 0;
}

}  // namespace

int wmain(int argc, wchar_t** argv) {
    if (argc >= 2 && std::wstring(argv[1]) == L"--run") return RunChild();
    if (argc < 2) {
        std::printf("usage: import_host <folder with built proxy DLLs>\n");
        return 2;
    }
    return RunParent(argv[1]);
}
