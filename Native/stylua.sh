#!/bin/bash
# SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
# Copyright (C) C3 contributors

# Runs StyLua, which formats the game's Luau, fetching
# its pinned release once under Native/build.
# usage: Native/stylua.sh [--check]
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"

VERSION=2.6.0
case "$(uname -s)-$(uname -m)" in
  Linux-x86_64) ASSET=stylua-linux-x86_64-musl.zip SHA=48ee7db28346f96f4bd545e190ab080a88a7b5a664e97649cf5d5c60426f402d ;;
  Linux-aarch64) ASSET=stylua-linux-aarch64-musl.zip SHA=278495597e3827417f3af7b9ad38011ad4a5ec725503553160ab69b7301059bb ;;
  Darwin-arm64) ASSET=stylua-macos-aarch64.zip SHA=dab9b66d340ca5ffc8225211f1dcf89b84783e09b8cbec8c518497eba81f3c42 ;;
  Darwin-x86_64) ASSET=stylua-macos-x86_64.zip SHA=90779aa873837b2dff8eb3361bd27950303914c24265a59cae0a0d0629d71585 ;;
  MINGW*|MSYS*|CYGWIN*) ASSET=stylua-windows-x86_64.zip SHA=fd13b4014e3b779c244bbc03f2c282e357f15bc526de6a6fa5ecbc447538313c ;;
  *) echo "No StyLua release for $(uname -s)-$(uname -m)" >&2; exit 1 ;;
esac
CACHE="$ROOT/Native/build/stylua-$VERSION"

STYLUA=$(find "$CACHE" -maxdepth 1 -type f \( -name stylua -o -name stylua.exe \) 2>/dev/null | head -n 1 || true)
if [ -z "$STYLUA" ]; then
  mkdir -p "$CACHE"
  ZIP="$CACHE/$ASSET"
  curl -fsSL -o "$ZIP" "https://github.com/JohnnyMorganz/StyLua/releases/download/v$VERSION/$ASSET"
  if [ "$(python3 -c 'import hashlib, sys; print(hashlib.sha256(open(sys.argv[1], "rb").read()).hexdigest())' "$ZIP")" != "$SHA" ]; then
    rm -f "$ZIP"
    echo "$ASSET does not match its pinned checksum" >&2
    exit 1
  fi
  python3 -m zipfile -e "$ZIP" "$CACHE"
  rm -f "$ZIP"
  STYLUA=$(find "$CACHE" -maxdepth 1 -type f \( -name stylua -o -name stylua.exe \) | head -n 1)
  chmod +x "$STYLUA"
fi

# Without a path, every hand-written script: .styluaignore leaves out what
# the records generator writes.
cd "$ROOT"
for argument in "$@"; do
  case "$argument" in
    -*) ;;
    *) exec "$STYLUA" "$@" ;;
  esac
done
exec "$STYLUA" "$@" builtin tools sdk/data/samples sdk/bot/samples sdk/generator/samples
