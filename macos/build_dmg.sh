#!/usr/bin/env bash
set -euo pipefail

VERSION="1.0.6"
ROOT="$(cd "$(dirname "$0")" && pwd)"
APP_DIR="$ROOT/FluxBrake.app"
DMG_STAGE="$ROOT/dmg_stage"
OUT_DMG="$ROOT/FluxBrake-${VERSION}-macos-arm64.dmg"
ICONSET="$ROOT/AppIcon.iconset"

cd "$ROOT"
echo "=== Building SwiftUI release binary ==="
swift build -c release

BIN="$ROOT/.build/release/FluxBrake"
test -x "$BIN"

echo "=== Generating AppIcon.icns ==="
rm -rf "$ICONSET" "$APP_DIR" "$DMG_STAGE" "$OUT_DMG"
mkdir -p "$ICONSET"
LOGO="$ROOT/logo.png"
if [ -f "$LOGO" ]; then
  for sz in 16 32 128 256 512; do
    sips -z "$sz" "$sz" "$LOGO" --out "$ICONSET/icon_${sz}x${sz}.png" >/dev/null
    sz2=$(( sz * 2 ))
    sips -z "$sz2" "$sz2" "$LOGO" --out "$ICONSET/icon_${sz}x${sz}@2x.png" >/dev/null
  done
  iconutil -c icns "$ICONSET" -o "$ROOT/AppIcon.icns"
fi

echo "=== Assembling FluxBrake.app ==="
mkdir -p "$APP_DIR/Contents/MacOS" "$APP_DIR/Contents/Resources"
cp "$BIN" "$APP_DIR/Contents/MacOS/FluxBrake"
chmod +x "$APP_DIR/Contents/MacOS/FluxBrake"
if [ -f "$ROOT/AppIcon.icns" ]; then
  cp "$ROOT/AppIcon.icns" "$APP_DIR/Contents/Resources/AppIcon.icns"
fi

cat > "$APP_DIR/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key><string>FluxBrake</string>
  <key>CFBundleDisplayName</key><string>FluxBrake</string>
  <key>CFBundleIdentifier</key><string>com.fluxbrake.macos</string>
  <key>CFBundleVersion</key><string>${VERSION}</string>
  <key>CFBundleShortVersionString</key><string>${VERSION}</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleExecutable</key><string>FluxBrake</string>
  <key>CFBundleIconFile</key><string>AppIcon</string>
  <key>LSMinimumSystemVersion</key><string>13.0</string>
  <key>NSHighResolutionCapable</key><true/>
</dict>
</plist>
PLIST

echo "=== Ad-hoc codesign ==="
codesign --force --deep --sign - "$APP_DIR"

echo "=== Running --selftest ==="
"$APP_DIR/Contents/MacOS/FluxBrake" --selftest

echo "=== Packing DMG ==="
mkdir -p "$DMG_STAGE"
cp -R "$APP_DIR" "$DMG_STAGE/"
ln -s /Applications "$DMG_STAGE/Applications"
hdiutil create -volname "FluxBrake ${VERSION}" -srcfolder "$DMG_STAGE" -ov -format UDZO "$OUT_DMG"
hdiutil verify "$OUT_DMG"
ls -lh "$OUT_DMG"
