using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using WallpaperDownloader.App.ViewModels;
using WpfAnimatedGif;

namespace WallpaperDownloader.App.Views;

public partial class LibraryPage : Page
{
    private readonly ShellViewModel _viewModel;
    private readonly PageViewport _viewport = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private Window? _host;
    private bool _playing;
    private bool _syncing;

    public LibraryPage()
    {
        InitializeComponent();
        DataContext = _viewModel = ((App)Application.Current).ViewModel;
        _timer.Tick += (_, _) => SyncTimeline();
    }

    private void OnLibraryPageLoaded(object sender, RoutedEventArgs e)
    {
        if (_host is not null) return;
        _host = Window.GetWindow(this);
        if (_host is null) return;
        _viewport.Attach(this);
        _host.PreviewKeyDown += OnKey;
        _viewModel.LibraryPreviewReleaseRequested += OnLibraryPreviewReleaseRequested;
        _viewModel.PropertyChanged += OnSelection;
        StartPreview();
    }

    private void OnLibraryPageUnloaded(object sender, RoutedEventArgs e)
    {
        if (_host is not null) _host.PreviewKeyDown -= OnKey;
        _host = null;
        _viewModel.PropertyChanged -= OnSelection;
        _viewModel.LibraryPreviewReleaseRequested -= OnLibraryPreviewReleaseRequested;
        ClosePreview();
        _viewport.Detach();
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            LibrarySearch.Focus();
            LibrarySearch.SelectAll();
        }
        else if (e.Key == Key.Escape && LibrarySearch.IsKeyboardFocusWithin)
            _viewModel.LibraryQuery = "";
        else if (e.Key == Key.Space && (Player.IsKeyboardFocused || Timeline.IsKeyboardFocused))
            TogglePlayback(this, e);
        else return;
        e.Handled = true;
    }

    private void OnSelection(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.SelectedProject)) StartPreview();
    }

    private void StartPreview()
    {
        StopVideo();
        if (_viewModel.SelectedProject?.MediaSource is not { } uri) return;
        PreviewMedia.Source = uri;
        PlayButton.Content = "暂停";
        _playing = true;
        PreviewMedia.Play();
    }

    private void StopVideo()
    {
        _timer.Stop();
        _playing = false;
        Timeline.IsEnabled = false;
        TimeLabel.Text = "00:00 / 00:00";
        try
        {
            PreviewMedia.Stop();
            PreviewMedia.Close();
        }
        catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException) { }
        PreviewMedia.Source = null;
    }

    private void OnMediaOpened(object sender, RoutedEventArgs e)
    {
        if (_host is null || PreviewMedia.Source is null) return;
        Timeline.IsEnabled = PreviewMedia.NaturalDuration.HasTimeSpan;
        SyncTimeline();
        if (_playing) _timer.Start();
    }

    private void OnMediaFailed(object sender, ExceptionRoutedEventArgs e)
    {
        _timer.Stop();
        _playing = false;
        PlayButton.Content = "播放";
        TimeLabel.Text = "预览不可用";
    }

    private void OnMediaEnded(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
        _playing = false;
        PlayButton.Content = "重播";
        PreviewMedia.Position = TimeSpan.Zero;
        SyncTimeline();
    }

    private void SyncTimeline()
    {
        if (!PreviewMedia.NaturalDuration.HasTimeSpan) return;
        var length = PreviewMedia.NaturalDuration.TimeSpan;
        var time = PreviewMedia.Position;
        _syncing = true;
        Timeline.Maximum = length.TotalSeconds;
        Timeline.Value = time.TotalSeconds;
        _syncing = false;
        TimeLabel.Text = $"{(int)time.TotalMinutes:D2}:{time.Seconds:D2} / {(int)length.TotalMinutes:D2}:{length.Seconds:D2}";
    }

    private void OnSeek(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_syncing && PreviewMedia?.Source is not null && PreviewMedia.NaturalDuration.HasTimeSpan)
        {
            PreviewMedia.Position = TimeSpan.FromSeconds(e.NewValue);
            if (!_playing) SyncTimeline();
        }
    }

    private void OnPreviewClick(object sender, MouseButtonEventArgs e)
    {
        Player.Focus();
        TogglePlayback(sender, e);
    }

    private void TogglePlayback(object sender, RoutedEventArgs e)
    {
        if (PreviewMedia.Source is null) return;
        if (_playing) { PreviewMedia.Pause(); _timer.Stop(); }
        else { PreviewMedia.Play(); _timer.Start(); }
        _playing = !_playing;
        PlayButton.Content = _playing ? "暂停" : "播放";
    }

    private void ToggleMute(object sender, RoutedEventArgs e)
    {
        PreviewMedia.IsMuted = !PreviewMedia.IsMuted;
        MuteButton.Content = PreviewMedia.IsMuted ? "取消静音" : "静音";
    }

    private async Task OnLibraryPreviewReleaseRequested(LocalProjectViewModel project)
    {
        ClosePreview();
        await Dispatcher.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
    }

    private void ClosePreview()
    {
        StopVideo();
        LocalImagePreview.SetCurrentValue(Image.SourceProperty, null);
        LocalGifPreview.SetCurrentValue(ImageBehavior.AnimatedSourceProperty, null);
        UnsupportedCoverPreview.SetCurrentValue(Image.SourceProperty, null);
    }
}
