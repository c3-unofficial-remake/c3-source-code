# SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
# Copyright (C) C3 contributors

# Compiler flags that rewrite build-machine paths in __FILE__ strings and
# debug info to neutral prefixes, so shipped libraries never name a user's
# home or checkout. The overlay triplets apply them to every vcpkg port,
# C3Native.cmake to the libraries themselves; build.py then scans the result.
# Paths must not contain spaces: the flags travel as one string.
set(C3_PATH_MAP_FILE "${CMAKE_CURRENT_LIST_FILE}")

# usage: c3_path_map_flags(<out-var> <path> <neutral> [<path> <neutral>...])
function(c3_path_map_flags out)
    set(flags "")
    if(CMAKE_HOST_WIN32)
        # MSVC ignores /pathmap without it.
        set(flags " /experimental:deterministic")
    endif()
    set(pairs ${ARGN})
    while(pairs)
        list(POP_FRONT pairs path neutral)
        file(TO_CMAKE_PATH "${path}" path)
        if(CMAKE_HOST_WIN32)
            # /pathmap matches either separator; /d1trimfile only strips
            # __FILE__ spelled with backslashes.
            file(TO_NATIVE_PATH "${path}" native)
            string(APPEND flags " /pathmap:${native}=${neutral} /d1trimfile:${native}\\")
        else()
            string(APPEND flags " -ffile-prefix-map=${path}=${neutral}")
        endif()
    endwhile()
    set(${out} "${flags}" PARENT_SCOPE)
endfunction()

# The roots every library and port compiles from: the repository (sources,
# the vcpkg checkout under Native/build, each project's vcpkg_installed) and,
# inside a port build, vcpkg's buildtrees, packages and installed trees, which
# Windows keeps under %LOCALAPPDATA% (the presets).
function(c3_path_map_roots out)
    get_filename_component(repository "${C3_PATH_MAP_FILE}/../../.." ABSOLUTE)
    set(roots "${repository}" /c3)
    if(DEFINED CURRENT_BUILDTREES_DIR)
        get_filename_component(buildtrees "${CURRENT_BUILDTREES_DIR}" DIRECTORY)
        list(APPEND roots "${buildtrees}" /vcpkg-buildtrees)
    endif()
    if(DEFINED CURRENT_PACKAGES_DIR)
        get_filename_component(packages "${CURRENT_PACKAGES_DIR}" DIRECTORY)
        list(APPEND roots "${packages}" /vcpkg-packages)
    endif()
    if(DEFINED _VCPKG_INSTALLED_DIR)
        list(APPEND roots "${_VCPKG_INSTALLED_DIR}" /vcpkg-installed)
    endif()
    if(DEFINED VCPKG_ROOT_DIR)
        list(APPEND roots "${VCPKG_ROOT_DIR}" /vcpkg)
    endif()
    c3_path_map_flags(flags ${roots})
    set(${out} "${flags}" PARENT_SCOPE)
endfunction()

# Called from a triplet: appends the flags to every port's compiles and hashes
# this file into the ports' ABI, so changing it rebuilds them.
macro(c3_path_map_triplet)
    c3_path_map_roots(_c3_path_map)
    string(APPEND VCPKG_C_FLAGS "${_c3_path_map}")
    string(APPEND VCPKG_CXX_FLAGS "${_c3_path_map}")
    list(APPEND VCPKG_HASH_ADDITIONAL_FILES "${C3_PATH_MAP_FILE}")
endmacro()
