using Avalonia.Controls;
using Avalonia.Interactivity;
using ScamStylus.Host.Windows.ViewModels;

namespace ScamStylus.Host.Windows.Views;

public partial class MainWindow : Window
{
    public bool AllowClose { get; set; }

    public MainWindow()
    {
        InitializeComponent();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!AllowClose)
        {
            // Keep running cleanly in Windows System Tray when user closes window
            e.Cancel = true;
            Hide();
        }
        base.OnClosing(e);
    }

    private void OnRefreshMonitorsClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            vm.RefreshMonitorsList();
        }
    }
}
