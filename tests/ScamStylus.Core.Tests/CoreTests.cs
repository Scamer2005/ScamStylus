using System.Net;
using System.Net.NetworkInformation;
using Microsoft.Extensions.Logging.Abstractions;
using ScamStylus.Core.Math;
using ScamStylus.Core.Models;
using ScamStylus.Core.Network;
using ScamStylus.Core.Protocol;
using Xunit;

namespace ScamStylus.Core.Tests;

public sealed class ProtocolTests
{
    [Fact]
    public void StylusPacket_RoundTrip_PreservesFieldsAndFlags()
    {
        var original = StylusPacket.CreateSample(
            sequence: 42,
            timestampMicroseconds: 1_234_567_890L,
            normalizedX: 0.25f,
            normalizedY: 0.75f,
            normalizedPressure: 0.5f,
            tiltXDegrees: -22.5f,
            tiltYDegrees: 14.25f,
            flags: StylusButtonFlags.InRange | StylusButtonFlags.InContact | StylusButtonFlags.Barrel1);

        Span<byte> buffer = stackalloc byte[StylusPacket.SizeInBytes];
        original.WriteTo(buffer);

        bool parsed = StylusPacket.TryRead(buffer, out StylusPacket decoded);

        Assert.True(parsed);
        Assert.Equal(StylusPacketType.StylusSample, decoded.PacketType);
        Assert.Equal(42u, decoded.Sequence);
        Assert.Equal(1_234_567_890L, decoded.TimestampMicroseconds);
        Assert.Equal(original.Flags, decoded.Flags);
        Assert.InRange(decoded.XFloat, 0.2499f, 0.2501f);
        Assert.InRange(decoded.YFloat, 0.7499f, 0.7501f);
        Assert.InRange(decoded.PressureFloat, 0.4999f, 0.5001f);
        Assert.InRange(decoded.TiltXDegrees, -22.51f, -22.49f);
        Assert.InRange(decoded.TiltYDegrees, 14.24f, 14.26f);
    }

    [Fact]
    public void StylusPacket_CorruptedChecksum_IsRejected()
    {
        var original = StylusPacket.CreateSample(1, 100, 0.5f, 0.5f, 0.8f, 0f, 0f, StylusButtonFlags.InRange);
        byte[] buffer = new byte[StylusPacket.SizeInBytes];
        original.WriteTo(buffer);

        buffer[21] ^= 0xFF; // Flip a payload byte

        Assert.False(StylusPacket.TryRead(buffer, out _));
    }

    [Fact]
    public async Task VideoStreamFraming_RoundTrip_WorksCleanly()
    {
        byte[] payload = [0x00, 0x00, 0x00, 0x01, 0x67, 0x42, 0x00, 0x1E];
        var header = new VideoFrameHeader
        {
            FrameType = VideoFrameType.Keyframe,
            Rotation = DisplayRotation.Deg90,
            Width = 1920,
            Height = 1080,
            FrameSequence = 99
        };

        using var ms = new MemoryStream();
        await VideoStreamFraming.WriteFrameAsync(ms, header, payload, CancellationToken.None);
        ms.Position = 0;

        var result = await VideoStreamFraming.ReadFrameAsync(ms, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(VideoFrameType.Keyframe, result.Value.Header.FrameType);
        Assert.Equal(DisplayRotation.Deg90, result.Value.Header.Rotation);
        Assert.Equal((ushort)1920, result.Value.Header.Width);
        Assert.Equal((ushort)1080, result.Value.Header.Height);
        Assert.Equal(99u, result.Value.Header.FrameSequence);
        Assert.Equal(payload, result.Value.Payload);
    }

    [Fact]
    public void ControlEnvelope_RoundTrip_PreservesPayload()
    {
        var hello = new ClientHelloPayload
        {
            ClientName = "Lenovo-Mint",
            ScreenWidth = 1920,
            ScreenHeight = 1200,
            StylusCapabilities = new StylusCapabilities
            {
                DeviceName = "Wacom AES Pen",
                MaxPressure = 4096,
                SupportsTilt = true
            }
        };

        ControlEnvelope env = ControlEnvelope.Create(ControlMessageType.Hello, hello);
        byte[] bytes = env.SerializeEnvelope();
        ControlEnvelope? decoded = ControlEnvelope.DeserializeEnvelope(bytes);

        Assert.NotNull(decoded);
        Assert.Equal(ControlMessageType.Hello, decoded.Type);
        ClientHelloPayload? payload = decoded.DeserializePayload<ClientHelloPayload>();
        Assert.NotNull(payload);
        Assert.Equal("Lenovo-Mint", payload.ClientName);
        Assert.True(payload.StylusCapabilities.SupportsTilt);
        Assert.Equal(4096, payload.StylusCapabilities.MaxPressure);
    }
}

public sealed class StylusCoordinateMapperTests
{
    private static readonly MonitorInfo SecondaryMonitor = new()
    {
        Index = 1,
        Left = -1920,
        Top = 0,
        Width = 1920,
        Height = 1080
    };

    [Fact]
    public void MapToMonitor_Deg0_MapsCornersCorrectly()
    {
        MappedStylusPoint topLeft = StylusCoordinateMapper.MapToMonitor(0f, 0f, 10f, -5f, SecondaryMonitor, DisplayRotation.Deg0);
        MappedStylusPoint bottomRight = StylusCoordinateMapper.MapToMonitor(1f, 1f, 10f, -5f, SecondaryMonitor, DisplayRotation.Deg0);

        Assert.Equal(-1920, topLeft.PixelX);
        Assert.Equal(0, topLeft.PixelY);
        Assert.Equal(-1, bottomRight.PixelX);
        Assert.Equal(1079, bottomRight.PixelY);
        Assert.Equal(10, topLeft.TiltXDegrees);
        Assert.Equal(-5, topLeft.TiltYDegrees);
    }

    [Fact]
    public void MapToMonitor_Deg90_InverseRotatesCoordinatesAndTilt()
    {
        // Tablet top-right (1, 0) corresponds to desktop top-left (0, 0) when displayed rotated 90° CW
        MappedStylusPoint desktopTopLeft = StylusCoordinateMapper.MapToMonitor(1f, 0f, 10f, 20f, SecondaryMonitor, DisplayRotation.Deg90);
        Assert.Equal(-1920, desktopTopLeft.PixelX);
        Assert.Equal(0, desktopTopLeft.PixelY);
        Assert.Equal(20, desktopTopLeft.TiltXDegrees);
        Assert.Equal(-10, desktopTopLeft.TiltYDegrees);
    }

    [Fact]
    public void MapToMonitor_Deg180_InvertsBothAxes()
    {
        MappedStylusPoint p = StylusCoordinateMapper.MapToMonitor(1f, 1f, 12f, -8f, SecondaryMonitor, DisplayRotation.Deg180);
        Assert.Equal(-1920, p.PixelX);
        Assert.Equal(0, p.PixelY);
        Assert.Equal(-12, p.TiltXDegrees);
        Assert.Equal(8, p.TiltYDegrees);
    }

    [Fact]
    public void MapToMonitor_Deg270_InverseRotatesCoordinates()
    {
        // Tablet bottom-left (0, 1) corresponds to desktop top-left (0, 0) when rotated 270° CW
        MappedStylusPoint p = StylusCoordinateMapper.MapToMonitor(0f, 1f, 10f, 20f, SecondaryMonitor, DisplayRotation.Deg270);
        Assert.Equal(-1920, p.PixelX);
        Assert.Equal(0, p.PixelY);
        Assert.Equal(-20, p.TiltXDegrees);
        Assert.Equal(10, p.TiltYDegrees);
    }

    [Fact]
    public void ComputeScaledStreamSize_DownscalesToMiix320PreservingAspectAndEvenDims()
    {
        (int w, int h) = StylusCoordinateMapper.ComputeScaledStreamSize(
            monitorWidth: 2560,
            monitorHeight: 1440,
            clientWidth: 1280,
            clientHeight: 800,
            scaleToClient: true);

        Assert.Equal(1280, w);
        Assert.Equal(720, h);
    }

    [Fact]
    public void ComputeScaledStreamSize_DoesNotUpscaleOrScaleWhenDisabled()
    {
        (int w1, int h1) = StylusCoordinateMapper.ComputeScaledStreamSize(1280, 800, 1920, 1200, scaleToClient: true);
        Assert.Equal((1280, 800), (w1, h1));

        (int w2, int h2) = StylusCoordinateMapper.ComputeScaledStreamSize(2560, 1440, 1280, 800, scaleToClient: false);
        Assert.Equal((2560, 1440), (w2, h2));
    }
}

public sealed class NetworkTests
{
    [Fact]
    public void NetworkInterfaceClassifier_DetectsUsbAndBroadcastsCorrectly()
    {
        Assert.Equal(
            ConnectionTransportType.UsbNetwork,
            NetworkInterfaceClassifier.ClassifyInterface("usb0", "UsbNcm Host Device", NetworkInterfaceType.Ethernet));

        Assert.Equal(
            ConnectionTransportType.UsbNetwork,
            NetworkInterfaceClassifier.ClassifyInterface("enp0s20f0u1", "Generic Adapter", NetworkInterfaceType.Ethernet, IPAddress.Parse("172.31.66.2")));

        Assert.Equal(
            ConnectionTransportType.Wlan,
            NetworkInterfaceClassifier.ClassifyInterface("wlp2s0", "Intel Wi-Fi 6", NetworkInterfaceType.Wireless80211));

        IPAddress bcast = NetworkInterfaceClassifier.ComputeBroadcastAddress(
            IPAddress.Parse("172.31.66.2"),
            IPAddress.Parse("255.255.255.252"));

        Assert.Equal(IPAddress.Parse("172.31.66.3"), bcast);
    }

    [Fact]
    public async Task UdpStylusTransport_DropsOutOfOrderPackets_AndMeasuresRtt()
    {
        await using var receiver = new UdpStylusTransport(NullLogger.Instance, 0);
        await using var sender = new UdpStylusTransport(NullLogger.Instance, 0);

        var receivedSequences = new List<uint>();
        var sampleEvent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rttEvent = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);

        receiver.StylusSampleReceived += (pkt, _) =>
        {
            receivedSequences.Add(pkt.Sequence);
            if (pkt.Sequence == 5)
            {
                sampleEvent.TrySetResult(true);
            }
        };
        sender.LatencyMeasuredMs += rtt => rttEvent.TrySetResult(rtt);

        receiver.StartListening();
        sender.StartListening();
        sender.SetRemoteEndpoint(new IPEndPoint(IPAddress.Loopback, receiver.LocalPort));

        sender.SendPacket(StylusPacket.CreateSample(10, 1, 0.5f, 0.5f, 0.5f, 0f, 0f, StylusButtonFlags.InRange));
        await Task.Delay(30);
        // Out-of-order stale packet (seq 5 < 10) must be dropped
        sender.SendPacket(StylusPacket.CreateSample(5, 2, 0.1f, 0.1f, 0.1f, 0f, 0f, StylusButtonFlags.InRange));
        sender.SendPacket(StylusPacket.CreateSample(11, 3, 0.6f, 0.6f, 0.6f, 0f, 0f, StylusButtonFlags.InRange));

        long nowUs = System.Diagnostics.Stopwatch.GetTimestamp() * 1_000_000L / System.Diagnostics.Stopwatch.Frequency;
        sender.SendPacket(StylusPacket.CreatePing(1, nowUs));

        double measuredRtt = await rttEvent.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(measuredRtt >= 0);
        Assert.DoesNotContain(5u, receivedSequences);
        Assert.Contains(10u, receivedSequences);
        Assert.Contains(11u, receivedSequences);
    }

    [Fact]
    public async Task TcpControlChannel_SendsAndReceivesControlEnvelopes()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        Task<System.Net.Sockets.TcpClient> acceptTask = listener.AcceptTcpClientAsync();
        using var clientTcp = new System.Net.Sockets.TcpClient();
        await clientTcp.ConnectAsync(IPAddress.Loopback, port);
        using System.Net.Sockets.TcpClient serverTcp = await acceptTask;

        await using var serverChannel = new TcpControlChannel(serverTcp, NullLogger.Instance);
        await using var clientChannel = new TcpControlChannel(clientTcp, NullLogger.Instance);

        var receivedTcs = new TaskCompletionSource<ControlEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        serverChannel.MessageReceived += env => receivedTcs.TrySetResult(env);

        serverChannel.StartReceiveLoop();
        clientChannel.StartReceiveLoop();

        await clientChannel.SendAsync(ControlEnvelope.Create(
            ControlMessageType.HostConfig,
            new HostConfigUpdatePayload
            {
                Settings = new HostSettings
                {
                    Mode = DisplayStreamMode.BlackScreenInputOnly,
                    Rotation = DisplayRotation.Deg270,
                    BitrateMbps = 24,
                    TargetFps = 90
                }
            }));

        ControlEnvelope received = await receivedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        HostConfigUpdatePayload? cfg = received.DeserializePayload<HostConfigUpdatePayload>();

        Assert.NotNull(cfg);
        Assert.Equal(DisplayStreamMode.BlackScreenInputOnly, cfg.Settings.Mode);
        Assert.Equal(DisplayRotation.Deg270, cfg.Settings.Rotation);
        Assert.Equal(24, cfg.Settings.BitrateMbps);
        Assert.Equal(90, cfg.Settings.TargetFps);
    }

    [Fact]
    public void VideoFrameHeader_RejectsOversizedPayload()
    {
        var header = new VideoFrameHeader
        {
            FrameType = VideoFrameType.Keyframe,
            Rotation = DisplayRotation.Deg0,
            Width = 1920,
            Height = 1080,
            FrameSequence = 1,
            PayloadLength = ProtocolConstants.MaxVideoFrameBytes + 1
        };

        byte[] buf = new byte[VideoFrameHeader.SizeInBytes];
        header.WriteTo(buf);

        Assert.False(VideoFrameHeader.TryRead(buf, out _));
    }

    [Fact]
    public async Task UdpStylusTransport_DeduplicatesWlanEdgeDuplicates()
    {
        await using var receiver = new UdpStylusTransport(NullLogger.Instance, 0);
        await using var sender = new UdpStylusTransport(NullLogger.Instance, 0);

        int count = 0;
        var gotFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.StylusSampleReceived += (pkt, _) =>
        {
            if (pkt.Sequence == 77)
            {
                Interlocked.Increment(ref count);
                gotFirst.TrySetResult(true);
            }
        };

        receiver.StartListening();
        sender.StartListening();
        sender.SetRemoteEndpoint(new IPEndPoint(IPAddress.Loopback, receiver.LocalPort));

        sender.SendPacket(
            StylusPacket.CreateSample(77, 1000, 0.5f, 0.5f, 0.8f, 0f, 0f, StylusButtonFlags.InRange | StylusButtonFlags.InContact),
            duplicateForWlanReliability: true);

        await gotFirst.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(50);
        Assert.Equal(1, Volatile.Read(ref count));
    }

    [Fact]
    public void SocketTuningHelper_ConfiguresTcpAndUdpWithoutThrowing()
    {
        using var udp = new System.Net.Sockets.UdpClient();
        SocketTuningHelper.ConfigureLowLatencyUdp(udp.Client, voicePriority: true);

        using var tcp = new System.Net.Sockets.TcpClient();
        SocketTuningHelper.ConfigureLowLatencyVideoTcp(tcp.Client, 65536);
        Assert.True(tcp.Client.NoDelay);
    }

    [Fact]
    public void NetworkInterfaceClassifier_HandlesNullSubnetMaskSafely()
    {
        IPAddress bcast = NetworkInterfaceClassifier.ComputeBroadcastAddress(IPAddress.Parse("192.168.178.42"), null);
        Assert.Equal(IPAddress.Broadcast, bcast);
    }

    [Fact]
    public void ControlEnvelope_TouchAsStylusPayloads_RoundTripCleanly()
    {
        ControlEnvelope modeEnv = ControlEnvelope.Create(
            ControlMessageType.ClientTouchMode,
            new ClientTouchModePayload { AllowTouchAsStylus = true });

        ControlEnvelope? decodedMode = ControlEnvelope.DeserializeEnvelope(modeEnv.SerializeEnvelope());
        Assert.NotNull(decodedMode);
        Assert.Equal(ControlMessageType.ClientTouchMode, decodedMode.Type);
        Assert.True(decodedMode.DeserializePayload<ClientTouchModePayload>()?.AllowTouchAsStylus);

        ControlEnvelope cfgEnv = ControlEnvelope.Create(
            ControlMessageType.HostConfig,
            new HostConfigUpdatePayload
            {
                Settings = new HostSettings { AllowTouchAsStylus = true }
            });

        ControlEnvelope? decodedCfg = ControlEnvelope.DeserializeEnvelope(cfgEnv.SerializeEnvelope());
        Assert.True(decodedCfg?.DeserializePayload<HostConfigUpdatePayload>()?.Settings.AllowTouchAsStylus);
    }
}
