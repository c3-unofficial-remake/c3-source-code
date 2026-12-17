# Building C3

## 1. Prerequisites

- The Unity CLI (`unity`), Unity's command-line tool for installing
  editors and building projects.
- Unity 6000.7.0f1 with the build support module of each platform
  you build for. The CLI installs it, for example with Windows, Linux and
  macOS Mono support:

  ```sh
  unity install 6000.7.0f1 --module windows-mono linux-mono mac-mono --accept-eula
  ```
- Your own Cossacks 3 install.
- For the launcher: the .NET 10 SDK, plus the platform's NativeAOT
  prerequisites (Visual Studio with C++ tools on Windows, the Xcode
  command-line tools on macOS, clang and zlib's headers on Linux).
- For the native libraries: Git, CMake and Ninja, plus a C++ toolchain:
  Visual Studio with C++ tools on Windows, the Xcode command-line tools on
  macOS, g++ and the OpenSSL build prerequisites on Linux.
## 2. Native libraries

The game loads three native libraries of its own, which ship here as
source only: `c3net` (transport and child processes), `c3luau` (the Luau
VM) and `c3platform` (the operating system's window, display, touchpad
and process calls). Build and install them
**before you open the project in Unity the first time**, so Unity finds
each library beside the import settings it already has. From the
repository root:

```sh
python Native/build.py c3net c3luau c3platform --install    # Windows
python3 Native/build.py c3net c3luau c3platform --install   # macOS
podman build --target out -o type=local,dest=. -f Native/Containerfile Native   # Linux
```

`--install`, and the Linux container, copy each library into
`Assets/Plugins/`. `Native/README.md` covers the toolchains and the pinned
dependencies the builds download.

## 3. Third-party libraries

No compiled library ships here, the third-party ones included. Get each
from nuget.org (`https://www.nuget.org/packages/<package>/<version>`,
Download package), open the `.nupkg` as a zip and copy the file to its
place, beside the `.meta` file that holds its import settings. Do it
**before you first open the project**.

| Package | Version | File in the package | Goes to |
| --- | --- | --- | --- |
| Gameloop.Vdf | 0.6.2 | `lib/netstandard1.0/Gameloop.Vdf.dll` | `Assets/Plugins/` |
| StbImageSharp | 2.30.16 | `lib/netstandard2.0/StbImageSharp.dll` | `Assets/Plugins/` |
| Microsoft.Data.Sqlite.Core | 10.0.0 | `lib/netstandard2.0/Microsoft.Data.Sqlite.dll` | `Assets/Plugins/SQLite/Managed/` |
| SQLitePCLRaw.core | 3.0.5 | `lib/netstandard2.0/SQLitePCLRaw.core.dll` | `Assets/Plugins/SQLite/Managed/` |
| SQLitePCLRaw.provider.e_sqlite3 | 3.0.5 | `lib/netstandard2.0/SQLitePCLRaw.provider.e_sqlite3.dll` | `Assets/Plugins/SQLite/Managed/` |
| System.Runtime.CompilerServices.Unsafe | 6.1.0 | `lib/netstandard2.0/System.Runtime.CompilerServices.Unsafe.dll` | `Assets/Plugins/SQLite/Managed/` |
| ZstdSharp.Port | 0.8.8 | `lib/netstandard2.1/ZstdSharp.dll` | `Assets/Plugins/SQLite/Managed/` |
| SQLitePCLRaw.lib.e_sqlite3 | 3.53.3 | `runtimes/win-x64/native/e_sqlite3.dll` | `Assets/Plugins/SQLite/Windows/` |
| SQLitePCLRaw.lib.e_sqlite3 | 3.53.3 | `runtimes/linux-x64/native/libe_sqlite3.so` | `Assets/Plugins/SQLite/Linux/` |
| SQLitePCLRaw.lib.e_sqlite3 | 3.53.3 | `runtimes/osx-arm64/native/libe_sqlite3.dylib` | `Assets/Plugins/SQLite/macOS/` |

The SQLite versions are also in `Assets/Plugins/SQLite/dependencies.json`.

## 4. Your Cossacks 3 install

The game reads the original data from your install. The launcher (step
7) uses a copy of the install's `data` folder placed beside `C3.exe`,
the `C3.app` bundle or the AppImage, else finds a Steam or GOG install,
and asks for the folder when it finds none. A `workshop` folder there,
one subfolder per item id, takes the place of Steam's Workshop folders. The editor, and a player started without the launcher, look in no
store's folders: name your install in a `c3.json` beside the project (in
the editor) or beside the built player:

```json
{
  "gameRoot": "<the folder of your Cossacks 3 install>",
  "workshopRoots": ["<a Steam library>/steamapps/workshop/content/333420"]
}
```

Only the folders `workshopRoots` names are read for Workshop items, the
game's own Steam library's included.

Running the player with `-c3-help` prints every setting it reads and
the files it reads them from. In the editor, the C3 project settings page
holds the game root as well.

## 5. Open and play in the editor

Open the repository folder as a Unity project. The first import takes a
while. Enter Play mode in `Assets/Scenes/SampleScene.unity`.

## 6. Build the player

From the editor: the C3 > Build menu. From the command line, the Unity
CLI opens the project in batch mode and runs the build script; from the
repository root:

```sh
# Windows
unity build . --target StandaloneWindows64 \
  --execute-method C3Editor.C3PlayerBuild.BuildWindowsPlayer \
  --args "-c3-build-output Build/Windows/C3Game.exe" --log-file Build/windows.log

# Linux
unity build . --target StandaloneLinux64 \
  --execute-method C3Editor.C3PlayerBuild.BuildLinuxPlayer \
  --args "-c3-build-output Build/Linux/C3Game.x86_64" --log-file Build/linux.log

# macOS
unity build . --target StandaloneOSX \
  --execute-method C3Editor.C3PlayerBuild.BuildMacPlayer \
  --args "-c3-build-output Build/macOS/C3.app" --log-file Build/macos.log
```

`--args` takes more of the build script's options: `-scriptingBackend il2cpp`
builds with IL2CPP instead of Mono, which needs the platform's IL2CPP
module and C++ toolchain, and `-c3-build-version <version>` stamps the
player's version. Without `-c3-build-output` the player goes under
`Build/`. On Windows, give paths with forward slashes: the CLI splits
`--args` itself.

Put the `c3.json` naming your install (step 4) beside the player, or
start it through the launcher (step 7).

### The macOS server bundle

A macOS player runs a local match's server, and a LAN room's, as a
background copy of itself: `C3.app/Contents/Helpers/C3Server.app`. The
build above leaves it out. Without it, start the player with
`-c3-in-process-server`, which plays local matches in the player's own
process but cannot host a LAN room. To add it, run on the Mac from the
folder holding `C3.app`, after the build:

1. Drop the transport exception Unity's template adds, before the copy
   takes the player's Info.plist:
   ```sh
   plutil -remove NSAppTransportSecurity C3.app/Contents/Info.plist
   ```
2. Make the bundle with its own executable, Info.plist and boot.config,
   and links to everything else (no second build: the server is the
   same player):
   ```sh
   s=C3.app/Contents/Helpers/C3Server.app/Contents
   mkdir -p "$s/Resources/Data"
   cp -R C3.app/Contents/MacOS C3.app/Contents/Info.plist "$s/"
   cp C3.app/Contents/Resources/Data/boot.config "$s/Resources/Data/"
   for e in C3.app/Contents/*; do
     case ${e##*/} in Helpers|_CodeSignature|Info.plist|MacOS|Resources) ;;
       *) ln -s "../../../${e##*/}" "$s/" ;; esac
   done
   for e in C3.app/Contents/Resources/*; do
     [ "${e##*/}" = Data ] || ln -s "../../../../Resources/${e##*/}" "$s/Resources/"
   done
   for e in C3.app/Contents/Resources/Data/*; do
     [ "${e##*/}" = boot.config ] || ln -s "../../../../../Resources/Data/${e##*/}" "$s/Resources/Data/"
   done
   ```
3. Give it its own identity and no Dock icon:
   ```sh
   id=$(plutil -extract CFBundleIdentifier raw "$s/Info.plist")
   plutil -replace CFBundleIdentifier -string "$id.server" "$s/Info.plist"
   plutil -replace LSUIElement -bool YES "$s/Info.plist"
   ```
4. Keep a development build's profiler from attaching to the server by
   itself (a release build has nothing to change):
   ```sh
   sed -i '' -e '/^profiler-enable=/d' -e '/^player-connection-wait-timeout=/d' \
     -e 's/^player-connection-mode=.*/player-connection-mode=Listen/' \
     "$s/Resources/Data/boot.config"
   ```
5. Sign both bundles ad hoc: `codesign --force --deep --sign - C3.app`.

The server reads the same `c3.json` beside `C3.app`.

Unity signs the bundle only when it builds on a Mac; built elsewhere,
copy it to the Mac and sign it there as in step 5 before the first start,
with or without the server bundle.

## 7. Build the launcher

The launcher (`Launcher/`) finds the Cossacks 3 install and Steam's
Workshop folders, then starts the player with them and, on Windows, the
saved graphics backend. It is a .NET NativeAOT program; NuGet fetches its
packages on the first build. From the repository root, for the platform
you build on:

```sh
dotnet publish Launcher/C3Launcher.csproj -c Release -r win-x64 -o Build/Launcher/Windows      # Windows
dotnet publish Launcher/C3Launcher.csproj -c Release -r linux-x64 -o Build/Launcher/Linux      # Linux
dotnet publish Launcher/C3Launcher.csproj -c Release -r osx-arm64 -o Build/Launcher/macOS      # macOS
```

Put its executable where it looks for the player:

- Windows: `C3.exe` one folder above the player, which sits in a `game`
  folder: build the player with
  `-c3-build-output Build/Windows/game/C3Game.exe` and copy `C3.exe` into
  `Build/Windows`.
- Linux: `C3` beside `C3Game.x86_64`.
- macOS: copy `C3` into `C3.app/Contents/MacOS` as `C3Launcher`, beside
  the player's own `C3`, make it the bundle's main executable and sign
  the bundle again, as for the server bundle:
  ```sh
  plutil -replace CFBundleExecutable -string C3Launcher C3.app/Contents/Info.plist
  codesign --force --deep --sign - C3.app
  ```

Start the game through the launcher from then on. It reads `gameRoot` and
`workshopRoots` from the same `c3.json` files as the player and passes
them on.
