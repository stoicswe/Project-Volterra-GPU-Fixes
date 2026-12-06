// Fallback export table for d3d12.dll: only the functions we implement.
// Used when tools/gen_exports.py has not been run (see CMakeLists.txt).
// Internal/undocumented exports are missing, which can break games or
// system DLLs that import them. Release builds always use the generated table.
#pragma once

#pragma comment(linker, "/export:D3D12CreateDevice=Proxy_D3D12CreateDevice")
#pragma comment(linker, "/export:D3D12GetDebugInterface=Proxy_D3D12GetDebugInterface")
#pragma comment(linker, "/export:D3D12SerializeRootSignature=Proxy_D3D12SerializeRootSignature")
#pragma comment(linker, "/export:D3D12SerializeVersionedRootSignature=Proxy_D3D12SerializeVersionedRootSignature")
#pragma comment(linker, "/export:D3D12CreateRootSignatureDeserializer=Proxy_D3D12CreateRootSignatureDeserializer")
#pragma comment(linker, "/export:D3D12CreateVersionedRootSignatureDeserializer=Proxy_D3D12CreateVersionedRootSignatureDeserializer")
#pragma comment(linker, "/export:D3D12EnableExperimentalFeatures=Proxy_D3D12EnableExperimentalFeatures")
#pragma comment(linker, "/export:D3D12GetInterface=Proxy_D3D12GetInterface")
