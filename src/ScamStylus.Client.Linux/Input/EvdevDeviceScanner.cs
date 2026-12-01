using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;
using ScamStylus.Core.Models;

namespace ScamStylus.Client.Linux.Input;

public sealed record EvdevDeviceDescriptor(
    string DevicePath,
    string Name,
    bool IsStylus,
    bool IsTouchscreen,
    bool IsCombinedTouchAndPen,
    LinuxEvdevInterop.InputAbsInfo AbsX,
    LinuxEvdevInterop.InputAbsInfo AbsY,
    LinuxEvdevInterop.InputAbsInfo AbsPressure,
    LinuxEvdevInterop.InputAbsInfo AbsTiltX,
    LinuxEvdevInterop.InputAbsInfo AbsTiltY,
    bool HasPressure,
    bool HasTilt,
    bool HasHover,
    bool HasEraser,
    bool HasBarrelButtons);

public sealed record EvdevScanResult(
    EvdevDeviceDescriptor? StylusDevice,
    EvdevDeviceDescriptor? TouchDevice,
    bool PermissionDenied);

public static unsafe class EvdevDeviceScanner
{
    public static EvdevScanResult ScanDevices(ILogger logger)
    {
        if (!OperatingSystem.IsLinux())
        {
            return new EvdevScanResult(null, null, false);
        }

        EvdevDeviceDescriptor? bestStylus = null;
        EvdevDeviceDescriptor? bestTouch = null;
        bool permissionDenied = false;

        string[] paths;
        try
        {
            paths = Directory.Exists("/dev/input")
                ? Directory.GetFiles("/dev/input", "event*")
                    .OrderBy(p => p, StringComparer.Ordinal)
                    .ToArray()
                : Array.Empty<string>();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to enumerate /dev/input.");
            return new EvdevScanResult(null, null, true);
        }

        foreach (string path in paths)
        {
            int fd = LinuxEvdevInterop.Open(path, LinuxEvdevInterop.O_RDONLY | LinuxEvdevInterop.O_NONBLOCK);
            if (fd < 0)
            {
                int err = Marshal.GetLastPInvokeError();
                if (err is 13 or 1) // EACCES / EPERM
                {
                    permissionDenied = true;
                }
                continue;
            }

            try
            {
                EvdevDeviceDescriptor? desc = InspectDevice(fd, path);
                if (desc is null)
                {
                    continue;
                }

                if (desc.IsStylus && bestStylus is null)
                {
                    bestStylus = desc;
                    logger.LogInformation(
                        "Found Stylus evdev: {Name} ({Path}), Pressure={HasP}, Tilt={HasT}, CombinedTouch={Combined}",
                        desc.Name, desc.DevicePath, desc.HasPressure, desc.HasTilt, desc.IsCombinedTouchAndPen);
                }

                if (desc.IsTouchscreen && bestTouch is null)
                {
                    bestTouch = desc;
                    logger.LogInformation("Found Touchscreen evdev: {Name} ({Path})", desc.Name, desc.DevicePath);
                }
            }
            finally
            {
                LinuxEvdevInterop.Close(fd);
            }
        }

        return new EvdevScanResult(bestStylus, bestTouch, permissionDenied && bestStylus is null);
    }

    public static StylusCapabilities ToCapabilities(EvdevScanResult scan)
    {
        if (scan.StylusDevice is null)
        {
            return new StylusCapabilities
            {
                DeviceName = "Avalonia Pointer Fallback",
                InputBackend = scan.PermissionDenied ? "X11/Avalonia (udev fehlt)" : "X11/Avalonia",
                TouchDeviceFound = scan.TouchDevice is not null,
                TouchDeviceName = scan.TouchDevice?.Name
            };
        }

        EvdevDeviceDescriptor s = scan.StylusDevice;
        return new StylusCapabilities
        {
            DeviceName = s.Name,
            MaxX = Math.Max(1, s.AbsX.Maximum),
            MaxY = Math.Max(1, s.AbsY.Maximum),
            MaxPressure = s.HasPressure ? Math.Max(1, s.AbsPressure.Maximum) : 1024,
            SupportsPressure = s.HasPressure,
            SupportsTilt = s.HasTilt,
            SupportsHover = s.HasHover,
            SupportsEraser = s.HasEraser,
            SupportsBarrelButtons = s.HasBarrelButtons,
            TouchDeviceFound = scan.TouchDevice is not null,
            TouchDeviceName = scan.TouchDevice?.Name,
            InputBackend = "Linux evdev"
        };
    }

    private static EvdevDeviceDescriptor? InspectDevice(int fd, string path)
    {
        byte[] nameBytes = new byte[256];
        fixed (byte* pName = nameBytes)
        {
            int rc = LinuxEvdevInterop.IoctlPtr(fd, LinuxEvdevInterop.EviocgName(nameBytes.Length), pName);
            if (rc < 0)
            {
                return null;
            }
        }

        int nullIdx = Array.IndexOf(nameBytes, (byte)0);
        string name = Encoding.UTF8.GetString(nameBytes, 0, nullIdx >= 0 ? nullIdx : nameBytes.Length).Trim();

        byte[] evBits = new byte[8];
        byte[] absBits = new byte[(LinuxEvdevInterop.ABS_MAX / 8) + 2];
        byte[] keyBits = new byte[(LinuxEvdevInterop.KEY_MAX / 8) + 2];
        byte[] propBits = new byte[4];

        fixed (byte* pEv = evBits)
        fixed (byte* pAbs = absBits)
        fixed (byte* pKey = keyBits)
        fixed (byte* pProp = propBits)
        {
            if (LinuxEvdevInterop.IoctlPtr(fd, LinuxEvdevInterop.EviocgBit(0, evBits.Length), pEv) < 0)
            {
                return null;
            }

            if (LinuxEvdevInterop.TestBit(evBits, LinuxEvdevInterop.EV_ABS))
            {
                _ = LinuxEvdevInterop.IoctlPtr(fd, LinuxEvdevInterop.EviocgBit((byte)LinuxEvdevInterop.EV_ABS, absBits.Length), pAbs);
            }

            if (LinuxEvdevInterop.TestBit(evBits, LinuxEvdevInterop.EV_KEY))
            {
                _ = LinuxEvdevInterop.IoctlPtr(fd, LinuxEvdevInterop.EviocgBit((byte)LinuxEvdevInterop.EV_KEY, keyBits.Length), pKey);
            }

            _ = LinuxEvdevInterop.IoctlPtr(fd, LinuxEvdevInterop.EviocgProp(propBits.Length), pProp);
        }

        bool hasAbsXY = LinuxEvdevInterop.TestBit(absBits, LinuxEvdevInterop.ABS_X) &&
                        LinuxEvdevInterop.TestBit(absBits, LinuxEvdevInterop.ABS_Y);
        bool hasMtXY = LinuxEvdevInterop.TestBit(absBits, LinuxEvdevInterop.ABS_MT_POSITION_X) &&
                       LinuxEvdevInterop.TestBit(absBits, LinuxEvdevInterop.ABS_MT_POSITION_Y);

        bool hasPenTool = LinuxEvdevInterop.TestBit(keyBits, LinuxEvdevInterop.BTN_TOOL_PEN);
        bool hasFingerTool = LinuxEvdevInterop.TestBit(keyBits, LinuxEvdevInterop.BTN_TOOL_FINGER);
        bool hasTouch = LinuxEvdevInterop.TestBit(keyBits, LinuxEvdevInterop.BTN_TOUCH);
        bool isDirect = LinuxEvdevInterop.TestBit(propBits, LinuxEvdevInterop.INPUT_PROP_DIRECT);
        bool isPointerPad = LinuxEvdevInterop.TestBit(propBits, LinuxEvdevInterop.INPUT_PROP_POINTER);

        bool isStylus = hasPenTool && hasAbsXY;

        // Important: Ignore touchpads (INPUT_PROP_POINTER) so laptop trackpads remain usable
        bool isTouchscreen = !isPointerPad && (isDirect || name.Contains("touch", StringComparison.OrdinalIgnoreCase)) &&
                             (hasMtXY || (hasFingerTool && hasTouch && hasAbsXY)) &&
                             !name.Contains("touchpad", StringComparison.OrdinalIgnoreCase);

        if (!isStylus && !isTouchscreen)
        {
            return null;
        }

        var absX = ReadAbsInfo(fd, LinuxEvdevInterop.ABS_X);
        var absY = ReadAbsInfo(fd, LinuxEvdevInterop.ABS_Y);
        bool hasPressure = LinuxEvdevInterop.TestBit(absBits, LinuxEvdevInterop.ABS_PRESSURE);
        var absPressure = hasPressure ? ReadAbsInfo(fd, LinuxEvdevInterop.ABS_PRESSURE) : default;
        bool hasTilt = LinuxEvdevInterop.TestBit(absBits, LinuxEvdevInterop.ABS_TILT_X) &&
                       LinuxEvdevInterop.TestBit(absBits, LinuxEvdevInterop.ABS_TILT_Y);
        var absTiltX = hasTilt ? ReadAbsInfo(fd, LinuxEvdevInterop.ABS_TILT_X) : default;
        var absTiltY = hasTilt ? ReadAbsInfo(fd, LinuxEvdevInterop.ABS_TILT_Y) : default;

        bool hasEraser = LinuxEvdevInterop.TestBit(keyBits, LinuxEvdevInterop.BTN_TOOL_RUBBER);
        bool hasBarrel = LinuxEvdevInterop.TestBit(keyBits, LinuxEvdevInterop.BTN_STYLUS) ||
                         LinuxEvdevInterop.TestBit(keyBits, LinuxEvdevInterop.BTN_STYLUS2);

        return new EvdevDeviceDescriptor(
            DevicePath: path,
            Name: name,
            IsStylus: isStylus,
            IsTouchscreen: isTouchscreen,
            IsCombinedTouchAndPen: isStylus && (hasFingerTool || hasMtXY),
            AbsX: absX,
            AbsY: absY,
            AbsPressure: absPressure,
            AbsTiltX: absTiltX,
            AbsTiltY: absTiltY,
            HasPressure: hasPressure,
            HasTilt: hasTilt,
            HasHover: hasPenTool,
            HasEraser: hasEraser,
            HasBarrelButtons: hasBarrel);
    }

    private static LinuxEvdevInterop.InputAbsInfo ReadAbsInfo(int fd, ushort axis)
    {
        LinuxEvdevInterop.InputAbsInfo info = default;
        LinuxEvdevInterop.IoctlPtr(fd, LinuxEvdevInterop.EviocgAbs((byte)axis), &info);
        return info;
    }
}
