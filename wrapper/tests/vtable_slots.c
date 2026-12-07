/* Compile-time check that the vtable slot numbers used by the phase-2 rules
 * (wrapper/common/present_hooks.cpp, wrapper/d3d12/device_hooks.cpp) match
 * the Windows SDK. C code sees the SDK's vtable structs, C++ code does not.
 * A wrong slot would call the wrong method, so this fails the build instead. */
#define COBJMACROS
#include <stddef.h>
#include <windows.h>
#include <d3d12.h>
#include <dxgi1_6.h>

#define SLOT(vtbl, method) (offsetof(vtbl, method) / sizeof(void*))
#define CHECK_SLOT(vtbl, method, n) typedef char check_##vtbl##_##method[(SLOT(vtbl, method) == (n)) ? 1 : -1]

/* present_hooks.cpp */
CHECK_SLOT(IDXGIFactoryVtbl, CreateSwapChain, 10);
CHECK_SLOT(IDXGIFactory2Vtbl, CreateSwapChainForHwnd, 15);
CHECK_SLOT(IDXGIFactory2Vtbl, CreateSwapChainForCoreWindow, 16);
CHECK_SLOT(IDXGIFactory2Vtbl, CreateSwapChainForComposition, 24);
CHECK_SLOT(IDXGISwapChainVtbl, Present, 8);
CHECK_SLOT(IDXGISwapChainVtbl, ResizeBuffers, 13);
CHECK_SLOT(IDXGISwapChain1Vtbl, Present1, 22);
CHECK_SLOT(IDXGISwapChain3Vtbl, ResizeBuffers1, 39);

/* memory_budget_win.cpp */
CHECK_SLOT(IDXGIAdapter3Vtbl, QueryVideoMemoryInfo, 14);

/* device_hooks.cpp */
CHECK_SLOT(ID3D12CommandQueueVtbl, ExecuteCommandLists, 10);
CHECK_SLOT(ID3D12DeviceVtbl, CreateCommandQueue, 8);
CHECK_SLOT(ID3D12DeviceVtbl, CreateCommandAllocator, 9);
CHECK_SLOT(ID3D12DeviceVtbl, CreateGraphicsPipelineState, 10);
CHECK_SLOT(ID3D12DeviceVtbl, CreateComputePipelineState, 11);
CHECK_SLOT(ID3D12DeviceVtbl, CreateCommandList, 12);
CHECK_SLOT(ID3D12DeviceVtbl, CheckFeatureSupport, 13);
CHECK_SLOT(ID3D12Device2Vtbl, CreatePipelineState, 47);
CHECK_SLOT(ID3D12Device4Vtbl, CreateCommandList1, 51);
CHECK_SLOT(ID3D12Device9Vtbl, CreateCommandQueue1, 75);

/* Keeps the file from being an empty translation unit. */
int gw_vtable_slots_checked(void) { return 1; }
