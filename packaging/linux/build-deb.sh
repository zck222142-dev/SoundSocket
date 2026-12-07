#!/usr/bin/env bash
# Builds SoundSocket-linux-x64.deb from a published Linux build.
# Usage: packaging/linux/build-deb.sh <version> <publish-folder> <output.deb>
set -euo pipefail

VERSION="${1//-/\~}"
PUBLISH="$2"
OUT="$3"
HERE="$(cd "$(dirname "$0")" && pwd)"
ROOT="$(cd "$HERE/../.." && pwd)"
PKG="$(mktemp -d)/soundsocket"

mkdir -p "$PKG/DEBIAN" "$PKG/opt/soundsocket" "$PKG/usr/bin" \
         "$PKG/usr/share/applications" "$PKG/usr/share/icons/hicolor/256x256/apps" \
         "$PKG/usr/share/icons/hicolor/scalable/apps"

# App files
cp -a "$PUBLISH/." "$PKG/opt/soundsocket/"
chmod 755 "$PKG/opt/soundsocket/SoundSocket"
ln -s /opt/soundsocket/SoundSocket "$PKG/usr/bin/soundsocket"

# Menu entry + icon
cp "$HERE/soundsocket.desktop" "$PKG/usr/share/applications/soundsocket.desktop"
cp "$ROOT/assets/icon-256.png" "$PKG/usr/share/icons/hicolor/256x256/apps/soundsocket.png"
cp "$ROOT/src/SoundSocket/wwwroot/icon.svg" "$PKG/usr/share/icons/hicolor/scalable/apps/soundsocket.svg"

SIZE_KB="$(du -sk "$PKG" | cut -f1)"
cat > "$PKG/DEBIAN/control" <<EOF
Package: soundsocket
Version: $VERSION
Section: sound
Priority: optional
Architecture: amd64
Installed-Size: $SIZE_KB
Depends: libc6, libpulse0, pulseaudio-utils, libssl3 | libssl3t64 | libssl1.1
Maintainer: zck222142-dev <zck222142-dev@users.noreply.github.com>
Homepage: https://github.com/zck222142-dev/soundsocket
Description: Send any audio anywhere on your PC
 SoundSocket routes audio from any input (microphones, speaker capture)
 to any output, with a noise gate, equalizer and compressor on every node,
 a recorder, hotkeys, virtual devices and one-press updates.
EOF

cat > "$PKG/DEBIAN/postinst" <<'EOF'
#!/bin/sh
set -e
command -v update-desktop-database >/dev/null 2>&1 && update-desktop-database -q /usr/share/applications || true
command -v gtk-update-icon-cache >/dev/null 2>&1 && gtk-update-icon-cache -q -t -f /usr/share/icons/hicolor || true
exit 0
EOF
cp "$PKG/DEBIAN/postinst" "$PKG/DEBIAN/postrm"
chmod 755 "$PKG/DEBIAN/postinst" "$PKG/DEBIAN/postrm"

dpkg-deb --build --root-owner-group "$PKG" "$OUT"
echo "Built $OUT"
