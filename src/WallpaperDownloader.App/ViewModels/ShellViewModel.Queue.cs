using System.Diagnostics;
using CommunityToolkit.Mvvm.Input;
using WallpaperDownloader.Core.Formatting;
using WallpaperDownloader.Core.Models;

namespace WallpaperDownloader.App.ViewModels;

public partial class ShellViewModel
{
    [RelayCommand]
    private Task PauseJobAsync(DownloadJobViewModel? job) =>
        job is null ? Task.CompletedTask : _services.QueueService.PauseAsync(job.JobId);

    [RelayCommand]
    private Task ResumeJobAsync(DownloadJobViewModel? job) =>
        job is null ? Task.CompletedTask : _services.QueueService.ResumeAsync(job.JobId);

    [RelayCommand]
    private Task RetryJobAsync(DownloadJobViewModel? job) =>
        job is null ? Task.CompletedTask : _services.QueueService.RetryAsync(job.JobId);

    [RelayCommand]
    private Task CancelJobAsync(DownloadJobViewModel? job) =>
        job is null ? Task.CompletedTask : _services.QueueService.CancelAsync(job.JobId);

    [RelayCommand]
    private Task ClearCompletedJobsAsync() => _services.QueueService.ClearCompletedAsync();

    private void OnJobsChanged(object? sender, EventArgs e) => OnUi(RefreshDownloads);

    private void RefreshDownloads()
    {
        var jobs = _services.QueueService.Jobs
            .OrderByDescending(job => job.CreatedAt)
            .ToArray();
        ApplyDownloadView(jobs);

        var summary = _queueSummaryCalculator.Calculate(
            jobs,
            Stopwatch.GetTimestamp(),
            Stopwatch.Frequency);
        DownloadTaskCount = summary.TaskCount;
        HasDownloadTasks = summary.TaskCount > 0;
        FailedDownloadCount = summary.FailedCount;
        CompletedDownloadCount = summary.CompletedCount;
        DownloadQueueProgress = summary.Progress;
        IsDownloadProgressIndeterminate = summary.IsProgressIndeterminate;
        DownloadSpeedText = $"{ByteSizeFormatter.Format(summary.BytesPerSecond)}/s";

        OnPropertyChanged(nameof(IsDownloadQueueEmpty));
    }

    private void ApplyDownloadView(IReadOnlyList<DownloadJob> allJobs)
    {
        var filtered = (SelectedDownloadView?.Value ?? DownloadJobViewKind.Active) switch
        {
            DownloadJobViewKind.Active => allJobs.Where(job => job.Status is not (
                DownloadJobStatus.Completed or DownloadJobStatus.Failed)),
            DownloadJobViewKind.Failed => allJobs.Where(job => job.Status == DownloadJobStatus.Failed),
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

        for (var index = 0; index < desired.Length; index++)
        {
            var job = desired[index];
            var existingIndex = -1;
            for (var candidate = 0; candidate < DownloadJobs.Count; candidate++)
            {
                if (DownloadJobs[candidate].JobId == job.JobId)
                {
                    existingIndex = candidate;
                    break;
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

        OnPropertyChanged(nameof(IsDownloadQueueEmpty));
    }

    partial void OnSelectedDownloadViewChanged(FilterOption<DownloadJobViewKind> value) => RefreshDownloads();
}
