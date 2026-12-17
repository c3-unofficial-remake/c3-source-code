# SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
# Copyright (C) C3 contributors

# Hash working-tree inputs, including uncommitted changes, rather than claiming
# that the current Git commit alone identifies the library's source: the
# project's own files and the shared ones under Native/.
get_filename_component(NATIVE_ROOT "${CMAKE_CURRENT_SOURCE_DIR}/.." ABSOLUTE)
get_filename_component(PROJECT_DIR "${CMAKE_CURRENT_SOURCE_DIR}" NAME)
file(GLOB_RECURSE BUILD_INPUTS CONFIGURE_DEPENDS
    RELATIVE "${NATIVE_ROOT}"
    "${CMAKE_CURRENT_SOURCE_DIR}/src/*" "${CMAKE_CURRENT_SOURCE_DIR}/include/*"
    "${NATIVE_ROOT}/cmake/*" "${NATIVE_ROOT}/vcpkg/*")
foreach(INPUT CMakeLists.txt CMakePresets.json vcpkg.json vcpkg-configuration.json)
    list(APPEND BUILD_INPUTS "${PROJECT_DIR}/${INPUT}")
endforeach()
list(APPEND BUILD_INPUTS build.py deps.json)
list(SORT BUILD_INPUTS)
set(INPUT_HASHES "")
foreach(INPUT IN LISTS BUILD_INPUTS)
    file(SHA256 "${NATIVE_ROOT}/${INPUT}" INPUT_HASH)
    string(APPEND INPUT_HASHES "${INPUT_HASH}  ${INPUT}\n")
endforeach()
string(SHA256 SOURCE_HASH "${INPUT_HASHES}")
set(SDK_VERSION "")
if(APPLE)
    execute_process(COMMAND xcrun --sdk macosx --show-sdk-version
        OUTPUT_VARIABLE SDK_VERSION OUTPUT_STRIP_TRAILING_WHITESPACE
        COMMAND_ERROR_IS_FATAL ANY)
elseif(WIN32)
    set(SDK_VERSION "${CMAKE_VS_WINDOWS_TARGET_PLATFORM_VERSION}")
endif()
if(MSVC)
    execute_process(COMMAND "${CMAKE_MAKE_PROGRAM}" -version -nologo
        OUTPUT_VARIABLE BUILD_TOOL_VERSION OUTPUT_STRIP_TRAILING_WHITESPACE
        COMMAND_ERROR_IS_FATAL ANY)
else()
    execute_process(COMMAND "${CMAKE_MAKE_PROGRAM}" --version
        OUTPUT_VARIABLE BUILD_TOOL_VERSION OUTPUT_STRIP_TRAILING_WHITESPACE
        COMMAND_ERROR_IS_FATAL ANY)
endif()
file(READ "${CMAKE_CURRENT_SOURCE_DIR}/vcpkg-configuration.json" VCPKG_CONFIG)
string(JSON VCPKG_BASELINE GET "${VCPKG_CONFIG}" default-registry baseline)
file(WRITE "${CMAKE_CURRENT_BINARY_DIR}/build-info.txt"
    "source_sha256=${SOURCE_HASH}\n"
    "vcpkg_baseline=${VCPKG_BASELINE}\n"
    "target_triplet=${VCPKG_TARGET_TRIPLET}\n"
    "configuration=Release\n"
    "compiler=${CMAKE_CXX_COMPILER}\n"
    "compiler_id=${CMAKE_CXX_COMPILER_ID}\n"
    "compiler_version=${CMAKE_CXX_COMPILER_VERSION}\n"
    "msvc_toolset=${MSVC_TOOLSET_VERSION}\n"
    "sdk_version=${SDK_VERSION}\n"
    "sysroot=${CMAKE_OSX_SYSROOT}\n"
    "macos_deployment_target=${CMAKE_OSX_DEPLOYMENT_TARGET}\n"
    "architectures=${CMAKE_OSX_ARCHITECTURES}\n"
    "cmake_version=${CMAKE_VERSION}\n"
    "generator=${CMAKE_GENERATOR}\n"
    "generator_instance=${CMAKE_GENERATOR_INSTANCE}\n"
    "build_tool=${CMAKE_MAKE_PROGRAM}\n"
    "build_tool_version=${BUILD_TOOL_VERSION}\n"
    "\nSource inputs:\n${INPUT_HASHES}")
