#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
# Copyright (C) C3 contributors

"""Builds the ffmpeg the video recorder runs.

LGPL only: no GPL or non-free part, so no software H.264 encoder. It encodes
H.264 with the GPU's own encoder (NVENC, AMF, QSV, VideoToolbox, VAAPI),
takes the recorder's raw NV12 video and float sound, and writes MP4 and
Matroska; everything else is left out to keep it small. Statically linked,
but for libva on Linux, which goes beside it.

  build.py --preset windows-x64|linux-x64|macos-arm64 [--install]

windows-x64 cross-builds with MinGW-w64 on Linux (Native/Containerfile);
linux-x64 builds there too; macos-arm64 on a Mac with Xcode's tools.
--install copies the result into ThirdParty/ffmpeg/<platform folder>, outside
Assets so Unity imports none of it,
with its licence and the source it came from, ready to publish as a native.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tarfile
import urllib.request

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent.parent
SOURCES = json.loads((HERE / "sources.json").read_text(encoding="utf-8"))

# preset: (plugin folder, executable, configure options, GPU encoders)
PRESETS = {
    "windows-x64": ("Windows/x86_64", "ffmpeg.exe",
                    ["--target-os=mingw32", "--arch=x86_64", "--cross-prefix=x86_64-w64-mingw32-", "--pkg-config=pkg-config",
                     "--enable-ffnvcodec", "--enable-nvenc", "--enable-amf", "--enable-libvpl",
                     "--extra-ldflags=-static", "--extra-libs=-lstdc++ -lole32 -luuid -lsetupapi -lshlwapi"],
                    ["h264_nvenc", "h264_amf", "h264_qsv"]),
    "linux-x64": ("Linux/x86_64", "ffmpeg",
                  ["--enable-ffnvcodec", "--enable-nvenc", "--enable-vaapi", "--enable-libvpl",
                   "--extra-libs=-lstdc++ -ldl -lpthread"],
                  ["h264_nvenc", "h264_vaapi", "h264_qsv"]),
    "macos-arm64": ("macOS", "ffmpeg",
                    ["--enable-videotoolbox", "--arch=arm64"],
                    ["h264_videotoolbox"]),
}

COMMON = [
    "--disable-gpl", "--disable-nonfree", "--disable-autodetect", "--disable-everything",
    "--disable-doc", "--disable-ffplay", "--disable-ffprobe", "--disable-network", "--disable-x86asm",
    "--disable-shared", "--enable-static", "--pkg-config-flags=--static",
    "--enable-protocol=file,pipe",
    "--enable-demuxer=rawvideo,wav,matroska,mov",
    "--enable-decoder=rawvideo,pcm_f32le,aac,wrapped_avframe",
    "--enable-encoder=aac,wrapped_avframe",
    "--enable-muxer=mp4,matroska,null",
    "--enable-parser=h264,aac",
    "--enable-bsf=h264_mp4toannexb,aac_adtstoasc,extract_extradata",
    "--enable-indev=lavfi", "--enable-avdevice",
    "--enable-filter=color,format,hwupload,null,anull,aresample,aformat,scale,atrim,acrossfade,select,setpts,asetpts",
]


def run(*args: str, cwd: Path, env: dict[str, str] | None = None) -> None:
    print("+", " ".join(args), flush=True)
    subprocess.run(args, cwd=cwd, env=env, check=True)


def fetch(name: str, work: Path) -> Path:
    """The named source, downloaded once, checked and unpacked."""
    source = SOURCES[name]
    archive = work / "downloads" / Path(source["url"]).name
    if not archive.is_file():
        archive.parent.mkdir(parents=True, exist_ok=True)
        with urllib.request.urlopen(source["url"], timeout=600) as response:
            archive.write_bytes(response.read())
    digest = hashlib.sha256(archive.read_bytes()).hexdigest()
    if digest != source["sha256"]:
        sys.exit(f"ffmpeg build: {archive.name} is {digest}, not its pinned {source['sha256']}")
    target = work / "src" / name
    if not target.is_dir():
        target.mkdir(parents=True)
        with tarfile.open(archive) as tar:
            tar.extractall(target, filter="data")
    folders = [path for path in target.iterdir() if path.is_dir()]
    return folders[0] if len(folders) == 1 else target


def build(preset: str, install: bool) -> None:
    folder, executable, options, encoders = PRESETS[preset]
    work = Path(os.environ.get("C3_FFMPEG_WORK") or HERE / "build" / preset)
    prefix = work / "prefix"
    prefix.mkdir(parents=True, exist_ok=True)
    env = dict(os.environ, PKG_CONFIG_PATH=str(prefix / "lib" / "pkgconfig"))
    if preset != "macos-arm64":
        headers = fetch("nv-codec-headers", work)
        run("make", f"PREFIX={prefix}", "install", cwd=headers)
        vpl = fetch("libvpl", work)
        vpl_build = work / "libvpl-build"
        cmake = ["cmake", "-S", str(vpl), "-B", str(vpl_build), "-DCMAKE_BUILD_TYPE=Release",
                 f"-DCMAKE_INSTALL_PREFIX={prefix}", "-DCMAKE_INSTALL_LIBDIR=lib", "-DBUILD_SHARED_LIBS=OFF", "-DBUILD_TOOLS=OFF",
                 "-DBUILD_EXAMPLES=OFF", "-DBUILD_TESTS=OFF", "-DINSTALL_EXAMPLES=OFF"]
        if preset == "windows-x64":
            cmake += ["-DCMAKE_SYSTEM_NAME=Windows", "-DCMAKE_C_COMPILER=x86_64-w64-mingw32-gcc",
                      "-DCMAKE_CXX_COMPILER=x86_64-w64-mingw32-g++", "-DCMAKE_RC_COMPILER=x86_64-w64-mingw32-windres"]
        run(*cmake, cwd=work)
        run("cmake", "--build", str(vpl_build), "--target", "install", "--parallel", cwd=work)
    if preset == "windows-x64":
        amf = fetch("amf-headers", work)
        shutil.copytree(amf / "AMF", prefix / "include" / "AMF", dirs_exist_ok=True)
    encoder_list = ",".join(encoders)
    ffmpeg = fetch("ffmpeg", work)
    out = work / "ffmpeg-build"
    out.mkdir(exist_ok=True)
    try:
        run("bash", str(ffmpeg / "configure"), f"--prefix={prefix}", *COMMON, f"--enable-encoder={encoder_list}",
            f"--extra-cflags=-I{prefix / 'include'}", f"--extra-ldflags=-L{prefix / 'lib'}", *options, cwd=out, env=env)
    except subprocess.CalledProcessError:
        # Why a check failed is in the log's end, not on the console.
        log = out / "ffbuild" / "config.log"
        if log.is_file():
            print("".join(log.read_text(errors="replace").splitlines(keepends=True)[-80:]))
        raise
    run("make", f"-j{os.cpu_count() or 4}", cwd=out, env=env)
    if preset == "linux-x64":
        # libva goes beside it, found through its run path. Set here, with no
        # shell between: a $ in the link flags passes configure's eval, make
        # and the linking shell, and each takes its share of it.
        run("patchelf", "--set-rpath", "$ORIGIN", str(out / executable), cwd=out)
        dynamic = subprocess.run(["readelf", "-d", str(out / executable)], capture_output=True, text=True, check=True).stdout
        if "[$ORIGIN]" not in dynamic:
            sys.exit("ffmpeg build: its run path is not $ORIGIN:\n" + dynamic)
    if not install:
        return
    target = ROOT / "ThirdParty" / "ffmpeg" / folder
    target.mkdir(parents=True, exist_ok=True)
    shutil.copy2(out / executable, target / executable)
    if preset == "linux-x64":
        # libva's own soname: the system's VA drivers load against it.
        for name in ("libva.so.2", "libva-drm.so.2"):
            found = subprocess.run(["sh", "-c", f"ldconfig -p | sed -n 's/.*{name} (.*) => //p' | head -n1"],
                                   capture_output=True, text=True, check=True).stdout.strip()
            if not found:
                sys.exit(f"ffmpeg build: no {name} to ship beside ffmpeg")
            shutil.copy2(Path(found).resolve(), target / name)
    shutil.copy2(ffmpeg / "COPYING.LGPLv2.1", target / "ffmpeg-LICENSE.txt")
    (target / "ffmpeg-SOURCE.txt").write_text(
        "This ffmpeg is LGPL 2.1, built by Native/ffmpeg/build.py from:\n" +
        "".join(f"  {name}: {source['url']} (sha256 {source['sha256']})\n" for name, source in SOURCES.items()) +
        "with: " + " ".join(COMMON + options + [f"--enable-encoder={encoder_list}"]) + "\n",
        encoding="utf-8")
    print(f"Installed {executable} into {target.relative_to(ROOT)}")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--preset", choices=PRESETS, required=True)
    parser.add_argument("--install", action="store_true")
    args = parser.parse_args()
    build(args.preset, args.install)


if __name__ == "__main__":
    main()
