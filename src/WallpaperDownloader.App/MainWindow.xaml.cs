using System.Windows;
using WallpaperDownloader.App.ViewModels;
using WallpaperDownloader.App.Views;
using WallpaperDownloader.Core.Services;
using Wpf.Ui;
using Wpf.Ui.Controls;
using Wpf.Ui.Extensions;

namespace WallpaperDownloader.App;

public partial class MainWindow : FluentWindow
{
    private readonly ShellViewModel _viewModel;
    private readonly ISteamSessionService _sessionService;
    private readonly ISnackbarService _snackbarService = new SnackbarService();

    public MainWindow(ShellViewModel viewModel, ISteamSessionService sessionService)
    {
        _viewModel = viewModel;
        _sessionService = sessionService;
        DataContext = viewModel;
        InitializeComponent();
        _snackbarService.SetSnackbarPresenter(NotificationPresenter);
        _viewModel.SettingsRequested += OnSettingsRequested;
        _viewModel.RemovalRequested += ConfirmRemoval;
        _viewModel.SignInRequested += OnSignInRequested;
        _viewModel.NotificationRequested += OnNotificationRequested;
        _viewModel.ConfirmationRequested += OnConfirmationRequested;
    }

    private void OnNavigationLoaded(object sender, RoutedEventArgs e) =>
        RootNavigation.Navigate(typeof(DiscoverPage));

    private void OnSettingsRequested(object? sender, EventArgs e) =>
        RootNavigation.Navigate(typeof(SettingsPage));

    private RemovalChoice ConfirmRemoval(DownloadJobViewModel job)
    {
        var dialog = new RemovalDialog(job) { Owner = this };
        dialog.ShowDialog();
        return dialog.Choice;
    }

    private void OnSignInRequested(object? sender, EventArgs e)
    {
        var dialog = new QrLoginWindow(_sessionService)
        {
            Owner = this
        };
        dialog.ShowDialog();
    }

    private void OnNotificationRequested(object? sender, AppNotificationEventArgs e)
    {
        var appearance = e.Kind switch
        {
            AppNotificationKind.Success => ControlAppearance.Success,
            AppNotificationKind.Error => ControlAppearance.Danger,
            _ => ControlAppearance.Info
        };
        _snackbarService.Show(e.Title, e.Message, appearance, TimeSpan.FromSeconds(3));
    }

    private async Task<bool> OnConfirmationRequested(ConfirmationRequest request)
    {
        var dialog = new Wpf.Ui.Controls.MessageBox
        {
            Owner = this,
            Title = request.Title,
            Content = request.Message,
            PrimaryButtonText = request.ConfirmButtonText,
            CloseButtonText = "取消",
            PrimaryButtonAppearance = request.IsDestructive
                ? ControlAppearance.Danger
                : ControlAppearance.Primary,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            MinWidth = 440,
            MaxWidth = 560
        };
        return await dialog.ShowDialogAsync() == Wpf.Ui.Controls.MessageBoxResult.Primary;
    }

    protected override void OnClosed(EventArgs e)
    {
        _viewModel.SettingsRequested -= OnSettingsRequested;
        _viewModel.RemovalRequested -= ConfirmRemoval;
        _viewModel.SignInRequested -= OnSignInRequested;
        _viewModel.NotificationRequested -= OnNotificationRequested;
        _viewModel.ConfirmationRequested -= OnConfirmationRequested;
        _viewModel.Dispose();
        base.OnClosed(e);
    }
}
