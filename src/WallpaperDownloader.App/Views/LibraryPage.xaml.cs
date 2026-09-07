using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using WallpaperDownloader.App.ViewModels;
using WpfAnimatedGif;

namespace WallpaperDownloader.App.Views;

public partial class LibraryPage : Page
{
    private readonly ShellViewModel _viewModel;
    private ScrollViewer? _outerScrollViewer;
    private ScrollBarVisibility _previousOuterScrollMode;
    private bool _isSubscribed;

    public LibraryPage()
    {
        InitializeComponent();
        _viewModel = ((App)Application.Current).ViewModel;
        DataContext = _viewModel;
    }

    private void OnLibraryPageLoaded(object sender, RoutedEventArgs e)
    {
        _outerScrollViewer = FindAncestor<ScrollViewer>(this);
        if (_outerScrollViewer is not null)
        {
            _previousOuterScrollMode = _outerScrollViewer.VerticalScrollBarVisibility;
            _outerScrollViewer.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        }

        if (!_isSubscribed)
        {
            _viewModel.LibraryPreviewReleaseRequested += OnLibraryPreviewReleaseRequested;
            _isSubscribed = true;
        }
    }

    private void OnLibraryPageUnloaded(object sender, RoutedEventArgs e)
    {
        if (_isSubscribed)
        {
            _viewModel.LibraryPreviewReleaseRequested -= OnLibraryPreviewReleaseRequested;
            _isSubscribed = false;
        }

        ClosePreview();
        if (_outerScrollViewer is not null)
        {
            _outerScrollViewer.VerticalScrollBarVisibility = _previousOuterScrollMode;
            _outerScrollViewer = null;
        }
    }

    private async Task OnLibraryPreviewReleaseRequested(LocalProjectViewModel project)
    {
        ClosePreview();
        await Dispatcher.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
    }

    private void ClosePreview()
    {
        PreviewMedia.SetCurrentValue(MediaElement.LoadedBehaviorProperty, MediaState.Manual);
        PreviewMedia.SetCurrentValue(MediaElement.UnloadedBehaviorProperty, MediaState.Manual);
        try
        {
            PreviewMedia.Stop();
            PreviewMedia.Close();
        }
        catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException)
        {
        }

        PreviewMedia.SetCurrentValue(MediaElement.SourceProperty, null);
        PreviewMedia.SetCurrentValue(MediaElement.LoadedBehaviorProperty, MediaState.Play);
        PreviewMedia.SetCurrentValue(MediaElement.UnloadedBehaviorProperty, MediaState.Close);
        LocalImagePreview.SetCurrentValue(Image.SourceProperty, null);
        LocalGifPreview.SetCurrentValue(ImageBehavior.AnimatedSourceProperty, null);
        UnsupportedCoverPreview.SetCurrentValue(Image.SourceProperty, null);
    }

    private static T? FindAncestor<T>(DependencyObject source) where T : DependencyObject
    {
        for (var current = source; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is T match)
            {
                return match;
            }
        }

        return null;
    }
}
