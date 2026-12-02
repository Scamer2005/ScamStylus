using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Microsoft.Extensions.Logging;
using ScamStylus.Client.Linux.Services;
using ScamStylus.Client.Linux.Views;

namespace ScamStylus.Client.Linux;

public partial class App : Application
{
    private ILoggerFactory? _loggerFactory;
    private ClientSessionCoordinator? _coordinator;
    private CanvasWindow? _canvasWindow;
    private TrayIcon? _trayIcon;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            _loggerFactory = LoggerFactory.Create(builder =>
            {
                builder.SetMinimumLevel(LogLevel.Information);
                builder.AddConsole();
            });

            _coordinator = new ClientSessionCoordinator(_loggerFactory);
            _canvasWindow = new CanvasWindow(_coordinator);

            WindowIcon icon = CreateStylusIcon();
            _canvasWindow.Icon = icon;
            _canvasWindow.ExitRequested += () => desktop.Shutdown();

            SetupTrayIcon(desktop, icon);
            _coordinator.Start();

            bool startMinimized = desktop.Args?.Contains("--minimized", StringComparer.OrdinalIgnoreCase) == true;
            if (startMinimized)
            {
                _coordinator.SetCanvasActive(false);
            }
            else
            {
                desktop.MainWindow = _canvasWindow;
                _canvasWindow.Show();
            }

            desktop.ShutdownRequested += async (_, _) =>
            {
                if (_trayIcon is not null)
                {
                    _trayIcon.IsVisible = false;
                    _trayIcon.Dispose();
                }

                if (_coordinator is not null)
                {
                    await _coordinator.DisposeAsync();
                }

                _loggerFactory?.Dispose();
            };
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void SetupTrayIcon(IClassicDesktopStyleApplicationLifetime desktop, WindowIcon icon)
    {
        var showItem = new NativeMenuItem("Zeichenfläche öffnen (Vollbild)");
        showItem.Click += (_, _) => _canvasWindow?.RestoreFullscreen();

        var minimizeItem = new NativeMenuItem("Minimieren (Touch freigeben)");
        minimizeItem.Click += (_, _) => _canvasWindow?.MinimizeToTray();

        var touchAsStylusItem = new NativeMenuItem("Touch als Stift ein/ausschalten");
        touchAsStylusItem.Click += (_, _) => _coordinator?.ToggleTouchAsStylus();

        var toggleTouchItem = new NativeMenuItem("Touch-Sperre umschalten (nur lokal)");
        toggleTouchItem.Click += (_, _) => _coordinator?.ToggleManualTouchLock();

        var exitItem = new NativeMenuItem("Beenden");
        exitItem.Click += (_, _) =>
        {
            if (_canvasWindow is not null)
            {
                _canvasWindow.AllowClose = true;
            }
            desktop.Shutdown();
        };

        var menu = new NativeMenu();
        menu.Items.Add(showItem);
        menu.Items.Add(minimizeItem);
        menu.Items.Add(touchAsStylusItem);
        menu.Items.Add(toggleTouchItem);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(exitItem);

        _trayIcon = new TrayIcon
        {
            ToolTipText = "ScamStylus Client",
            Icon = icon,
            Menu = menu,
            IsVisible = true
        };
        _trayIcon.Clicked += (_, _) => _canvasWindow?.RestoreFullscreen();
    }

    private static unsafe WindowIcon CreateStylusIcon()
    {
        const int size = 32;
        var bitmap = new WriteableBitmap(
            new PixelSize(size, size),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Premul);

        using (ILockedFramebuffer fb = bitmap.Lock())
        {
            byte* ptr = (byte*)fb.Address;
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    int offset = y * fb.RowBytes + x * 4;
                    bool border = x is < 2 or >= size - 2 || y is < 2 or >= size - 2;
                    bool diagonalNib = Math.Abs((size - 1 - x) - y) <= 2 && x >= 7 && x <= 24;

                    if (diagonalNib || border)
                    {
                        ptr[offset + 0] = 0xF8;
                        ptr[offset + 1] = 0xBD;
                        ptr[offset + 2] = 0x38;
                        ptr[offset + 3] = 0xFF;
                    }
                    else
                    {
                        ptr[offset + 0] = 0x1B;
                        ptr[offset + 1] = 0x18;
                        ptr[offset + 2] = 0x18;
                        ptr[offset + 3] = 0xFF;
                    }
                }
            }
        }

        return new WindowIcon(bitmap);
    }
}
