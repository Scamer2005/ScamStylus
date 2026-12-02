using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Microsoft.Extensions.Logging;
using ScamStylus.Core.Models;
using ScamStylus.Host.Windows.Services;
using ScamStylus.Host.Windows.ViewModels;
using ScamStylus.Host.Windows.Views;

namespace ScamStylus.Host.Windows;

public partial class App : Application
{
    private ILoggerFactory? _loggerFactory;
    private HostSessionCoordinator? _coordinator;
    private MainWindow? _mainWindow;
    private MainViewModel? _viewModel;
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

            _coordinator = new HostSessionCoordinator(_loggerFactory);
            _viewModel = new MainViewModel(_coordinator);
            _mainWindow = new MainWindow { DataContext = _viewModel };

            WindowIcon appIcon = CreateStylusAppIcon();
            _mainWindow.Icon = appIcon;

            SetupTrayIcon(desktop, appIcon);
            _coordinator.Start();

            bool startMinimized = desktop.Args?.Contains("--minimized", StringComparer.OrdinalIgnoreCase) == true;
            if (!startMinimized)
            {
                desktop.MainWindow = _mainWindow;
                _mainWindow.Show();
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

    private void SetupTrayIcon(IClassicDesktopStyleApplicationLifetime desktop, WindowIcon appIcon)
    {
        var openItem = new NativeMenuItem("ScamStylus Host öffnen");
        openItem.Click += (_, _) => ShowMainWindow();

        var mirrorItem = new NativeMenuItem("Display-Modus (Spiegeln)");
        mirrorItem.Click += (_, _) => _viewModel?.SetMode(DisplayStreamMode.MirrorDisplay);

        var blackItem = new NativeMenuItem("Black-Screen-Modus (Nur Eingabe)");
        blackItem.Click += (_, _) => _viewModel?.SetMode(DisplayStreamMode.BlackScreenInputOnly);

        var touchStylusItem = new NativeMenuItem("Touch als Stift ein/ausschalten");
        touchStylusItem.Click += (_, _) => _viewModel?.ToggleTouchAsStylus();

        var exitItem = new NativeMenuItem("Beenden");
        exitItem.Click += (_, _) =>
        {
            if (_mainWindow is not null)
            {
                _mainWindow.AllowClose = true;
            }
            desktop.Shutdown();
        };

        var menu = new NativeMenu();
        menu.Items.Add(openItem);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(mirrorItem);
        menu.Items.Add(blackItem);
        menu.Items.Add(touchStylusItem);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(exitItem);

        _trayIcon = new TrayIcon
        {
            ToolTipText = "ScamStylus Host",
            Icon = appIcon,
            Menu = menu,
            IsVisible = true
        };
        _trayIcon.Clicked += (_, _) => ShowMainWindow();
    }

    private void ShowMainWindow()
    {
        if (_mainWindow is null)
        {
            return;
        }

        _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }
        _mainWindow.Activate();
    }

    private static unsafe WindowIcon CreateStylusAppIcon()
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

                    if (diagonalNib)
                    {
                        ptr[offset + 0] = 0xF8; // B (#38BDF8)
                        ptr[offset + 1] = 0xBD; // G
                        ptr[offset + 2] = 0x38; // R
                        ptr[offset + 3] = 0xFF;
                    }
                    else if (border)
                    {
                        ptr[offset + 0] = 0xF8;
                        ptr[offset + 1] = 0xBD;
                        ptr[offset + 2] = 0x38;
                        ptr[offset + 3] = 0xFF;
                    }
                    else
                    {
                        ptr[offset + 0] = 0x1B; // #18181B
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
