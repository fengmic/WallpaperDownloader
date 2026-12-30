using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using WallpaperDownloader.Core.Formatting;
using WallpaperDownloader.Core.Models;
using WallpaperDownloader.Core.Services;

namespace WallpaperDownloader.App.ViewModels;

public partial class ShellViewModel
{
    private int _scanVersion;
    private int _pageBeforeSearch = 1;
    private int _lastLibraryPage = 1;
    private IReadOnlyList<LocalProjectViewModel> _visibleProjects = [];

    public string[] LibraryTypes { get; } = ["全部类型", "视频壁纸", "场景壁纸", "网页壁纸", "应用壁纸", "图片壁纸", "未知类型"];
    public string[] LibrarySorts { get; } = ["最近下载", "最近修改", "标题排序"];
    [ObservableProperty] private string _libraryQuery = "";
    [ObservableProperty] private string _libraryType = "全部类型";
    [ObservableProperty] private string _librarySort = "最近下载";
    [ObservableProperty] private string _jumpPage = "1";
    [ObservableProperty] private string _libraryEmptyText = "暂无已下载壁纸";

    partial void OnLibraryQueryChanged(string? oldValue, string newValue)
    {
        if (string.IsNullOrWhiteSpace(oldValue)) _pageBeforeSearch = _libraryPageNumber;
        UpdateLibraryView(string.IsNullOrWhiteSpace(newValue) ? _pageBeforeSearch : 1);
    }

    partial void OnLibraryTypeChanged(string value) => UpdateLibraryView(1);
    partial void OnLibrarySortChanged(string value) => UpdateLibraryView(1);

    [RelayCommand]
    private void JumpLibraryPage()
    {
        if (!int.TryParse(JumpPage, out var page) || page < 1 || page > _lastLibraryPage)
        {
            JumpPage = _libraryPageNumber.ToString();
            RequestNotification("页码无效", $"请输入 1 到 {_lastLibraryPage} 的页码。", AppNotificationKind.Information);
            return;
        }
        ShowLibraryPage(page);
    }

    private void UpdateLibraryView(int page, ulong? preferred = null)
    {
        var query = LibraryQuery.Trim();
        var matches = _allLibraryProjects.Where(x => (LibraryType == LibraryTypes[0] || x.TypeText == LibraryType) &&
            (query.Length == 0 || x.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
             x.PublishedFileId.ToString().Contains(query, StringComparison.Ordinal)));
        _visibleProjects = (LibrarySort switch
        {
            "最近修改" => matches.OrderByDescending(x => x.Modified),
            "标题排序" => matches.OrderBy(x => x.Title, StringComparer.CurrentCultureIgnoreCase),
            _ => matches
        }).ToArray();
        LibraryEmptyText = _allLibraryProjects.Count == 0 ? "暂无已下载壁纸" : "没有匹配项，请调整搜索或类型";
        ShowLibraryPage(page, preferred);
        OnPropertyChanged(nameof(IsLibraryEmpty));
    }

    [RelayCommand]
    private async Task RefreshLibraryAsync()
    {
        var version = ++_scanVersion;
        var root = DownloadRoot;
        var jobs = _services.QueueService.GetJobSummaries();
        var updates = _updates;
        try
        {
            var projects = await Task.Run(async () =>
            {
                var scanned = await _services.LibraryService.ScanAsync(root, jobs, _lifetime.Token);
                return scanned.Select(project => new LocalProjectViewModel(
                    project, updates.Contains(project.PublishedFileId))).ToArray();
            }, _lifetime.Token);
            if (version != _scanVersion || _disposed || root != DownloadRoot)
            {
                return;
            }

            _allLibraryProjects = projects;
            UpdateLibraryView(_libraryPageNumber, SelectedProject?.PublishedFileId);
        }
        catch (OperationCanceledException) when (_disposed)
        {
        }
        catch (Exception exception)
        {
            if (version == _scanVersion && !_disposed)
            {
                RequestNotification("刷新已下载列表失败", exception.Message, AppNotificationKind.Error);
            }
        }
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
            var root = DownloadRoot;
            var updates = await _services.LibraryService.FindUpdatesAsync(
                _allLibraryProjects.Select(item => item.Project),
                _services.CatalogService, _lifetime.Token);
            if (_disposed || root != DownloadRoot)
            {
                return;
            }

            _updates = updates;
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
            if (!CanDownload)
            {
                RequestNotification("暂时无法更新", "请登录拥有 Wallpaper Engine 的 Steam 账号。", AppNotificationKind.Information);
                return;
            }

            var root = DownloadRoot;
            var item = (await _services.CatalogService.GetDetailsAsync([project.PublishedFileId], _lifetime.Token)).SingleOrDefault();
            if (root != DownloadRoot || _disposed)
            {
                return;
            }
            if (item is null)
            {
                StatusMessage = "无法获取这个壁纸的更新信息。";
                RequestNotification("加入更新队列失败", StatusMessage, AppNotificationKind.Error);
                return;
            }

            await _services.QueueService.EnqueueUpdateAsync(item, root, project.Project, _lifetime.Token);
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
            var root = DownloadRoot;
            var result = await Task.Run(() => _services.PackageExtractionService.ExtractMediaAsync(
                project.Project, root, _lifetime.Token), _lifetime.Token);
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
            var jobs = _services.QueueService.GetJobSummaries()
                .Where(job => job.PublishedFileId == project.PublishedFileId &&
                    string.Equals(job.TargetDirectory, project.Project.Directory, StringComparison.OrdinalIgnoreCase))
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
            var remainingJobs = _services.QueueService.GetJobSummaries()
                .Where(job => job.PublishedFileId == project.PublishedFileId &&
                    string.Equals(job.TargetDirectory, project.Project.Directory, StringComparison.OrdinalIgnoreCase))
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
            _visibleProjects,
            requestedPageNumber,
            _libraryPageSize);
        _libraryPageNumber = page.PageNumber;
        _lastLibraryPage = page.TotalPages;
        JumpPage = page.PageNumber.ToString();
        Library.Clear();
        foreach (var project in page.Items)
        {
            Library.Add(project);
        }

        SelectedProject = preferredPublishedFileId is { } publishedFileId
            ? Library.FirstOrDefault(item => item.PublishedFileId == publishedFileId) ?? Library.FirstOrDefault()
            : Library.FirstOrDefault();
        LibraryPageText = $"第 {page.PageNumber} / {page.TotalPages} 页";
        LibraryTotalText = $"{page.TotalItems} / {_allLibraryProjects.Count} 项";
        CanGoPreviousLibraryPage = page.PageNumber > 1;
        CanGoNextLibraryPage = page.PageNumber < page.TotalPages;
    }

    private void RestoreLibrarySelection(LocalProjectViewModel project)
    {
        var index = -1;
        for (var itemIndex = 0; itemIndex < _visibleProjects.Count; itemIndex++)
        {
            if (_visibleProjects[itemIndex].PublishedFileId == project.PublishedFileId)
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

        var pageNumber = index / _libraryPageSize + 1;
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
