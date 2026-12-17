# SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
# Copyright (C) C3 contributors

cmake_minimum_required(VERSION 3.21)
if(NOT EXISTS "${LIBRARY}" OR NOT EXISTS "${BUILD_INFO}")
    message(FATAL_ERROR "Expected a built library and configured build-info.txt")
endif()
file(SHA256 "${LIBRARY}" LIBRARY_HASH)
file(READ "${BUILD_INFO}" INFO)
get_filename_component(LIBRARY_NAME "${LIBRARY}" NAME)
file(WRITE "${LIBRARY}.build-info.txt"
    "binary=${LIBRARY_NAME}\nbinary_sha256=${LIBRARY_HASH}\n${INFO}")
