// Phase-2 rules that act on presenting frames (see core/pacing.h for why):
//   frameCap         space frames at least 1/cap s apart
//   maxFrameLatency  limit frames queued on the GPU (D3D11 device setting, or a
//                    frame-latency wait object on flip-model swap chains)
//   presentFixes     a crash inside Present drops that frame instead of the game
//
// Swap chains are reached by patching the factory and swap chain vtables of
// the real dxgi.dll (shared by every object of that class), so this works for
// D3D11 and D3D12 games alike. Nothing is patched unless a rule is on.
// [untested on the Dev Kit; covered by smoke tests on WARP in CI]
#pragma once

#include <windows.h>
#include <unknwn.h>

namespace gw {

// True when gpuwrap.json turns on any present rule.
bool PresentRulesActive();

// Hooks swap-chain creation on a DXGI factory (any IDXGIFactory*).
void HookFactory(IUnknown* factory);

// For swap chains we didn't create through a hooked factory
// (D3D11CreateDeviceAndSwapChain): pacing and Present guarding only.
void HookSwapChain(IUnknown* swapChain);

// D3D11: IDXGIDevice1::SetMaximumFrameLatency, and hooks the device's own
// factory (games often get it through GetAdapter/GetParent, not CreateDXGIFactory).
void ApplyToD3D11Device(IUnknown* device);

}  // namespace gw
