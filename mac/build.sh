#!/bin/bash
# Builds "YT Auto Queue.app" into ./build
set -euo pipefail
cd "$(dirname "$0")"

swift build -c release
BIN_DIR="$(swift build -c release --show-bin-path)"

APP="build/YT Auto Queue.app"
rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
cp "$BIN_DIR/YTAutoQueue" "$APP/Contents/MacOS/YTAutoQueue"
cp Info.plist "$APP/Contents/Info.plist"
codesign --force --deep --sign - "$APP"

echo ""
echo "Built: $APP"
echo "Drag it into /Applications, then open it. Look for the icon in your menu bar."
