# SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
# Copyright (C) C3 contributors

# c3luau: the Luau VM and compiler behind a small C ABI for P/Invoke, with
# the bounds a host cannot set from outside the VM. Luau comes from vcpkg
# (vcpkg.json), linked statically into one shared library.
cmake_minimum_required(VERSION 3.21)
project(c3luau CXX)

include(../cmake/C3Native.cmake)

find_package(unofficial-luau CONFIG REQUIRED)
c3_native_library(c3luau c3luau src/luau.cpp)
target_link_libraries(c3luau PRIVATE unofficial::luau::Luau.VM unofficial::luau::Luau.Compiler)

include(../cmake/Provenance.cmake)
