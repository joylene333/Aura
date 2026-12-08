#!/usr/bin/env bash
# Builds FlowDesk.app from this repository: a self-contained build for the Mac, wrapped by make-app.sh.
# Run it on a Mac for signing and the icon; elsewhere it still builds the bundle.
#
#   build/macos/package.sh [arm64|x64]     (default: this Mac's processor, else arm64)
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
arch="${1:-}"
if [ -z "$arch" ]; then
  if [ "$(uname -s)" = "Darwin" ] && [ "$(uname -m)" = "x86_64" ]; then arch=x64; else arch=arm64; fi
fi
case "$arch" in arm64|x64) ;; *) echo "Use arm64 or x64" >&2; exit 2 ;; esac

out="$repo/artifacts/macos-$arch"
publish="$out/publish"
rm -rf "$out"
dotnet publish "$repo/src/FlowDesk" -c Release -r "osx-$arch" --self-contained -o "$publish"
bash "$here/make-app.sh" "$publish" "$out"
rm -rf "$publish"
