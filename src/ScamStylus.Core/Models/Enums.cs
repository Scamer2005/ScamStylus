namespace ScamStylus.Core.Models;

public enum ConnectionTransportType : byte
{
    Unknown = 0,
    UsbNetwork = 1,
    Lan = 2,
    Wlan = 3
}

public enum DisplayStreamMode : byte
{
    MirrorDisplay = 0,
    BlackScreenInputOnly = 1
}

public enum DisplayRotation : ushort
{
    Deg0 = 0,
    Deg90 = 90,
    Deg180 = 180,
    Deg270 = 270
}

public enum ConnectionState : byte
{
    Disconnected = 0,
    Discovering = 1,
    Connecting = 2,
    Connected = 3,
    Reconnecting = 4
}

[Flags]
public enum StylusButtonFlags : ushort
{
    None = 0,
    InRange = 1 << 0,
    InContact = 1 << 1,
    Barrel1 = 1 << 2,
    Barrel2 = 1 << 3,
    Eraser = 1 << 4,
    Inverted = 1 << 5
}
