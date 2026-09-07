using System.Windows;
using System.Windows.Controls;

namespace WallpaperDownloader.App.Views;

public partial class DownloadsPage : Page
{
    public DownloadsPage()
    {
        InitializeComponent();
        DataContext = ((App)Application.Current).ViewModel;
    }
}
