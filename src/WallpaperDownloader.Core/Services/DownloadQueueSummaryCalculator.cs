using WallpaperDownloader.Core.Models;

namespace WallpaperDownloader.Core.Services;

public sealed record DownloadQueueSummary(
    int ActiveCount,
    int FailedCount,
    int CompletedCount,
    double Progress,
    long BytesPerSecond,
    bool IsProgressIndeterminate)
{
    public int TaskCount => ActiveCount + FailedCount;
}

public sealed class DownloadQueueSummaryCalculator
{
    private Dictionary<Guid, long> _previousBytes = [];
    private long _previousTimestamp;

    public DownloadQueueSummary Calculate(
        IReadOnlyCollection<DownloadJob> jobs,
        long timestamp,
        long timestampFrequency)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        ArgumentOutOfRangeException.ThrowIfNegative(timestamp);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timestampFrequency);

        var activeJobs = jobs
            .Where(job => job.Status is not (DownloadJobStatus.Completed or DownloadJobStatus.Failed))
            .ToArray();
        var failedCount = jobs.Count(job => job.Status == DownloadJobStatus.Failed);
        var completedCount = jobs.Count(job => job.Status == DownloadJobStatus.Completed);
        var jobsWithKnownSize = activeJobs
            .Where(job => job.TotalBytes > 0)
            .ToArray();

        double progress;
        if (jobs.Count == 0)
        {
            progress = 0;
        }
        else if (activeJobs.Length == 0)
        {
            progress = completedCount > 0 && failedCount == 0 ? 100 : 0;
        }
        else
        {
            var totalBytes = jobsWithKnownSize.Sum(job => (double)job.TotalBytes);
            var downloadedBytes = jobsWithKnownSize.Sum(job =>
                (double)Math.Clamp(job.BytesDownloaded, 0, job.TotalBytes));
            progress = totalBytes <= 0
                ? 0
                : Math.Clamp(downloadedBytes / totalBytes * 100, 0, 100);
        }

        var isIndeterminate = activeJobs.Length > 0 &&
            jobsWithKnownSize.Length == 0 &&
            activeJobs.Any(job => job.Status is
                DownloadJobStatus.Queued or
                DownloadJobStatus.Resolving or
                DownloadJobStatus.Downloading or
                DownloadJobStatus.Verifying);

        var bytesPerSecond = CalculateSpeed(jobs, timestamp, timestampFrequency);
        _previousBytes = jobs.ToDictionary(
            job => job.JobId,
            job => Math.Max(0, job.BytesDownloaded));
        _previousTimestamp = timestamp;

        return new DownloadQueueSummary(
            activeJobs.Length,
            failedCount,
            completedCount,
            progress,
            bytesPerSecond,
            isIndeterminate);
    }

    private long CalculateSpeed(
        IReadOnlyCollection<DownloadJob> jobs,
        long timestamp,
        long timestampFrequency)
    {
        if (_previousTimestamp == 0 ||
            timestamp <= _previousTimestamp ||
            !jobs.Any(job => job.Status == DownloadJobStatus.Downloading))
        {
            return 0;
        }

        double downloadedDelta = 0;
        foreach (var job in jobs)
        {
            if (_previousBytes.TryGetValue(job.JobId, out var previousBytes))
            {
                downloadedDelta += Math.Max(0, job.BytesDownloaded - previousBytes);
            }
        }

        var elapsedSeconds = (timestamp - _previousTimestamp) / (double)timestampFrequency;
        if (downloadedDelta <= 0 || elapsedSeconds <= 0)
        {
            return 0;
        }

        return (long)Math.Clamp(
            Math.Round(downloadedDelta / elapsedSeconds),
            0,
            long.MaxValue);
    }
}
