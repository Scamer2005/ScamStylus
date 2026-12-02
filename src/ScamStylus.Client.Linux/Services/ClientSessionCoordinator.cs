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
    bool IsTouchAsStylusActive,
    bool UsingEvdevStylus,
    double LatencyMs,
    string DecoderBackend,
    bool HasVideoFrames,
    string VideoStatus);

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
    private readonly SemaphoreSlim _sessionGate = new(1, 1);

    private EvdevScanResult _scanResult = new(null, null, false);
    private StylusCapabilities _capabilities = new();
    private CancellationTokenSource? _cts;
    private Task? _connectionManagerTask;
    private TcpControlChannel? _controlChannel;
    private TaskCompletionSource<bool>? _helloAckTcs;
    private CancellationTokenSource? _videoCts;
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
    private bool _allowTouchAsStylus;
    private bool _usingEvdev;
    private uint _stylusSeq;
    private StylusButtonFlags _lastSentStylusFlags;
    private int _screenW = 1920;
    private int _screenH = 1080;
    private bool _hasVideoFrames;
    private string _videoStatus = "Warte auf Host...";

    public event Action<ClientUiState>? StateChanged;
    public event Action<DecodedFrame>? FrameDecoded;

    public bool IsUsingEvdevStylus => _usingEvdev;
    public bool IsTouchAsStylusActive => _allowTouchAsStylus && _canvasActive;
    public DisplayStreamMode StreamMode => _mode;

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
        _decoder.FrameDecoded += frame =>
        {
            if (!_hasVideoFrames)
            {
                _hasVideoFrames = true;
                _videoStatus = $"Video {frame.Width}×{frame.Height}";
                PublishState();
            }
            FrameDecoded?.Invoke(frame);
        };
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

        ApplyTouchPolicy();
        _discovery.StartClientScanner();
        _connectionManagerTask = Task.Run(() => ConnectionManagerLoopAsync(_cts.Token));
        PublishState();
    }

    public void SetCanvasActive(bool active)
    {
        _canvasActive = active;
        ApplyTouchPolicy();
        _ = SendClientStatusAsync();
        PublishState();
    }

    public void ToggleManualTouchLock()
    {
        _manualTouchUnlock = !_manualTouchUnlock;
        ApplyTouchPolicy();
        _ = SendClientStatusAsync();
        PublishState();
    }

    public void ToggleTouchAsStylus()
    {
        _allowTouchAsStylus = !_allowTouchAsStylus;
        if (_allowTouchAsStylus)
        {
            _manualTouchUnlock = false;
        }

        ApplyTouchPolicy();
        _ = SendTouchModeToHostAsync(_allowTouchAsStylus);
        _ = SendClientStatusAsync();
        PublishState();
    }

    public void SendFallbackPointerSample(
        float normalizedX,
        float normalizedY,
        float pressure,
        float tiltX,
        float tiltY,
        StylusButtonFlags flags,
        bool isTouchInput = false)
    {
        if (_state != ConnectionState.Connected || !_canvasActive)
        {
            return;
        }

        if (isTouchInput)
        {
            if (!_allowTouchAsStylus)
            {
                return;
            }
        }
        else if (_usingEvdev)
        {
            return;
        }

        long nowUs = Stopwatch.GetTimestamp() * 1_000_000L / Stopwatch.Frequency;
        uint seq = Interlocked.Increment(ref _stylusSeq);
        bool stateEdge = flags != _lastSentStylusFlags;
        _lastSentStylusFlags = flags;
        _stylusTransport.SendPacket(
            StylusPacket.CreateSample(seq, nowUs, normalizedX, normalizedY, pressure, tiltX, tiltY, flags),
            duplicateForWlanReliability: stateEdge);
    }

    private void ApplyTouchPolicy()
    {
        _evdevStylusReader.ForwardTouchAsStylus = _allowTouchAsStylus && _canvasActive;

        // Touch is locked ONLY when canvas is active, user hasn't manually unlocked it, and Touch-as-Stylus is OFF
        bool shouldLock = _canvasActive && !_manualTouchUnlock && !_allowTouchAsStylus;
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
            StylusPacket orderedSample = sample with { Sequence = Interlocked.Increment(ref _stylusSeq) };
            bool stateEdge = orderedSample.Flags != _lastSentStylusFlags;
            _lastSentStylusFlags = orderedSample.Flags;
            _stylusTransport.SendPacket(orderedSample, duplicateForWlanReliability: stateEdge);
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
                if (_state is ConnectionState.Disconnected or ConnectionState.Discovering)
                {
                    DiscoveredHost? best = SelectBestHost();
                    if (best is not null)
                    {
                        await TryConnectToHostAsync(best, ct).ConfigureAwait(false);
                    }
                }
                else if (_state == ConnectionState.Connected && _controlChannel is { IsConnected: true })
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
                _logger.LogWarning(ex, "Client connection manager tick error.");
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
        if (!await _sessionGate.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return;
        }

        TcpControlChannel? channel = null;
        bool handshakeCompleted = false;

        try
        {
            if (_state is ConnectionState.Connected or ConnectionState.Connecting)
            {
                return;
            }

            if (_controlChannel is not null)
            {
                TcpControlChannel old = _controlChannel;
                _controlChannel = null;
                await old.DisposeAsync().ConfigureAwait(false);
            }

            _state = ConnectionState.Connecting;
            _statusMessage = $"Verbinde mit {host.HostName} ({host.Address})...";
            PublishState();

            var tcp = new TcpClient { NoDelay = true };
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(4));

            await tcp.ConnectAsync(host.Address, host.ControlPort, timeoutCts.Token).ConfigureAwait(false);

            channel = new TcpControlChannel(tcp, _loggerFactory.CreateLogger<TcpControlChannel>());
            var helloAckTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _helloAckTcs = helloAckTcs;
            _controlChannel = channel;

            channel.MessageReceived += env => HandleControlMessage(host.Address, env);
            channel.Disconnected += ex =>
            {
                _logger.LogInformation(ex, "Control channel disconnected from host {Host}.", host.Address);
                helloAckTcs.TrySetResult(false);
                _ = DisconnectCurrentSessionAsync("Verbindung zum Host getrennt.", channel);
            };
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

            await channel.SendAsync(ControlEnvelope.Create(ControlMessageType.Hello, hello), timeoutCts.Token).ConfigureAwait(false);

            using var ackTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ackTimeoutCts.CancelAfter(TimeSpan.FromSeconds(3));
            using CancellationTokenRegistration reg = ackTimeoutCts.Token.Register(() => helloAckTcs.TrySetResult(false));

            handshakeCompleted = await helloAckTcs.Task.ConfigureAwait(false);
            if (!handshakeCompleted)
            {
                _logger.LogWarning("Did not receive HelloAck from {Host} within timeout; resetting session.", host.Address);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed connecting to {Host}:{Port}", host.Address, host.ControlPort);
        }
        finally
        {
            _helloAckTcs = null;
            _sessionGate.Release();
        }

        if (!handshakeCompleted && !ct.IsCancellationRequested)
        {
            await DisconnectCurrentSessionAsync("Suche ScamStylus Host im Netzwerk...", channel).ConfigureAwait(false);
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
                    _allowTouchAsStylus = ack.ActiveSettings.AllowTouchAsStylus;
                    _statusMessage = $"Verbunden mit {ack.HostName}";

                    ApplyTouchPolicy();
                    _stylusTransport.SetRemoteEndpoint(new IPEndPoint(hostAddress, ack.HostStylusPort));
                    StartVideoReceiver(hostAddress, ack.HostVideoPort);
                    _ = SendClientStatusAsync();
                    PublishState();
                    _helloAckTcs?.TrySetResult(true);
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
                    _allowTouchAsStylus = cfg.Settings.AllowTouchAsStylus;

                    ApplyTouchPolicy();
                    _ = SendClientStatusAsync();

                    if (resumedFromBlack && _controlChannel is { IsConnected: true })
                    {
                        _decoder.Reset();
                        _ = _controlChannel.SendAsync(ControlEnvelope.Create(ControlMessageType.RequestKeyframe, new HeartbeatPayload()));
                    }

                    PublishState();
                }
                break;

            case ControlMessageType.Goodbye:
                _ = DisconnectCurrentSessionAsync("Host wurde beendet.", _controlChannel);
                break;
        }
    }

    private void StartVideoReceiver(IPAddress hostAddress, int videoPort)
    {
        StopVideoReceiver();
        CancellationToken baseCt = _cts?.Token ?? CancellationToken.None;
        _videoCts = CancellationTokenSource.CreateLinkedTokenSource(baseCt);
        CancellationToken ct = _videoCts.Token;
        _videoReceiveTask = Task.Run(() => VideoReceiveLoopAsync(hostAddress, videoPort, ct), ct);
    }

    private async Task VideoReceiveLoopAsync(IPAddress hostAddress, int videoPort, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _state == ConnectionState.Connected)
        {
            TcpClient? client = null;
            try
            {
                client = new TcpClient();
                _videoClient = client;

                using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectTimeout.CancelAfter(TimeSpan.FromSeconds(3));
                await client.ConnectAsync(hostAddress, videoPort, connectTimeout.Token).ConfigureAwait(false);

                SocketTuningHelper.ConfigureLowLatencyVideoTcp(client.Client, bufferBytes: 65536);
                _logger.LogInformation("Connected to video stream {Host}:{Port}.", hostAddress, videoPort);
                _videoStatus = "Stream verbunden · Warte auf Keyframe...";
                PublishState();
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
                        _videoStatus = "Black-Screen-Modus";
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
                break;
            }
            catch (Exception ex)
            {
                _hasVideoFrames = false;
                _videoStatus = $"Video-Stream-Fehler ({ex.GetType().Name})";
                PublishState();
                _logger.LogWarning(ex, "Video receive connection to {Host}:{Port} failed or closed; retrying...", hostAddress, videoPort);
            }
            finally
            {
                try { client?.Close(); } catch { /* ignore */ }
                if (ReferenceEquals(_videoClient, client))
                {
                    _videoClient = null;
                }
            }

            if (!ct.IsCancellationRequested && _state == ConnectionState.Connected)
            {
                try { await Task.Delay(500, ct).ConfigureAwait(false); } catch { break; }
            }
        }
    }

    private void StopVideoReceiver()
    {
        try { _videoCts?.Cancel(); } catch { /* ignore */ }
        try { _videoClient?.Close(); } catch { /* ignore */ }
        _videoClient = null;
        _videoCts?.Dispose();
        _videoCts = null;
    }

    private async Task SendTouchModeToHostAsync(bool enabled)
    {
        TcpControlChannel? ch = _controlChannel;
        if (ch is not { IsConnected: true })
        {
            return;
        }

        try
        {
            await ch.SendAsync(ControlEnvelope.Create(
                ControlMessageType.ClientTouchMode,
                new ClientTouchModePayload { AllowTouchAsStylus = enabled })).ConfigureAwait(false);
        }
        catch
        {
            // Ignore transient send error
        }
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
                    IsTouchAsStylusActive = IsTouchAsStylusActive,
                    DecoderBackend = _decoder.ActiveBackend,
                    WarningMessage = warning
                })).ConfigureAwait(false);
        }
        catch
        {
            // Ignore transient send error
        }
    }

    private async Task DisconnectCurrentSessionAsync(string reason, TcpControlChannel? expectedChannel = null)
    {
        await _sessionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (expectedChannel is not null && _controlChannel is not null && !ReferenceEquals(_controlChannel, expectedChannel))
            {
                return;
            }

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
            _hasVideoFrames = false;
            _videoStatus = "Getrennt";
            _statusMessage = reason;
            PublishState();
        }
        finally
        {
            _sessionGate.Release();
        }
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
            IsTouchAsStylusActive,
            _usingEvdev,
            _latencyMs,
            _decoder.ActiveBackend,
            _hasVideoFrames,
            _videoStatus));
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

        _sessionGate.Dispose();
        _cts?.Dispose();
    }
}
