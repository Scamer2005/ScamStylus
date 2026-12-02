namespace ScamStylus.Core.Models;

public sealed record MonitorInfo
{
    public int Index { get; init; }
    public string DeviceName { get; init; } = string.Empty;
    public string FriendlyName { get; init; } = string.Empty;
    public int Left { get; init; }
    public int Top { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public float DpiScale { get; init; } = 1.0f;
    public bool IsPrimary { get; init; }

    public string DisplayLabel =>
        $"{(IsPrimary ? "[Primär] " : string.Empty)}{FriendlyName} ({Width}×{Height})";
}

public sealed record StylusCapabilities
{
    public string DeviceName { get; init; } = "Unknown Stylus";
    public int MaxX { get; init; } = 65535;
    public int MaxY { get; init; } = 65535;
    public int MaxPressure { get; init; } = 4096;
    public bool SupportsPressure { get; init; } = true;
    public bool SupportsTilt { get; init; }
    public bool SupportsHover { get; init; } = true;
    public bool SupportsEraser { get; init; }
    public bool SupportsBarrelButtons { get; init; } = true;
    public bool TouchDeviceFound { get; init; }
    public string? TouchDeviceName { get; init; }
    public string InputBackend { get; init; } = "evdev";
}

public sealed record HostSettings
{
    public int SelectedMonitorIndex { get; init; }
    public DisplayRotation Rotation { get; init; } = DisplayRotation.Deg0;
    public DisplayStreamMode Mode { get; init; } = DisplayStreamMode.MirrorDisplay;
    public int TargetFps { get; init; } = 60;
    public int BitrateMbps { get; init; } = 12;
    public bool ScaleToTabletResolution { get; init; } = true;
    public bool AllowTouchAsStylus { get; init; }
    public bool PreferUsbTransport { get; init; } = true;
    public bool StartMinimizedToTray { get; init; }
}

public sealed record SessionMetrics
{
    public ConnectionState State { get; init; } = ConnectionState.Disconnected;
    public ConnectionTransportType TransportType { get; init; } = ConnectionTransportType.Unknown;
    public string? PeerName { get; init; }
    public string? PeerAddress { get; init; }
    public double RoundTripLatencyMs { get; init; }
    public int ResolutionWidth { get; init; }
    public int ResolutionHeight { get; init; }
    public int StreamWidth { get; init; }
    public int StreamHeight { get; init; }
    public double CurrentVideoFps { get; init; }
    public double CurrentBitrateMbps { get; init; }
    public float StylusPressureNormalized { get; init; }
    public float StylusTiltX { get; init; }
    public float StylusTiltY { get; init; }
    public bool IsPenInRange { get; init; }
    public bool IsPenInContact { get; init; }
    public bool IsTouchLocked { get; init; }
    public bool IsTouchAsStylusActive { get; init; }
    public string EncoderBackend { get; init; } = "-";
    public string DecoderBackend { get; init; } = "-";
    public string? WarningMessage { get; init; }
}
