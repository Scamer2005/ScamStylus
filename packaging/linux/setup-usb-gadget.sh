#!/usr/bin/env bash
set -euo pipefail

# ScamStylus USB Gadget Setup (Linux Mint / Debian / Ubuntu)
# Konfiguriert USB CDC-NCM (Windows 11 Plug-and-Play) oder optional --legacy-rndis (Windows 10).
# Fällt sauber mit klarer Diagnose zurück, falls das Tablet keinen USB Device Controller (xDCI / UDC) besitzt.

GADGET_DIR="/sys/kernel/config/usb_gadget/scamstylus"
MODE="ncm"
IFACE_IP="172.31.66.2/30"

if [[ "${1:-}" == "--legacy-rndis" ]]; then
  MODE="rndis"
elif [[ "${1:-}" == "--stop" ]]; then
  if [[ -d "$GADGET_DIR" ]]; then
    echo "" > "$GADGET_DIR/UDC" 2>/dev/null || true
    rm -f "$GADGET_DIR/configs/c.1/"*.usb0 2>/dev/null || true
    rmdir "$GADGET_DIR/configs/c.1/strings/0x409" "$GADGET_DIR/configs/c.1" 2>/dev/null || true
    rmdir "$GADGET_DIR/functions/"*.usb0 2>/dev/null || true
    rmdir "$GADGET_DIR/strings/0x409" "$GADGET_DIR" 2>/dev/null || true
    echo "[ScamStylus] USB-Gadget gestoppt und entfernt."
  fi
  exit 0
fi

if [[ $EUID -ne 0 ]]; then
  echo "Fehler: Bitte mit sudo ausführen: sudo $0 [--legacy-rndis|--stop]" >&2
  exit 1
fi

echo "[ScamStylus] Lade Kernel-Module für USB-Device-Mode (dwc3 / libcomposite)..."
modprobe dwc3 2>/dev/null || true
modprobe dwc3-pci 2>/dev/null || true
modprobe libcomposite 2>/dev/null || true

# Optional: Dual-Role-Port explizit auf 'device' umschalten, falls unterstützt
for role_file in /sys/class/usb_role/*/role; do
  if [[ -w "$role_file" ]]; then
    echo "device" > "$role_file" 2>/dev/null || true
  fi
done

UDC_NAME="$(ls /sys/class/udc 2>/dev/null | head -n 1 || true)"
if [[ -z "$UDC_NAME" ]]; then
  echo ""
  echo "========================================================================"
  echo "[ScamStylus] KEIN USB Device Controller (/sys/class/udc) gefunden!"
  echo "========================================================================"
  echo "Dein Lenovo-Tablet besitzt am USB-C-Port entweder nur einen reinen"
  echo "USB-Host-Controller (xHCI) oder der xDCI-Controller ist im BIOS/UEFI"
  echo "gesperrt. Ein passives USB-A-auf-USB-C-Kabel zwischen zwei USB-Hosts"
  echo "kann hardwarebedingt keine Netzwerkverbindung herstellen."
  echo ""
  echo "Empfohlene Alternativen (funktionieren ohne Konfiguration):"
  echo "  1. WLAN / 5-GHz-Hotspot am Windows-PC aktivieren und Tablet verbinden."
  echo "  2. Kabelgebunden: Zwei USB-Ethernet-Adapter + kurzes Patchkabel"
  echo "     oder USB-C-Ethernet-Dongle am Tablet."
  echo "ScamStylus erkennt Host & Client über LAN/WLAN automatisch per Broadcast."
  exit 2
fi

echo "[ScamStylus] UDC gefunden: $UDC_NAME (Protokoll: $MODE)"
mountpoint -q /sys/kernel/config || mount -t configfs none /sys/kernel/config

if [[ -d "$GADGET_DIR" ]]; then
  echo "" > "$GADGET_DIR/UDC" 2>/dev/null || true
else
  mkdir -p "$GADGET_DIR"
fi

cd "$GADGET_DIR"
echo 0x1d6b > idVendor   # Linux Foundation
echo 0x0104 > idProduct  # Multifunction Composite Gadget
echo 0x0100 > bcdDevice
echo 0x0200 > bcdUSB

mkdir -p strings/0x409
echo "SCAMSTYLUS-001" > strings/0x409/serialnumber
echo "ScamStylus" > strings/0x409/manufacturer
echo "ScamStylus USB Network" > strings/0x409/product

mkdir -p configs/c.1/strings/0x409
echo "ScamStylus USB Network Config" > configs/c.1/strings/0x409/configuration
echo 250 > configs/c.1/MaxPower

if [[ "$MODE" == "rndis" ]]; then
  echo 0xEF > bDeviceClass
  echo 0x02 > bDeviceSubClass
  echo 0x01 > bDeviceProtocol
  mkdir -p os_desc
  echo 1 > os_desc/use
  echo 0xcd > os_desc/b_vendor_code
  echo "MSFT100" > os_desc/qw_sign
  mkdir -p functions/rndis.usb0
  echo "02:53:43:41:4D:01" > functions/rndis.usb0/dev_addr
  echo "02:53:43:41:4D:02" > functions/rndis.usb0/host_addr
  ln -sf functions/rndis.usb0 configs/c.1/
  ln -sf configs/c.1 os_desc/
else
  mkdir -p functions/ncm.usb0
  echo "02:53:43:41:4D:01" > functions/ncm.usb0/dev_addr
  echo "02:53:43:41:4D:02" > functions/ncm.usb0/host_addr
  ln -sf functions/ncm.usb0 configs/c.1/
fi

echo "$UDC_NAME" > UDC
sleep 1

USB_IFACE="usb0"
if ip link show "$USB_IFACE" >/dev/null 2>&1; then
  ip addr flush dev "$USB_IFACE" || true
  ip addr add "$IFACE_IP" dev "$USB_IFACE"
  ip link set "$USB_IFACE" up
  echo "[ScamStylus] Schnittstelle $USB_IFACE aktiv auf $IFACE_IP."
  if command -v dnsmasq >/dev/null 2>&1; then
    pkill -f "dnsmasq.*$USB_IFACE" 2>/dev/null || true
    dnsmasq --interface="$USB_IFACE" --bind-interfaces \
            --dhcp-range=172.31.66.1,172.31.66.1,255.255.255.252,1h \
            --no-resolv --pid-file="/run/scamstylus-dnsmasq.pid"
    echo "[ScamStylus] DHCP-Server für Windows-Host (172.31.66.1) auf $USB_IFACE gestartet."
  else
    echo "[ScamStylus] Hinweis: Installiere 'dnsmasq' (optional), damit Windows automatisch 172.31.66.1 per DHCP erhält,"
    echo "             oder konfiguriere auf dem Windows-USB-Adapter statisch 172.31.66.1 / 255.255.255.252."
  fi
else
  echo "[ScamStylus] Warnung: usb0 noch nicht sichtbar. Prüfe dmesg nach USB-Verbindung."
fi
