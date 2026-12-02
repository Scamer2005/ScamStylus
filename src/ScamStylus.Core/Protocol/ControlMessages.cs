using System.Text.Json;
using System.Text.Json.Serialization;
using ScamStylus.Core.Models;

namespace ScamStylus.Core.Protocol;

public enum ControlMessageType
{
    Hello = 1,
    HelloAck = 2,
    HostConfig = 3,
    RequestKeyframe = 4,
    ClientStatus = 5,
    Heartbeat = 6,
    Goodbye = 7,
    ClientTouchMode = 8
}

public sealed record ControlEnvelope
{
    public ControlMessageType Type { get; init; }
    public string PayloadJson { get; init; } = "{}";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    public static ControlEnvelope Create<T>(ControlMessageType type, T payload) =>
        new()
        {
            Type = type,
            PayloadJson = JsonSerializer.Serialize(payload, JsonOptions)
        };

    public T? DeserializePayload<T>() =>
        JsonSerializer.Deserialize<T>(PayloadJson, JsonOptions);

    public byte[] SerializeEnvelope() =>
        JsonSerializer.SerializeToUtf8Bytes(this, JsonOptions);

    public static ControlEnvelope? DeserializeEnvelope(ReadOnlySpan<byte> utf8Json) =>
        JsonSerializer.Deserialize<ControlEnvelope>(utf8Json, JsonOptions);
}

public sealed record ClientHelloPayload
{
    public string ClientName { get; init; } = Environment.MachineName;
    public string OsDescription { get; init; } = "Linux";
    public int ScreenWidth { get; init; }
    public int ScreenHeight { get; init; }
    public StylusCapabilities StylusCapabilities { get; init; } = new();
    public int ClientStylusPort { get; init; } = ProtocolConstants.StylusPort;
}

public sealed record HostHelloAckPayload
{
    public string HostName { get; init; } = Environment.MachineName;
    public int HostStylusPort { get; init; } = ProtocolConstants.StylusPort;
    public int HostVideoPort { get; init; } = ProtocolConstants.VideoPort;
    public HostSettings ActiveSettings { get; init; } = new();
    public MonitorInfo ActiveMonitor { get; init; } = new();
    public string EncoderBackend { get; init; } = "Unknown";
}

public sealed record HostConfigUpdatePayload
{
    public HostSettings Settings { get; init; } = new();
    public MonitorInfo ActiveMonitor { get; init; } = new();
}

public sealed record ClientStatusPayload
{
    public bool IsTouchLocked { get; init; }
    public bool IsTouchAsStylusActive { get; init; }
    public string DecoderBackend { get; init; } = "Unknown";
    public string? WarningMessage { get; init; }
}

public sealed record ClientTouchModePayload
{
    public bool AllowTouchAsStylus { get; init; }
}

public sealed record HeartbeatPayload
{
    public long TimestampUtcTicks { get; init; } = DateTime.UtcNow.Ticks;
}
