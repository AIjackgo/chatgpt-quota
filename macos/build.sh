#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
ROOT="$PWD"
BUILD="$ROOT/build"
APP="$BUILD/ChatGPTQuota.app"
rm -rf "$BUILD"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"

HOST="$(uname -m)"
if [ "${UNIVERSAL:-1}" = "1" ]; then
  if [ "$HOST" = "arm64" ]; then TARGETS="arm64 x86_64"; else TARGETS="x86_64 arm64"; fi
else
  TARGETS="$HOST"
fi

BINS=""
for a in $TARGETS; do
  OUT="$BUILD/ChatGPTQuota-$a"
  echo "==> compiling $a (macOS 14.0)"
  if swiftc -O -swift-version 5 -target "$a-apple-macos14.0" \
      Sources/*.swift -o "$OUT" \
      -framework AppKit -framework SwiftUI -framework Carbon -framework UserNotifications -framework CryptoKit; then
    BINS="$BINS $OUT"
  else
    echo "!! $a build failed"
  fi
done
BINS="$(echo $BINS)"
if [ -z "$BINS" ]; then
  echo "!! build failed"
  exit 1
fi
COUNT="$(echo "$BINS" | wc -w | tr -d ' ')"
if [ "$COUNT" -ge 2 ]; then
  lipo -create $BINS -output "$APP/Contents/MacOS/ChatGPTQuota"
  echo "==> universal binary: $(lipo -archs "$APP/Contents/MacOS/ChatGPTQuota")"
else
  cp $BINS "$APP/Contents/MacOS/ChatGPTQuota"
  echo "==> single-arch binary: $BINS"
fi
chmod +x "$APP/Contents/MacOS/ChatGPTQuota"

cp Resources/Info.plist "$APP/Contents/Info.plist"
cp Resources/Report.html "$APP/Contents/Resources/Report.html"

if [ -f Resources/icon_512.png ]; then
  ICONSET="$BUILD/AppIcon.iconset"
  mkdir -p "$ICONSET"
  for sz in 16 32 128 256 512; do
    sips -z $sz $sz Resources/icon_512.png --out "$ICONSET/icon_${sz}x${sz}.png" >/dev/null
    sips -z $((sz*2)) $((sz*2)) Resources/icon_512.png --out "$ICONSET/icon_${sz}x${sz}@2x.png" >/dev/null
  done
  iconutil -c icns "$ICONSET" -o "$APP/Contents/Resources/AppIcon.icns"
fi

if /usr/bin/codesign --force --deep --sign - "$APP"; then
  echo "==> ad-hoc signed"
else
  echo "!! codesign failed"
  exit 1
fi
touch "$APP"
echo "==> built $APP"
