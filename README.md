# ScamStylus

**ScamStylus** verwandelt ein älteres Lenovo-Detachable-Tablet unter **Linux Mint XFCE** in ein latenzarmes Grafiktablett (inkl. Druckempfindlichkeit, Neigung, Hover, Stift-Tasten, Radierer und automatischer Touch-Sperre) für einen **Windows 10/11 Main-PC**.

---

## Architektur-Überblick

* **`ScamStylus.Core`**: Gemeinsame .NET-10-Bibliothek für zero-allocation UDP-Stiftpakete (Port `48102`), TCP-Videostream-Framing (Port `48103`), TCP-Steuerkanal (Port `48101`), automatische UDP-Subnetz-Erkennung (Port `48100`) und Rotations-/Monitormathematik.
* **`ScamStylus.Host.Windows`**: Native Avalonia-UI-Desktop-App im Dark-Mode-Fluent-Design (`#18181B` / `#27272A` / `#38BDF8`) mit System-Tray, DXGI Desktop Duplication, GPU BGRA→NV12 (`ID3D11VideoProcessor`), Hardware-H.264-Encoding (Windows Media Foundation inkl. Software-MFT-Fallback) und nativer `InjectSyntheticPointerInput` (`PT_PEN` / Windows Ink)-Stift-Injektion.
* **`ScamStylus.Client.Linux`**: Native Avalonia-UI-Vollbild-App mit XFCE-System-Tray, direktem `evdev`-Stylus-Capture, exklusiver `EVIOCGRAB`-Touchscreen-Sperre (inkl. XInput2-Fallback), `libavcodec`-VA-API-Hardware-Decoding (`libscamstylus_native.so`) und energiesparendem `#000000`-Black-Screen-Modus.

---

## Systemabhängigkeiten & bekannte Einschränkungen

### 1. USB-Netzwerk (USB-A auf USB-C) vs. LAN/WLAN
* **Hardware-Voraussetzung:** Direktes USB-Netzwerk über ein passives USB-A-auf-USB-C-Kabel funktioniert nur, wenn das Lenovo-Tablet einen aktiven **USB Device Controller (`xDCI` / `dwc3-pci`)** unter `/sys/class/udc/` im Kernel freigibt. Viele x86-Tablets sperren diesen Modus im UEFI/ACPI.
* **Protokollwahl unter Windows:** Statt klassischem `g_ether` (CDC-ECM, unter Windows ohne Treiber nicht unterstützt) richtet `packaging/linux/setup-usb-gadget.sh` **USB CDC-NCM** ein (natives Plug-and-Play unter Windows 11 via `UsbNcm.sys`) – mit optionalem `--legacy-rndis`-Schalter für ältere Windows-10-Builds.
* **Automatischer Fallback:** Ist kein UDC vorhanden, zeigt `setup-usb-gadget.sh` eine klare Diagnose. ScamStylus verbindet sich automatisch per UDP-Broadcast über **LAN, 5-GHz-WLAN/Hotspot oder USB-Ethernet-Adapter**.

```bash
# Optional auf dem Linux-Mint-Tablet ausführen:
sudo /usr/lib/scamstylus/setup-usb-gadget.sh
# Für ältere Windows-10-Systeme ohne CDC-NCM:
sudo /usr/lib/scamstylus/setup-usb-gadget.sh --legacy-rndis
```

### 2. Stift-Kompatibilität unter Windows (Photoshop, Krita, Clip Studio Paint)
ScamStylus nutzt **`InjectSyntheticPointerInput` (`PT_PEN`)** über **Windows Ink (`WM_POINTER`)** (treiberlos, kein unsignierter Kernel-Treiber nötig):
* **Adobe Photoshop:** Funktioniert direkt mit Standardeinstellung (Windows Ink / kein `UseSystemStylus 0` in `PSUserConfig.txt`).
* **Krita:** *Einstellungen → Krita einrichten → Tablett-Einstellungen → Windows 8+ Pointer Input (Windows Ink)*.
* **Clip Studio Paint:** *Datei → Präferenzen → Tablett → Tablet PC*.
* **UIPI-Hinweis:** Läuft Photoshop/Krita „Als Administrator“, blockiert Windows Sicherheits-bedingt Eingaben eines nicht-erhöhten Host-Prozesses. ScamStylus Host erkennt dies und zeigt einen Warnhinweis im Header an.

### 3. Linux-Voraussetzungen
* Bei Installation des `.deb`-Pakets (`sudo apt install ./scamstylus-client_*.deb`) werden `udev`-Regeln (`/etc/udev/rules.d/99-scamstylus-input.rules`), XFCE-Autostart, Desktop-Verknüpfung und die native VA-API/XInput2-Bibliothek automatisch eingerichtet.
* Falls das Tablet nach Paketinstallation neu gestartet wird (oder `sudo udevadm trigger`), stehen volle `evdev`-Subpixel-Auflösung und `EVIOCGRAB`-Touchsperre ohne Root-Rechte zur Verfügung.
* **Tastenkürzel & Touch-als-Stift am Tablet:** `Strg+Alt+T` (Touch aktivieren & als Stifteingabe senden ein/aus), `Strg+Alt+L` (Touch-Sperre lokal umschalten), `Strg+Alt+F` (in Tray minimieren & Touch freigeben), `Strg+Alt+Q` (beenden).
* **Windows-Firewall-Hinweis:** Stelle sicher, dass unter Windows die Ports UDP `48100`/`48102` und TCP `48101`/`48103` für `ScamStylus.Host.exe` (auch für *Öffentliche Netzwerke*) freigegeben sind.

### 4. Lenovo Miix 320 & WLAN-Latenz-Optimierungen
* **Hardware-VA-API (Cherry Trail):** Der Intel Atom x5-Z8350 (HD Graphics 400) benötigt unter Linux Mint den Legacy-Treiber **`i965-va-driver`** (wird vom `.deb` empfohlen und beim Start über `LIBVA_DRIVER_NAME=i965` automatisch gewählt). Prüfe auf dem Tablet mit `vainfo`, ob H.264-Decoding aktiv ist.
* **WLAN-Energiesparmodus deaktiviert:** Das `.deb`-Paket installiert `/etc/NetworkManager/conf.d/99-scamstylus-wifi-lowlatency.conf` (`wifi.powersave = 2`) und `/etc/modprobe.d/scamstylus-iwlwifi.conf` (`power_save=0 uapsd_disable=1` für den Intel AC-3165-Adapter), um 40–150 ms Jitter-Spitzen zu verhindern.
* **Protokoll- & Stream-Tuning:**
  * **WLAN-Turbo-Skalierung (Standard aktiv):** Der Windows Host skaliert den Stream per GPU (`ID3D11VideoProcessor`) auf die native Tablet-Auflösung (z. B. `1280×720` für das Miix 320 statt `2560×1440`), erzwingt `0` B-Frames im Media-Foundation-Encoder, überspringt statische Desktop-Frames und nutzt unter Linux `FF_THREAD_SLICE` + `TCP_QUICKACK` + `64 KB` TCP-Puffer gegen Bufferbloat.
  * **WMM QoS & Edge-Redundanz:** Stift-UDP-Pakete erhalten DSCP `EF` (`AC_VO`), Video-TCP DSCP `AF41` (`AC_VI`), und kritische Stift-Übergänge (`Pen Down` / `Pen Up` / `Hover`) werden doppelt gesendet und empfängerseitig per Sequenznummer dedupliziert.
  * **Praxis-Tipp:** Nutze für minimale Latenz entweder das **5-GHz-WLAN** (Intel AC 3165 unterstützt 802.11ac) oder aktiviere am Windows-PC einen **5-GHz-Mobilen Hotspot**, mit dem sich das Miix 320 direkt verbindet (1 Hop ohne Router-Umweg).

---

## Lokale Build- & Paket-Befehle

```bash
# Unit-Tests ausführen
dotnet test tests/ScamStylus.Core.Tests/ScamStylus.Core.Tests.csproj -c Release

# Linux .deb bauen (benötigt gcc, pkg-config, dpkg-dev, libavcodec-dev, libavutil-dev, libswscale-dev, libx11-dev, libxi-dev)
chmod +x packaging/linux/build-deb.sh
./packaging/linux/build-deb.sh
```

Auf Windows (`win-x64`):
```powershell
dotnet publish src/ScamStylus.Host.Windows/ScamStylus.Host.Windows.csproj -c Release -r win-x64 --self-contained true -o publish/win-x64
dotnet build packaging/windows/ScamStylus.Setup.wixproj -c Release -p:PublishDir=..\..\publish\win-x64
```
