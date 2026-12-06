# Project Volterra GPU Fixes

Crash-proofing for x64 games on the Windows Dev Kit 2023 (Snapdragon 8cx Gen 3, Adreno 690).

Two parts:

* **GPU wrapper**: proxy `dxgi.dll`, `d3d11.dll` and `d3d12.dll`, built as ARM64EC, that sit in a game's folder in front of Microsoft's runtime and Qualcomm's driver. Phase 1 (this code) only passes calls through, logs, keeps crash breadcrumbs and turns on D3D12 DRED. Later phases add the rules that block or rewrite crashing calls.
* **Game Fixer**: a one-window ARM64 app for a non-technical player. It finds Steam games, has one "Fix this game" switch per game, applies launch options and the wrapper, watches for crashes and steps up to a stronger fix by itself, and has one "Undo everything" button.

Design doc: [Crash-proofing GPU wrapper: design](https://claude.ai/artifact/H8dNzFdPATGBD87W2wqp9i).

> **Status: scaffold. Nothing here has run on the Dev Kit yet.** See [What is untested](#what-is-untested).

## Layout

| Path | What |
|---|---|
| `wrapper/common/` | Logging, breadcrumb ring buffer, `gpuwrap.json` reader, real-DLL loader |
| `wrapper/{dxgi,d3d11,d3d12}/` | The three proxies. Only the documented exports have code; everything else is forwarded |
| `wrapper/fallback/` | Export tables used when `tools/gen_exports.py` has not run (dev builds only) |
| `tools/gen_exports.py` | Reads the real System32 DLLs and generates full export tables (forwarders keep original ordinals) |
| `tools/check_dlls.py` | Post-build check: machine type and required exports |
| `tools/read_breadcrumbs.py` | Prints a `*.breadcrumbs` file after a crash |
| `app/GameFixer/` | The Game Fixer app (.NET 10 WinForms, self-contained win-arm64) |
| `profiles/` | Per-game fix ladders. `peak.json` for PEAK; defaults for other Unity and non-Unity games |
| `installer/GameFixer.iss` | Inno Setup script: one installer, one admin prompt |
| `tests/GameFixer.Tests/` | Unit tests for the Steam file handling (run anywhere) |
| `.github/workflows/build.yml` | Builds everything on a `windows-11-arm` runner |

## Building

### On GitHub (recommended)

Push to GitHub. The workflow builds the DLLs, runs the tests, publishes the app and builds `GameFixer-Setup-<version>.exe`, which shows up as a workflow artifact. Push a tag like `v0.1.0` to also attach it to a release.

The `windows-11-arm` runner is free for public repositories; private repositories pay per minute.

### On the Mac

The Mac can't build ARM64EC. What does work there:

```sh
dotnet build app/GameFixer -c Release    # compile check only; it runs on Windows
dotnet test tests/GameFixer.Tests        # Steam file handling tests
```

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
3. They play from Steam as usual. If a game crashes, a notification says Game Fixer applied a stronger fix (Steam may close and reopen by itself).
4. If a game still crashes at the top step, Game Fixer says it isn't supported yet. "Save a report" puts a zip on the Desktop to send to you.
5. "Undo everything" (or uninstalling) reverses every change.

## What Game Fixer changes, and how it undoes it

Every change is written to a journal before Game Fixer moves on, so undo works even after a crash halfway through.

| Change | Where | Undo |
|---|---|---|
| Wrapper DLLs + `gpuwrap.json` | Next to the game's exe | Deleted, only if they are still ours (checked by version info / marker) |
| Steam launch options | `Steam\userdata\*\config\localconfig.vdf` (Steam closed and reopened around the edit) | Previous value restored, unless the user changed it since |
| GPU timeout keys `TdrDelay=8`, `TdrDdiDelay=15` | `HKLM\System\CurrentControlSet\Control\GraphicsDrivers` (installer, after a restore point) | Original values restored by uninstall or "Undo everything" |
| Crash watcher at login | `HKCU\...\Run\GameFixerWatcher` | Removed |

Journals: `%LOCALAPPDATA%\GameFixer\changes.json` (per user) and `%ProgramData%\GameFixer\system-changes.json` (registry).

Safety rules in the code: never overwrite another mod's `dxgi/d3d11/d3d12.dll` (ReShade etc.); skip the wrapper for games with anti-cheat, and for non-x64 games; refuse to rewrite a `localconfig.vdf` it can't round-trip byte-for-byte.

## Fix ladder

Each profile in `profiles/` lists levels. After a crash the watcher moves the game up one level (at most one per crash).

| Level | PEAK |
|---|---|
| 1 | `-force-d3d11 -gpuCulling false`, wrapper in logging-only mode |
| 2 | + feature masking, present fixes, 60 FPS cap |
| 3 | + upload splitting, 70% memory budget |
| 4 | + D3D11 through D3D11On12 |

Level 1 installs the wrapper even though the design doc's ladder starts with launch options only. In phase 1 the wrapper only observes, and having its log from the first crash is what tells us which rule to write. **Levels 2-4 write rule flags into `gpuwrap.json` that the phase-1 wrapper ignores.** Until phase 2 lands, those levels change nothing but the log label.

## Where the logs go

`%LOCALAPPDATA%\GameFixer\logs\<game exe>\`:

* `d3d12.log`, `d3d11.log`, `dxgi.log` (plus `.previous.log` from the last run): adapter and driver version, device creation, Agility SDK use, and on a GPU reset the removal reason plus DRED output (which command list op was running, page-fault address and nearby allocations).
* `*.breadcrumbs`: last 4096 events in a memory-mapped file. `python tools/read_breadcrumbs.py d3d12.breadcrumbs`.
* `device-removed.marker`: written on a GPU reset; the crash watcher uses it.

## What is untested

Everything below compiles only as far as noted; none of it has run on the Dev Kit.

* **ARM64EC build**: the C++ has been syntax-checked with MinGW against current DirectX-Headers (x64), not compiled with MSVC for ARM64EC. The first CI run is the first real compile.
* **Export forwarding**: undocumented exports are forwarded through `\\.\GLOBALROOT\SystemRoot\System32\<dll>.dll`, and the real DLL is loaded through the same path so it maps once. This is a known proxy-DLL technique but has not been tried inside an emulated x64 process on Windows on ARM. `gen_exports.py` reads the native export table of the ARM64X system DLLs and assumes the x64/EC view has the same names.
* **Device-removed watch**: D3D12 uses Microsoft's fence-at-`UINT64_MAX` pattern; D3D11 uses `RegisterDeviceRemovedEvent`. Both keep a reference to the device, so it lives until the game exits. Fine for one-device games like PEAK; set `"watchDeviceRemoved": false` in a profile for games that recreate devices.
* **Crash detection**: Windows error exit codes, Unity `Crashes` folder and `Player.log`, the wrapper marker, and Display event 4101. Not yet confirmed which of these fire for the actual PEAK crash.
* **Steam `localconfig.vdf` editing**: unit-tested on a sample file, not on a live Steam install.
* **Installer**: Inno Setup ARM64 mode, restore point and RunOnce first launch are untested. SmartScreen will warn because nothing is code-signed yet.
* **Non-Unity games**: exe detection picks the biggest exe in the top folder, which is wrong for Unreal games (`Binaries\Win64`).

## Next steps

1. Push to GitHub and get the first green CI build.
2. Phase 0 on the Dev Kit: PEAK with `-force-d3d11 -gpuCulling false` and without, collect `Player.log`, event 4101s, and the wrapper logs.
3. Phase 1 exit test: PEAK and one known-good game run identically with the proxies present.
4. Phase 2: COM wrappers and the first rules, driven by what phase 0 shows.
