using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.Input;
using WallpaperDownloader.Core.Formatting;
using WallpaperDownloader.Core.Models;
using WallpaperDownloader.Core.Services;

namespace WallpaperDownloader.App.ViewModels;

public partial class ShellViewModel
{
    [RelayCommand]
    private async Task RefreshLibraryAsync()
    {
        var selectedPublishedFileId = SelectedProject?.PublishedFileId;
        var projects = await _services.LibraryService.ScanAsync(
            DownloadRoot,
            _services.QueueService.Jobs);
        _allLibraryProjects = projects
            .Select(project => new LocalProjectViewModel(
                project,
                _updates.Contains(project.PublishedFileId)))
            .ToArray();
        ShowLibraryPage(_libraryPageNumber, selectedPublishedFileId);
        OnPropertyChanged(nameof(IsLibraryEmpty));
    }

    [RelayCommand]
    private void PreviousLibraryPage()
    {
        if (CanGoPreviousLibraryPage)
        {
            ShowLibraryPage(_libraryPageNumber - 1);
        }
    }

    [RelayCommand]
    private void NextLibraryPage()
    {
        if (CanGoNextLibraryPage)
        {
            ShowLibraryPage(_libraryPageNumber + 1);
        }
    }

    [RelayCommand]
    private async Task CheckUpdatesAsync()
    {
        try
        {
            _updates = await _services.LibraryService.FindUpdatesAsync(
                _allLibraryProjects.Select(item => item.Project),
                _services.CatalogService);
            await RefreshLibraryAsync();
            RequestNotification(
                "更新检查完成",
                _updates.Count == 0 ? "所有本地壁纸均为最新版本。" : $"发现 {_updates.Count} 个可用更新。",
                AppNotificationKind.Success);
        }
        catch (Exception exception)
        {
            RequestNotification("更新检查失败", exception.Message, AppNotificationKind.Error);
        }
    }

    [RelayCommand]
    private async Task UpdateProjectAsync(LocalProjectViewModel? project)
    {
        if (project is null || !project.UpdateAvailable)
        {
            return;
        }

        try
        {
            var item = (await _services.CatalogService.GetDetailsAsync([project.PublishedFileId])).SingleOrDefault();
            if (item is null)
            {
                StatusMessage = "无法获取这个壁纸的更新信息。";
                RequestNotification("加入更新队列失败", StatusMessage, AppNotificationKind.Error);
                return;
            }

            await _services.QueueService.EnqueueAsync(item, DownloadRoot);
            StatusMessage = $"已加入更新队列：{project.Title}";
            RequestNotification("已加入更新队列", project.Title, AppNotificationKind.Success);
        }
        catch (Exception exception)
        {
            StatusMessage = $"加入更新队列失败：{exception.Message}";
            RequestNotification("加入更新队列失败", exception.Message, AppNotificationKind.Error);
        }
    }

    [RelayCommand]
    private static void OpenProjectFolder(LocalProjectViewModel? project)
    {
        var directory = project?.Project.Directory;
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return;
        }

        var startInfo = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
        startInfo.ArgumentList.Add(directory);
        Process.Start(startInfo);
    }

    [RelayCommand]
    private async Task ExtractProjectMediaAsync(LocalProjectViewModel? project)
    {
        if (project is null || !project.CanExtractMedia)
        {
            return;
        }

        project.IsExtracting = true;
        project.RefreshExtractionState();
        RequestNotification(
            "正在提取媒体",
            $"{project.Title}，文件将保存到 pkg提取 文件夹。",
            AppNotificationKind.Information);
        try
        {
            var result = await _services.PackageExtractionService.ExtractMediaAsync(project.Project, DownloadRoot);
            project.RefreshExtractionState();
            RequestNotification(
                "媒体提取完成",
                $"已保存 {result.MediaFileCount} 个文件到 pkg提取，共 {ByteSizeFormatter.Format(result.TotalBytes)}。",
                AppNotificationKind.Success);
        }
        catch (Exception exception)
        {
            RequestNotification("提取媒体失败", exception.Message, AppNotificationKind.Error);
        }
        finally
        {
            project.IsExtracting = false;
            project.RefreshExtractionState();
        }
    }

    [RelayCommand]
    private async Task DeleteProjectAsync(LocalProjectViewModel? project)
    {
        if (project is null || !project.CanDelete)
        {
            return;
        }

        bool confirmed;
        try
        {
            confirmed = await RequestConfirmationAsync(new ConfirmationRequest(
                "删除已下载壁纸？",
                $"“{project.Title}”的整个项目文件夹将移入 Windows 回收站，相关下载任务记录也会被移除。",
                "移到回收站",
                IsDestructive: true));
        }
        catch (Exception exception)
        {
            RequestNotification("无法确认删除", exception.Message, AppNotificationKind.Error);
            return;
        }

        if (!confirmed)
        {
            return;
        }

        project.IsDeleting = true;
        var selectedBeforeDelete = SelectedProject;
        if (ReferenceEquals(SelectedProject, project))
        {
            SelectedProject = null;
        }

        RequestNotification("正在删除壁纸", project.Title, AppNotificationKind.Information);
        try
        {
            await RequestLibraryPreviewReleaseAsync(project);
            var jobs = _services.QueueService.Jobs
                .Where(job => job.PublishedFileId == project.PublishedFileId)
                .ToArray();
            foreach (var job in jobs.Where(job => job.Status is
                         DownloadJobStatus.Queued or
                         DownloadJobStatus.Resolving or
                         DownloadJobStatus.Downloading or
                         DownloadJobStatus.Paused or
                         DownloadJobStatus.Verifying))
            {
                await _services.QueueService.CancelAsync(job.JobId);
            }

            await _services.RecycleBinService.MoveProjectToRecycleBinAsync(
                project.Project.Directory,
                DownloadRoot);
            var remainingJobs = _services.QueueService.Jobs
                .Where(job => job.PublishedFileId == project.PublishedFileId)
                .ToArray();
            foreach (var job in remainingJobs)
            {
                await _services.QueueService.CancelAsync(job.JobId);
            }

            _updates = _updates
                .Where(publishedFileId => publishedFileId != project.PublishedFileId)
                .ToHashSet();
            await RefreshLibraryAsync();
            RequestNotification("壁纸已删除", "项目文件夹已移到 Windows 回收站。", AppNotificationKind.Success);
        }
        catch (Exception exception)
        {
            RestoreLibrarySelection(selectedBeforeDelete ?? project);
            RequestNotification("删除壁纸失败", exception.Message, AppNotificationKind.Error);
        }
        finally
        {
            project.IsDeleting = false;
        }
    }

    private void ShowLibraryPage(int requestedPageNumber, ulong? preferredPublishedFileId = null)
    {
        var page = Pagination.Create(
            _allLibraryProjects,
            requestedPageNumber,
            SelectedLibraryPageSize.Value);
        _libraryPageNumber = page.PageNumber;
        Library.Clear();
        foreach (var project in page.Items)
        {
            Library.Add(project);
        }

        SelectedProject = preferredPublishedFileId is { } publishedFileId
            ? Library.FirstOrDefault(item => item.PublishedFileId == publishedFileId) ?? Library.FirstOrDefault()
            : Library.FirstOrDefault();
        LibraryPageText = $"第 {page.PageNumber} / {page.TotalPages} 页";
        LibraryTotalText = $"共 {page.TotalItems} 项";
        CanGoPreviousLibraryPage = page.PageNumber > 1;
        CanGoNextLibraryPage = page.PageNumber < page.TotalPages;
    }

    private void RestoreLibrarySelection(LocalProjectViewModel project)
    {
        var index = -1;
        for (var itemIndex = 0; itemIndex < _allLibraryProjects.Count; itemIndex++)
        {
            if (_allLibraryProjects[itemIndex].PublishedFileId == project.PublishedFileId)
            {
                index = itemIndex;
                break;
            }
        }

        if (index < 0)
        {
            ShowLibraryPage(_libraryPageNumber);
            return;
        }

        var pageNumber = index / SelectedLibraryPageSize.Value + 1;
        ShowLibraryPage(pageNumber, project.PublishedFileId);
    }

    private async Task RequestLibraryPreviewReleaseAsync(LocalProjectViewModel project)
    {
        if (LibraryPreviewReleaseRequested is not { } requested)
        {
            return;
        }

        foreach (var handler in requested.GetInvocationList().Cast<Func<LocalProjectViewModel, Task>>())
        {
            await handler(project);
        }
    }
}
