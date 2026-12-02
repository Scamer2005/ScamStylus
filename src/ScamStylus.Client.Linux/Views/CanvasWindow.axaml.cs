using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using ScamStylus.Client.Linux.Services;
using ScamStylus.Client.Linux.Video;
using ScamStylus.Core.Models;

namespace ScamStylus.Client.Linux.Views;

public partial class CanvasWindow : Window
{
    private readonly ClientSessionCoordinator? _coordinator;
    private WriteableBitmap? _bitmap;
    private int _bitmapW;
    private int _bitmapH;
    private DispatcherTimer? _hudHideTimer;
    private bool _touchContactActive;

    public bool AllowClose { get; set; }
    public event Action? ExitRequested;

    public CanvasWindow()
    {
        InitializeComponent();
    }

    public CanvasWindow(ClientSessionCoordinator coordinator) : this()
    {
        _coordinator = coordinator;
        _coordinator.StateChanged += OnCoordinatorStateChanged;
        _coordinator.FrameDecoded += OnFrameDecoded;

        _hudHideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _hudHideTimer.Tick += (_, _) =>
        {
            _hudHideTimer.Stop();
            StatusHud.IsVisible = false;
        };

        Opened += (_, _) =>
        {
            if (Screens.Primary is { } primary)
            {
                _coordinator.SetScreenSize(primary.Bounds.Width, primary.Bounds.Height);
            }
            _coordinator.SetCanvasActive(true);
        };

        PointerMoved += OnCanvasPointerEvent;
        PointerPressed += OnCanvasPointerEvent;
        PointerReleased += OnCanvasPointerEvent;
        PointerCaptureLost += OnCanvasPointerCaptureLost;
        KeyDown += OnCanvasKeyDown;
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!AllowClose)
        {
            e.Cancel = true;
            MinimizeToTray();
        }
        base.OnClosing(e);
    }

    public void RestoreFullscreen()
    {
        Show();
        WindowState = WindowState.FullScreen;
        Activate();
        _coordinator?.SetCanvasActive(true);
        StatusHud.IsVisible = true;
        _hudHideTimer?.Start();
    }

    public void MinimizeToTray()
    {
        _coordinator?.SetCanvasActive(false);
        Hide();
    }

    private void OnCanvasKeyDown(object? sender, KeyEventArgs e)
    {
        bool ctrlAlt = e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        if (!ctrlAlt)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.F:
                MinimizeToTray();
                e.Handled = true;
                break;
            case Key.T:
                _coordinator?.ToggleTouchAsStylus();
                StatusHud.IsVisible = true;
                _hudHideTimer?.Start();
                e.Handled = true;
                break;
            case Key.L:
                _coordinator?.ToggleManualTouchLock();
                StatusHud.IsVisible = true;
                _hudHideTimer?.Start();
                e.Handled = true;
                break;
            case Key.Q:
                AllowClose = true;
                ExitRequested?.Invoke();
                e.Handled = true;
                break;
        }
    }

    private void OnCanvasPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_coordinator is not null && _touchContactActive)
        {
            _touchContactActive = false;
            _coordinator.SendFallbackPointerSample(0.5f, 0.5f, 0f, 0f, 0f, StylusButtonFlags.None, isTouchInput: true);
        }
    }

    private void OnCanvasPointerEvent(object? sender, PointerEventArgs e)
    {
        if (_coordinator is null)
        {
            return;
        }

        PointerPoint point = e.GetCurrentPoint(this);
        PointerType pType = point.Pointer.Type;
        PointerPointProperties props = point.Properties;

        double w = Math.Max(1, Bounds.Width);
        double h = Math.Max(1, Bounds.Height);
        float nx = Math.Clamp((float)(point.Position.X / w), 0f, 1f);
        float ny = Math.Clamp((float)(point.Position.Y / h), 0f, 1f);

        if (pType == PointerType.Pen)
        {
            if (_coordinator.IsUsingEvdevStylus)
            {
                return;
            }

            StylusButtonFlags penFlags = StylusButtonFlags.InRange;
            if (props.IsLeftButtonPressed || props.Pressure > 0f)
            {
                penFlags |= StylusButtonFlags.InContact;
            }
            if (props.IsBarrelButtonPressed)
            {
                penFlags |= StylusButtonFlags.Barrel1;
            }
            if (props.IsEraser)
            {
                penFlags |= StylusButtonFlags.Eraser | StylusButtonFlags.Inverted;
            }

            _coordinator.SendFallbackPointerSample(
                nx, ny,
                props.Pressure,
                props.XTilt,
                props.YTilt,
                penFlags,
                isTouchInput: false);
            return;
        }

        if (!_coordinator.IsTouchAsStylusActive)
        {
            return;
        }

        bool isTouchOrPressedMouse = pType == PointerType.Touch || pType == PointerType.Mouse;
        if (!isTouchOrPressedMouse)
        {
            return;
        }

        bool isRelease = e.RoutedEvent == PointerReleasedEvent;
        bool isPress = e.RoutedEvent == PointerPressedEvent;
        bool inContact = !isRelease && (props.IsLeftButtonPressed || (pType == PointerType.Touch && (isPress || _touchContactActive)));

        if (isRelease)
        {
            if (!_touchContactActive && pType == PointerType.Mouse)
            {
                return;
            }
            _touchContactActive = false;
            _coordinator.SendFallbackPointerSample(nx, ny, 0f, 0f, 0f, StylusButtonFlags.None, isTouchInput: true);
            return;
        }

        if (inContact)
        {
            _touchContactActive = true;
            float touchPressure = props.Pressure > 0.01f ? props.Pressure : 0.75f;
            _coordinator.SendFallbackPointerSample(
                nx, ny,
                touchPressure,
                0f, 0f,
                StylusButtonFlags.InRange | StylusButtonFlags.InContact,
                isTouchInput: true);
        }
    }

    private void OnCoordinatorStateChanged(ClientUiState state)
    {
        Dispatcher.UIThread.Post(() =>
        {
            bool isBlack = state.StreamMode == DisplayStreamMode.BlackScreenInputOnly;
            VideoSurface.IsVisible = !isBlack && state.ConnectionState == ConnectionState.Connected;

            RotationHost.LayoutTransform = state.Rotation switch
            {
                DisplayRotation.Deg90 => new RotateTransform(90),
                DisplayRotation.Deg180 => new RotateTransform(180),
                DisplayRotation.Deg270 => new RotateTransform(270),
                _ => new RotateTransform(0)
            };

            HudDot.Fill = state.ConnectionState == ConnectionState.Connected
                ? SolidColorBrush.Parse("#22C55E")
                : SolidColorBrush.Parse("#F59E0B");

            string modeLabel = isBlack ? "Black-Screen (Nur Eingabe)" : state.VideoStatus;
            string lockLabel = state.IsTouchAsStylusActive
                ? "Touch aktiv (als Stift)"
                : state.IsTouchLocked
                    ? "Touch gesperrt"
                    : "Touch entsperrt";
            HudTitle.Text = $"ScamStylus Client · {state.StatusMessage}";
            HudSubtitle.Text = state.ConnectionState == ConnectionState.Connected
                ? $"{modeLabel} · {lockLabel} · {state.LatencyMs:F1} ms · {state.DecoderBackend}"
                : $"{state.StatusMessage} · {lockLabel}";

            StatusHud.IsVisible = true;
            if (state.ConnectionState == ConnectionState.Connected && (state.HasVideoFrames || isBlack))
            {
                _hudHideTimer?.Start();
            }
            else
            {
                _hudHideTimer?.Stop();
            }
        });
    }

    private unsafe void OnFrameDecoded(DecodedFrame frame)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_coordinator?.StreamMode == DisplayStreamMode.BlackScreenInputOnly)
            {
                return;
            }

            if (!VideoSurface.IsVisible)
            {
                VideoSurface.IsVisible = true;
            }

            if (_bitmap is null || _bitmapW != frame.Width || _bitmapH != frame.Height)
            {
                _bitmap = new WriteableBitmap(
                    new PixelSize(frame.Width, frame.Height),
                    new Vector(96, 96),
                    PixelFormat.Bgra8888,
                    AlphaFormat.Opaque);
                _bitmapW = frame.Width;
                _bitmapH = frame.Height;
                VideoSurface.Source = _bitmap;
            }

            using (ILockedFramebuffer fb = _bitmap.Lock())
            {
                int copyWidthBytes = Math.Min(frame.Stride, fb.RowBytes);
                fixed (byte* srcBase = frame.BgraBytes)
                {
                    byte* dstBase = (byte*)fb.Address;
                    for (int y = 0; y < frame.Height; y++)
                    {
                        Buffer.MemoryCopy(
                            srcBase + (y * frame.Stride),
                            dstBase + (y * fb.RowBytes),
                            fb.RowBytes,
                            copyWidthBytes);
                    }
                }
            }

            VideoSurface.InvalidateVisual();
            RotationHost.InvalidateVisual();
        }, DispatcherPriority.Render);
    }
}
