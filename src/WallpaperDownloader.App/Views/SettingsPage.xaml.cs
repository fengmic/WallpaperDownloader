using System.Windows;
using System.Windows.Controls;

namespace WallpaperDownloader.App.Views;

public partial class SettingsPage : Page
{
    private readonly PageViewport _viewport = new();
    private void OnLoaded(object sender, RoutedEventArgs e) => _viewport.Attach(this);
    private void OnUnloaded(object sender, RoutedEventArgs e) => _viewport.Detach();

    public SettingsPage()
    {
        InitializeComponent();
        DataContext = ((App)Application.Current).ViewModel;
    }
}
