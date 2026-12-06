# Volterra GPU wrapper: ARM64EC proxy DLLs (dxgi.dll, d3d11.dll, d3d12.dll).
#
# Build on Windows (ARM64 or x64 host) with Visual Studio 2022 17.4+ or 2026
# and the "MSVC ARM64 build tools" component:
#
#   python tools/gen_exports.py --out-dir build/generated
#   cmake -S . -B build -A ARM64EC
#   cmake --build build --config Release
#
# The GitHub Actions workflow in .github/workflows/build.yml does exactly this.
cmake_minimum_required(VERSION 3.24)
project(VolterraGpuWrapper VERSION 0.1.0 LANGUAGES CXX RC)

if(NOT MSVC)
  message(FATAL_ERROR "The proxy DLLs are built with MSVC for ARM64EC. See README.md.")
endif()

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
# Static CRT: the game folder must not need the VC++ redistributable.
set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")

set(GW_GENERATED_DIR "${CMAKE_BINARY_DIR}/generated" CACHE PATH
    "Output of tools/gen_exports.py (full export tables with forwarders)")

add_library(gw_common STATIC wrapper/common/gw.cpp wrapper/common/gw.h)
target_compile_definitions(gw_common PUBLIC UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX)
target_compile_options(gw_common PUBLIC /W4 /permissive- /EHsc /GS)

function(gw_proxy name)
  add_library(${name} SHARED wrapper/${name}/${name}_proxy.cpp wrapper/version.rc)
  target_link_libraries(${name} PRIVATE gw_common)
  target_compile_definitions(${name} PRIVATE GW_MODULE_FILE="${name}.dll")
  if(EXISTS "${GW_GENERATED_DIR}/${name}/exports.h")
    target_include_directories(${name} PRIVATE "${GW_GENERATED_DIR}/${name}")
    message(STATUS "${name}: using generated export table")
  else()
    target_include_directories(${name} PRIVATE "${CMAKE_SOURCE_DIR}/wrapper/fallback/${name}")
    message(WARNING "${name}: tools/gen_exports.py output not found, using the fallback "
                    "export table (implemented functions only). Do not ship this build.")
  endif()
  set_target_properties(${name} PROPERTIES OUTPUT_NAME ${name} PREFIX "")
endfunction()

gw_proxy(dxgi)
gw_proxy(d3d11)
gw_proxy(d3d12)
