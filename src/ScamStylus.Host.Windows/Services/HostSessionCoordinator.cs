using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using ScamStylus.Core.Models;
using ScamStylus.Core.Network;
using ScamStylus.Core.Protocol;
using ScamStylus.Host.Windows.Capture;
using ScamStylus.Host.Windows.Input;

namespace ScamStylus.Host.Windows.Services;

public sealed class HostSessionCoordinator : IAsyncDisposable
{
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<HostSessionCoordinator> _logger;
    private readonly IPenInputInjector _penInjector;
    private readonly VideoStreamServer _videoServer;
    private readonly UdpDiscoveryService _discovery;
    private readonly UdpStylusTransport _stylusTransport;
    private readonly object _stateSync = new();

    private TcpListener? _controlListener;
    private TcpControlChannel? _activeControl;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private Task? _watchdogTask;

    private IReadOnlyList<MonitorInfo> _monitors = Array.Empty<MonitorInfo>();
    private HostSettings _settings = new();
    private ConnectionState _connectionState = ConnectionState.Discovering;
    private ConnectionTransportType _transportType = ConnectionTransportType.Unknown;
    private string? _peerName;
    private string? _peerAddress;
    private double _rttMs;
    private float _lastPressure;
    private float _lastTiltX;
    private float _lastTiltY;
    private bool _lastInRange;
    private bool _lastInContact;
    private bool _clientTouchLocked;
    private bool _clientTouchAsStylus;
    private string _clientDecoderBackend = "-";
    private string? _clientWarning;
    private DateTime _lastClientActivityUtc = DateTime.MinValue;

    public event Action<SessionMetrics>? MetricsUpdated;

    public HostSessionCoordinator(ILoggerFactory loggerFactory)
    {
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<HostSessionCoordinator>();
        _penInjector = new SyntheticPenInjector(loggerFactory.CreateLogger<SyntheticPenInjector>());
        _videoServer = new VideoStreamServer(
            loggerFactory.CreateLogger<VideoStreamServer>(),
            new DxgiScreenCapturer(loggerFactory.CreateLogger<DxgiScreenCapturer>()),
            new MfH264Encoder(loggerFactory.CreateLogger<MfH264Encoder>()));
        _discovery = new UdpDiscoveryService(loggerFactory.CreateLogger<UdpDiscoveryService>());
        _stylusTransport = new UdpStylusTransport(loggerFactory.CreateLogger<UdpStylusTransport>(), ProtocolConstants.StylusPort);

        _stylusTransport.StylusSampleReceived += OnStylusSampleReceived;
        _stylusTransport.LatencyMeasuredMs += rtt =>
        {
            _rttMs = rtt;
            PublishMetrics();
        };

        RefreshMonitors();
    }

    public IReadOnlyList<MonitorInfo> Monitors => _monitors;
    public HostSettings CurrentSettings => _settings;

    public void Start()
    {
        if (_cts is not null)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        _penInjector.Initialize();
        _stylusTransport.StartListening();
        _videoServer.Start(ProtocolConstants.VideoPort);
        _videoServer.UpdateConfiguration(GetSelectedMonitor(), _settings);

        _controlListener = new TcpListener(IPAddress.Any, ProtocolConstants.ControlPort);
        _controlListener.Start();

        _discovery.StartHostBroadcaster();
        _connectionState = ConnectionState.Discovering;

        _acceptTask = Task.Run(() => AcceptControlLoopAsync(_cts.Token));
        _watchdogTask = Task.Run(() => HeartbeatWatchdogLoopAsync(_cts.Token));

        PublishMetrics();
        _logger.LogInformation("ScamStylus Host coordinator started.");
    }

    public void RefreshMonitors()
    {
        _monitors = MonitorEnumerator.GetMonitors();
        if (_settings.SelectedMonitorIndex >= _monitors.Count)
        {
            _settings = _settings with { SelectedMonitorIndex = 0 };
        }
        _videoServer.UpdateConfiguration(GetSelectedMonitor(), _settings);
        PublishMetrics();
    }

    public void UpdateSettings(HostSettings newSettings)
    {
        MonitorInfo activeMonitor;
        lock (_stateSync)
        {
            _settings = newSettings;
            activeMonitor = GetSelectedMonitor();
        }

        _videoServer.UpdateConfiguration(activeMonitor, newSettings);
        _ = SendHostConfigAsync(newSettings, activeMonitor);
        PublishMetrics();
    }

    public MonitorInfo GetSelectedMonitor()
    {
        if (_monitors.Count == 0)
        {
            return new MonitorInfo { Index = 0, Width = 1920, Height = 1080, FriendlyName = "Monitor 1", IsPrimary = true };
        }

        int idx = Math.Clamp(_settings.SelectedMonitorIndex, 0, _monitors.Count - 1);
        return _monitors[idx];
    }

    public SessionMetrics GetSnapshot()
    {
        MonitorInfo mon = GetSelectedMonitor();
        string? warning = _penInjector.IsElevatedWarningActive
            ? "Das aktive Zielfenster läuft mit Administratorrechten (UIPI). Starte ScamStylus Host bei Bedarf ebenfalls als Administrator."
            : _videoServer.LastError ?? _clientWarning;

        return new SessionMetrics
        {
            State = _connectionState,
            TransportType = _transportType,
            PeerName = _peerName,
            PeerAddress = _peerAddress,
            RoundTripLatencyMs = _rttMs,
            ResolutionWidth = mon.Width,
            ResolutionHeight = mon.Height,
            StreamWidth = _videoServer.StreamWidth,
            StreamHeight = _videoServer.StreamHeight,
            CurrentVideoFps = _settings.Mode == DisplayStreamMode.BlackScreenInputOnly ? 0 : _videoServer.CurrentFps,
            CurrentBitrateMbps = _settings.Mode == DisplayStreamMode.BlackScreenInputOnly ? 0 : _videoServer.CurrentBitrateMbps,
            StylusPressureNormalized = _lastPressure,
            StylusTiltX = _lastTiltX,
            StylusTiltY = _lastTiltY,
            IsPenInRange = _lastInRange,
            IsPenInContact = _lastInContact,
            IsTouchLocked = _clientTouchLocked,
            IsTouchAsStylusActive = _settings.AllowTouchAsStylus || _clientTouchAsStylus,
            EncoderBackend = _settings.Mode == DisplayStreamMode.BlackScreenInputOnly ? "Pausiert (Black-Screen)" : _videoServer.ActiveEncoderBackend,
            DecoderBackend = _clientDecoderBackend,
            WarningMessage = warning
        };
    }

    private async Task AcceptControlLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _controlListener is not null)
        {
            try
            {
                TcpClient tcpClient = await _controlListener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                var channel = new TcpControlChannel(tcpClient, _loggerFactory.CreateLogger<TcpControlChannel>());

                TcpControlChannel? previousControl = _activeControl;
                _activeControl = channel;

                if (previousControl is not null)
                {
                    await previousControl.DisposeAsync().ConfigureAwait(false);
                }

                _stylusTransport.ResetSequenceTracking();
                _connectionState = ConnectionState.Connecting;
                _lastClientActivityUtc = DateTime.UtcNow;

                if (channel.RemoteEndPoint is IPEndPoint ep)
                {
                    _peerAddress = ep.Address.ToString();
                    _transportType = UdpDiscoveryService.ResolveTransportForRemoteIp(ep.Address);
                    _stylusTransport.SetRemoteEndpoint(new IPEndPoint(ep.Address, ProtocolConstants.StylusPort));
                }

                channel.MessageReceived += msg => HandleControlMessage(channel, msg);
                channel.Disconnected += ex =>
                {
                    _logger.LogInformation(ex, "Control channel disconnected from {Peer}.", channel.RemoteEndPoint);
                    HandleClientDisconnected(channel);
                };
                channel.StartReceiveLoop();

                PublishMetrics();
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
                _logger.LogWarning(ex, "Control accept error.");
                await Task.Delay(300, ct).ConfigureAwait(false);
            }
        }
    }

    private void HandleControlMessage(TcpControlChannel channel, ControlEnvelope env)
    {
        _lastClientActivityUtc = DateTime.UtcNow;

        switch (env.Type)
        {
            case ControlMessageType.Hello:
                ClientHelloPayload? hello = env.DeserializePayload<ClientHelloPayload>();
                if (hello is not null)
                {
                    _peerName = hello.ClientName;
                    _connectionState = ConnectionState.Connected;
                    _videoServer.SetClientDisplaySize(hello.ScreenWidth, hello.ScreenHeight);
                    if (channel.RemoteEndPoint is IPEndPoint ep)
                    {
                        int clientStylusPort = hello.ClientStylusPort > 0 ? hello.ClientStylusPort : ProtocolConstants.StylusPort;
                        _stylusTransport.SetRemoteEndpoint(new IPEndPoint(ep.Address, clientStylusPort));
                    }

                    MonitorInfo activeMonitor = GetSelectedMonitor();
                    var ack = new HostHelloAckPayload
                    {
                        HostName = Environment.MachineName,
                        HostStylusPort = ProtocolConstants.StylusPort,
                        HostVideoPort = ProtocolConstants.VideoPort,
                        ActiveSettings = _settings,
                        ActiveMonitor = activeMonitor,
                        EncoderBackend = _videoServer.ActiveEncoderBackend
                    };

                    _ = channel.SendAsync(ControlEnvelope.Create(ControlMessageType.HelloAck, ack));
                    _videoServer.RequestKeyframe();
                    PublishMetrics();
                }
                break;

            case ControlMessageType.RequestKeyframe:
                _videoServer.RequestKeyframe();
                break;

            case ControlMessageType.ClientStatus:
                ClientStatusPayload? status = env.DeserializePayload<ClientStatusPayload>();
                if (status is not null)
                {
                    _clientTouchLocked = status.IsTouchLocked;
                    _clientTouchAsStylus = status.IsTouchAsStylusActive;
                    _clientDecoderBackend = status.DecoderBackend;
                    _clientWarning = status.WarningMessage;
                    PublishMetrics();
                }
                break;

            case ControlMessageType.ClientTouchMode:
                ClientTouchModePayload? touchMode = env.DeserializePayload<ClientTouchModePayload>();
                if (touchMode is not null)
                {
                    lock (_stateSync)
                    {
                        _settings = _settings with { AllowTouchAsStylus = touchMode.AllowTouchAsStylus };
                        _clientTouchAsStylus = touchMode.AllowTouchAsStylus;
                    }
                    PublishMetrics();
                }
                break;

            case ControlMessageType.Heartbeat:
                _ = channel.SendAsync(ControlEnvelope.Create(ControlMessageType.Heartbeat, new HeartbeatPayload()));
                break;

            case ControlMessageType.Goodbye:
                HandleClientDisconnected(channel);
                break;
        }
    }

    private void HandleClientDisconnected(TcpControlChannel channel)
    {
        if (!ReferenceEquals(_activeControl, channel))
        {
            return;
        }

        _penInjector.ReleasePenIfActive();
        _activeControl = null;
        _connectionState = ConnectionState.Discovering;
        _peerName = null;
        _peerAddress = null;
        _rttMs = 0;
        _lastPressure = 0;
        _lastInRange = false;
        _lastInContact = false;
        _clientTouchLocked = false;
        _clientTouchAsStylus = false;
        _clientDecoderBackend = "-";
        _clientWarning = null;
        PublishMetrics();
    }

    private void OnStylusSampleReceived(StylusPacket packet, IPEndPoint remoteEp)
    {
        _lastClientActivityUtc = DateTime.UtcNow;
        MonitorInfo mon = GetSelectedMonitor();
        _penInjector.InjectSample(packet, mon, _settings.Rotation);

        _lastPressure = packet.PressureFloat;
        _lastTiltX = packet.TiltXDegrees;
        _lastTiltY = packet.TiltYDegrees;
        _lastInRange = packet.Flags.HasFlag(StylusButtonFlags.InRange);
        _lastInContact = packet.Flags.HasFlag(StylusButtonFlags.InContact);
    }

    private async Task SendHostConfigAsync(HostSettings settings, MonitorInfo monitor)
    {
        TcpControlChannel? channel = _activeControl;
        if (channel is not { IsConnected: true })
        {
            return;
        }

        try
        {
            await channel.SendAsync(ControlEnvelope.Create(
                ControlMessageType.HostConfig,
                new HostConfigUpdatePayload { Settings = settings, ActiveMonitor = monitor })).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to push HostConfig update.");
        }
    }

    private async Task HeartbeatWatchdogLoopAsync(CancellationToken ct)
    {
        uint pingSeq = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(500, ct).ConfigureAwait(false);

                if (_connectionState == ConnectionState.Connected)
                {
                    long nowUs = System.Diagnostics.Stopwatch.GetTimestamp() * 1_000_000L / System.Diagnostics.Stopwatch.Frequency;
                    _stylusTransport.SendPacket(StylusPacket.CreatePing(++pingSeq, nowUs));

                    if ((DateTime.UtcNow - _lastClientActivityUtc).TotalSeconds > 8)
                    {
                        _logger.LogWarning("Client heartbeat timeout; resetting connection.");
                        if (_activeControl is not null)
                        {
                            TcpControlChannel dead = _activeControl;
                            await dead.DisposeAsync().ConfigureAwait(false);
                            HandleClientDisconnected(dead);
                        }
                    }
                }

                PublishMetrics();
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Host watchdog loop tick error.");
            }
        }
    }

    private void PublishMetrics()
    {
        MetricsUpdated?.Invoke(GetSnapshot());
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        }

        _discovery.Stop();
        try { _controlListener?.Stop(); } catch { /* ignore */ }

        if (_activeControl is not null)
        {
            try
            {
                await _activeControl.SendAsync(ControlEnvelope.Create(ControlMessageType.Goodbye, new HeartbeatPayload())).ConfigureAwait(false);
            }
            catch { /* ignore */ }
            await _activeControl.DisposeAsync().ConfigureAwait(false);
        }

        await _stylusTransport.DisposeAsync().ConfigureAwait(false);
        await _videoServer.DisposeAsync().ConfigureAwait(false);
        await _discovery.DisposeAsync().ConfigureAwait(false);
        _penInjector.Dispose();

        if (_acceptTask is not null) { try { await _acceptTask.ConfigureAwait(false); } catch { /* ignore */ } }
        if (_watchdogTask is not null) { try { await _watchdogTask.ConfigureAwait(false); } catch { /* ignore */ } }
        _cts?.Dispose();
    }
}
