using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Threading;
using ScamStylus.Core.Models;
using ScamStylus.Host.Windows.Services;

namespace ScamStylus.Host.Windows.ViewModels;

public sealed class MainViewModel : INotifyPropertyChanged
{
    private readonly HostSessionCoordinator _coordinator;
    private bool _suppressUpdates;

    private string _statusText = "Suche Tablet...";
    private string _statusBadgeColor = "#F59E0B";
    private string _transportLabel = "Auto-Discovery aktiv";
    private string _latencyLabel = "- ms";
    private string _resolutionLabel = "1920 × 1080";
    private string _fpsStatsLabel = "0 FPS";
    private string _peerLabel = "Kein Tablet verbunden";
    private string _encoderBackendLabel = "-";
    private string _decoderBackendLabel = "-";
    private string? _warningMessage;

    private int _selectedMonitorIndex;
    private DisplayRotation _rotation = DisplayRotation.Deg0;
    private DisplayStreamMode _mode = DisplayStreamMode.MirrorDisplay;
    private int _bitrateMbps = 12;
    private int _targetFps = 60;
    private bool _scaleToTabletResolution = true;
    private bool _allowTouchAsStylus;

    private double _pressurePercent;
    private string _pressureText = "0 % (0 / 1024)";
    private string _penStateText = "Außer Reichweite";
    private string _tiltText = "X: 0°  Y: 0°";
    private bool _isTouchLocked;
    private bool _isTouchAsStylusActive;

    public ObservableCollection<MonitorInfo> Monitors { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;

    public MainViewModel(HostSessionCoordinator coordinator)
    {
        _coordinator = coordinator;
        RefreshMonitorsList();
        _coordinator.MetricsUpdated += OnMetricsUpdated;
    }

    public string StatusText { get => _statusText; private set => SetField(ref _statusText, value); }
    public string StatusBadgeColor { get => _statusBadgeColor; private set => SetField(ref _statusBadgeColor, value); }
    public string TransportLabel { get => _transportLabel; private set => SetField(ref _transportLabel, value); }
    public string LatencyLabel { get => _latencyLabel; private set => SetField(ref _latencyLabel, value); }
    public string ResolutionLabel { get => _resolutionLabel; private set => SetField(ref _resolutionLabel, value); }
    public string FpsStatsLabel { get => _fpsStatsLabel; private set => SetField(ref _fpsStatsLabel, value); }
    public string PeerLabel { get => _peerLabel; private set => SetField(ref _peerLabel, value); }
    public string EncoderBackendLabel { get => _encoderBackendLabel; private set => SetField(ref _encoderBackendLabel, value); }
    public string DecoderBackendLabel { get => _decoderBackendLabel; private set => SetField(ref _decoderBackendLabel, value); }
    public string? WarningMessage { get => _warningMessage; private set { if (SetField(ref _warningMessage, value)) OnPropertyChanged(nameof(HasWarning)); } }
    public bool HasWarning => !string.IsNullOrWhiteSpace(WarningMessage);

    public int SelectedMonitorIndex
    {
        get => _selectedMonitorIndex;
        set
        {
            if (value >= 0 && SetField(ref _selectedMonitorIndex, value) && !_suppressUpdates)
            {
                PushSettings();
            }
        }
    }

    public DisplayRotation Rotation
    {
        get => _rotation;
        set
        {
            if (SetField(ref _rotation, value))
            {
                OnPropertyChanged(nameof(IsRot0));
                OnPropertyChanged(nameof(IsRot90));
                OnPropertyChanged(nameof(IsRot180));
                OnPropertyChanged(nameof(IsRot270));
                if (!_suppressUpdates) PushSettings();
            }
        }
    }

    public bool IsRot0 { get => _rotation == DisplayRotation.Deg0; set { if (value) Rotation = DisplayRotation.Deg0; } }
    public bool IsRot90 { get => _rotation == DisplayRotation.Deg90; set { if (value) Rotation = DisplayRotation.Deg90; } }
    public bool IsRot180 { get => _rotation == DisplayRotation.Deg180; set { if (value) Rotation = DisplayRotation.Deg180; } }
    public bool IsRot270 { get => _rotation == DisplayRotation.Deg270; set { if (value) Rotation = DisplayRotation.Deg270; } }

    public DisplayStreamMode Mode
    {
        get => _mode;
        set
        {
            if (SetField(ref _mode, value))
            {
                OnPropertyChanged(nameof(IsMirrorMode));
                OnPropertyChanged(nameof(IsBlackScreenMode));
                if (!_suppressUpdates) PushSettings();
            }
        }
    }

    public bool IsMirrorMode { get => _mode == DisplayStreamMode.MirrorDisplay; set { if (value) Mode = DisplayStreamMode.MirrorDisplay; } }
    public bool IsBlackScreenMode { get => _mode == DisplayStreamMode.BlackScreenInputOnly; set { if (value) Mode = DisplayStreamMode.BlackScreenInputOnly; } }

    public int BitrateMbps
    {
        get => _bitrateMbps;
        set
        {
            if (SetField(ref _bitrateMbps, value))
            {
                OnPropertyChanged(nameof(BitrateLabel));
                if (!_suppressUpdates) PushSettings();
            }
        }
    }

    public string BitrateLabel => $"{BitrateMbps} Mbps";

    public int TargetFps
    {
        get => _targetFps;
        set
        {
            if (SetField(ref _targetFps, value))
            {
                OnPropertyChanged(nameof(TargetFpsLabel));
                if (!_suppressUpdates) PushSettings();
            }
        }
    }

    public string TargetFpsLabel => $"{TargetFps} FPS";

    public bool ScaleToTabletResolution
    {
        get => _scaleToTabletResolution;
        set
        {
            if (SetField(ref _scaleToTabletResolution, value) && !_suppressUpdates)
            {
                PushSettings();
            }
        }
    }

    public bool AllowTouchAsStylus
    {
        get => _allowTouchAsStylus;
        set
        {
            if (SetField(ref _allowTouchAsStylus, value) && !_suppressUpdates)
            {
                PushSettings();
            }
        }
    }

    public double PressurePercent { get => _pressurePercent; private set => SetField(ref _pressurePercent, value); }
    public string PressureText { get => _pressureText; private set => SetField(ref _pressureText, value); }
    public string PenStateText { get => _penStateText; private set => SetField(ref _penStateText, value); }
    public string TiltText { get => _tiltText; private set => SetField(ref _tiltText, value); }
    public bool IsTouchLocked { get => _isTouchLocked; private set { if (SetField(ref _isTouchLocked, value)) OnPropertyChanged(nameof(TouchLockLabel)); } }
    public bool IsTouchAsStylusActive { get => _isTouchAsStylusActive; private set { if (SetField(ref _isTouchAsStylusActive, value)) OnPropertyChanged(nameof(TouchLockLabel)); } }
    public string TouchLockLabel => IsTouchAsStylusActive
        ? "Touch aktiv (als Stift)"
        : IsTouchLocked
            ? "Touch-Sperre aktiv"
            : "Touch-Sperre inaktiv";

    public void RefreshMonitorsList()
    {
        _suppressUpdates = true;
        try
        {
            _coordinator.RefreshMonitors();
            Monitors.Clear();
            foreach (MonitorInfo m in _coordinator.Monitors)
            {
                Monitors.Add(m);
            }
            SelectedMonitorIndex = Math.Clamp(_selectedMonitorIndex, 0, Math.Max(0, Monitors.Count - 1));
        }
        finally
        {
            _suppressUpdates = false;
        }
    }

    public void SetRotation(DisplayRotation rotation) => Rotation = rotation;
    public void SetMode(DisplayStreamMode mode) => Mode = mode;
    public void ToggleTouchAsStylus() => AllowTouchAsStylus = !AllowTouchAsStylus;

    private void PushSettings()
    {
        _coordinator.UpdateSettings(new HostSettings
        {
            SelectedMonitorIndex = SelectedMonitorIndex,
            Rotation = Rotation,
            Mode = Mode,
            TargetFps = TargetFps,
            BitrateMbps = BitrateMbps,
            ScaleToTabletResolution = ScaleToTabletResolution,
            AllowTouchAsStylus = AllowTouchAsStylus,
            PreferUsbTransport = true
        });
    }

    private void OnMetricsUpdated(SessionMetrics metrics)
    {
        Dispatcher.UIThread.Post(() =>
        {
            (StatusText, StatusBadgeColor) = metrics.State switch
            {
                ConnectionState.Connected => ("Verbunden", "#22C55E"),
                ConnectionState.Connecting => ("Verbinde...", "#38BDF8"),
                ConnectionState.Discovering => ("Suche Tablet...", "#F59E0B"),
                ConnectionState.Reconnecting => ("Verbindung wird wiederhergestellt...", "#F59E0B"),
                _ => ("Getrennt", "#EF4444")
            };

            TransportLabel = metrics.TransportType switch
            {
                ConnectionTransportType.UsbNetwork => "USB-Netzwerk (Direct)",
                ConnectionTransportType.Lan => "LAN (Ethernet)",
                ConnectionTransportType.Wlan => "WLAN",
                _ => metrics.State == ConnectionState.Connected ? "Netzwerk (Auto)" : "Warte auf Netzwerk..."
            };

            LatencyLabel = metrics.State == ConnectionState.Connected
                ? $"{metrics.RoundTripLatencyMs:F1} ms"
                : "- ms";

            ResolutionLabel = (metrics.StreamWidth > 0 && metrics.StreamHeight > 0 &&
                               (metrics.StreamWidth != metrics.ResolutionWidth || metrics.StreamHeight != metrics.ResolutionHeight))
                ? $"{metrics.ResolutionWidth}×{metrics.ResolutionHeight} → {metrics.StreamWidth}×{metrics.StreamHeight}"
                : $"{metrics.ResolutionWidth} × {metrics.ResolutionHeight}";
            FpsStatsLabel = Mode == DisplayStreamMode.BlackScreenInputOnly
                ? "Video pausiert (0 FPS)"
                : $"{metrics.CurrentVideoFps:F0} FPS · {metrics.CurrentBitrateMbps:F1} Mbps";

            PeerLabel = string.IsNullOrWhiteSpace(metrics.PeerName)
                ? "Kein Tablet verbunden"
                : $"{metrics.PeerName} ({metrics.PeerAddress})";

            EncoderBackendLabel = metrics.EncoderBackend;
            DecoderBackendLabel = metrics.DecoderBackend;
            WarningMessage = metrics.WarningMessage;

            double pct = Math.Clamp(metrics.StylusPressureNormalized * 100.0, 0.0, 100.0);
            int raw1024 = (int)Math.Round(metrics.StylusPressureNormalized * 1024.0);
            PressurePercent = pct;
            PressureText = $"{pct:F0} % ({raw1024} / 1024)";
            TiltText = $"X: {metrics.StylusTiltX:F0}°  Y: {metrics.StylusTiltY:F0}°";
            PenStateText = metrics.IsPenInContact
                ? "Stift zeichnet (Kontakt)"
                : metrics.IsPenInRange
                    ? "Stift schwebt (Hover)"
                    : "Außer Reichweite";
            IsTouchLocked = metrics.IsTouchLocked;
            IsTouchAsStylusActive = metrics.IsTouchAsStylusActive;
            if (metrics.State == ConnectionState.Connected && _allowTouchAsStylus != metrics.IsTouchAsStylusActive)
            {
                _suppressUpdates = true;
                try
                {
                    AllowTouchAsStylus = metrics.IsTouchAsStylusActive;
                }
                finally
                {
                    _suppressUpdates = false;
                }
            }
        });
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
