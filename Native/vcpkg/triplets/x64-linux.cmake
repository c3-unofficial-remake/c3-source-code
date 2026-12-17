set(VCPKG_TARGET_ARCHITECTURE x64)
set(VCPKG_CRT_LINKAGE dynamic)
set(VCPKG_LIBRARY_LINKAGE static)
set(VCPKG_CMAKE_SYSTEM_NAME Linux)

# OpenSSL compiles its install directory in as string defines, the default
# engine and provider search paths, which no prefix map reaches. Nothing loads
# either from disk and the port installs into neither, so make command-line
# variables (through MAKEFLAGS) point them at the neutral prefix.
if(PORT STREQUAL "openssl")
  set(ENV{MAKEFLAGS} "-- ENGINESDIR=/vcpkg-installed/lib/engines-3 MODULESDIR=/vcpkg-installed/lib/ossl-modules")
endif()

include("${CMAKE_CURRENT_LIST_DIR}/../../cmake/PathMap.cmake")
c3_path_map_triplet()
