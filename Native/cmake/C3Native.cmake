# SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
# Copyright (C) C3 contributors

# Shared by the native libraries: C++17, hidden visibility, and one shared
# library that exports only its own C ABI, so its static dependencies never
# meet another library's in one process.
set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_VISIBILITY_PRESET hidden)
set(CMAKE_VISIBILITY_INLINES_HIDDEN ON)

include(${CMAKE_CURRENT_LIST_DIR}/PathMap.cmake)
c3_path_map_roots(C3_PATH_MAP_FLAGS)
string(APPEND CMAKE_C_FLAGS "${C3_PATH_MAP_FLAGS}")
string(APPEND CMAKE_CXX_FLAGS "${C3_PATH_MAP_FLAGS}")

# prefixes: the exported C names' prefixes, a list ("c3net;c3proc").
function(c3_native_library name prefixes)
    add_library(${name} SHARED ${ARGN})
    target_include_directories(${name} PRIVATE include)
    if(MSVC)
        # A PDB, if any, is named without its build directory.
        target_link_options(${name} PRIVATE "/PDBALTPATH:%_PDB%")
    elseif(APPLE)
        set_target_properties(${name} PROPERTIES
            INSTALL_NAME_DIR "@rpath"
            BUILD_WITH_INSTALL_NAME_DIR ON)
        foreach(prefix IN LISTS prefixes)
            target_link_options(${name} PRIVATE "LINKER:-exported_symbol,_${prefix}_*")
        endforeach()
    elseif(UNIX)
        # Players run on distributions other than the build host: carry the
        # C++ runtime, and keep every static library's symbols private.
        set(exports "${CMAKE_CURRENT_BINARY_DIR}/${name}.map")
        set(globals "")
        foreach(prefix IN LISTS prefixes)
            string(APPEND globals "${prefix}_*; ")
        endforeach()
        file(WRITE "${exports}" "{ global: ${globals} local: *; };\n")
        target_link_options(${name} PRIVATE
            -static-libstdc++ -static-libgcc -Wl,--exclude-libs,ALL
            "-Wl,--version-script=${exports}")
        set_target_properties(${name} PROPERTIES LINK_DEPENDS "${exports}")
    endif()
endfunction()
