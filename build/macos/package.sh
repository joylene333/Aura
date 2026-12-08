#!/usr/bin/env bash
# Builds FlowDesk.app for a Mac: a self-contained build of the app, wrapped in an application bundle that
# runs in the menu bar (no Dock icon). Run it on a Mac for signing and the icon; elsewhere it still builds the bundle.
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

version="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$repo/Directory.Build.props" | head -n1)"
out="$repo/artifacts/macos-$arch"
app="$out/FlowDesk.app"
publish="$out/publish"

rm -rf "$out"
dotnet publish "$repo/src/FlowDesk" -c Release -r "osx-$arch" --self-contained -o "$publish"

mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
cp -R "$publish/." "$app/Contents/MacOS/"
chmod +x "$app/Contents/MacOS/FlowDesk"
sed -e "s/@VERSION@/$version/g" "$here/Info.plist" > "$app/Contents/Info.plist"

# The icon, from the app's PNG (iconutil and sips come with macOS).
if command -v iconutil >/dev/null && command -v sips >/dev/null; then
  set_dir="$out/FlowDesk.iconset"
  mkdir -p "$set_dir"
  for size in 16 32 128 256 512; do
    sips -z $size $size "$repo/src/FlowDesk/Assets/flowdesk.png" --out "$set_dir/icon_${size}x${size}.png" >/dev/null
    sips -z $((size * 2)) $((size * 2)) "$repo/src/FlowDesk/Assets/flowdesk.png" --out "$set_dir/icon_${size}x${size}@2x.png" >/dev/null
  done
  iconutil -c icns "$set_dir" -o "$app/Contents/Resources/FlowDesk.icns"
  rm -rf "$set_dir"
fi

# An ad-hoc signature lets macOS remember the Screen Recording and Accessibility permissions for this build.
# For other people's Macs, sign with a Developer ID and notarize instead (see README).
if command -v codesign >/dev/null; then
  codesign --force --deep --sign - "$app"
fi

rm -rf "$publish"
echo "Built $app"
