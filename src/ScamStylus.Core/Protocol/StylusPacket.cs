using System.Buffers.Binary;
using ScamStylus.Core.Models;

namespace ScamStylus.Core.Protocol;

public enum StylusPacketType : byte
{
    StylusSample = 1,
    Ping = 2,
    Pong = 3
}

public readonly record struct StylusPacket
{
    public const int SizeInBytes = 32;

    public StylusPacketType PacketType { get; init; }
    public StylusButtonFlags Flags { get; init; }
    public uint Sequence { get; init; }
    public long TimestampMicroseconds { get; init; }
    public ushort NormalizedX { get; init; }
    public ushort NormalizedY { get; init; }
    public ushort NormalizedPressure { get; init; }
    public short TiltXCentiDegrees { get; init; }
    public short TiltYCentiDegrees { get; init; }

    public float XFloat => NormalizedX / 65535f;
    public float YFloat => NormalizedY / 65535f;
    public float PressureFloat => NormalizedPressure / 65535f;
    public float TiltXDegrees => TiltXCentiDegrees / 100f;
    public float TiltYDegrees => TiltYCentiDegrees / 100f;

    public static StylusPacket CreateSample(
        uint sequence,
        long timestampMicroseconds,
        float normalizedX,
        float normalizedY,
        float normalizedPressure,
        float tiltXDegrees,
        float tiltYDegrees,
        StylusButtonFlags flags)
    {
        return new StylusPacket
        {
            PacketType = StylusPacketType.StylusSample,
            Flags = flags,
            Sequence = sequence,
            TimestampMicroseconds = timestampMicroseconds,
            NormalizedX = ClampToUInt16(normalizedX),
            NormalizedY = ClampToUInt16(normalizedY),
            NormalizedPressure = ClampToUInt16(normalizedPressure),
            TiltXCentiDegrees = ClampTiltToInt16(tiltXDegrees),
            TiltYCentiDegrees = ClampTiltToInt16(tiltYDegrees)
        };
    }

    public static StylusPacket CreatePing(uint sequence, long timestampMicroseconds) =>
        new()
        {
            PacketType = StylusPacketType.Ping,
            Sequence = sequence,
            TimestampMicroseconds = timestampMicroseconds
        };

    public static StylusPacket CreatePong(uint sequence, long echoedTimestampMicroseconds) =>
        new()
        {
            PacketType = StylusPacketType.Pong,
            Sequence = sequence,
            TimestampMicroseconds = echoedTimestampMicroseconds
        };

    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < SizeInBytes)
        {
            throw new ArgumentException($"Destination buffer must be at least {SizeInBytes} bytes.", nameof(destination));
        }

        BinaryPrimitives.WriteUInt32LittleEndian(destination[0..4], ProtocolConstants.Magic);
        destination[4] = ProtocolConstants.Version;
        destination[5] = (byte)PacketType;
        BinaryPrimitives.WriteUInt16LittleEndian(destination[6..8], (ushort)Flags);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[8..12], Sequence);
        BinaryPrimitives.WriteInt64LittleEndian(destination[12..20], TimestampMicroseconds);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[20..22], NormalizedX);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[22..24], NormalizedY);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[24..26], NormalizedPressure);
        BinaryPrimitives.WriteInt16LittleEndian(destination[26..28], TiltXCentiDegrees);
        BinaryPrimitives.WriteInt16LittleEndian(destination[28..30], TiltYCentiDegrees);

        ushort checksum = ComputeChecksum(destination[0..30]);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[30..32], checksum);
    }

    public static bool TryRead(ReadOnlySpan<byte> source, out StylusPacket packet)
    {
        packet = default;
        if (source.Length < SizeInBytes)
        {
            return false;
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(source[0..4]);
        if (magic != ProtocolConstants.Magic || source[4] != ProtocolConstants.Version)
        {
            return false;
        }

        ushort expectedChecksum = ComputeChecksum(source[0..30]);
        ushort actualChecksum = BinaryPrimitives.ReadUInt16LittleEndian(source[30..32]);
        if (expectedChecksum != actualChecksum)
        {
            return false;
        }

        byte rawType = source[5];
        if (rawType is < (byte)StylusPacketType.StylusSample or > (byte)StylusPacketType.Pong)
        {
            return false;
        }

        packet = new StylusPacket
        {
            PacketType = (StylusPacketType)rawType,
            Flags = (StylusButtonFlags)BinaryPrimitives.ReadUInt16LittleEndian(source[6..8]),
            Sequence = BinaryPrimitives.ReadUInt32LittleEndian(source[8..12]),
            TimestampMicroseconds = BinaryPrimitives.ReadInt64LittleEndian(source[12..20]),
            NormalizedX = BinaryPrimitives.ReadUInt16LittleEndian(source[20..22]),
            NormalizedY = BinaryPrimitives.ReadUInt16LittleEndian(source[22..24]),
            NormalizedPressure = BinaryPrimitives.ReadUInt16LittleEndian(source[24..26]),
            TiltXCentiDegrees = BinaryPrimitives.ReadInt16LittleEndian(source[26..28]),
            TiltYCentiDegrees = BinaryPrimitives.ReadInt16LittleEndian(source[28..30])
        };

        return true;
    }

    private static ushort ClampToUInt16(float value)
    {
        float clamped = System.Math.Clamp(value, 0f, 1f);
        return (ushort)MathF.Round(clamped * 65535f);
    }

    private static short ClampTiltToInt16(float degrees)
    {
        float clamped = System.Math.Clamp(degrees, -90f, 90f);
        return (short)MathF.Round(clamped * 100f);
    }

    private static ushort ComputeChecksum(ReadOnlySpan<byte> data)
    {
        uint sum1 = 0xFFFF;
        uint sum2 = 0xFFFF;
        for (int i = 0; i < data.Length; i++)
        {
            sum1 = (sum1 + data[i]) % 255;
            sum2 = (sum2 + sum1) % 255;
        }

        return (ushort)((sum2 << 8) | sum1);
    }
}
