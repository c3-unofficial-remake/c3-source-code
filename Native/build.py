#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
# Copyright (C) C3 contributors

"""Builds native libraries; --install updates their Unity plugins and licences (Native/README.md)."""

from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import platform
import shutil
import subprocess
import sys

NATIVE = Path(__file__).resolve().parent
DEPS = json.loads((NATIVE / "deps.json").read_text(encoding="utf-8"))
VCPKG = NATIVE / "build" / f"vcpkg-{DEPS['vcpkg']}"

# preset: (vcpkg triplet, plugin folder, library file under the build folder,
# launcher folder under Launcher/native, static library file)
PRESETS = {
    "windows-x64": ("x64-windows-static", "Windows/x86_64", "Release/{}.dll", "windows-x64", "Release/{}_static.lib"),
    "linux-x64": ("x64-linux", "Linux/x86_64", "lib{}.so", "linux-x64", "lib{}_static.a"),
    "macos-arm64": ("arm64-osx", "macOS", "lib{}.dylib", "macos-arm64", "lib{}_static.a"),
    "macos-universal": ("universal-osx", "macOS", "lib{}.dylib", "macos-arm64", "lib{}_static.a"),
}
# Also built static, for the launcher to link (Launcher/C3Launcher.csproj).
STATIC = {"c3platform"}


def run(*args: str | Path, cwd: Path | None = None) -> None:
    subprocess.run([str(arg) for arg in args], cwd=cwd, check=True)


def windows() -> tuple[str, Path]:
    """Visual Studio 2026's own CMake, and a cache under LOCALAPPDATA."""
    vswhere = Path(os.environ["ProgramFiles(x86)"]) / "Microsoft Visual Studio/Installer/vswhere.exe"
    installation = subprocess.run(
        [
            str(vswhere),
            "-latest",
            "-products", "*",
            "-version", "[18.0,19.0)",
            "-requires",
            "Microsoft.VisualStudio.Component.VC.Tools.x86.x64",
            "Microsoft.VisualStudio.Component.VC.CMake.Project",
            "-property", "installationPath",
        ],
        check=True,
        capture_output=True,
        text=True,
    ).stdout.strip()
    if not installation:
        sys.exit("Visual Studio 2026 with C++ tools and CMake is required")
    os.environ["CMAKE_GENERATOR_INSTANCE"] = installation
    cmake = Path(installation) / "Common7/IDE/CommonExtensions/Microsoft/CMake/CMake/bin/cmake.exe"
    return str(cmake), Path(os.environ["LOCALAPPDATA"]) / "vcpkg/archives"


def posix() -> tuple[str, Path]:
    """CMake and Ninja from PATH, on macOS and Linux alike."""
    cache = Path(os.environ.get("XDG_CACHE_HOME") or Path.home() / ".cache")
    return "cmake", cache / "vcpkg/archives"


def fetch_vcpkg() -> None:
    """One vcpkg checkout at the pinned commit, shared by every library."""
    for configuration in NATIVE.glob("*/vcpkg-configuration.json"):
        baseline = json.loads(configuration.read_text(encoding="utf-8"))["default-registry"]["baseline"]
        if baseline != DEPS["vcpkg"]:
            sys.exit(f"{configuration} pins vcpkg {baseline}, deps.json {DEPS['vcpkg']}")
    if not (VCPKG / ".git").is_dir():
        run("git", "init", "--quiet", VCPKG)
        run("git", "-C", VCPKG, "remote", "add", "origin", "https://github.com/microsoft/vcpkg.git")
    head = subprocess.run(["git", "-C", str(VCPKG), "rev-parse", "HEAD"], capture_output=True, text=True).stdout.strip()
    if head != DEPS["vcpkg"]:
        run("git", "-C", VCPKG, "fetch", "--depth=1", "origin", DEPS["vcpkg"])
        run("git", "-C", VCPKG, "checkout", "--quiet", "--detach", DEPS["vcpkg"])
    if sys.platform == "win32":
        if not (VCPKG / "vcpkg.exe").exists():
            run("cmd.exe", "/c", VCPKG / "bootstrap-vcpkg.bat", "-disableMetrics")
    elif not (VCPKG / "vcpkg").exists():
        run(VCPKG / "bootstrap-vcpkg.sh", "-disableMetrics")


def check_paths(library: Path) -> None:
    """Fails on build-machine paths that survived cmake/PathMap.cmake: the user
    name, the home directory and the checkout. A container's root names nobody."""
    names = {os.environ.get("USER", ""), os.environ.get("USERNAME", ""), Path.home().name}
    paths = {os.environ.get("HOME", ""), os.environ.get("USERPROFILE", ""), str(NATIVE)}
    patterns = {name for name in names if name not in ("", "root")}
    for path in paths - {"", "/", "/root"}:
        patterns |= {path, path.replace("\\", "/"), path.replace("/", "\\")}
    content = library.read_bytes().lower()
    leaks = [pattern for pattern in sorted(patterns) if pattern.lower().encode() in content]
    if leaks:
        sys.exit(f"{library} names the build machine: {leaks}")


def build(project: str, preset: str, cmake: str, install: bool) -> None:
    triplet, plugin_folder, library_file, launcher_folder, static_file = PRESETS[preset]
    project_dir = NATIVE / project
    build_dir = project_dir / "build" / preset
    library = build_dir / library_file.format(project)
    static = build_dir / static_file.format(project) if project in STATIC else None

    run(cmake, "--preset", preset, cwd=project_dir)
    run(cmake, "--build", "--preset", preset, cwd=project_dir)
    check_paths(library)
    if static:
        check_paths(static)
    run(
        cmake,
        f"-DLIBRARY={library.as_posix()}",
        f"-DBUILD_INFO={(build_dir / 'build-info.txt').as_posix()}",
        "-P", NATIVE / "cmake/WriteProvenance.cmake",
    )

    # The licences of everything vcpkg installed for the library, for
    # THIRD-PARTY-NOTICES; vcpkg's own build helpers are never linked in. The
    # port's manifest gives the licenses window its version, licence type and
    # homepage; an overlay port shadows the baseline's.
    licenses = build_dir / "licenses"
    shutil.rmtree(licenses, ignore_errors=True)
    licenses.mkdir()
    for copyright in (build_dir / "vcpkg_installed" / triplet / "share").glob("*/copyright"):
        port = copyright.parent.name
        if port.startswith("vcpkg-"):
            continue
        shutil.copy(copyright, licenses / f"{port}.txt")
        manifest = NATIVE / "vcpkg/ports" / port / "vcpkg.json"
        if not manifest.exists():
            manifest = VCPKG / "ports" / port / "vcpkg.json"
        shutil.copy(manifest, licenses / f"{port}.json")
    has_dependencies = bool(json.loads((project_dir / "vcpkg.json").read_text(encoding="utf-8"))["dependencies"])
    if has_dependencies and not any(licenses.iterdir()):
        sys.exit(f"No licence texts under {build_dir / 'vcpkg_installed' / triplet / 'share'}")
    print(f"Built: {library}")

    if install:
        target = NATIVE.parent / "Assets/Plugins" / project / plugin_folder
        target.mkdir(parents=True, exist_ok=True)
        shutil.copy(library, target)
        shutil.copy(f"{library}.build-info.txt", target)
        shutil.rmtree(project_dir / "licenses", ignore_errors=True)
        if has_dependencies:
            shutil.copytree(licenses, project_dir / "licenses")
        print(f"Installed: {target / library.name}")
        if static:
            target = NATIVE.parent / "Launcher/native" / launcher_folder
            target.mkdir(parents=True, exist_ok=True)
            shutil.copy(static, target)
            print(f"Installed: {target / static.name}")


def main() -> None:
    if sys.platform == "win32":
        default_preset, toolchain = "windows-x64", windows
    elif sys.platform == "darwin":
        default_preset = "macos-arm64" if platform.machine() == "arm64" else "macos-universal"
        toolchain = posix
    else:
        default_preset, toolchain = "linux-x64", posix

    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("libraries", nargs="+", choices=["c3net", "c3luau", "c3platform"])
    parser.add_argument("--preset", choices=PRESETS, default=default_preset)
    parser.add_argument("--install", action="store_true", help="copy into Assets/Plugins and refresh licenses/")
    args = parser.parse_args()

    cmake, cache = toolchain()
    cache = Path(os.environ.get("C3_VCPKG_CACHE") or cache)
    cache.mkdir(parents=True, exist_ok=True)
    fetch_vcpkg()
    os.environ["VCPKG_ROOT"] = VCPKG.as_posix()
    os.environ["VCPKG_DISABLE_METRICS"] = "1"
    os.environ["VCPKG_BINARY_SOURCES"] = f"clear;files,{cache.as_posix()},readwrite"
    for library in args.libraries:
        build(library, args.preset, cmake, args.install)


if __name__ == "__main__":
    main()
