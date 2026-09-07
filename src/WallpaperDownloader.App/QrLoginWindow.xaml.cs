using System.ComponentModel;
using System.Windows;
using WallpaperDownloader.App.ViewModels;
using WallpaperDownloader.Core.Services;
using Wpf.Ui.Controls;

namespace WallpaperDownloader.App;

public partial class QrLoginWindow : FluentWindow
{
    private readonly QrLoginViewModel _viewModel;

    public QrLoginWindow(ISteamSessionService sessionService)
    {
        _viewModel = new QrLoginViewModel(sessionService);
        DataContext = _viewModel;
        InitializeComponent();
        Loaded += OnLoaded;
        _viewModel.CloseRequested += OnCloseRequested;
    }

    private void OnLoaded(object sender, RoutedEventArgs e) => _ = _viewModel.StartAsync();

    private void OnCloseRequested(object? sender, EventArgs e)
    {
        if (Dispatcher.CheckAccess())
        {
            Close();
        }
        else
        {
            _ = Dispatcher.InvokeAsync(Close);
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        Loaded -= OnLoaded;
        _viewModel.CloseRequested -= OnCloseRequested;
        _viewModel.Dispose();
        base.OnClosing(e);
    }
}
