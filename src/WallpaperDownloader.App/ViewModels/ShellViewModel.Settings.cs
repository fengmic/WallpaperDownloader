using System.IO;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using WallpaperDownloader.Core.Models;

namespace WallpaperDownloader.App.ViewModels;

public partial class ShellViewModel
{
    public bool HasPendingSettings => SelectedTheme is not null && SelectedLibraryPageSize is not null &&
        (SelectedTheme.Value != _services.Settings.Theme ||
         SelectedLibraryPageSize.Value != _libraryPageSize ||
         SelectedChunkCount != _services.Settings.ConcurrentChunks ||
         SelectedCacheSize * 1024L * 1024 != _services.Settings.ThumbnailCacheLimitBytes);

    partial void OnSelectedThemeChanged(FilterOption<AppThemeMode> value) => OnPropertyChanged(nameof(HasPendingSettings));
    partial void OnSelectedLibraryPageSizeChanged(FilterOption<int> value) => OnPropertyChanged(nameof(HasPendingSettings));
    partial void OnSelectedChunkCountChanged(int value) => OnPropertyChanged(nameof(HasPendingSettings));
    partial void OnSelectedCacheSizeChanged(int value) => OnPropertyChanged(nameof(HasPendingSettings));

    [RelayCommand]
    private void RevertSettings()
    {
        SelectedTheme = ThemeOptions.FirstOrDefault(x => x.Value == _services.Settings.Theme) ?? ThemeOptions[0];
        SelectedLibraryPageSize = LibraryPageSizeOptions.First(x => x.Value == _libraryPageSize);
        SelectedChunkCount = Math.Clamp(_services.Settings.ConcurrentChunks, 1, 16);
        SelectedCacheSize = (int)Math.Clamp(_services.Settings.ThumbnailCacheLimitBytes / (1024 * 1024), 16, 4096);
    }

    [RelayCommand]
    private async Task ChooseDownloadRootAsync()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择壁纸下载目录",
            Multiselect = false
        };
        if (Directory.Exists(DownloadRoot))
        {
            dialog.InitialDirectory = DownloadRoot;
        }

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        if (!await TrySaveSettingsAsync(settings => settings with { DownloadRoot = dialog.FolderName }))
        {
            return;
        }

        DownloadRoot = dialog.FolderName;
        _libraryPageNumber = 1;
        _updates = new HashSet<ulong>();
        _allLibraryProjects = [];
        UpdateLibraryView(1);
        await RefreshLibraryAsync();
    }

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        var theme = SelectedTheme.Value;
        var pageSize = SelectedLibraryPageSize.Value;
        var chunks = SelectedChunkCount;
        var cacheBytes = SelectedCacheSize * 1024L * 1024;
        if (!await TrySaveSettingsAsync(current => WithBrowseFilters(current) with
            {
                Theme = theme,
                LibraryPageSize = pageSize,
                ConcurrentChunks = chunks,
                ThumbnailCacheLimitBytes = cacheBytes
            }))
        {
            return;
        }

        _services.QueueService.SetChunkConcurrency(chunks);
        _services.ThumbnailCache.SetSizeLimit(cacheBytes);
        ThemeService.Apply(theme);
        if (_libraryPageSize != pageSize)
        {
            _libraryPageSize = pageSize;
            ShowLibraryPage(1);
        }

        OnPropertyChanged(nameof(HasPendingSettings));
        StatusMessage = "设置已保存。";
        RequestNotification("设置已保存", "并行分块数从下一次启动任务时生效。", AppNotificationKind.Success);
        try
        {
            await Task.Run(() => _services.ThumbnailCache.TrimAsync(_lifetime.Token));
        }
        catch (OperationCanceledException) when (_disposed)
        {
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            RequestNotification("缓存清理失败", exception.Message, AppNotificationKind.Error);
        }
    }

    private async Task<bool> TrySaveSettingsAsync(Func<AppSettings, AppSettings> update)
    {
        try
        {
            await _services.SettingsStore.UpdateAsync(update);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            RequestNotification("设置保存失败", exception.Message, AppNotificationKind.Error);
            return false;
        }
    }
}
