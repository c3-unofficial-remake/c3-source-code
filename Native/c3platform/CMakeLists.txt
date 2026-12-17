# SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
# Copyright (C) C3 contributors

# c3platform: the operating system calls the game makes beyond Unity's own
# (window, display scale, touchpad, process), behind one flat C ABI for
# P/Invoke. Every function exists on every platform; system libraries only.
# The same sources build a static library the launcher links, so it stays
# one file and needs none of the player's plugins.
cmake_minimum_required(VERSION 3.21)
# CXX too: the provenance names the toolchain by its C++ compiler.
project(c3platform C CXX)

include(../cmake/C3Native.cmake)

if(WIN32)
    set(sources src/windows.c src/stubs.c)
elseif(APPLE)
    enable_language(OBJC)
    string(APPEND CMAKE_OBJC_FLAGS "${C3_PATH_MAP_FLAGS}")
    set(sources src/macos.m src/posix.c src/stubs.c)
else()
    set(sources src/linux.c src/posix.c src/stubs.c)
endif()

c3_native_library(c3platform c3platform ${sources})
add_library(c3platform_static STATIC ${sources})
target_include_directories(c3platform_static PRIVATE include)
target_compile_definitions(c3platform_static PRIVATE C3PLATFORM_STATIC)
set_target_properties(c3platform_static PROPERTIES POSITION_INDEPENDENT_CODE ON)

foreach(target c3platform c3platform_static)
    if(WIN32)
        target_compile_definitions(${target} PRIVATE WIN32_LEAN_AND_MEAN _WIN32_WINNT=0x0A00 UNICODE)
    elseif(APPLE)
        target_compile_options(${target} PRIVATE -fobjc-arc)
    endif()
endforeach()

if(WIN32)
    target_link_libraries(c3platform PRIVATE user32 hid psapi ole32 uuid)
elseif(APPLE)
    target_link_libraries(c3platform PRIVATE "-framework AppKit" "-framework CoreGraphics")
else()
    target_link_libraries(c3platform PRIVATE ${CMAKE_DL_LIBS})
endif()

include(../cmake/Provenance.cmake)
