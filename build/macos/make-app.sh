#!/usr/bin/env bash
# Wraps a published FlowDesk build into FlowDesk.app on a Mac, so macOS gives it its own permissions, it runs in the
# menu bar (no Dock icon) and "Start at login" works. Run it on the Mac. No .NET is needed there.
#
# 1. Publish FlowDesk for the Mac, for example in Visual Studio: target runtime osx-arm64 (Apple Silicon) or osx-x64
#    (Intel), deployment mode Self-contained, "Produce single file" off. Or: dotnet publish src/FlowDesk -c Release
#    -r osx-arm64 --self-contained -o publish
# 2. Copy the publish folder and this script to the Mac.
# 3. In Terminal:   bash make-app.sh /path/to/publish
#    (or put this script inside the publish folder and run: bash make-app.sh)
#
# FlowDesk.app is made next to the publish folder, unless you name another folder:
#    bash make-app.sh /path/to/publish ~/Desktop
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
publish="${1:-$here}"
if [ ! -d "$publish" ]; then echo "No folder at $publish" >&2; exit 2; fi
publish="$(cd "$publish" && pwd)"

if [ ! -f "$publish/FlowDesk" ] || [ ! -f "$publish/FlowDesk.dll" ]; then
  echo "$publish is not a FlowDesk build for the Mac: it has no FlowDesk program." >&2
  echo "Publish with target runtime osx-arm64 or osx-x64 and copy the whole publish folder." >&2
  exit 2
fi
if [ ! -f "$publish/libcoreclr.dylib" ]; then
  echo "$publish is not self-contained (libcoreclr.dylib is missing): publish with deployment mode Self-contained." >&2
  exit 2
fi
if [ -f "$publish/FlowDesk.exe" ]; then
  echo "$publish is a Windows build (it has FlowDesk.exe): publish with target runtime osx-arm64 or osx-x64." >&2
  exit 2
fi

out="${2:-$(dirname "$publish")}"
mkdir -p "$out"
out="$(cd "$out" && pwd)"
app="$out/FlowDesk.app"
case "$app/" in "$publish"/*) echo "Choose an output folder outside the publish folder." >&2; exit 2 ;; esac

# The version FlowDesk was built with, from its dependency file.
version="$(grep -o '"FlowDesk/[0-9][^"]*"' "$publish/FlowDesk.deps.json" 2>/dev/null | head -n1 | sed 's:"FlowDesk/\(.*\)":\1:' || true)"
version="${version:-0.1.0}"

if [ -d "$app" ]; then
  echo "Replacing $app (quit FlowDesk first if it is running)."
  rm -rf "$app"
fi
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
# Everything except this script and the icon source goes next to the program.
(cd "$publish" && tar -cf - --exclude ./make-app.sh --exclude ./flowdesk.png .) | (cd "$app/Contents/MacOS" && tar -xf -)

cat > "$app/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key>
  <string>FlowDesk</string>
  <key>CFBundleDisplayName</key>
  <string>FlowDesk</string>
  <key>CFBundleIdentifier</key>
  <string>com.flowdesk.agent</string>
  <key>CFBundleExecutable</key>
  <string>FlowDesk</string>
  <key>CFBundleIconFile</key>
  <string>FlowDesk</string>
  <key>CFBundlePackageType</key>
  <string>APPL</string>
  <key>CFBundleShortVersionString</key>
  <string>$version</string>
  <key>CFBundleVersion</key>
  <string>$version</string>
  <key>LSMinimumSystemVersion</key>
  <string>12.0</string>
  <key>LSUIElement</key>
  <true/>
  <key>NSHighResolutionCapable</key>
  <true/>
  <key>NSAppleEventsUsageDescription</key>
  <string>FlowDesk brings the applications a task uses to the front.</string>
</dict>
</plist>
PLIST

# Copying from Windows loses the "runnable" flag.
chmod +x "$app/Contents/MacOS/FlowDesk"
[ -f "$app/Contents/MacOS/createdump" ] && chmod +x "$app/Contents/MacOS/createdump"
# Web search's browser driver.
for node in "$app"/Contents/MacOS/.playwright/node/*/node; do
  [ -f "$node" ] && chmod +x "$node"
done

# The icon, from the PNG the Mac build carries (sips and iconutil come with macOS).
icon=""
for candidate in "$publish/flowdesk.png" "$here/../../src/FlowDesk/Assets/flowdesk.png"; do
  if [ -f "$candidate" ]; then icon="$candidate"; break; fi
done
if [ -n "$icon" ] && command -v iconutil >/dev/null && command -v sips >/dev/null; then
  set_dir="$(mktemp -d)/FlowDesk.iconset"
  mkdir -p "$set_dir"
  for size in 16 32 128 256 512; do
    sips -z $size $size "$icon" --out "$set_dir/icon_${size}x${size}.png" >/dev/null
    sips -z $((size * 2)) $((size * 2)) "$icon" --out "$set_dir/icon_${size}x${size}@2x.png" >/dev/null
  done
  iconutil -c icns "$set_dir" -o "$app/Contents/Resources/FlowDesk.icns"
  rm -rf "$(dirname "$set_dir")"
fi

on_mac=false
[ "$(uname -s)" = "Darwin" ] && on_mac=true

# Files copied onto a Mac are quarantined, and macOS refuses to open unsigned quarantined programs.
if command -v xattr >/dev/null; then
  xattr -cr "$app" 2>/dev/null || true
fi

# Apple Silicon runs only signed code. An ad-hoc signature is enough on this Mac and lets macOS remember the
# permissions for this build. For other people's Macs, sign with a Developer ID and notarize instead.
if command -v codesign >/dev/null; then
  codesign --force --deep --sign - "$app"
  codesign --verify "$app"
elif $on_mac; then
  echo "codesign is missing: install the Xcode command line tools (xcode-select --install) and run this again." >&2
  exit 1
else
  echo "Not on a Mac: FlowDesk.app is made but not signed. Run this script on the Mac to sign it."
fi

# A build for the other kind of processor still runs (Intel builds through Rosetta), but say so.
if $on_mac && command -v lipo >/dev/null; then
  built="$(lipo -archs "$app/Contents/MacOS/FlowDesk" 2>/dev/null || true)"
  machine="$(uname -m)"
  if [ -n "$built" ] && [[ " $built " != *" $machine "* ]]; then
    echo "Note: this build is for $built but this Mac is $machine. Publish for osx-$([ "$machine" = arm64 ] && echo arm64 || echo x64) for the best result."
  fi
fi

cat <<DONE
Made $app (version $version).

Next:
  1. Move FlowDesk.app to /Applications (macOS ties its permissions to where the app is).
  2. Open it. It appears in the menu bar at the top right, not in the Dock.
  3. When macOS asks, allow Screen Recording and Accessibility for FlowDesk in
     System Settings > Privacy & Security, then quit FlowDesk from its menu and open it again.
DONE
