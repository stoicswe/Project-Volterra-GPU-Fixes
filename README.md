# Project Volterra GPU Fixes

Crash-proofing for x64 games on the Windows Dev Kit 2023 (Snapdragon 8cx Gen 3, Adreno 690).

Two parts:

* **GPU wrapper**: proxy `dxgi.dll`, `d3d11.dll` and `d3d12.dll`, built as ARM64EC, that sit in a game's folder in front of Microsoft's runtime and Qualcomm's driver. They pass calls through, log, keep crash breadcrumbs and turn on D3D12 DRED. The phase-2 rules (below), switched on per level in `gpuwrap.json`, change how the game drives the GPU so it is less likely to hang or crash the driver.
* **Game Fixer**: a one-window ARM64 app for a non-technical player. It finds Steam games, has one "Fix this game" switch per game, applies launch options and the wrapper, watches for crashes and steps up to a stronger fix by itself, and has one "Undo everything" button.

Design doc: [Crash-proofing GPU wrapper: design](https://claude.ai/artifact/H8dNzFdPATGBD87W2wqp9i).

> **Status: scaffold. Nothing here has run on the Dev Kit yet.** See [What is untested](#what-is-untested).

## Download

The [Releases page](../../releases) has two kinds of download:

* **Latest build (main)**: a pre-release that CI refreshes after every push to `main` whose build and tests pass. Always the newest code, not a tested release.
* **Tagged releases** (`v0.2.0` and so on): made when a version tag is pushed, with release notes generated from the commits since the previous tag:

  ```
  git tag v0.2.0
  git push origin v0.2.0
  ```

Each has `GameFixer-Setup-<version>.exe` (the installer to give to players) and `Volterra-GPU-wrapper-<version>.zip` (the proxy DLLs on their own). Every CI run, pull requests included, also keeps the same files as a workflow artifact for 90 days.

## Layout

| Path | What |
|---|---|
| `wrapper/core/` | Portable logic with no Windows headers: config parsing, per-export fault policy, DRED summary, breadcrumb format |
| `wrapper/common/` | Windows side: logging, crash guards, real-DLL loader, device-removed marker |
| `wrapper/{dxgi,d3d11,d3d12}/` | The three proxies. Only the documented exports have code; everything else is forwarded |
| `wrapper/fallback/` | Export tables used when `tools/gen_exports.py` has not run (dev builds only) |
| `tools/gen_exports.py` | Reads the real System32 DLLs and generates full export tables (forwarders keep original ordinals) |
| `tools/check_dlls.py` | Post-build check: machine type and required exports |
| `tools/read_breadcrumbs.py` | Prints a `*.breadcrumbs` file after a crash |
| `app/GameFixer.Core/` | All Game Fixer logic (Steam files, fix ladder, crash detection, undo, reports). Plain .NET 10, runs anywhere |
| `app/GameFixer/` | The Windows app (.NET 10, self-contained win-arm64): WPF window with the Windows 11 Fluent look ([WPF-UI](https://github.com/lepoco/wpfui): Mica, Fluent controls, light/dark follows Windows), crash watcher with native Windows notifications, registry, Steam process |
| `profiles/` | Per-game fix ladders. `peak.json` for PEAK; defaults for other Unity and non-Unity games |
| `installer/GameFixer.iss` | Inno Setup script: one installer, one admin prompt |
| `wrapper/tests/` | `core_tests.cpp` (runs anywhere) and `smoke_tests.cpp` (Windows: loads the built proxies with WARP) |
| `tests/GameFixer.Tests/` | 122 unit tests for Game Fixer.Core (run anywhere) |
| `.github/workflows/build.yml` | Builds everything on a `windows-11-arm` runner |

## Building

### On GitHub (recommended)

Push to GitHub. The workflow builds the DLLs, runs the tests, publishes the app and builds `GameFixer-Setup-<version>.exe`, which shows up as a workflow artifact. Push a tag like `v0.1.0` to also attach it to a release.

The `windows-11-arm` runner is free for public repositories; private repositories pay per minute.

### On the Mac

The Mac can't build ARM64EC. What does work there:

```sh
dotnet test tests/GameFixer.Tests                              # Game Fixer logic, 122 tests
dotnet build app/GameFixer -p:EnableWindowsTargeting=true      # compile check of the Windows app
cmake -S . -B build-mac && cmake --build build-mac && ctest --test-dir build-mac   # wrapper core tests
```

The wrapper smoke tests need Windows and run in CI.

For a full local build, use a Windows 11 on ARM VM (Parallels or UTM) with the steps below.

### On Windows

Needs Visual Studio 2022 17.4+ or 2026 with "MSVC ARM64 build tools", CMake 3.24+, Python 3, .NET 10 SDK, Inno Setup 6.3+.

```bat
python tools\gen_exports.py --out-dir build\generated
cmake -S . -B build -A ARM64EC -DGW_GENERATED_DIR=%CD%\build\generated
cmake --build build --config Release
python tools\check_dlls.py build\Release
dotnet publish app\GameFixer\GameFixer.csproj -c Release -r win-arm64 -o out\app
mkdir out\wrapper & copy build\Release\*.dll out\wrapper\
"C:\Program Files (x86)\Inno Setup 6\ISCC.exe" installer\GameFixer.iss
```

## What the player sees

1. Run `GameFixer-Setup.exe`, say yes to the admin prompt, let the PC restart.
2. Game Fixer opens by itself after the restart and lists their Steam games. PEAK is switched on already.
3. They play from Steam as usual. If a game crashes, a Windows notification explains what happened in plain words and that Game Fixer applied a stronger fix (Steam may close and reopen by itself). Its "Save the logs" button puts a zip on the Desktop.
4. If a game still crashes at the top step, Game Fixer says it isn't supported yet. "Save a report" puts a zip on the Desktop to send to you.
5. "Undo everything" (or uninstalling) reverses every change.

## What Game Fixer changes, and how it undoes it

Every change is written to a journal before Game Fixer moves on, so undo works even after a crash halfway through.

| Change | Where | Undo |
|---|---|---|
| Wrapper DLLs + `gpuwrap.json` | Next to the game's exe | Deleted, only if they are still ours (checked by version info / marker) |
| Steam launch options | `Steam\userdata\*\config\localconfig.vdf` (Steam closed and reopened around the edit) | Previous value restored, unless the user changed it since |
| GPU timeout keys | Not changed any more. Raising `TdrDelay` lengthens freezes without preventing them, so the wrapper's frame pacing rules are used instead. Earlier versions set `TdrDelay=8`, `TdrDdiDelay=15`. | Uninstall, "Undo everything" or "Put GPU timeout back to normal" restore the original values |
| Crash watcher at login | `HKCU\...\Run\GameFixerWatcher` | Removed |
| Windows on Arm emulation settings (top fix level only) | `HKCU\Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers`, value = game exe path. The same setting as the exe's Properties > Compatibility > "Change emulation settings". Only our `ARM64*` flags are added; other compatibility settings in the value are kept | Previous value restored; if it changed since, only our flags are removed. Skipped when the player already chose emulation settings |

Journals: `%LOCALAPPDATA%\GameFixer\changes.json` (per user) and `%ProgramData%\GameFixer\system-changes.json` (registry).

Safety rules in the code: never overwrite another mod's `dxgi/d3d11/d3d12.dll` (ReShade etc.); skip the wrapper for games with anti-cheat, and for non-x64 games; refuse to rewrite a `localconfig.vdf` it can't round-trip byte-for-byte.

## Fix ladder

Each profile in `profiles/` lists levels. After a crash the watcher moves the game up one level (at most one per crash).

| Level | PEAK |
|---|---|
| 1 | `-force-d3d11 -gpuCulling false`, 60 FPS cap, 1 queued frame, Present crash guard, reset guard, memory watch, pipeline logging |
| 2 | + D3D12 copy queues made direct, feature masking |
| 3 | + upload splitting, 70% memory budget |
| 4 | + D3D11 through D3D11On12 (`d3d11On12` rule) |

Engine defaults (`default-unity.json`, `default-unreal.json`, `default-generic.json`) follow the same idea: start with crash protection, then move the game off Qualcomm's D3D12 driver (`-force-d3d11` for Unity, `-dx11` for Unreal from level 2), then split work and limit memory. Their last level adds Windows on Arm's strict x64 emulation (`"emulation": "strict"`: Strict execution + Strict multi-core operation), which also helps 32-bit games that can't use the wrapper. It is slower, so it is only used when everything else failed. Presets and flag names are in `EmulationSettings.cs`.

Level 1 installs the wrapper even though the design doc's ladder starts with launch options only: its log from the first crash is what tells us which rule to write.

### Rules (`"rules"` in `gpuwrap.json`)

Rules are general, chosen by failure class rather than per game. All are off unless a profile level turns them on.

| Rule | What it does | Failure class |
|---|---|---|
| `frameCap` | Spaces frames at least 1/cap s apart | GPU hangs from too much work per second; heat |
| `maxFrameLatency` | At most N frames queued on the GPU (D3D11 device setting, or a frame-latency wait object on flip-model swap chains) | Long GPU queues that end in a timeout (TDR) |
| `presentFixes` | A crash inside `Present` drops that frame; 3 in a row report "device removed" so the game can recover | Driver crashes while presenting |
| `copyQueueToDirect` | D3D12 copy queues, allocators and command lists are created as direct ones | Crashes in texture uploads on copy queues (Unity UUM-115028 and similar) |
| `resetGuard` | After N GPU resets within 60 s (also across restarts of the game), refuses new hardware devices until the minute has passed. WARP/software devices and capability probes still work. On at every level with N=2 | Repeated GPU timeouts: Windows blue-screens on the 5th in a minute |
| `logPipelineErrors` | Logs every rejected pipeline state with a summary, and each feature check (first time, and every failure). Observes only | Shader/pipeline rejections, "GPU not supported" |
| `d3d11On12` | A hardware D3D11 device (from `D3D11CreateDevice` or `D3D11CreateDeviceAndSwapChain`) is created as D3D11On12 on a D3D12 device and direct queue, so D3D11 games run on Qualcomm's D3D12 driver. Falls back to a normal device if any step fails; the debug flag is dropped | Crashes or freezes inside the D3D11 driver |
| `maxListsPerSubmit` | D3D12: one `ExecuteCommandLists` call with many lists becomes several calls of at most N, same order, same queue. Each call is a point where Windows can switch GPU work. On at level 3+ with 4 | One huge submission holding the GPU long enough to time out |
| `memoryWatch` | About once a second (from `Present`), logs `MEMORY HIGH` at 75% and `MEMORY CRITICAL` at 90% of the video memory budget; Game Fixer uses the critical line to explain a crash as running out of memory. On at every level | Freezes and resets from running out of the shared memory |
| `memoryBudgetPercent` | Games that ask how much video memory they may use (`QueryVideoMemoryInfo`) are told this share of the real budget; logs when a game goes over it. On at level 3+ with 70 | The GPU shares the PC's RAM: engines that fill the whole budget push Windows into paging, then stalls, timeouts and "out of memory" resets |
| `featureMasking`, `splitUploads`, `d3d11On12` | Not implemented yet; ignored | |

A freeze that starts inside the kernel driver can't be caught from user mode. These rules make one less likely; they can't stop it once it has started.

## Tests and how failures are handled

**Wrapper.** Every export the proxies implement goes through one guard. If the real driver call (or our own logging) crashes, the guard catches it and the per-export policy in `wrapper/core/policy.cpp` decides what the game gets back:

* *Critical* calls (creating the factory or device, serializing a root signature) return an error code with their out-pointers cleared. Games already handle "device creation failed", usually by trying another API.
* *Non-critical* calls (debug layers, experimental features, `DeclareAdapterRemovalSupport`, deserializers) get a harmless "not supported" or `S_OK`, so the game keeps running.

Each caught fault is logged (`CAUGHT ... in <export>`, the exception code and the fallback), recorded as a breadcrumb, and written to `wrapper-caught.marker`. If the real DLL can't load, the log says `FATAL:` and Game Fixer turns the wrapper off for that game.

`wrapper_smoke_tests` checks these paths for real: pass-through for D3D11 and D3D12, a forced device removal, a crash injected into a non-critical call (the game must keep running), a crash in device creation (must return an error, not crash), bad or missing configs, logging off, and an unwritable log folder. The fault injection uses the `GW_TEST_FAULT` environment variable and is meant for tests only.

**Game Fixer.** Every action returns an `Outcome`: a list of problems, each with a plain sentence for the player and a detailed line for `gamefixer.log`. The tests cover success paths and the failure paths: game running (files in use), no permission, full disk, Steam won't close, Steam files in an unknown format, damaged state or journal files, missing wrapper files, anti-cheat, another mod, ARM64 or 32-bit games, crash detection for every signal, and partial undo that can be retried.

## Where the logs go

`%LOCALAPPDATA%\GameFixer\logs\<game exe>\`:

* `d3d12.log`, `d3d11.log`, `dxgi.log` (plus `.previous.log` from the last run): adapter and driver version, device creation, Agility SDK use, and on a GPU reset the removal reason plus DRED output (which command list op was running, page-fault address and nearby allocations).
* `*.breadcrumbs`: last 4096 events in a memory-mapped file. `python tools/read_breadcrumbs.py d3d12.breadcrumbs`.
* `device-removed.marker`: written on a GPU reset; the crash watcher uses it.
* `wrapper-caught.marker`: written when the wrapper caught a crash in a driver call and kept the game running.

Game Fixer's own log is `%LOCALAPPDATA%\GameFixer\gamefixer.log`. "Save a report" zips all of this onto the Desktop.

## What is untested

Everything below compiles only as far as noted; none of it has run on the Dev Kit.

* **ARM64EC build**: the C++ has been syntax-checked with MinGW against current DirectX-Headers (x64), not compiled with MSVC for ARM64EC. The first CI run is the first real compile.
* **Crash guards**: catching a crash only helps if the driver's state is still usable afterwards. For a crash inside the Qualcomm driver this is not guaranteed; the guard stops the game from dying at that moment, and the logs show whether it kept working.
* **Export forwarding**: undocumented exports are forwarded to `\\?\GLOBALROOT\SystemRoot\System32\<dll>` (no `.dll`; the loader adds it), and the real DLL is loaded through the same path so it maps once. ARM64EC's linker needs an import library naming every forward target and splits the target at the first dot, so `gen_exports.py` also writes `forwards.def` and the path avoids `\\.\`. `check_dlls.py` and the `forwarded_exports_reach_system_dll` smoke test check the result. Ordinal-only exports are not forwarded.
* **Device-removed watch**: D3D12 uses Microsoft's fence-at-`UINT64_MAX` pattern; D3D11 uses `RegisterDeviceRemovedEvent`. Both keep a reference to the device, so it lives until the game exits. Fine for one-device games like PEAK; set `"watchDeviceRemoved": false` in a profile for games that recreate devices.
* **Crash detection**: Windows error exit codes, Unity `Crashes` folder and `Player.log`, the wrapper marker, and Display event 4101. Not yet confirmed which of these fire for the actual PEAK crash.
* **Steam `localconfig.vdf` editing**: unit-tested on a sample file, not on a live Steam install.
* **Installer**: Inno Setup ARM64 mode, restore point and RunOnce first launch are untested. SmartScreen will warn because nothing is code-signed yet.
* **Non-Unity games**: exe detection picks the biggest exe in the top folder, which is wrong for Unreal games (`Binaries\Win64`).

## Git note

This repository uses SHA-256 object IDs. `actions/checkout` can't fetch those yet, so the workflow checks out with plain `git` (first step of `build.yml`).

## Next steps

1. Push to GitHub and get the first green CI build.
2. Phase 0 on the Dev Kit: PEAK with `-force-d3d11 -gpuCulling false` and without, collect `Player.log`, event 4101s, and the wrapper logs.
3. Phase 1 exit test: PEAK and one known-good game run identically with the proxies present.
4. More phase-2 rules: smaller GPU submissions and staying under the memory budget.
