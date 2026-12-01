using System.Buffers.Binary;
using ScamStylus.Core.Models;

namespace ScamStylus.Core.Protocol;

public enum VideoFrameType : byte
{
    Keyframe = 1,
    DeltaFrame = 2,
    CodecConfig = 3,
    StreamPaused = 4
}

public readonly record struct VideoFrameHeader
{
    public const int SizeInBytes = 20;

    public VideoFrameType FrameType { get; init; }
    public DisplayRotation Rotation { get; init; }
    public ushort Width { get; init; }
    public ushort Height { get; init; }
    public uint FrameSequence { get; init; }
    public int PayloadLength { get; init; }

    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < SizeInBytes)
        {
            throw new ArgumentException($"Destination must be at least {SizeInBytes} bytes.", nameof(destination));
        }

        BinaryPrimitives.WriteUInt32LittleEndian(destination[0..4], ProtocolConstants.Magic);
        destination[4] = (byte)FrameType;
        destination[5] = (byte)((ushort)Rotation / 90);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[6..8], Width);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[8..10], Height);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[10..12], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[12..16], FrameSequence);
        BinaryPrimitives.WriteInt32LittleEndian(destination[16..20], PayloadLength);
    }

    public static bool TryRead(ReadOnlySpan<byte> source, out VideoFrameHeader header)
    {
        header = default;
        if (source.Length < SizeInBytes)
        {
            return false;
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(source[0..4]) != ProtocolConstants.Magic)
        {
            return false;
        }

        byte rawType = source[4];
        if (rawType is < (byte)VideoFrameType.Keyframe or > (byte)VideoFrameType.StreamPaused)
        {
            return false;
        }

        int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(source[16..20]);
        if (payloadLen < 0 || payloadLen > ProtocolConstants.MaxVideoFrameBytes)
        {
            return false;
        }

        DisplayRotation rotation = (source[5] % 4) switch
        {
            1 => DisplayRotation.Deg90,
            2 => DisplayRotation.Deg180,
            3 => DisplayRotation.Deg270,
            _ => DisplayRotation.Deg0
        };

        header = new VideoFrameHeader
        {
            FrameType = (VideoFrameType)rawType,
            Rotation = rotation,
            Width = BinaryPrimitives.ReadUInt16LittleEndian(source[6..8]),
            Height = BinaryPrimitives.ReadUInt16LittleEndian(source[8..10]),
            FrameSequence = BinaryPrimitives.ReadUInt32LittleEndian(source[12..16]),
            PayloadLength = payloadLen
        };

        return true;
    }
}

public static class VideoStreamFraming
{
    public static async Task WriteFrameAsync(
        Stream stream,
        VideoFrameHeader header,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken)
    {
        byte[] headerBuffer = new byte[VideoFrameHeader.SizeInBytes];
        VideoFrameHeader normalizedHeader = header with { PayloadLength = payload.Length };
        normalizedHeader.WriteTo(headerBuffer);

        await stream.WriteAsync(headerBuffer, cancellationToken).ConfigureAwait(false);
        if (!payload.IsEmpty)
        {
            await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        }
    }

    public static async Task<(VideoFrameHeader Header, byte[] Payload)?> ReadFrameAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        byte[] headerBuffer = new byte[VideoFrameHeader.SizeInBytes];
        if (!await ReadExactAsync(stream, headerBuffer, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        if (!VideoFrameHeader.TryRead(headerBuffer, out VideoFrameHeader header))
        {
            throw new InvalidDataException("Invalid ScamStylus video frame header received.");
        }

        byte[] payload = header.PayloadLength > 0 ? new byte[header.PayloadLength] : Array.Empty<byte>();
        if (payload.Length > 0 && !await ReadExactAsync(stream, payload, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return (header, payload);
    }

    public static async Task<bool> ReadExactAsync(
        Stream stream,
        Memory<byte> buffer,
        CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer[offset..], cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }
            offset += read;
        }

        return true;
    }
}
