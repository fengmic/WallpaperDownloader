using System.Windows;
using WallpaperDownloader.App.ViewModels;
using WallpaperDownloader.Core.Formatting;

namespace WallpaperDownloader.App.Views;

public partial class RemovalDialog : Window
{
    public RemovalChoice Choice { get; private set; } = RemovalChoice.Cancel;

    public RemovalDialog(DownloadJobViewModel job)
    {
        InitializeComponent();
        DataContext = job;
        RemoveButton.Content = job.IsCompleted ? "移除记录" : "移除并清理";
        Warning.Text = job.IsCompleted ? "仅移除任务记录，已下载的壁纸不会删除。" :
            $"已下载 {ByteSizeFormatter.Format(job.Job.BytesDownloaded)}。移除将清理本任务的临时文件，无法从当前进度续传。已完成的壁纸不会删除。";
        Loaded += (_, _) => Keep.Focus();
    }

    private void Pause(object sender, RoutedEventArgs e)
    {
        Choice = RemovalChoice.Pause;
        Close();
    }

    private void Remove(object sender, RoutedEventArgs e)
    {
        Choice = RemovalChoice.Remove;
        Close();
    }
}
