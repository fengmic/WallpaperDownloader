using System.Windows;
using System.Windows.Controls;
using WallpaperDownloader.App.ViewModels;

namespace WallpaperDownloader.App.Views;

public partial class DownloadsPage : Page
{
    private readonly ShellViewModel _model;
    private readonly PageViewport _viewport = new();

    public DownloadsPage()
    {
        InitializeComponent();
        DataContext = _model = ((App)Application.Current).ViewModel;
    }

    private void OnLoaded(object sender, RoutedEventArgs e) => _viewport.Attach(this);
    private void OnUnloaded(object sender, RoutedEventArgs e) => _viewport.Detach();
    private void SelectAllFailed(object sender, RoutedEventArgs e) => Jobs.SelectAll();

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var count = Jobs.SelectedItems.OfType<DownloadJobViewModel>().Count(job => job.CanRetry);
        RetrySelected.Content = $"重试所选 ({count})";
        RetrySelected.IsEnabled = count > 0;
    }

    private async void OnRetrySelected(object sender, RoutedEventArgs e)
    {
        RetrySelected.IsEnabled = false;
        await _model.RetrySelectedAsync(Jobs.SelectedItems.OfType<DownloadJobViewModel>().ToArray());
        RetrySelected.IsEnabled = Jobs.SelectedItems.OfType<DownloadJobViewModel>().Any(job => job.CanRetry);
    }
}
