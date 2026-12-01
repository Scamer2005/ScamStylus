#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
VERSION="1.0.0"
ARCH="amd64"
PKG_NAME="scamstylus-client"
STAGE_DIR="$ROOT_DIR/publish/deb-stage"
OUT_DEB="$ROOT_DIR/publish/${PKG_NAME}_${VERSION}_${ARCH}.deb"

echo "[ScamStylus] Bereinige Staging-Verzeichnis..."
rm -rf "$STAGE_DIR"
mkdir -p \
  "$STAGE_DIR/DEBIAN" \
  "$STAGE_DIR/opt/scamstylus" \
  "$STAGE_DIR/usr/bin" \
  "$STAGE_DIR/usr/share/applications" \
  "$STAGE_DIR/etc/xdg/autostart" \
  "$STAGE_DIR/etc/udev/rules.d" \
  "$STAGE_DIR/etc/NetworkManager/conf.d" \
  "$STAGE_DIR/etc/modprobe.d" \
  "$STAGE_DIR/usr/lib/scamstylus"

echo "[ScamStylus] Kompiliere libscamstylus_native.so (FFmpeg VA-API + XInput2)..."
gcc -O2 -shared -fPIC \
  "$ROOT_DIR/src/ScamStylus.Client.Linux/Native/scamstylus_native.c" \
  -o "$STAGE_DIR/opt/scamstylus/libscamstylus_native.so" \
  $(pkg-config --cflags --libs libavcodec libavutil libswscale x11 xi)

echo "[ScamStylus] Veröffentliche ScamStylus.Client (.NET 10 self-contained linux-x64)..."
dotnet publish "$ROOT_DIR/src/ScamStylus.Client.Linux/ScamStylus.Client.Linux.csproj" \
  -c Release \
  -r linux-x64 \
  --self-contained true \
  -p:PublishSingleFile=false \
  -o "$STAGE_DIR/opt/scamstylus"

cat > "$STAGE_DIR/usr/bin/scamstylus-client" << 'EOF'
#!/usr/bin/env bash
export LD_LIBRARY_PATH="/opt/scamstylus:${LD_LIBRARY_PATH:-}"

# Lenovo Miix 320 (Intel Atom x5-Z8350 / Cherry Trail HD Graphics 400, PCI IDs 0x22b0/0x22b1)
# benötigt den Legacy-Treiber i965 statt intel-media-va-driver (iHD) für Hardware-VA-API.
if [[ -z "${LIBVA_DRIVER_NAME:-}" ]]; then
  for dev_file in /sys/class/drm/card*/device/device; do
    if [[ -r "$dev_file" ]]; then
      pci_id="$(cat "$dev_file" 2>/dev/null || true)"
      if [[ "$pci_id" == "0x22b0" || "$pci_id" == "0x22b1" ]]; then
        if [[ -f /usr/lib/x86_64-linux-gnu/dri/i965_drv_video.so || -f /usr/lib/dri/i965_drv_video.so ]]; then
          export LIBVA_DRIVER_NAME="i965"
        fi
        break
      fi
    fi
  done
fi

exec /opt/scamstylus/ScamStylus.Client "$@"
EOF
chmod 0755 "$STAGE_DIR/usr/bin/scamstylus-client"

cp "$ROOT_DIR/packaging/linux/scamstylus-client.desktop" \
   "$STAGE_DIR/usr/share/applications/scamstylus-client.desktop"
cp "$ROOT_DIR/packaging/linux/scamstylus-client-autostart.desktop" \
   "$STAGE_DIR/etc/xdg/autostart/scamstylus-client.desktop"
cp "$ROOT_DIR/packaging/linux/99-scamstylus-input.rules" \
   "$STAGE_DIR/etc/udev/rules.d/99-scamstylus-input.rules"
cp "$ROOT_DIR/packaging/linux/99-scamstylus-wifi-lowlatency.conf" \
   "$STAGE_DIR/etc/NetworkManager/conf.d/99-scamstylus-wifi-lowlatency.conf"
cp "$ROOT_DIR/packaging/linux/scamstylus-iwlwifi.conf" \
   "$STAGE_DIR/etc/modprobe.d/scamstylus-iwlwifi.conf"
cp "$ROOT_DIR/packaging/linux/setup-usb-gadget.sh" \
   "$STAGE_DIR/usr/lib/scamstylus/setup-usb-gadget.sh"
chmod 0755 "$STAGE_DIR/usr/lib/scamstylus/setup-usb-gadget.sh"

# Ermittle dynamisch exakte FFmpeg/X11-Shared-Library-Abhängigkeiten der Ziel-Distro
SHLIBS_DEP=""
if command -v dpkg-shlibdeps >/dev/null 2>&1; then
  mkdir -p "$STAGE_DIR/debian"
  touch "$STAGE_DIR/debian/control"
  pushd "$STAGE_DIR" >/dev/null
  SHLIBS_DEP="$(dpkg-shlibdeps -O "$STAGE_DIR/opt/scamstylus/libscamstylus_native.so" 2>/dev/null | sed 's/^shlibs:Depends=//')"
  popd >/dev/null
  rm -rf "$STAGE_DIR/debian"
fi

if [[ -z "$SHLIBS_DEP" ]]; then
  SHLIBS_DEP="libavcodec60 | libavcodec58 | libavcodec61 | libavcodec-extra, libavutil58 | libavutil56 | libavutil59, libswscale7 | libswscale5 | libswscale8, libx11-6, libxi6"
fi

cat > "$STAGE_DIR/DEBIAN/control" << EOF
Package: $PKG_NAME
Version: $VERSION
Section: graphics
Priority: optional
Architecture: $ARCH
Maintainer: ScamStylus Contributors <dev@scamstylus.local>
Depends: $SHLIBS_DEP, libicu74 | libicu72 | libicu70 | libicu67, xinput, udev
Recommends: i965-va-driver, va-driver-all, mesa-va-drivers
Description: ScamStylus Linux Tablet Client
 Verwandelt ein Linux-Tablet mit aktivem Stylus in ein latenzarmes
 Grafiktablett fuer Windows 10/11 (ScamStylus Host) inkl. Touch-Sperre,
 Hardware-VA-API-Videostreaming, WLAN-Low-Latency-Tuning und Black-Screen-Modus.
EOF

cat > "$STAGE_DIR/DEBIAN/postinst" << 'EOF'
#!/usr/bin/env bash
set -e
if command -v udevadm >/dev/null 2>&1; then
  udevadm control --reload-rules || true
  udevadm trigger --subsystem-match=input || true
fi
if command -v systemctl >/dev/null 2>&1; then
  systemctl reload NetworkManager || true
fi
if command -v iw >/dev/null 2>&1; then
  for iface in $(iw dev 2>/dev/null | awk '$1=="Interface"{print $2}'); do
    iw dev "$iface" set power_save off || true
  done
fi
exit 0
EOF
chmod 0755 "$STAGE_DIR/DEBIAN/postinst"

mkdir -p "$(dirname "$OUT_DEB")"
dpkg-deb --root-owner-group --build "$STAGE_DIR" "$OUT_DEB"
echo "[ScamStylus] .deb Paket erstellt: $OUT_DEB"
