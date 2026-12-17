set(VCPKG_TARGET_ARCHITECTURE x64)
set(VCPKG_CRT_LINKAGE static)
set(VCPKG_LIBRARY_LINKAGE static)
set(VCPKG_PROVIDED_FORTRAN ON)

include("${CMAKE_CURRENT_LIST_DIR}/../../cmake/PathMap.cmake")
c3_path_map_triplet()
