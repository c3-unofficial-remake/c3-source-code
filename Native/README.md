# Native libraries

Three libraries behind C interfaces for Unity P/Invoke, each its own CMake
project with its own vcpkg manifest and licences:

| Library | Holds | Loaded by | Header |
| --- | --- | --- | --- |
| c3net | GameNetworkingSockets with ICE: the transport; child processes (`c3proc`: POSIX pipes on Linux and macOS, Win32 pipes on Windows) | every player and editor | `c3net/include/c3net.h`, `c3net/include/c3proc.h` |
| c3luau | the Luau VM and compiler for host-driven scripts: sandboxed, with a memory cap and a time and step budget per call, never calling back | every player and server | `c3luau/include/c3luau.h` |
| c3platform | every operating system call beyond Unity's own: window frame and focus, display scale, touchpad gestures and contacts, process memory, console input, and the launcher's dialogs, foreground grant and exec ([c3platform](c3platform/README.md)) | every player and editor, and linked statically into the launcher; system libraries only, no licences | `c3platform/include/c3platform.h` |

Beside them, `ffmpeg/` builds the video recorder's ffmpeg executable
(C3RecorderMode) from the sources `ffmpeg/sources.json`
pins: LGPL only, with no software H.264 encoder, encoding H.264 on the GPU
(NVENC, AMF and QSV on Windows, NVENC, VAAPI and QSV on Linux,
VideoToolbox on macOS). `ffmpeg/build.py` builds it, for Windows with
MinGW-w64 in the Linux container (its `ffmpeg-out` target), for macOS on a
Mac; it installs under `ThirdParty/ffmpeg`, outside Assets, with its licence and a note
of its sources, and the player build copies that into the player's data
folder.

Shared by all three: `build.py` (the build driver), `deps.json` (every
pinned dependency), `Containerfile` (the Linux build), `cmake/` (presets,
the library helper, provenance and the path map) and `vcpkg/` (overlay
triplets and the GameNetworkingSockets port that links protobuf
statically). Each library links its dependencies statically and exports
only its C ABI (a version script on Linux, exported symbols on macOS).

## Building

From the repository root, Windows and macOS:

```sh
python Native/build.py c3net c3luau c3platform --install
```

Linux, with Podman or Docker:

```sh
podman build --target out -o type=local,dest=. -f Native/Containerfile Native
```

- Windows: Git, Python and Visual Studio 2026 with C++ tools and CMake
  (the driver uses its bundled CMake). Package builds go under
  `%LOCALAPPDATA%` to stay under MAX_PATH.
- macOS: Git, Python, Xcode command-line tools, CMake and Ninja. Presets
  `macos-arm64` (the default on Apple Silicon) and `macos-universal`.
- Linux: the container builds on Ubuntu 22.04, the oldest supported
  distribution, as the libraries need the glibc of their build host. It
  writes the installed plugins and licences into the checkout;
  `--build-arg LIBRARIES=c3net` builds one library.

## Dependencies

`deps.json` pins what the build downloads: the vcpkg commit, the
snapshot.ubuntu.com date for the container's packages and the CMake wheel
with its hash. The base image's digest sits on the Containerfile's `FROM`
line, the one pin a Containerfile cannot read from a file. Every library's
`vcpkg-configuration.json` names the same vcpkg commit as its registry
baseline, and the driver refuses a mismatch; vcpkg's ports pin their
sources by hash. Windows and macOS toolchains come from the host.

The driver checks vcpkg out into `Native/build/`, ignoring an external
`VCPKG_ROOT`. Built packages land in one binary cache shared by every
library and worktree; `C3_VCPKG_CACHE` moves it. The container keeps both
in build cache mounts.

## Outputs

Builds stay in each project's ignored `build/`. Every compile, the vcpkg
ports' included, maps the checkout and vcpkg's trees to neutral prefixes
(`cmake/PathMap.cmake`), and the driver fails a library that still names
the user, their home or the checkout. Changing the triplets or the path
map rebuilds every dependency.

`--install` copies the library and its `.build-info.txt` manifest into
`Assets/Plugins/<library>`, c3platform's static build into
`Launcher/native/<platform>`, and refreshes the project's `licenses/` with the
copyright file and port manifest of every port vcpkg installed for it. The
Settings licenses page reads them only after the third-party licence
bundle is regenerated. Close Unity before replacing a
loaded plugin. Libraries and manifests are never committed; commit the
source changes, the licences and any new Unity metadata.

Manifests record binary and source hashes and toolchain versions, not a
guarantee of byte-identical output. Rebuild every distributed platform
after a dependency update. Both macOS presets install to the same place; a
universal binary needs AnyCPU in both editor and player importer settings
and a check of both architecture slices.
