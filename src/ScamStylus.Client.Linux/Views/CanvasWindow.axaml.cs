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

    private void OnCanvasPointerEvent(object? sender, PointerEventArgs e)
    {
        if (_coordinator is null || _coordinator.IsUsingEvdevStylus)
        {
            return;
        }

        PointerPoint point = e.GetCurrentPoint(this);
        if (point.Pointer.Type != PointerType.Pen)
        {
            // Ignore non-pen finger touch in fallback mode too
            return;
        }

        double w = Math.Max(1, Bounds.Width);
        double h = Math.Max(1, Bounds.Height);
        float nx = (float)(point.Position.X / w);
        float ny = (float)(point.Position.Y / h);

        PointerPointProperties props = point.Properties;
        StylusButtonFlags flags = StylusButtonFlags.InRange;
        if (props.IsLeftButtonPressed || props.Pressure > 0f)
        {
            flags |= StylusButtonFlags.InContact;
        }
        if (props.IsBarrelButtonPressed)
        {
            flags |= StylusButtonFlags.Barrel1;
        }
        if (props.IsEraser)
        {
            flags |= StylusButtonFlags.Eraser | StylusButtonFlags.Inverted;
        }

        _coordinator.SendFallbackPointerSample(
            nx, ny,
            props.Pressure,
            props.XTilt,
            props.YTilt,
            flags);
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

            string modeLabel = isBlack ? "Black-Screen (Nur Eingabe)" : "Display-Spiegelung";
            string lockLabel = state.IsTouchLocked ? "Touch gesperrt" : "Touch entsperrt";
            HudTitle.Text = $"ScamStylus Client · {state.StatusMessage}";
            HudSubtitle.Text = state.ConnectionState == ConnectionState.Connected
                ? $"{modeLabel} · {lockLabel} · {state.LatencyMs:F1} ms · {state.DecoderBackend}"
                : $"{state.StatusMessage} · {lockLabel}";

            StatusHud.IsVisible = true;
            if (state.ConnectionState == ConnectionState.Connected)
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
            if (!VideoSurface.IsVisible)
            {
                return;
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
        }, DispatcherPriority.Render);
    }
}
