// Fallback export table for d3d11.dll: only the functions we implement.
// Used when tools/gen_exports.py has not been run (see CMakeLists.txt).
// Internal/undocumented exports are missing, which can break games or
// system DLLs that import them. Release builds always use the generated table.
#pragma once

#pragma comment(linker, "/export:D3D11CreateDevice=Proxy_D3D11CreateDevice")
#pragma comment(linker, "/export:D3D11CreateDeviceAndSwapChain=Proxy_D3D11CreateDeviceAndSwapChain")
#pragma comment(linker, "/export:D3D11On12CreateDevice=Proxy_D3D11On12CreateDevice")
