using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using ScamStylus.Core.Protocol;

namespace ScamStylus.Core.Network;

public sealed class UdpStylusTransport : IAsyncDisposable
{
    private readonly ILogger _logger;
    private readonly UdpClient _udp;
    private readonly CancellationTokenSource _cts = new();
    private readonly byte[] _sendBuffer = new byte[StylusPacket.SizeInBytes];
    private readonly object _sendSync = new();

    private IPEndPoint? _remoteEndpoint;
    private uint _lastSampleSequence;
    private bool _hasReceivedSample;
    private Task? _receiveTask;

    public int LocalPort => ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;

    public event Action<StylusPacket, IPEndPoint>? StylusSampleReceived;
    public event Action<double>? LatencyMeasuredMs;

    public UdpStylusTransport(ILogger logger, int listenPort = 0)
    {
        _logger = logger;
        _udp = new UdpClient();
        _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _udp.Client.Bind(new IPEndPoint(IPAddress.Any, listenPort));
        SocketTuningHelper.ConfigureLowLatencyUdp(_udp.Client, voicePriority: true);
    }

    public void SetRemoteEndpoint(IPEndPoint remoteEndpoint)
    {
        _remoteEndpoint = remoteEndpoint;
    }

    public void ResetSequenceTracking()
    {
        _hasReceivedSample = false;
        _lastSampleSequence = 0;
    }

    public void StartListening()
    {
        _receiveTask ??= Task.Run(() => ReceiveLoopAsync(_cts.Token));
    }

    public void SendPacket(in StylusPacket packet, bool duplicateForWlanReliability = false)
    {
        IPEndPoint? target = _remoteEndpoint;
        if (target is null || _cts.IsCancellationRequested)
        {
            return;
        }

        try
        {
            lock (_sendSync)
            {
                packet.WriteTo(_sendBuffer);
                _udp.Send(_sendBuffer, StylusPacket.SizeInBytes, target);
                if (duplicateForWlanReliability)
                {
                    // Duplicate critical state transitions (Down/Up/Hover); receiver deduplicates by Sequence
                    _udp.Send(_sendBuffer, StylusPacket.SizeInBytes, target);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "UDP stylus packet send failed.");
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                UdpReceiveResult result = await _udp.ReceiveAsync(ct).ConfigureAwait(false);
                if (!StylusPacket.TryRead(result.Buffer, out StylusPacket packet))
                {
                    continue;
                }

                switch (packet.PacketType)
                {
                    case StylusPacketType.StylusSample:
                        if (IsSequenceNewer(packet.Sequence))
                        {
                            StylusSampleReceived?.Invoke(packet, result.RemoteEndPoint);
                        }
                        break;

                    case StylusPacketType.Ping:
                        StylusPacket pong = StylusPacket.CreatePong(packet.Sequence, packet.TimestampMicroseconds);
                        byte[] pongBytes = new byte[StylusPacket.SizeInBytes];
                        pong.WriteTo(pongBytes);
                        await _udp.SendAsync(pongBytes, result.RemoteEndPoint, ct).ConfigureAwait(false);
                        break;

                    case StylusPacketType.Pong:
                        long nowUs = System.Diagnostics.Stopwatch.GetTimestamp() * 1_000_000L / System.Diagnostics.Stopwatch.Frequency;
                        if (nowUs >= packet.TimestampMicroseconds)
                        {
                            double rttMs = (nowUs - packet.TimestampMicroseconds) / 1000.0;
                            LatencyMeasuredMs?.Invoke(rttMs);
                        }
                        break;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "UDP stylus receive error.");
            }
        }
    }

    private bool IsSequenceNewer(uint sequence)
    {
        if (!_hasReceivedSample)
        {
            _hasReceivedSample = true;
            _lastSampleSequence = sequence;
            return true;
        }

        // Handle uint wrap-around via signed delta
        int delta = unchecked((int)(sequence - _lastSampleSequence));
        if (delta > 0)
        {
            _lastSampleSequence = sequence;
            return true;
        }

        return false;
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        try { _udp.Close(); } catch { /* ignore */ }
        _udp.Dispose();

        if (_receiveTask is not null)
        {
            try { await _receiveTask.ConfigureAwait(false); } catch { /* ignore */ }
        }

        _cts.Dispose();
    }
}
