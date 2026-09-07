using System.Windows;
using Microsoft.Win32;
using WallpaperDownloader.App.ViewModels;
using WallpaperDownloader.Core.Models;
using WallpaperDownloader.Core.Storage;

namespace WallpaperDownloader.App;

public partial class App : Application
{
    private Mutex? _instanceMutex;
    private bool _ownsInstanceMutex;

    public AppServices Services { get; private set; } = null!;
    public ShellViewModel ViewModel { get; private set; } = null!;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            _instanceMutex = new Mutex(
                initiallyOwned: true,
                @"Local\WallpaperDownloader-431960",
                out _ownsInstanceMutex);
            if (!_ownsInstanceMutex)
            {
                MessageBox.Show(
                    "Wallpaper Downloader 已经在运行。",
                    "Wallpaper Downloader",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                Shutdown();
                return;
            }

            var paths = new AppDataPaths();
            var settingsStore = new AtomicJsonStore<AppSettings>(paths.SettingsFile, () => new AppSettings());
            var settings = await settingsStore.LoadAsync();
            ThemeService.Apply(settings.Theme);
            Services = new AppServices(paths, settingsStore, settings);
            ViewModel = new ShellViewModel(Services);
            var window = new MainWindow(ViewModel, Services.SessionService);
            MainWindow = window;
            window.Show();
            if (string.IsNullOrWhiteSpace(settings.DownloadRoot))
            {
                var dialog = new OpenFolderDialog
                {
                    Title = "选择壁纸下载目录",
                    Multiselect = false
                };
                if (dialog.ShowDialog(window) == true)
                {
                    settings.DownloadRoot = dialog.FolderName;
                    ViewModel.DownloadRoot = dialog.FolderName;
                    await settingsStore.SaveAsync(settings);
                }
            }

            await ViewModel.InitializeAsync();
        }
        catch (Exception exception)
        {
            MessageBox.Show(
                $"应用启动失败。\n\n{exception.Message}",
                "Wallpaper Downloader",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (Services is not null)
        {
            Services.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        ThemeService.Shutdown();
        if (_ownsInstanceMutex)
        {
            _instanceMutex?.ReleaseMutex();
        }

        _instanceMutex?.Dispose();

        base.OnExit(e);
    }
}
