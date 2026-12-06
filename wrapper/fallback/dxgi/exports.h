// Fallback export table for dxgi.dll: only the functions we implement.
// Used when tools/gen_exports.py has not been run (see CMakeLists.txt).
// Internal/undocumented exports are missing, which can break games or
// system DLLs that import them. Release builds always use the generated table.
#pragma once

#pragma comment(linker, "/export:CreateDXGIFactory=Proxy_CreateDXGIFactory")
#pragma comment(linker, "/export:CreateDXGIFactory1=Proxy_CreateDXGIFactory1")
#pragma comment(linker, "/export:CreateDXGIFactory2=Proxy_CreateDXGIFactory2")
#pragma comment(linker, "/export:DXGIGetDebugInterface1=Proxy_DXGIGetDebugInterface1")
#pragma comment(linker, "/export:DXGIDeclareAdapterRemovalSupport=Proxy_DXGIDeclareAdapterRemovalSupport")
#pragma comment(linker, "/export:DXGIDisableVBlankVirtualization=Proxy_DXGIDisableVBlankVirtualization")
