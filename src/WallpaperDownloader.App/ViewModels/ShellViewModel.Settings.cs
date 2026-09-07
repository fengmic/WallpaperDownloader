using System.IO;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using WallpaperDownloader.Core.Models;

namespace WallpaperDownloader.App.ViewModels;

public partial class ShellViewModel
{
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

        DownloadRoot = dialog.FolderName;
        _services.Settings.DownloadRoot = DownloadRoot;
        await _services.SettingsStore.SaveAsync(_services.Settings);
        await RefreshLibraryAsync();
    }

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        var libraryPageSizeChanged = _services.Settings.LibraryPageSize != SelectedLibraryPageSize.Value;
        _services.Settings.DownloadRoot = DownloadRoot;
        _services.Settings.Theme = SelectedTheme.Value;
        _services.Settings.LibraryPageSize = SelectedLibraryPageSize.Value;
        _services.Settings.AgeRating = _appliedAgeRatings.FirstOrDefault(AgeRating.Everyone);
        UpdateBrowseFilterSettings();
        await _services.SettingsStore.SaveAsync(_services.Settings);
        ThemeService.Apply(SelectedTheme.Value);
        if (libraryPageSizeChanged)
        {
            ShowLibraryPage(1);
        }

        StatusMessage = "设置已保存。";
        RequestNotification("设置已保存", "新的设置已经生效。", AppNotificationKind.Success);
    }
}
