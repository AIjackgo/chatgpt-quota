#!/bin/bash
# Build ChatGPTQuota.app first (bash build.sh), then run this to produce a portable zip.
set -euo pipefail
cd "$(dirname "$0")"
APP="build/ChatGPTQuota.app"
if [ ! -x "$APP/Contents/MacOS/ChatGPTQuota" ]; then
  echo "!! $APP not found; run bash build.sh first"
  exit 1
fi
VERSION="$(/usr/libexec/PlistBuddy -c 'Print :CFBundleShortVersionString' Resources/Info.plist)"
ARCHS="$(lipo -archs "$APP/Contents/MacOS/ChatGPTQuota" | tr ' ' '+')"
COUNT="$(lipo -archs "$APP/Contents/MacOS/ChatGPTQuota" | wc -w | tr -d ' ')"
if [ "$COUNT" -ge 2 ]; then TAG="universal"; else TAG="$ARCHS"; fi
NAME="ChatGPTQuota-${VERSION}-macOS-${TAG}"
DIST="dist/$NAME"
rm -rf "$DIST" "dist/$NAME.zip"
mkdir -p "$DIST"
ditto "$APP" "$DIST/ChatGPTQuota.app"
cp "使用说明_Mac.md" "$DIST/使用说明_Mac.md"
ditto -c -k --sequesterRsrc --keepParent "$DIST" "dist/$NAME.zip"
shasum -a 256 "dist/$NAME.zip" | awk '{print $1}' > "dist/$NAME.sha256"
ls -la "dist/$NAME.zip"
echo "sha256 $(cat "dist/$NAME.sha256")"
echo "==> dist/$NAME.zip"
