using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace ScamStylus.Client.Linux.Input;

public sealed unsafe class TouchLockManager : IDisposable
{
    private readonly ILogger<TouchLockManager> _logger;
    private readonly object _sync = new();

    private int _grabbedTouchFd = -1;
    private CancellationTokenSource? _drainCts;
    private Task? _drainTask;
    private string? _xinputDisabledDeviceName;

    public bool IsLocked { get; private set; }
    public string? ActiveTouchDeviceName { get; private set; }

    public TouchLockManager(ILogger<TouchLockManager> logger)
    {
        _logger = logger;
    }

    public bool LockTouchscreen(EvdevDeviceDescriptor? touchDevice)
    {
        lock (_sync)
        {
            if (IsLocked)
            {
                return true;
            }

            if (!OperatingSystem.IsLinux() || touchDevice is null)
            {
                return false;
            }

            ActiveTouchDeviceName = touchDevice.Name;

            // If combined with stylus on the exact same node, EvdevStylusReader filters finger events directly.
            if (touchDevice.IsCombinedTouchAndPen)
            {
                IsLocked = true;
                _logger.LogInformation("Combined touch/stylus device detected ({Name}); finger filtering delegated to EvdevStylusReader.", touchDevice.Name);
                return true;
            }

            // Primary: kernel-level exclusive EVIOCGRAB (automatically released by kernel on crash/exit!)
            int fd = LinuxEvdevInterop.Open(touchDevice.DevicePath, LinuxEvdevInterop.O_RDONLY | LinuxEvdevInterop.O_NONBLOCK);
            if (fd >= 0)
            {
                int rc = LinuxEvdevInterop.IoctlInt(fd, LinuxEvdevInterop.EviocGrab(), 1);
                if (rc == 0)
                {
                    _grabbedTouchFd = fd;
                    _drainCts = new CancellationTokenSource();
                    _drainTask = Task.Run(() => DrainGrabbedTouchLoop(fd, _drainCts.Token));
                    IsLocked = true;
                    _logger.LogInformation("Touchscreen locked via EVIOCGRAB: {Name} ({Path})", touchDevice.Name, touchDevice.DevicePath);
                    return true;
                }

                LinuxEvdevInterop.Close(fd);
                _logger.LogWarning("EVIOCGRAB failed on {Path} (errno={Errno}). Trying XInput2 fallback.",
                    touchDevice.DevicePath, Marshal.GetLastPInvokeError());
            }

            // Fallback: X11 XInput2 disable property via native helper or xinput CLI
            if (TrySetX11TouchEnabled(touchDevice.Name, enabled: false))
            {
                _xinputDisabledDeviceName = touchDevice.Name;
                IsLocked = true;
                _logger.LogInformation("Touchscreen locked via XInput2: {Name}", touchDevice.Name);
                return true;
            }

            return false;
        }
    }

    public void UnlockTouchscreen()
    {
        lock (_sync)
        {
            if (!IsLocked)
            {
                return;
            }

            try
            {
                _drainCts?.Cancel();
                if (_grabbedTouchFd >= 0)
                {
                    _ = LinuxEvdevInterop.IoctlInt(_grabbedTouchFd, LinuxEvdevInterop.EviocGrab(), 0);
                    _ = LinuxEvdevInterop.Close(_grabbedTouchFd);
                    _grabbedTouchFd = -1;
                }

                if (!string.IsNullOrEmpty(_xinputDisabledDeviceName))
                {
                    TrySetX11TouchEnabled(_xinputDisabledDeviceName, enabled: true);
                    _xinputDisabledDeviceName = null;
                }

                _logger.LogInformation("Touchscreen lock released.");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error while unlocking touchscreen.");
            }
            finally
            {
                _drainCts?.Dispose();
                _drainCts = null;
                _drainTask = null;
                IsLocked = false;
            }
        }
    }

    private static void DrainGrabbedTouchLoop(int fd, CancellationToken ct)
    {
        LinuxEvdevInterop.InputEvent* evBuf = stackalloc LinuxEvdevInterop.InputEvent[32];
        var pfd = new LinuxEvdevInterop.PollFd { Fd = fd, Events = LinuxEvdevInterop.POLLIN };

        while (!ct.IsCancellationRequested)
        {
            int ready = LinuxEvdevInterop.Poll(&pfd, 1, 200);
            if (ready <= 0)
            {
                continue;
            }

            // Read and intentionally discard all finger touch events while locked
            while (!ct.IsCancellationRequested)
            {
                nint bytesRead = LinuxEvdevInterop.Read(fd, evBuf, (nuint)(32 * sizeof(LinuxEvdevInterop.InputEvent)));
                if (bytesRead <= 0)
                {
                    break;
                }
            }
        }
    }

    private bool TrySetX11TouchEnabled(string deviceName, bool enabled)
    {
        try
        {
            if (LinuxNativeBridge.IsAvailable &&
                LinuxNativeBridge.SetXi2DeviceEnabled(deviceName, enabled ? 1 : 0) == 0)
            {
                return true;
            }
        }
        catch (DllNotFoundException)
        {
            // Fall through to xinput CLI fallback
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Native XI2 toggle failed; trying xinput CLI.");
        }

        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "xinput",
                ArgumentList = { enabled ? "enable" : "disable", deviceName },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });

            if (proc is null)
            {
                return false;
            }

            proc.WaitForExit(1000);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        UnlockTouchscreen();
    }
}
