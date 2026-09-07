using System.Windows;
using System.Windows.Controls;

namespace WallpaperDownloader.App.Views;

public partial class SettingsPage : Page
{
    public SettingsPage()
    {
        InitializeComponent();
        DataContext = ((App)Application.Current).ViewModel;
    }
}
