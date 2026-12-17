set(VCPKG_TARGET_ARCHITECTURE arm64)
set(VCPKG_CRT_LINKAGE dynamic)
set(VCPKG_LIBRARY_LINKAGE static)
set(VCPKG_CMAKE_SYSTEM_NAME Darwin)
set(VCPKG_OSX_ARCHITECTURES "arm64;x86_64")
set(VCPKG_OSX_DEPLOYMENT_TARGET 12.0)

# The macOS 27 SDK declares pipe2, which c-ares then calls unguarded; it does
# not exist on the deployment target.
if(PORT STREQUAL "c-ares")
  list(APPEND VCPKG_CMAKE_CONFIGURE_OPTIONS -DHAVE_PIPE2=OFF)
endif()

# OpenSSL compiles its install directory in as string defines, the default
# engine and provider search paths, which no prefix map reaches. Nothing loads
# either from disk and the port installs into neither, so make command-line
# variables (through MAKEFLAGS) point them at the neutral prefix.
if(PORT STREQUAL "openssl")
  set(ENV{MAKEFLAGS} "-- ENGINESDIR=/vcpkg-installed/lib/engines-3 MODULESDIR=/vcpkg-installed/lib/ossl-modules")
endif()

include("${CMAKE_CURRENT_LIST_DIR}/../../cmake/PathMap.cmake")
c3_path_map_triplet()
