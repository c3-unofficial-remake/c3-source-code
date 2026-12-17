# SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
# Copyright (C) C3 contributors

# c3net: GameNetworkingSockets behind a small C ABI for P/Invoke, and child processes over OS pipes (c3proc.h). Every
# player, server and editor loads it. Dependencies come from vcpkg
# (vcpkg.json), linked statically into one shared library.
cmake_minimum_required(VERSION 3.21)
project(c3net CXX)

include(../cmake/C3Native.cmake)

find_package(GameNetworkingSockets CONFIG REQUIRED)
if(WIN32)
    set(process_source src/process_win32.cpp)
else()
    set(process_source src/process_posix.cpp)
endif()

c3_native_library(c3net "c3net;c3proc" src/c3net.cpp src/signaling.cpp ${process_source})
target_link_libraries(c3net PRIVATE GameNetworkingSockets::static)

include(../cmake/Provenance.cmake)
