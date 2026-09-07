using WallpaperDownloader.Core.Models;
using WallpaperDownloader.Core.Services;

namespace WallpaperDownloader.Tests;

public sealed class DownloadQueueSummaryCalculatorTests
{
    [Fact]
    public void Calculate_CountsOnlyUnfinishedTasksAndAggregatesTheirBytes()
    {
        var calculator = new DownloadQueueSummaryCalculator();
        var jobs = new[]
        {
            CreateJob(DownloadJobStatus.Completed, 1_000, 1_000),
            CreateJob(DownloadJobStatus.Downloading, 250, 1_000),
            CreateJob(DownloadJobStatus.Paused, 500, 1_000)
        };

        var summary = calculator.Calculate(jobs, timestamp: 1_000, timestampFrequency: 1_000);

        Assert.Equal(2, summary.TaskCount);
        Assert.Equal(37.5, summary.Progress);
        Assert.False(summary.IsProgressIndeterminate);
    }

    [Fact]
    public void Calculate_UsesIndeterminateProgressUntilSizeIsKnown()
    {
        var calculator = new DownloadQueueSummaryCalculator();

        var summary = calculator.Calculate(
            [CreateJob(DownloadJobStatus.Resolving, 0, 0)],
            timestamp: 1_000,
            timestampFrequency: 1_000);

        Assert.Equal(0, summary.Progress);
        Assert.True(summary.IsProgressIndeterminate);
    }

    [Fact]
    public void Calculate_ReportsOneHundredPercentWhenAllTasksCompleted()
    {
        var calculator = new DownloadQueueSummaryCalculator();

        var summary = calculator.Calculate(
            [CreateJob(DownloadJobStatus.Completed, 1_000, 1_000)],
            timestamp: 1_000,
            timestampFrequency: 1_000);

        Assert.Equal(100, summary.Progress);
        Assert.Equal(0, summary.TaskCount);
        Assert.False(summary.IsProgressIndeterminate);
    }

    [Fact]
    public void Calculate_ExcludesCompletedHistoryFromActiveTaskBadge()
    {
        var calculator = new DownloadQueueSummaryCalculator();
        var jobs = new[]
        {
            CreateJob(DownloadJobStatus.Completed, 1_000, 1_000),
            CreateJob(DownloadJobStatus.Completed, 2_000, 2_000),
            CreateJob(DownloadJobStatus.Completed, 3_000, 3_000),
            CreateJob(DownloadJobStatus.Queued, 0, 0)
        };

        var summary = calculator.Calculate(jobs, timestamp: 1_000, timestampFrequency: 1_000);

        Assert.Equal(1, summary.TaskCount);
        Assert.Equal(1, summary.ActiveCount);
        Assert.Equal(0, summary.FailedCount);
        Assert.Equal(3, summary.CompletedCount);
    }

    [Fact]
    public void Calculate_DistinguishesFailedTasksFromActiveWork()
    {
        var calculator = new DownloadQueueSummaryCalculator();
        var jobs = new[]
        {
            CreateJob(DownloadJobStatus.Failed, 100, 1_000),
            CreateJob(DownloadJobStatus.Downloading, 200, 1_000),
            CreateJob(DownloadJobStatus.Completed, 1_000, 1_000)
        };

        var summary = calculator.Calculate(jobs, timestamp: 1_000, timestampFrequency: 1_000);

        Assert.Equal(1, summary.ActiveCount);
        Assert.Equal(1, summary.FailedCount);
        Assert.Equal(1, summary.CompletedCount);
        Assert.Equal(2, summary.TaskCount);
        Assert.Equal(20, summary.Progress);
    }

    [Fact]
    public void Calculate_UsesPositiveByteDeltaForCurrentSpeed()
    {
        var calculator = new DownloadQueueSummaryCalculator();
        var job = CreateJob(DownloadJobStatus.Downloading, 1_000, 10_000);
        calculator.Calculate([job], timestamp: 1_000, timestampFrequency: 1_000);
        job.BytesDownloaded = 3_000;

        var summary = calculator.Calculate([job], timestamp: 2_000, timestampFrequency: 1_000);

        Assert.Equal(2_000, summary.BytesPerSecond);
    }

    [Fact]
    public void Calculate_ClampsResetByteCounterToZeroSpeed()
    {
        var calculator = new DownloadQueueSummaryCalculator();
        var job = CreateJob(DownloadJobStatus.Downloading, 5_000, 10_000);
        calculator.Calculate([job], timestamp: 1_000, timestampFrequency: 1_000);
        job.BytesDownloaded = 500;

        var summary = calculator.Calculate([job], timestamp: 2_000, timestampFrequency: 1_000);

        Assert.Equal(0, summary.BytesPerSecond);
    }

    [Fact]
    public void Calculate_RemovedJobsDoNotContributeToLaterSpeed()
    {
        var calculator = new DownloadQueueSummaryCalculator();
        var removed = CreateJob(DownloadJobStatus.Downloading, 1_000, 10_000);
        calculator.Calculate([removed], timestamp: 1_000, timestampFrequency: 1_000);
        calculator.Calculate([], timestamp: 2_000, timestampFrequency: 1_000);
        var replacement = CreateJob(DownloadJobStatus.Downloading, 8_000, 10_000);

        var summary = calculator.Calculate([replacement], timestamp: 3_000, timestampFrequency: 1_000);

        Assert.Equal(0, summary.BytesPerSecond);
    }

    private static DownloadJob CreateJob(DownloadJobStatus status, long downloaded, long total) => new()
    {
        Status = status,
        BytesDownloaded = downloaded,
        TotalBytes = total
    };
}
