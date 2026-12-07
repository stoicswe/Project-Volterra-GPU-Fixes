# Volterra GPU wrapper: ARM64EC proxy DLLs (dxgi.dll, d3d11.dll, d3d12.dll)
# plus their tests.
#
# Windows (Visual Studio 2022 17.4+ or 2026 with "MSVC ARM64 build tools"):
#   python tools/gen_exports.py --out-dir build/generated
#   cmake -S . -B build -A ARM64EC -DGW_GENERATED_DIR=<abs path>/build/generated
#   cmake --build build --config Release
#   ctest --test-dir build -C Release --output-on-failure
#
# macOS/Linux: only the portable core and its unit tests are built.
#   cmake -S . -B build-tests && cmake --build build-tests && ctest --test-dir build-tests
cmake_minimum_required(VERSION 3.24)
project(VolterraGpuWrapper VERSION 0.1.0 LANGUAGES C CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
enable_testing()

# Portable logic shared by the proxies and unit-tested everywhere.
add_library(gw_core STATIC
  wrapper/core/config.cpp wrapper/core/policy.cpp
  wrapper/core/dred_format.cpp wrapper/core/crumbs.cpp wrapper/core/pacing.cpp
  wrapper/core/reset_guard.cpp wrapper/core/memory_budget.cpp)
target_include_directories(gw_core PUBLIC wrapper)

find_package(Threads REQUIRED)
add_executable(wrapper_core_tests wrapper/tests/core_tests.cpp)
target_link_libraries(wrapper_core_tests PRIVATE gw_core Threads::Threads)
add_test(NAME wrapper_core_tests COMMAND wrapper_core_tests)

if(NOT MSVC)
  message(STATUS "Not MSVC: building the portable core and its tests only.")
  return()
endif()

# End-to-end tests of built proxies, in real processes on WARP:
#   wrapper_smoke_tests: loads the proxies in child processes, one per scenario.
#   import_host: an exe that imports the proxies at load time, like a game.
function(gw_test_programs proxy_dir)
  add_executable(wrapper_smoke_tests wrapper/tests/smoke_tests.cpp wrapper/tests/vtable_slots.c)
  add_executable(import_host wrapper/tests/import_host.cpp)
  foreach(t wrapper_smoke_tests import_host)
    target_compile_definitions(${t} PRIVATE UNICODE _UNICODE NOMINMAX)
    set_property(TARGET ${t} PROPERTY MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
    add_test(NAME ${t} COMMAND ${t} "${proxy_dir}")
  endforeach()
endfunction()

# Games on the Dev Kit are x64 programs running under emulation, while the
# proxies are ARM64EC. CI builds the test programs a second time as x64
# (cmake -A x64 -DGW_HOST_TESTS_ONLY=ON -DGW_PROXY_DIR=<ARM64EC build>/Release)
# and runs them against the ARM64EC proxies, which is what a game does.
option(GW_HOST_TESTS_ONLY "Build only the test programs and run them against GW_PROXY_DIR" OFF)
set(GW_PROXY_DIR "" CACHE PATH "Folder with proxies built elsewhere (GW_HOST_TESTS_ONLY)")
if(GW_HOST_TESTS_ONLY)
  if(NOT GW_PROXY_DIR)
    message(FATAL_ERROR "GW_HOST_TESTS_ONLY needs GW_PROXY_DIR")
  endif()
  set_property(TARGET gw_core wrapper_core_tests PROPERTY MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
  gw_test_programs("${GW_PROXY_DIR}")
  return()
endif()

enable_language(RC)
# Static CRT: the game folder must not need the VC++ redistributable.
set_property(TARGET gw_core wrapper_core_tests PROPERTY MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
target_compile_options(gw_core PRIVATE /W4 /permissive- /EHsc)
target_compile_definitions(gw_core PRIVATE _CRT_SECURE_NO_WARNINGS)  # strncpy into fixed, zero-filled fields is intended

set(GW_GENERATED_DIR "${CMAKE_BINARY_DIR}/generated" CACHE PATH
    "Output of tools/gen_exports.py (full export tables with forwarders)")

add_library(gw_common STATIC wrapper/common/gw.cpp wrapper/common/gw.h
  wrapper/common/present_hooks.cpp wrapper/common/present_hooks.h
  wrapper/common/vtable_patch.cpp wrapper/common/vtable_patch.h
  wrapper/common/reset_guard_win.cpp wrapper/common/reset_guard_win.h
  wrapper/common/memory_budget_win.cpp wrapper/common/memory_budget_win.h)
target_link_libraries(gw_common PUBLIC gw_core)
target_compile_definitions(gw_common PUBLIC UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX)
target_compile_options(gw_common PUBLIC /W4 /permissive- /EHsc /GS)
set_property(TARGET gw_common PROPERTY MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")

function(gw_proxy name)
  add_library(${name} SHARED wrapper/${name}/${name}_proxy.cpp wrapper/version.rc)
  target_link_libraries(${name} PRIVATE gw_common)
  target_compile_definitions(${name} PRIVATE GW_MODULE_FILE="${name}.dll")
  set_property(TARGET ${name} PROPERTY MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
  if(EXISTS "${GW_GENERATED_DIR}/${name}/exports.h")
    target_include_directories(${name} PRIVATE "${GW_GENERATED_DIR}/${name}")
    # ARM64EC link.exe resolves each export forwarder's target against an
    # import library (see tools/gen_exports.py), so build one from the
    # generated forwards.def. It is only used to satisfy the linker;
    # tools/check_dlls.py fails the build if it ever becomes a real import.
    set(fwd_def "${GW_GENERATED_DIR}/${name}/forwards.def")
    if(EXISTS "${fwd_def}")
      set(fwd_lib "${CMAKE_BINARY_DIR}/fwd/${name}_forward_targets.lib")
      add_custom_command(OUTPUT "${fwd_lib}"
        COMMAND "${CMAKE_COMMAND}" -E make_directory "${CMAKE_BINARY_DIR}/fwd"
        COMMAND "${CMAKE_AR}" /nologo /machine:arm64ec "/def:${fwd_def}" "/out:${fwd_lib}"
        DEPENDS "${fwd_def}"
        COMMENT "Import library for ${name} forwarders")
      add_custom_target(${name}_forward_targets DEPENDS "${fwd_lib}")
      add_dependencies(${name} ${name}_forward_targets)
      target_link_libraries(${name} PRIVATE "${fwd_lib}")
    endif()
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
target_sources(d3d12 PRIVATE wrapper/d3d12/device_hooks.cpp wrapper/d3d12/device_hooks.h)

gw_test_programs("$<TARGET_FILE_DIR:d3d12>")
add_dependencies(wrapper_smoke_tests dxgi d3d11 d3d12)
add_dependencies(import_host dxgi d3d11 d3d12)
