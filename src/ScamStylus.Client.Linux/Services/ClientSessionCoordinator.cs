using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using ScamStylus.Client.Linux.Input;
using ScamStylus.Client.Linux.Video;
using ScamStylus.Core.Models;
using ScamStylus.Core.Network;
using ScamStylus.Core.Protocol;

namespace ScamStylus.Client.Linux.Services;

public sealed record ClientUiState(
    ConnectionState ConnectionState,
    ConnectionTransportType TransportType,
    string StatusMessage,
    DisplayStreamMode StreamMode,
    DisplayRotation Rotation,
    bool IsTouchLocked,
    bool UsingEvdevStylus,
    double LatencyMs,
    string DecoderBackend);

public sealed class ClientSessionCoordinator : IAsyncDisposable
{
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<ClientSessionCoordinator> _logger;
    private readonly UdpDiscoveryService _discovery;
    private readonly UdpStylusTransport _stylusTransport;
    private readonly EvdevStylusReader _evdevStylusReader;
    private readonly TouchLockManager _touchLock;
    private readonly FfmpegVaapiDecoder _decoder;

    private readonly ConcurrentDictionary<IPAddress, DiscoveredHost> _discoveredHosts = new();
    private readonly SemaphoreSlim _connectGate = new(1, 1);

    private EvdevScanResult _scanResult = new(null, null, false);
    private StylusCapabilities _capabilities = new();
    private CancellationTokenSource? _cts;
    private Task? _connectionManagerTask;
    private TcpControlChannel? _controlChannel;
    private TcpClient? _videoClient;
    private Task? _videoReceiveTask;

    private ConnectionState _state = ConnectionState.Discovering;
    private ConnectionTransportType _transport = ConnectionTransportType.Unknown;
    private DisplayStreamMode _mode = DisplayStreamMode.MirrorDisplay;
    private DisplayRotation _rotation = DisplayRotation.Deg0;
    private string _statusMessage = "Suche ScamStylus Host im Netzwerk...";
    private double _latencyMs;
    private bool _canvasActive = true;
    private bool _manualTouchUnlock;
    private bool _usingEvdev;
    private uint _fallbackSeq;
    private StylusButtonFlags _lastSentStylusFlags;
    private int _screenW = 1920;
    private int _screenH = 1080;

    public event Action<ClientUiState>? StateChanged;
    public event Action<DecodedFrame>? FrameDecoded;

    public bool IsUsingEvdevStylus => _usingEvdev;

    public ClientSessionCoordinator(ILoggerFactory loggerFactory)
    {
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<ClientSessionCoordinator>();
        _discovery = new UdpDiscoveryService(loggerFactory.CreateLogger<UdpDiscoveryService>());
        _stylusTransport = new UdpStylusTransport(loggerFactory.CreateLogger<UdpStylusTransport>(), 0);
        _evdevStylusReader = new EvdevStylusReader(loggerFactory.CreateLogger<EvdevStylusReader>());
        _touchLock = new TouchLockManager(loggerFactory.CreateLogger<TouchLockManager>());
        _decoder = new FfmpegVaapiDecoder(loggerFactory.CreateLogger<FfmpegVaapiDecoder>());

        _discovery.HostDiscovered += OnHostDiscovered;
        _evdevStylusReader.SampleReady += OnEvdevSampleReady;
        _evdevStylusReader.ReaderFaulted += msg =>
        {
            _logger.LogWarning("Evdev stylus reader faulted: {Message}; falling back to Avalonia pointer.", msg);
            _usingEvdev = false;
            PublishState();
        };
        _stylusTransport.LatencyMeasuredMs += rtt =>
        {
            _latencyMs = rtt;
            PublishState();
        };
        _decoder.FrameDecoded += frame => FrameDecoded?.Invoke(frame);
    }

    public void SetScreenSize(int width, int height)
    {
        _screenW = Math.Max(1, width);
        _screenH = Math.Max(1, height);
    }

    public void Start()
    {
        if (_cts is not null)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        _scanResult = EvdevDeviceScanner.ScanDevices(_logger);
        _capabilities = EvdevDeviceScanner.ToCapabilities(_scanResult);

        _stylusTransport.StartListening();
        _decoder.Initialize(_screenW, _screenH);

        if (_scanResult.StylusDevice is not null && _evdevStylusReader.Start(_scanResult.StylusDevice))
        {
            _usingEvdev = true;
        }
        else
        {
            _usingEvdev = false;
            _logger.LogInformation("Using Avalonia pointer input fallback (evdev device unavailable or permission denied).");
        }

        ApplyTouchLockPolicy();
        _discovery.StartClientScanner();
        _connectionManagerTask = Task.Run(() => ConnectionManagerLoopAsync(_cts.Token));
        PublishState();
    }

    public void SetCanvasActive(bool active)
    {
        _canvasActive = active;
        ApplyTouchLockPolicy();
        PublishState();
    }

    public void ToggleManualTouchLock()
    {
        _manualTouchUnlock = !_manualTouchUnlock;
        ApplyTouchLockPolicy();
        _ = SendClientStatusAsync();
        PublishState();
    }

    public void SendFallbackPointerSample(
        float normalizedX,
        float normalizedY,
        float pressure,
        float tiltX,
        float tiltY,
        StylusButtonFlags flags)
    {
        if (_usingEvdev || _state != ConnectionState.Connected)
        {
            return;
        }

        long nowUs = Stopwatch.GetTimestamp() * 1_000_000L / Stopwatch.Frequency;
        uint seq = Interlocked.Increment(ref _fallbackSeq);
        bool stateEdge = flags != _lastSentStylusFlags;
        _lastSentStylusFlags = flags;
        _stylusTransport.SendPacket(
            StylusPacket.CreateSample(seq, nowUs, normalizedX, normalizedY, pressure, tiltX, tiltY, flags),
            duplicateForWlanReliability: stateEdge);
    }

    private void ApplyTouchLockPolicy()
    {
        bool shouldLock = _canvasActive && !_manualTouchUnlock;
        if (shouldLock)
        {
            _touchLock.LockTouchscreen(_scanResult.TouchDevice);
        }
        else
        {
            _touchLock.UnlockTouchscreen();
        }
    }

    private void OnEvdevSampleReady(StylusPacket sample)
    {
        if (_state == ConnectionState.Connected && _canvasActive)
        {
            bool stateEdge = sample.Flags != _lastSentStylusFlags;
            _lastSentStylusFlags = sample.Flags;
            _stylusTransport.SendPacket(sample, duplicateForWlanReliability: stateEdge);
        }
    }

    private void OnHostDiscovered(DiscoveredHost host)
    {
        _discoveredHosts[host.Address] = host;
    }

    private async Task ConnectionManagerLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_state != ConnectionState.Connected)
                {
                    DiscoveredHost? best = SelectBestHost();
                    if (best is not null)
                    {
                        await TryConnectToHostAsync(best, ct).ConfigureAwait(false);
                    }
                }
                else if (_controlChannel is { IsConnected: true })
                {
                    await _controlChannel.SendAsync(
                        ControlEnvelope.Create(ControlMessageType.Heartbeat, new HeartbeatPayload()), ct)
                        .ConfigureAwait(false);
                }

                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Client connection manager tick error.");
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
        }
    }

    private DiscoveredHost? SelectBestHost()
    {
        DateTime cutoff = DateTime.UtcNow.AddSeconds(-5);
        return _discoveredHosts.Values
            .Where(h => h.LastSeenUtc >= cutoff)
            .OrderBy(h => NetworkInterfaceClassifier.GetTransportPriority(h.TransportType))
            .ThenByDescending(h => h.LastSeenUtc)
            .FirstOrDefault();
    }

    private async Task TryConnectToHostAsync(DiscoveredHost host, CancellationToken ct)
    {
        if (!await _connectGate.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            _state = ConnectionState.Connecting;
            _statusMessage = $"Verbinde mit {host.HostName} ({host.Address})...";
            PublishState();

            var tcp = new TcpClient { NoDelay = true };
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(4));

            await tcp.ConnectAsync(host.Address, host.ControlPort, timeoutCts.Token).ConfigureAwait(false);

            var channel = new TcpControlChannel(tcp, _loggerFactory.CreateLogger<TcpControlChannel>());
            _controlChannel = channel;

            channel.MessageReceived += env => HandleControlMessage(host.Address, env);
            channel.Disconnected += _ex => _ = DisconnectCurrentSessionAsync("Verbindung zum Host getrennt.");
            channel.StartReceiveLoop();

            var hello = new ClientHelloPayload
            {
                ClientName = Environment.MachineName,
                OsDescription = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
                ScreenWidth = _screenW,
                ScreenHeight = _screenH,
                StylusCapabilities = _capabilities,
                ClientStylusPort = _stylusTransport.LocalPort
            };

            await channel.SendAsync(ControlEnvelope.Create(ControlMessageType.Hello, hello), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed connecting to {Host}", host.Address);
            await DisconnectCurrentSessionAsync("Suche ScamStylus Host im Netzwerk...").ConfigureAwait(false);
        }
        finally
        {
            _connectGate.Release();
        }
    }

    private void HandleControlMessage(IPAddress hostAddress, ControlEnvelope env)
    {
        switch (env.Type)
        {
            case ControlMessageType.HelloAck:
                HostHelloAckPayload? ack = env.DeserializePayload<HostHelloAckPayload>();
                if (ack is not null)
                {
                    _state = ConnectionState.Connected;
                    _transport = UdpDiscoveryService.ResolveTransportForRemoteIp(hostAddress);
                    _mode = ack.ActiveSettings.Mode;
                    _rotation = ack.ActiveSettings.Rotation;
                    _statusMessage = $"Verbunden mit {ack.HostName}";

                    _stylusTransport.SetRemoteEndpoint(new IPEndPoint(hostAddress, ack.HostStylusPort));
                    StartVideoReceiver(hostAddress, ack.HostVideoPort);
                    _ = SendClientStatusAsync();
                    PublishState();
                }
                break;

            case ControlMessageType.HostConfig:
                HostConfigUpdatePayload? cfg = env.DeserializePayload<HostConfigUpdatePayload>();
                if (cfg is not null)
                {
                    bool resumedFromBlack = _mode == DisplayStreamMode.BlackScreenInputOnly &&
                                            cfg.Settings.Mode == DisplayStreamMode.MirrorDisplay;
                    _mode = cfg.Settings.Mode;
                    _rotation = cfg.Settings.Rotation;

                    if (resumedFromBlack && _controlChannel is { IsConnected: true })
                    {
                        _decoder.Reset();
                        _ = _controlChannel.SendAsync(ControlEnvelope.Create(ControlMessageType.RequestKeyframe, new HeartbeatPayload()));
                    }

                    PublishState();
                }
                break;

            case ControlMessageType.Goodbye:
                _ = DisconnectCurrentSessionAsync("Host wurde beendet.");
                break;
        }
    }

    private void StartVideoReceiver(IPAddress hostAddress, int videoPort)
    {
        StopVideoReceiver();
        CancellationToken ct = _cts?.Token ?? CancellationToken.None;
        _videoReceiveTask = Task.Run(() => VideoReceiveLoopAsync(hostAddress, videoPort, ct), ct);
    }

    private async Task VideoReceiveLoopAsync(IPAddress hostAddress, int videoPort, CancellationToken ct)
    {
        try
        {
            var client = new TcpClient();
            _videoClient = client;
            await client.ConnectAsync(hostAddress, videoPort, ct).ConfigureAwait(false);
            SocketTuningHelper.ConfigureLowLatencyVideoTcp(client.Client, bufferBytes: 65536);
            NetworkStream stream = client.GetStream();

            while (!ct.IsCancellationRequested && _state == ConnectionState.Connected)
            {
                (VideoFrameHeader Header, byte[] Payload)? frame =
                    await VideoStreamFraming.ReadFrameAsync(stream, ct).ConfigureAwait(false);

                SocketTuningHelper.RefreshLinuxTcpQuickAck(client.Client);

                if (frame is null)
                {
                    break;
                }

                VideoFrameHeader header = frame.Value.Header;
                _rotation = header.Rotation;

                if (header.FrameType == VideoFrameType.StreamPaused)
                {
                    _mode = DisplayStreamMode.BlackScreenInputOnly;
                    PublishState();
                    continue;
                }

                if (_mode != DisplayStreamMode.BlackScreenInputOnly)
                {
                    _decoder.DecodeAccessUnit(frame.Value.Payload, header.Width, header.Height);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal close
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Video receive loop terminated.");
        }
    }

    private void StopVideoReceiver()
    {
        try { _videoClient?.Close(); } catch { /* ignore */ }
        _videoClient = null;
    }

    private async Task SendClientStatusAsync()
    {
        TcpControlChannel? ch = _controlChannel;
        if (ch is not { IsConnected: true })
        {
            return;
        }

        string? warning = _scanResult.PermissionDenied
            ? "Keine udev-Berechtigung für /dev/input/event* – Fallback-Modus aktiv. Bitte .deb-Paket installieren."
            : null;

        try
        {
            await ch.SendAsync(ControlEnvelope.Create(
                ControlMessageType.ClientStatus,
                new ClientStatusPayload
                {
                    IsTouchLocked = _touchLock.IsLocked,
                    DecoderBackend = _decoder.ActiveBackend,
                    WarningMessage = warning
                })).ConfigureAwait(false);
        }
        catch
        {
            // Ignore transient send error
        }
    }

    private async Task DisconnectCurrentSessionAsync(string reason)
    {
        StopVideoReceiver();

        if (_controlChannel is not null)
        {
            TcpControlChannel old = _controlChannel;
            _controlChannel = null;
            await old.DisposeAsync().ConfigureAwait(false);
        }

        _state = ConnectionState.Discovering;
        _transport = ConnectionTransportType.Unknown;
        _latencyMs = 0;
        _statusMessage = reason;
        PublishState();
    }

    private void PublishState()
    {
        StateChanged?.Invoke(new ClientUiState(
            _state,
            _transport,
            _statusMessage,
            _mode,
            _rotation,
            _touchLock.IsLocked,
            _usingEvdev,
            _latencyMs,
            _decoder.ActiveBackend));
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        }

        _evdevStylusReader.Dispose();
        _touchLock.Dispose();
        _discovery.Stop();
        StopVideoReceiver();

        if (_controlChannel is not null)
        {
            try
            {
                await _controlChannel.SendAsync(ControlEnvelope.Create(ControlMessageType.Goodbye, new HeartbeatPayload())).ConfigureAwait(false);
            }
            catch { /* ignore */ }
            await _controlChannel.DisposeAsync().ConfigureAwait(false);
        }

        await _stylusTransport.DisposeAsync().ConfigureAwait(false);
        await _discovery.DisposeAsync().ConfigureAwait(false);
        _decoder.Dispose();

        if (_connectionManagerTask is not null) { try { await _connectionManagerTask.ConfigureAwait(false); } catch { /* ignore */ } }
        if (_videoReceiveTask is not null) { try { await _videoReceiveTask.ConfigureAwait(false); } catch { /* ignore */ } }

        _connectGate.Dispose();
        _cts?.Dispose();
    }
}
