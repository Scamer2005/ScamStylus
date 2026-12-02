using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using ScamStylus.Core.Math;
using ScamStylus.Core.Models;
using ScamStylus.Core.Protocol;

namespace ScamStylus.Client.Linux.Input;

public sealed unsafe class EvdevStylusReader : IDisposable
{
    private readonly ILogger<EvdevStylusReader> _logger;
    private CancellationTokenSource? _cts;
    private Task? _readTask;
    private int _fd = -1;
    private uint _sequence;

    public bool ForwardTouchAsStylus { get; set; }

    public event Action<StylusPacket>? SampleReady;
    public event Action<string>? ReaderFaulted;

    public EvdevStylusReader(ILogger<EvdevStylusReader> logger)
    {
        _logger = logger;
    }

    public bool Start(EvdevDeviceDescriptor stylus)
    {
        Stop();

        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        int fd = LinuxEvdevInterop.Open(stylus.DevicePath, LinuxEvdevInterop.O_RDONLY | LinuxEvdevInterop.O_NONBLOCK);
        if (fd < 0)
        {
            _logger.LogWarning("Cannot open stylus device {Path} (errno={Errno}).",
                stylus.DevicePath, Marshal.GetLastPInvokeError());
            return false;
        }

        // Exclusive grab prevents the local XFCE cursor from fighting the stylus input
        if (LinuxEvdevInterop.IoctlInt(fd, LinuxEvdevInterop.EviocGrab(), 1) != 0)
        {
            _logger.LogWarning("Could not EVIOCGRAB stylus {Path}; continuing non-exclusive.", stylus.DevicePath);
        }

        _fd = fd;
        _cts = new CancellationTokenSource();
        _readTask = Task.Factory.StartNew(
            () => ReadLoop(fd, stylus, _cts.Token),
            _cts.Token,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        _logger.LogInformation("Started evdev stylus reader on {Name} ({Path})", stylus.Name, stylus.DevicePath);
        return true;
    }

    public void Stop()
    {
        try
        {
            _cts?.Cancel();
            if (_fd >= 0)
            {
                _ = LinuxEvdevInterop.IoctlInt(_fd, LinuxEvdevInterop.EviocGrab(), 0);
                _ = LinuxEvdevInterop.Close(_fd);
                _fd = -1;
            }
        }
        catch
        {
            // Ignore shutdown cleanup errors
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            _readTask = null;
        }
    }

    private void ReadLoop(int fd, EvdevDeviceDescriptor desc, CancellationToken ct)
    {
        const int batchSize = 64;
        LinuxEvdevInterop.InputEvent* events = stackalloc LinuxEvdevInterop.InputEvent[batchSize];
        var pfd = new LinuxEvdevInterop.PollFd { Fd = fd, Events = LinuxEvdevInterop.POLLIN };

        int rawX = desc.AbsX.Minimum;
        int rawY = desc.AbsY.Minimum;
        int rawPressure = 0;
        int rawTiltX = 0;
        int rawTiltY = 0;

        bool penInRange = false;
        bool eraserActive = false;
        bool fingerActive = false;
        bool tipTouch = false;
        bool barrel1 = false;
        bool barrel2 = false;
        bool mtToolIsFinger = false;
        bool dirty = false;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                int ready = LinuxEvdevInterop.Poll(&pfd, 1, 100);
                if (ready < 0)
                {
                    int err = Marshal.GetLastPInvokeError();
                    if (err == 4) // EINTR
                    {
                        continue;
                    }
                    throw new IOException($"poll() failed with errno {err}");
                }

                if (ready == 0)
                {
                    continue;
                }

                while (!ct.IsCancellationRequested)
                {
                    nint bytesRead = LinuxEvdevInterop.Read(fd, events, (nuint)(batchSize * sizeof(LinuxEvdevInterop.InputEvent)));
                    if (bytesRead <= 0)
                    {
                        int err = Marshal.GetLastPInvokeError();
                        if (bytesRead < 0 && (err == 11 || err == 4)) // EAGAIN / EINTR
                        {
                            break;
                        }
                        if (bytesRead == 0)
                        {
                            throw new EndOfStreamException("Stylus evdev device disconnected.");
                        }
                        throw new IOException($"read() failed with errno {err}");
                    }

                    int count = (int)(bytesRead / sizeof(LinuxEvdevInterop.InputEvent));
                    for (int i = 0; i < count; i++)
                    {
                        ref readonly LinuxEvdevInterop.InputEvent ev = ref events[i];

                        switch (ev.Type)
                        {
                            case LinuxEvdevInterop.EV_ABS:
                                switch (ev.Code)
                                {
                                    case LinuxEvdevInterop.ABS_X:
                                        rawX = ev.Value;
                                        dirty = true;
                                        break;
                                    case LinuxEvdevInterop.ABS_Y:
                                        rawY = ev.Value;
                                        dirty = true;
                                        break;
                                    case LinuxEvdevInterop.ABS_PRESSURE:
                                        rawPressure = ev.Value;
                                        dirty = true;
                                        break;
                                    case LinuxEvdevInterop.ABS_TILT_X:
                                        rawTiltX = ev.Value;
                                        dirty = true;
                                        break;
                                    case LinuxEvdevInterop.ABS_TILT_Y:
                                        rawTiltY = ev.Value;
                                        dirty = true;
                                        break;
                                    case LinuxEvdevInterop.ABS_MT_TOOL_TYPE:
                                        mtToolIsFinger = ev.Value == LinuxEvdevInterop.MT_TOOL_FINGER;
                                        break;
                                }
                                break;

                            case LinuxEvdevInterop.EV_KEY:
                                bool pressed = ev.Value != 0;
                                switch (ev.Code)
                                {
                                    case LinuxEvdevInterop.BTN_TOOL_PEN:
                                        penInRange = pressed;
                                        if (!pressed) { tipTouch = false; rawPressure = 0; }
                                        dirty = true;
                                        break;
                                    case LinuxEvdevInterop.BTN_TOOL_RUBBER:
                                        eraserActive = pressed;
                                        if (!pressed) { tipTouch = false; rawPressure = 0; }
                                        dirty = true;
                                        break;
                                    case LinuxEvdevInterop.BTN_TOOL_FINGER:
                                        fingerActive = pressed;
                                        if (!pressed) { tipTouch = false; }
                                        if (ForwardTouchAsStylus) { dirty = true; }
                                        break;
                                    case LinuxEvdevInterop.BTN_TOUCH:
                                        tipTouch = pressed;
                                        dirty = true;
                                        break;
                                    case LinuxEvdevInterop.BTN_STYLUS:
                                        barrel1 = pressed;
                                        dirty = true;
                                        break;
                                    case LinuxEvdevInterop.BTN_STYLUS2:
                                        barrel2 = pressed;
                                        dirty = true;
                                        break;
                                }
                                break;

                            case LinuxEvdevInterop.EV_SYN:
                                if (ev.Code == LinuxEvdevInterop.SYN_REPORT && dirty)
                                {
                                    dirty = false;

                                    bool isFingerFrame = desc.IsCombinedTouchAndPen && (fingerActive || mtToolIsFinger) && !penInRange && !eraserActive;
                                    if (isFingerFrame && !ForwardTouchAsStylus)
                                    {
                                        break;
                                    }

                                    bool inRange;
                                    bool inContact;
                                    float np;
                                    StylusButtonFlags flags = StylusButtonFlags.None;

                                    if (isFingerFrame)
                                    {
                                        inContact = tipTouch && fingerActive;
                                        inRange = inContact;
                                        if (inRange) flags |= StylusButtonFlags.InRange;
                                        if (inContact) flags |= StylusButtonFlags.InContact;
                                        np = inContact ? 0.75f : 0.0f;
                                    }
                                    else
                                    {
                                        inRange = penInRange || eraserActive;
                                        inContact = inRange && (tipTouch || (desc.HasPressure && rawPressure > desc.AbsPressure.Minimum));

                                        if (inRange) flags |= StylusButtonFlags.InRange;
                                        if (inContact) flags |= StylusButtonFlags.InContact;
                                        if (barrel1) flags |= StylusButtonFlags.Barrel1;
                                        if (barrel2) flags |= StylusButtonFlags.Barrel2;
                                        if (eraserActive) flags |= StylusButtonFlags.Eraser | StylusButtonFlags.Inverted;

                                        np = desc.HasPressure
                                            ? StylusCoordinateMapper.NormalizeAxis(rawPressure, desc.AbsPressure.Minimum, desc.AbsPressure.Maximum)
                                            : (inContact ? 1.0f : 0.0f);
                                    }

                                    float nx = StylusCoordinateMapper.NormalizeAxis(rawX, desc.AbsX.Minimum, desc.AbsX.Maximum);
                                    float ny = StylusCoordinateMapper.NormalizeAxis(rawY, desc.AbsY.Minimum, desc.AbsY.Maximum);

                                    float tiltX = desc.HasTilt ? ConvertTiltToDegrees(rawTiltX, desc.AbsTiltX.Resolution) : 0f;
                                    float tiltY = desc.HasTilt ? ConvertTiltToDegrees(rawTiltY, desc.AbsTiltY.Resolution) : 0f;

                                    long nowUs = Stopwatch.GetTimestamp() * 1_000_000L / Stopwatch.Frequency;
                                    uint seq = Interlocked.Increment(ref _sequence);

                                    SampleReady?.Invoke(StylusPacket.CreateSample(
                                        seq, nowUs, nx, ny, np, tiltX, tiltY, flags));
                                }
                                break;
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on stop
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Evdev stylus reader stopped unexpectedly.");
            ReaderFaulted?.Invoke(ex.Message);
        }
    }

    private static float ConvertTiltToDegrees(int rawValue, int resolutionUnitsPerRadian)
    {
        if (resolutionUnitsPerRadian > 0)
        {
            return (float)(rawValue * (180.0 / (Math.PI * resolutionUnitsPerRadian)));
        }

        // Standard HID fallback when resolution == 0 is direct degrees (-90..90)
        return Math.Clamp((float)rawValue, -90f, 90f);
    }

    public void Dispose()
    {
        Stop();
    }
}
