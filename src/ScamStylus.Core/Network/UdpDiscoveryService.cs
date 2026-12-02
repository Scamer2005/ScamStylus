using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using ScamStylus.Core.Models;
using ScamStylus.Core.Protocol;

namespace ScamStylus.Core.Network;

public sealed record DiscoveryMessage
{
    public string Signature { get; init; } = ProtocolConstants.DiscoverySignature;
    public string Role { get; init; } = "Host"; // "Host" or "ClientProbe"
    public string MachineName { get; init; } = Environment.MachineName;
    public int ControlPort { get; init; } = ProtocolConstants.ControlPort;
    public ConnectionTransportType SenderTransport { get; init; } = ConnectionTransportType.Unknown;
    public long TimestampUtcTicks { get; init; } = DateTime.UtcNow.Ticks;
}

public sealed record DiscoveredHost(
    IPAddress Address,
    int ControlPort,
    string HostName,
    ConnectionTransportType TransportType,
    DateTime LastSeenUtc);

public sealed class UdpDiscoveryService : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly ILogger<UdpDiscoveryService> _logger;
    private readonly int _discoveryPort;
    private readonly int _controlPort;
    private UdpClient? _udpClient;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    public event Action<DiscoveredHost>? HostDiscovered;

    public UdpDiscoveryService(
        ILogger<UdpDiscoveryService> logger,
        int discoveryPort = ProtocolConstants.DiscoveryPort,
        int controlPort = ProtocolConstants.ControlPort)
    {
        _logger = logger;
        _discoveryPort = discoveryPort;
        _controlPort = controlPort;
    }

    public void StartHostBroadcaster()
    {
        Stop();
        _cts = new CancellationTokenSource();
        _udpClient = CreateBoundBroadcastClient(_discoveryPort);
        _loopTask = Task.Run(() => RunHostLoopAsync(_udpClient, _cts.Token));
    }

    public void StartClientScanner()
    {
        Stop();
        _cts = new CancellationTokenSource();
        _udpClient = CreateBoundBroadcastClient(_discoveryPort);
        _loopTask = Task.Run(() => RunClientLoopAsync(_udpClient, _cts.Token));
    }

    public void Stop()
    {
        try
        {
            _cts?.Cancel();
            _udpClient?.Close();
            _udpClient?.Dispose();
        }
        catch
        {
            // Ignore shutdown socket errors
        }
        finally
        {
            _udpClient = null;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private static UdpClient CreateBoundBroadcastClient(int port)
    {
        var client = new UdpClient();
        client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        client.EnableBroadcast = true;
        client.Client.Bind(new IPEndPoint(IPAddress.Any, port));
        return client;
    }

    private async Task RunHostLoopAsync(UdpClient client, CancellationToken ct)
    {
        Task receiveTask = ReceiveHostProbesAsync(client, ct);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                await BroadcastHostBeaconsAsync(client, ct).ConfigureAwait(false);
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Host discovery broadcast loop encountered an error.");
        }

        try { await receiveTask.ConfigureAwait(false); } catch { /* ignore */ }
    }

    private async Task ReceiveHostProbesAsync(UdpClient client, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                UdpReceiveResult result = await client.ReceiveAsync(ct).ConfigureAwait(false);
                DiscoveryMessage? msg = TryDeserialize(result.Buffer);
                if (msg is null || msg.Role != "ClientProbe")
                {
                    continue;
                }

                ConnectionTransportType localTransport = ResolveTransportForRemoteIp(result.RemoteEndPoint.Address);
                byte[] replyBytes = SerializeMessage(new DiscoveryMessage
                {
                    Role = "Host",
                    MachineName = Environment.MachineName,
                    ControlPort = _controlPort,
                    SenderTransport = localTransport
                });

                await client.SendAsync(replyBytes, result.RemoteEndPoint, ct).ConfigureAwait(false);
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
                _logger.LogDebug(ex, "Discovery probe listener error.");
            }
        }
    }

    private async Task BroadcastHostBeaconsAsync(UdpClient client, CancellationToken ct)
    {
        IReadOnlyList<LocalNetworkEndpointInfo> endpoints = NetworkInterfaceClassifier.GetActiveIpv4Endpoints();
        var sentBroadcasts = new HashSet<IPAddress>();

        foreach (LocalNetworkEndpointInfo ep in endpoints)
        {
            if (!sentBroadcasts.Add(ep.BroadcastAddress))
            {
                continue;
            }

            byte[] bytes = SerializeMessage(new DiscoveryMessage
            {
                Role = "Host",
                MachineName = Environment.MachineName,
                ControlPort = _controlPort,
                SenderTransport = ep.TransportType
            });

            try
            {
                await client.SendAsync(bytes, new IPEndPoint(ep.BroadcastAddress, _discoveryPort), ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed sending broadcast on {Broadcast}", ep.BroadcastAddress);
            }
        }

        if (!sentBroadcasts.Contains(IPAddress.Broadcast))
        {
            byte[] bytes = SerializeMessage(new DiscoveryMessage
            {
                Role = "Host",
                MachineName = Environment.MachineName,
                ControlPort = _controlPort,
                SenderTransport = ConnectionTransportType.Unknown
            });

            try
            {
                await client.SendAsync(bytes, new IPEndPoint(IPAddress.Broadcast, _discoveryPort), ct).ConfigureAwait(false);
            }
            catch
            {
                // Best effort
            }
        }
    }

    private async Task RunClientLoopAsync(UdpClient client, CancellationToken ct)
    {
        Task probeTask = SendClientProbesAsync(client, ct);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                UdpReceiveResult result = await client.ReceiveAsync(ct).ConfigureAwait(false);
                DiscoveryMessage? msg = TryDeserialize(result.Buffer);
                if (msg is null || msg.Role != "Host")
                {
                    continue;
                }

                ConnectionTransportType transport = ResolveTransportForRemoteIp(result.RemoteEndPoint.Address);
                if (transport == ConnectionTransportType.Unknown)
                {
                    transport = msg.SenderTransport;
                }

                HostDiscovered?.Invoke(new DiscoveredHost(
                    result.RemoteEndPoint.Address,
                    msg.ControlPort > 0 ? msg.ControlPort : _controlPort,
                    msg.MachineName,
                    transport,
                    DateTime.UtcNow));
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        catch (ObjectDisposedException)
        {
            // Normal shutdown
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Client discovery listener stopped unexpectedly.");
        }

        try { await probeTask.ConfigureAwait(false); } catch { /* ignore */ }
    }

    private async Task SendClientProbesAsync(UdpClient client, CancellationToken ct)
    {
        byte[] probeBytes = SerializeMessage(new DiscoveryMessage
        {
            Role = "ClientProbe",
            MachineName = Environment.MachineName,
            ControlPort = _controlPort
        });

        while (!ct.IsCancellationRequested)
        {
            IReadOnlyList<LocalNetworkEndpointInfo> endpoints = NetworkInterfaceClassifier.GetActiveIpv4Endpoints();
            var targets = new HashSet<IPAddress> { IPAddress.Broadcast };
            foreach (LocalNetworkEndpointInfo ep in endpoints)
            {
                targets.Add(ep.BroadcastAddress);
            }

            foreach (IPAddress target in targets)
            {
                try
                {
                    await client.SendAsync(probeBytes, new IPEndPoint(target, _discoveryPort), ct).ConfigureAwait(false);
                }
                catch
                {
                    // Best effort
                }
            }

            try
            {
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public static ConnectionTransportType ResolveTransportForRemoteIp(IPAddress remoteAddress)
    {
        try
        {
            byte[] remoteBytes = remoteAddress.GetAddressBytes();
            if (remoteBytes.Length == 4 && remoteBytes[0] == 172 && remoteBytes[1] == 31 && remoteBytes[2] == 66)
            {
                return ConnectionTransportType.UsbNetwork;
            }

            foreach (LocalNetworkEndpointInfo local in NetworkInterfaceClassifier.GetActiveIpv4Endpoints())
            {
                if (local.BroadcastAddress.Equals(NetworkInterfaceClassifier.ComputeBroadcastAddress(remoteAddress, IPAddress.Parse("255.255.255.0"))))
                {
                    return local.TransportType;
                }
            }
        }
        catch
        {
            // Fall back safely so control channel message handling cannot crash
        }

        return ConnectionTransportType.Unknown;
    }

    private static byte[] SerializeMessage(DiscoveryMessage msg) =>
        JsonSerializer.SerializeToUtf8Bytes(msg, JsonOptions);

    private static DiscoveryMessage? TryDeserialize(byte[] buffer)
    {
        try
        {
            DiscoveryMessage? msg = JsonSerializer.Deserialize<DiscoveryMessage>(buffer, JsonOptions);
            if (msg is null || !string.Equals(msg.Signature, ProtocolConstants.DiscoverySignature, StringComparison.Ordinal))
            {
                return null;
            }
            return msg;
        }
        catch
        {
            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Stop();
        if (_loopTask is not null)
        {
            try { await _loopTask.ConfigureAwait(false); } catch { /* ignore */ }
        }
    }
}
