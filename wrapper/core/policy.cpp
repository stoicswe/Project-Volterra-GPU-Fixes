#include "policy.h"

#include <cstring>

namespace gw {
namespace {

const ExportPolicy kPolicies[] = {
    // dxgi.dll
    {"CreateDXGIFactory", true, kDXGI_ERROR_UNSUPPORTED, "needed to find the GPU"},
    {"CreateDXGIFactory1", true, kDXGI_ERROR_UNSUPPORTED, "needed to find the GPU"},
    {"CreateDXGIFactory2", true, kDXGI_ERROR_UNSUPPORTED, "needed to find the GPU"},
    {"DXGIGetDebugInterface1", false, kE_NOINTERFACE, "debug-only; games handle E_NOINTERFACE"},
    {"DXGIDeclareAdapterRemovalSupport", false, kS_OK, "hint only; ignoring it changes nothing visible"},
    {"DXGIDisableVBlankVirtualization", false, kS_OK, "hint only; ignoring it changes nothing visible"},
    // d3d11.dll
    {"D3D11CreateDevice", true, kDXGI_ERROR_UNSUPPORTED, "needed to draw with DirectX 11"},
    {"D3D11CreateDeviceAndSwapChain", true, kDXGI_ERROR_UNSUPPORTED, "needed to draw with DirectX 11"},
    {"D3D11On12CreateDevice", true, kDXGI_ERROR_UNSUPPORTED, "needed for DirectX 11 on 12"},
    // d3d12.dll
    {"D3D12CreateDevice", true, kDXGI_ERROR_UNSUPPORTED, "needed to draw with DirectX 12"},
    {"D3D12GetDebugInterface", false, kE_NOINTERFACE, "debug-only; games handle E_NOINTERFACE"},
    {"D3D12SerializeRootSignature", true, kE_FAIL, "needed to build shaders' resource layout"},
    {"D3D12SerializeVersionedRootSignature", true, kE_FAIL, "needed to build shaders' resource layout"},
    {"D3D12CreateRootSignatureDeserializer", false, kE_NOINTERFACE, "tools/debug use; rarely needed by games"},
    {"D3D12CreateVersionedRootSignatureDeserializer", false, kE_NOINTERFACE, "tools/debug use; rarely needed by games"},
    {"D3D12EnableExperimentalFeatures", false, kE_NOINTERFACE, "opt-in features; games fall back without them"},
    {"D3D12GetInterface", false, kE_NOINTERFACE, "optional SDK configuration; games fall back to the OS runtime"},
};

}  // namespace

const ExportPolicy* FindPolicy(const char* name) {
    if (!name) return nullptr;
    for (const auto& p : kPolicies)
        if (std::strcmp(p.name, name) == 0) return &p;
    return nullptr;
}

const ExportPolicy* AllPolicies(int* count) {
    *count = static_cast<int>(sizeof(kPolicies) / sizeof(kPolicies[0]));
    return kPolicies;
}

const char* HrName(uint32_t hr) {
    switch (hr) {
        case 0x00000000: return "S_OK";
        case 0x00000001: return "S_FALSE";
        case 0x80004002: return "E_NOINTERFACE";
        case 0x80004005: return "E_FAIL";
        case 0x80070057: return "E_INVALIDARG";
        case 0x8007000E: return "E_OUTOFMEMORY";
        case 0x887A0001: return "DXGI_ERROR_INVALID_CALL";
        case 0x887A0002: return "DXGI_ERROR_NOT_FOUND";
        case 0x887A0004: return "DXGI_ERROR_UNSUPPORTED";
        case 0x887A0005: return "DXGI_ERROR_DEVICE_REMOVED";
        case 0x887A0006: return "DXGI_ERROR_DEVICE_HUNG";
        case 0x887A0007: return "DXGI_ERROR_DEVICE_RESET";
        case 0x887A0020: return "DXGI_ERROR_DRIVER_INTERNAL_ERROR";
        case 0x887A002B: return "DXGI_ERROR_ACCESS_DENIED";
        case 0x887A002D: return "DXGI_ERROR_SDK_COMPONENT_MISSING";
        default: return "";
    }
}

const char* HrMeaning(uint32_t hr) {
    switch (hr) {
        case 0x887A0005: return "the GPU was removed or the driver restarted";
        case 0x887A0006: return "the GPU took too long on a job and Windows reset it (TDR)";
        case 0x887A0007: return "the GPU hit a fault and was reset";
        case 0x887A0020: return "the graphics driver hit an internal error";
        case 0x8007000E: return "out of memory";
        case 0x887A0004: return "this GPU/driver doesn't support what was asked";
        case 0x887A002D: return "a required DirectX component (debug layer or Agility SDK) is not installed";
        default: return "";
    }
}

}  // namespace gw
