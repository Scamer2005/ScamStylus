using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using ScamStylus.Core.Math;
using ScamStylus.Core.Models;
using ScamStylus.Core.Protocol;

namespace ScamStylus.Host.Windows.Input;

/// <summary>
/// Injects Windows Ink (WM_POINTER / PT_PEN) pen frames via CreateSyntheticPointerDevice
/// and InjectSyntheticPointerInput with strict hover/down/update/up state transitions.
/// </summary>
public sealed unsafe partial class SyntheticPenInjector : IPenInputInjector
{
    private const uint PT_PEN = 3;
    private const uint POINTER_FEEDBACK_INDIRECT = 2;

    private const uint POINTER_FLAG_NONE = 0x00000000;
    private const uint POINTER_FLAG_INRANGE = 0x00000002;
    private const uint POINTER_FLAG_INCONTACT = 0x00000004;
    private const uint POINTER_FLAG_FIRSTBUTTON = 0x00000010;
    private const uint POINTER_FLAG_SECONDBUTTON = 0x00000020;
    private const uint POINTER_FLAG_DOWN = 0x00010000;
    private const uint POINTER_FLAG_UPDATE = 0x00020000;
    private const uint POINTER_FLAG_UP = 0x00040000;

    private const uint PEN_FLAG_NONE = 0x00000000;
    private const uint PEN_FLAG_BARREL = 0x00000001;
    private const uint PEN_FLAG_INVERTED = 0x00000002;
    private const uint PEN_FLAG_ERASER = 0x00000004;

    private const uint PEN_MASK_PRESSURE = 0x00000001;
    private const uint PEN_MASK_ROTATION = 0x00000002;
    private const uint PEN_MASK_TILT_X = 0x00000004;
    private const uint PEN_MASK_TILT_Y = 0x00000008;

    private static readonly nint DpiAwarenessContextPerMonitorAwareV2 = new(-4);

    private readonly ILogger<SyntheticPenInjector> _logger;
    private readonly object _sync = new();

    private nint _deviceHandle;
    private bool _wasInRange;
    private bool _wasInContact;
    private MappedStylusPoint _lastPoint;
    private long _lastUipiCheckTicks;

    public bool IsInitialized => _deviceHandle != 0;
    public bool IsElevatedWarningActive { get; private set; }
    public string BackendName => "Windows Ink (PT_PEN)";

    public SyntheticPenInjector(ILogger<SyntheticPenInjector> logger)
    {
        _logger = logger;
    }

    public bool Initialize()
    {
        lock (_sync)
        {
            if (_deviceHandle != 0)
            {
                return true;
            }

            if (!OperatingSystem.IsWindows())
            {
                return false;
            }

            try
            {
                _ = SetProcessDpiAwarenessContext(DpiAwarenessContextPerMonitorAwareV2);
                _deviceHandle = CreateSyntheticPointerDevice(PT_PEN, 1, POINTER_FEEDBACK_INDIRECT);
                if (_deviceHandle == 0)
                {
                    int err = Marshal.GetLastWin32Error();
                    _logger.LogError("CreateSyntheticPointerDevice(PT_PEN) failed with Win32 error {Error}.", err);
                    return false;
                }

                _logger.LogInformation("Initialized Windows Ink synthetic pen device (PT_PEN).");
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to initialize SyntheticPenInjector.");
                return false;
            }
        }
    }

    public void InjectSample(in StylusPacket packet, MonitorInfo monitor, DisplayRotation rotation)
    {
        lock (_sync)
        {
            if (_deviceHandle == 0 && !Initialize())
            {
                return;
            }

            CheckForegroundWindowUipi();

            MappedStylusPoint mapped = StylusCoordinateMapper.MapToMonitor(
                packet.XFloat,
                packet.YFloat,
                packet.TiltXDegrees,
                packet.TiltYDegrees,
                monitor,
                rotation);

            _lastPoint = mapped;

            bool inRange = packet.Flags.HasFlag(StylusButtonFlags.InRange);
            bool inContact = inRange && packet.Flags.HasFlag(StylusButtonFlags.InContact);
            bool barrel1 = packet.Flags.HasFlag(StylusButtonFlags.Barrel1);
            bool barrel2 = packet.Flags.HasFlag(StylusButtonFlags.Barrel2);
            bool eraser = packet.Flags.HasFlag(StylusButtonFlags.Eraser);

            uint penFlags = PEN_FLAG_NONE;
            if (barrel1) penFlags |= PEN_FLAG_BARREL;
            if (eraser) penFlags |= PEN_FLAG_ERASER | PEN_FLAG_INVERTED;

            uint pressure = inContact
                ? (uint)System.Math.Clamp((int)MathF.Round(packet.PressureFloat * 1024f), 1, 1024)
                : 0u;

            // Mandatory Windows PT_PEN state transitions:
            // 1) Never enter DOWN without an active INRANGE frame first.
            if (inContact && !_wasInRange)
            {
                InjectFrame(mapped, POINTER_FLAG_INRANGE | POINTER_FLAG_UPDATE, penFlags, 0, barrel2);
                _wasInRange = true;
            }

            // 2) Leaving range while still in contact requires UP first.
            if (!inRange && _wasInContact)
            {
                InjectFrame(mapped, POINTER_FLAG_INRANGE | POINTER_FLAG_UP, penFlags, 0, barrel2);
                _wasInContact = false;
            }

            if (inRange)
            {
                uint pointerFlags = POINTER_FLAG_INRANGE;
                if (inContact)
                {
                    pointerFlags |= POINTER_FLAG_INCONTACT | POINTER_FLAG_FIRSTBUTTON;
                    pointerFlags |= _wasInContact ? POINTER_FLAG_UPDATE : POINTER_FLAG_DOWN;
                }
                else
                {
                    pointerFlags |= _wasInContact ? POINTER_FLAG_UP : POINTER_FLAG_UPDATE;
                }

                if (barrel2)
                {
                    pointerFlags |= POINTER_FLAG_SECONDBUTTON;
                }

                InjectFrame(mapped, pointerFlags, penFlags, pressure, barrel2);
                _wasInRange = true;
                _wasInContact = inContact;
            }
            else if (_wasInRange)
            {
                InjectFrame(mapped, POINTER_FLAG_UPDATE, PEN_FLAG_NONE, 0, false);
                _wasInRange = false;
                _wasInContact = false;
            }
        }
    }

    public void ReleasePenIfActive()
    {
        lock (_sync)
        {
            if (_deviceHandle == 0 || !OperatingSystem.IsWindows())
            {
                _wasInRange = false;
                _wasInContact = false;
                return;
            }

            if (_wasInContact)
            {
                InjectFrame(_lastPoint, POINTER_FLAG_INRANGE | POINTER_FLAG_UP, PEN_FLAG_NONE, 0, false);
                _wasInContact = false;
            }

            if (_wasInRange)
            {
                InjectFrame(_lastPoint, POINTER_FLAG_UPDATE, PEN_FLAG_NONE, 0, false);
                _wasInRange = false;
            }
        }
    }

    private void InjectFrame(
        MappedStylusPoint point,
        uint pointerFlags,
        uint penFlags,
        uint pressure,
        bool secondaryButton)
    {
        if (secondaryButton)
        {
            pointerFlags |= POINTER_FLAG_SECONDBUTTON;
        }

        var info = new PointerTypeInfo
        {
            Type = PT_PEN,
            PenInfo = new PointerPenInfo
            {
                PointerInfo = new PointerInfo
                {
                    PointerType = PT_PEN,
                    PointerId = 0,
                    FrameId = 0,
                    PointerFlags = pointerFlags,
                    PtPixelLocation = new NativePoint { X = point.PixelX, Y = point.PixelY },
                    PtPixelLocationRaw = new NativePoint { X = point.PixelX, Y = point.PixelY }
                },
                PenFlags = penFlags,
                PenMask = PEN_MASK_PRESSURE | PEN_MASK_TILT_X | PEN_MASK_TILT_Y,
                Pressure = pressure,
                Rotation = 0,
                TiltX = point.TiltXDegrees,
                TiltY = point.TiltYDegrees
            }
        };

        if (!InjectSyntheticPointerInput(_deviceHandle, &info, 1))
        {
            int err = Marshal.GetLastWin32Error();
            if (err == 5) // ERROR_ACCESS_DENIED -> UIPI
            {
                IsElevatedWarningActive = true;
            }
            _logger.LogDebug("InjectSyntheticPointerInput failed with error {Error} (flags=0x{Flags:X})", err, pointerFlags);
        }
    }

    private void CheckForegroundWindowUipi()
    {
        long now = Stopwatch.GetTimestamp();
        if (now - _lastUipiCheckTicks < Stopwatch.Frequency * 2)
        {
            return;
        }
        _lastUipiCheckTicks = now;

        try
        {
            nint hwnd = GetForegroundWindow();
            if (hwnd == 0)
            {
                return;
            }

            _ = GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || pid == (uint)Environment.ProcessId)
            {
                IsElevatedWarningActive = false;
                return;
            }

            nint hProcess = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
            if (hProcess == 0)
            {
                IsElevatedWarningActive = true;
                return;
            }

            try
            {
                if (OpenProcessToken(hProcess, 0x0008 /* TOKEN_QUERY */, out nint hToken))
                {
                    try
                    {
                        uint elevation = 0;
                        uint retLen = 0;
                        if (GetTokenInformation(hToken, 20 /* TokenElevation */, &elevation, sizeof(uint), out retLen))
                        {
                            IsElevatedWarningActive = elevation != 0 && !Environment.IsPrivilegedProcess;
                        }
                    }
                    finally
                    {
                        CloseHandle(hToken);
                    }
                }
            }
            finally
            {
                CloseHandle(hProcess);
            }
        }
        catch
        {
            // Ignore non-critical foreground elevation probe errors
        }
    }

    public void Dispose()
    {
        ReleasePenIfActive();
        lock (_sync)
        {
            if (_deviceHandle != 0 && OperatingSystem.IsWindows())
            {
                DestroySyntheticPointerDevice(_deviceHandle);
                _deviceHandle = 0;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointerInfo
    {
        public uint PointerType;
        public uint PointerId;
        public uint FrameId;
        public uint PointerFlags;
        public nint SourceDevice;
        public nint HwndTarget;
        public NativePoint PtPixelLocation;
        public NativePoint PtHimetricLocation;
        public NativePoint PtPixelLocationRaw;
        public NativePoint PtHimetricLocationRaw;
        public uint DwTime;
        public uint HistoryCount;
        public int InputData;
        public uint DwKeyStates;
        public ulong PerformanceCount;
        public int ButtonChangeType;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointerPenInfo
    {
        public PointerInfo PointerInfo;
        public uint PenFlags;
        public uint PenMask;
        public uint Pressure;
        public uint Rotation;
        public int TiltX;
        public int TiltY;
    }

    [StructLayout(LayoutKind.Explicit, Size = 152)]
    private struct PointerTypeInfo
    {
        [FieldOffset(0)]
        public uint Type;

        [FieldOffset(8)]
        public PointerPenInfo PenInfo;
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial nint CreateSyntheticPointerDevice(uint pointerType, uint maxCount, uint mode);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool InjectSyntheticPointerInput(nint device, PointerTypeInfo* pointerInfo, uint count);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial void DestroySyntheticPointerDevice(nint device);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessDpiAwarenessContext(nint dpiContext);

    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint hWnd, out uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(nint processHandle, uint desiredAccess, out nint tokenHandle);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetTokenInformation(nint tokenHandle, int tokenInformationClass, void* tokenInformation, uint tokenInformationLength, out uint returnLength);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
