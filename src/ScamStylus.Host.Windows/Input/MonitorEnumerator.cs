using System.Runtime.InteropServices;
using ScamStylus.Core.Models;

namespace ScamStylus.Host.Windows.Input;

public static unsafe partial class MonitorEnumerator
{
    public static IReadOnlyList<MonitorInfo> GetMonitors()
    {
        if (!OperatingSystem.IsWindows())
        {
            return
            [
                new MonitorInfo
                {
                    Index = 0,
                    DeviceName = "DISPLAY1",
                    FriendlyName = "Hauptmonitor",
                    Left = 0,
                    Top = 0,
                    Width = 1920,
                    Height = 1080,
                    DpiScale = 1.0f,
                    IsPrimary = true
                }
            ];
        }

        var monitors = new List<MonitorInfo>();
        var listHandle = GCHandle.Alloc(monitors);

        try
        {
            EnumDisplayMonitors(0, 0, &MonitorCallback, GCHandle.ToIntPtr(listHandle));
        }
        finally
        {
            listHandle.Free();
        }

        if (monitors.Count == 0)
        {
            monitors.Add(new MonitorInfo
            {
                Index = 0,
                DeviceName = @"\\.\DISPLAY1",
                FriendlyName = "Monitor 1",
                Left = 0,
                Top = 0,
                Width = 1920,
                Height = 1080,
                DpiScale = 1.0f,
                IsPrimary = true
            });
        }

        return monitors;
    }

    [UnmanagedCallersOnly]
    private static int MonitorCallback(nint hMonitor, nint hdcMonitor, NativeRect* lprcMonitor, nint dwData)
    {
        var list = (List<MonitorInfo>?)GCHandle.FromIntPtr(dwData).Target;
        if (list is null)
        {
            return 0;
        }

        MonitorInfoExW info = default;
        info.CbSize = (uint)sizeof(MonitorInfoExW);

        if (GetMonitorInfoW(hMonitor, &info))
        {
            uint dpiX = 96, dpiY = 96;
            try
            {
                _ = GetDpiForMonitor(hMonitor, 0, out dpiX, out dpiY);
            }
            catch
            {
                dpiX = 96;
            }

            int width = info.RcMonitor.Right - info.RcMonitor.Left;
            int height = info.RcMonitor.Bottom - info.RcMonitor.Top;
            string devName = new string(info.SzDevice).TrimEnd('\0');
            int index = list.Count;

            list.Add(new MonitorInfo
            {
                Index = index,
                DeviceName = devName,
                FriendlyName = $"Monitor {index + 1}",
                Left = info.RcMonitor.Left,
                Top = info.RcMonitor.Top,
                Width = Math.Max(1, width),
                Height = Math.Max(1, height),
                DpiScale = dpiX / 96f,
                IsPrimary = (info.DwFlags & 1u) != 0
            });
        }

        return 1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoExW
    {
        public uint CbSize;
        public NativeRect RcMonitor;
        public NativeRect RcWork;
        public uint DwFlags;
        public fixed char SzDevice[32];
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EnumDisplayMonitors(
        nint hdc,
        nint lprcClip,
        delegate* unmanaged<nint, nint, NativeRect*, nint, int> lpfnEnum,
        nint dwData);

    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorInfoW(nint hMonitor, MonitorInfoExW* lpmi);

    [LibraryImport("shcore.dll")]
    private static partial int GetDpiForMonitor(nint hMonitor, int dpiType, out uint dpiX, out uint dpiY);
}
