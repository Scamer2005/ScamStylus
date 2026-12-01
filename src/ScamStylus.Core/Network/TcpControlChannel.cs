using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using ScamStylus.Core.Protocol;

namespace ScamStylus.Core.Network;

public sealed class TcpControlChannel : IAsyncDisposable
{
    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();

    public IPEndPoint? RemoteEndPoint => _client.Client.RemoteEndPoint as IPEndPoint;
    public bool IsConnected => _client.Connected && !_cts.IsCancellationRequested;

    public event Action<ControlEnvelope>? MessageReceived;
    public event Action<Exception?>? Disconnected;

    public TcpControlChannel(TcpClient client, ILogger logger)
    {
        _client = client;
        _client.NoDelay = true;
        _stream = client.GetStream();
        _logger = logger;
    }

    public void StartReceiveLoop()
    {
        _ = Task.Run(() => ReceiveLoopAsync(_cts.Token));
    }

    public async Task SendAsync(ControlEnvelope envelope, CancellationToken cancellationToken = default)
    {
        if (!IsConnected)
        {
            return;
        }

        byte[] body = envelope.SerializeEnvelope();
        if (body.Length > ProtocolConstants.MaxControlMessageBytes)
        {
            throw new InvalidOperationException($"Control payload too large: {body.Length} bytes.");
        }

        byte[] lengthPrefix = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lengthPrefix, body.Length);

        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(lengthPrefix, cancellationToken).ConfigureAwait(false);
            await _stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
            await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        Exception? disconnectReason = null;
        byte[] lengthBuf = new byte[4];

        try
        {
            while (!ct.IsCancellationRequested)
            {
                bool gotLength = await VideoStreamFraming.ReadExactAsync(_stream, lengthBuf, ct).ConfigureAwait(false);
                if (!gotLength)
                {
                    break;
                }

                int length = BinaryPrimitives.ReadInt32LittleEndian(lengthBuf);
                if (length <= 0 || length > ProtocolConstants.MaxControlMessageBytes)
                {
                    throw new InvalidDataException($"Invalid control message length: {length}");
                }

                byte[] payload = new byte[length];
                bool gotPayload = await VideoStreamFraming.ReadExactAsync(_stream, payload, ct).ConfigureAwait(false);
                if (!gotPayload)
                {
                    break;
                }

                ControlEnvelope? envelope = ControlEnvelope.DeserializeEnvelope(payload);
                if (envelope is not null)
                {
                    MessageReceived?.Invoke(envelope);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal close
        }
        catch (Exception ex)
        {
            disconnectReason = ex;
            _logger.LogDebug(ex, "TCP control channel receive loop terminated.");
        }
        finally
        {
            Disconnected?.Invoke(disconnectReason);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        try { _stream.Close(); } catch { /* ignore */ }
        try { _client.Close(); } catch { /* ignore */ }
        _sendLock.Dispose();
        _cts.Dispose();
    }
}
