using System.Diagnostics;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using WallpaperDownloader.Core.Formatting;
using WallpaperDownloader.Core.Models;

namespace WallpaperDownloader.App.ViewModels;

public partial class ShellViewModel
{
    private int _refreshPending;
    private HashSet<Guid>? _completedJobs;

    private void OnPersistenceFailed(object? sender, string message) =>
        OnUi(() => RequestNotification("队列保存失败", message, AppNotificationKind.Error));

    private async Task RunQueueActionAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception exception)
        {
            RequestNotification("任务操作失败", exception.Message, AppNotificationKind.Error);
            RefreshDownloads();
        }
    }

    [RelayCommand]
    private Task PauseJobAsync(DownloadJobViewModel? job) =>
        job is null ? Task.CompletedTask : RunQueueActionAsync(() => _services.QueueService.PauseAsync(job.JobId));

    [RelayCommand]
    private Task ResumeJobAsync(DownloadJobViewModel? job) =>
        job is null ? Task.CompletedTask : RunQueueActionAsync(() => _services.QueueService.ResumeAsync(job.JobId));

    public event Func<DownloadJobViewModel, RemovalChoice>? RemovalRequested;

    [RelayCommand]
    private Task RetryJobAsync(DownloadJobViewModel? job) =>
        job is null ? Task.CompletedTask : RetrySelectedAsync([job]);

    public Task RetrySelectedAsync(IReadOnlyList<DownloadJobViewModel> items) => RunQueueActionAsync(async () =>
    {
        if (!CanDownload)
        {
            OpenSettings();
            return;
        }

        var ids = items.Where(item => item.CanRetry).Select(item => item.JobId).Distinct().ToArray();
        var count = await _services.QueueService.RetryFailedAsync(ids);
        RequestNotification("重试任务", $"已将 {count} 项重新加入队列。", AppNotificationKind.Information);
    });

    [RelayCommand]
    private Task CancelJobAsync(DownloadJobViewModel? job) => RunQueueActionAsync(async () =>
    {
        if (job is null) return;
        var decision = RemovalRequested?.Invoke(job) ?? RemovalChoice.Cancel;
        if (decision == RemovalChoice.Pause && job.CanPause)
        {
            await _services.QueueService.PauseAsync(job.JobId);
        }
        else if (decision == RemovalChoice.Remove)
        {
            await _services.QueueService.CancelAsync(job.JobId);
        }
    });

    public string QueueDescription => $"下载任务，活动 {DownloadTaskCount} 项，失败 {FailedDownloadCount} 项";
    public bool HasFailed => FailedDownloadCount > 0;
    public bool HasCompleted => CompletedDownloadCount > 0;
    public bool IsActiveView => SelectedDownloadView.Value == DownloadJobViewKind.Active;
    public bool IsAllView => SelectedDownloadView.Value == DownloadJobViewKind.All;
    public bool IsFailureView => SelectedDownloadView.Value == DownloadJobViewKind.Failed;
    public bool ShowFailureLink => IsDownloadQueueEmpty && HasFailed && !IsFailureView;
    public int AllJobCount => DownloadTaskCount + FailedDownloadCount + CompletedDownloadCount;
    public string[] FailureReasons { get; } = ["全部原因", .. Enum.GetValues<DownloadErrorType>()
        .Select(DownloadJobViewModel.Reason).Distinct()];

    [ObservableProperty]
    private string _failureReason = "全部原因";

    partial void OnFailureReasonChanged(string value) => RefreshDownloads();

    [RelayCommand]
    private void SelectQueueView(string index)
    {
        SelectedDownloadView = DownloadViewOptions[int.Parse(index)];
        FailureReason = FailureReasons[0];
    }

    [RelayCommand]
    private Task ClearCompletedJobsAsync() => RunQueueActionAsync(() => _services.QueueService.ClearCompletedAsync());

    private void OnJobsChanged(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _refreshPending, 1) == 0)
        {
            OnUi(() =>
            {
                Interlocked.Exchange(ref _refreshPending, 0);
                if (!_disposed)
                {
                    RefreshDownloads();
                }
            });
        }
    }

    private void RefreshDownloads()
    {
        var jobs = _services.QueueService.GetJobSummaries()
            .OrderByDescending(job => job.CreatedAt)
            .ToArray();
        ApplyDownloadView(jobs);
        var completed = jobs.Where(job => job.Status == DownloadJobStatus.Completed).ToArray();
        if (_completedJobs is not null)
        {
            var finished = completed.Where(job => !_completedJobs.Contains(job.JobId))
                .Select(job => job.PublishedFileId).ToHashSet();
            if (finished.Count > 0)
            {
                _updates = _updates.Where(id => !finished.Contains(id)).ToHashSet();
                _ = RefreshLibraryAsync();
            }
        }

        _completedJobs = completed.Select(job => job.JobId).ToHashSet();

        var summary = _queueSummaryCalculator.Calculate(
            jobs,
            Stopwatch.GetTimestamp(),
            Stopwatch.Frequency);
        DownloadTaskCount = summary.ActiveCount;
        HasDownloadTasks = summary.ActiveCount > 0;
        FailedDownloadCount = summary.FailedCount;
        CompletedDownloadCount = summary.CompletedCount;
        DownloadQueueProgress = summary.Progress;
        IsDownloadProgressIndeterminate = summary.IsProgressIndeterminate;
        DownloadSpeedText = $"{ByteSizeFormatter.Format(summary.BytesPerSecond)}/s";

        OnPropertyChanged(nameof(IsDownloadQueueEmpty));
        OnPropertyChanged(nameof(QueueDescription));
        OnPropertyChanged(nameof(HasFailed));
        OnPropertyChanged(nameof(HasCompleted));
        OnPropertyChanged(nameof(IsActiveView));
        OnPropertyChanged(nameof(IsAllView));
        OnPropertyChanged(nameof(IsFailureView));
        OnPropertyChanged(nameof(ShowFailureLink));
        OnPropertyChanged(nameof(AllJobCount));
    }

    private void ApplyDownloadView(IReadOnlyList<DownloadJob> allJobs)
    {
        var filtered = (SelectedDownloadView?.Value ?? DownloadJobViewKind.Active) switch
        {
            DownloadJobViewKind.Active => allJobs.Where(job => job.Status is not (
                DownloadJobStatus.Completed or DownloadJobStatus.Failed)),
            DownloadJobViewKind.Failed => allJobs.Where(job => job.Status == DownloadJobStatus.Failed &&
                (FailureReason == FailureReasons[0] || DownloadJobViewModel.Reason(job.ErrorType) == FailureReason)),
            _ => allJobs
        };
        var desired = filtered.ToArray();
        var desiredIds = desired.Select(job => job.JobId).ToHashSet();
        for (var index = DownloadJobs.Count - 1; index >= 0; index--)
        {
            if (!desiredIds.Contains(DownloadJobs[index].JobId))
            {
                DownloadJobs.RemoveAt(index);
            }
        }

        var existingIds = DownloadJobs.Select(job => job.JobId).ToHashSet();
        for (var index = 0; index < desired.Length; index++)
        {
            var job = desired[index];
            // Progress updates keep the same order. Search only on insertion or a move.
            if (index < DownloadJobs.Count && DownloadJobs[index].JobId == job.JobId)
            {
                DownloadJobs[index].Update(job);
                continue;
            }

            var existingIndex = -1;
            if (existingIds.Contains(job.JobId))
            {
                for (var candidate = index + 1; candidate < DownloadJobs.Count; candidate++)
                {
                    if (DownloadJobs[candidate].JobId == job.JobId)
                    {
                        existingIndex = candidate;
                        break;
                    }
                }
            }

            if (existingIndex < 0)
            {
                DownloadJobs.Insert(index, new DownloadJobViewModel(job));
            }
            else
            {
                DownloadJobs[existingIndex].Update(job);
                if (existingIndex != index)
                {
                    DownloadJobs.Move(existingIndex, index);
                }
            }
        }
    }

    partial void OnSelectedDownloadViewChanged(FilterOption<DownloadJobViewKind> value) => RefreshDownloads();
}
