using WallpaperDownloader.Core.Models;
using WallpaperDownloader.Core.Services;

namespace WallpaperDownloader.Tests;

public sealed class DownloadQueueTests
{
    [Fact]
    public async Task Queue_WaitsForAuthorizationBeforeStartingRestoredWork()
    {
        using var temporary = new TempDirectory();
        var path = Path.Combine(temporary.Path, "queue.json");
        var downloader = new BlockingDownloadService { CompleteImmediately = true };
        await using (var first = new DownloadQueueService(new FakeCatalogService(), downloader, path))
        {
            first.SetAuthorized(false);
            await first.InitializeAsync();
            await first.EnqueueAsync(CreateItem(), Path.Combine(temporary.Path, "downloads"));
        }
        await using var queue = new DownloadQueueService(new FakeCatalogService(), downloader, path);
        queue.SetAuthorized(false);
        await queue.InitializeAsync();
        Assert.Equal(DownloadJobStatus.Queued, Assert.Single(queue.Jobs).Status);
        Assert.Equal(0, downloader.InvocationCount);
        queue.SetAuthorized(true);
        await WaitUntilAsync(() => queue.Jobs.Single().Status == DownloadJobStatus.Completed);
        Assert.Equal(1, downloader.InvocationCount);
    }

    [Fact]
    public async Task Queue_BatchRetrySkipsDuplicatesPausedAndUnselectedJobs()
    {
        using var temporary = new TempDirectory();
        var path = Path.Combine(temporary.Path, "queue.json");
        DownloadJob Failed(ulong id) => new()
        {
            PublishedFileId = id, Status = DownloadJobStatus.Failed,
            TargetDirectory = Path.Combine(temporary.Path, $"test--{id}"),
            BytesDownloaded = 2, TotalBytes = 4, CompletedChunkIndices = [1]
        };
        var failed = Failed(123);
        var paused = Failed(456);
        paused.Status = DownloadJobStatus.Paused;
        var other = Failed(789);
        var store = new WallpaperDownloader.Core.Storage.AtomicJsonStore<List<DownloadJob>>(path, () => []);
        await store.SaveAsync([failed, paused, other]);
        var downloader = new BlockingDownloadService();
        await using var queue = new DownloadQueueService(new FakeCatalogService(), downloader, path);
        await queue.InitializeAsync();
        queue.SetAuthorized(false);
        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.RetryFailedAsync([failed.JobId]));
        Assert.All(queue.Jobs, item => Assert.Equal(0, item.RetryCount));
        queue.SetAuthorized(true);
        Assert.Equal(1, await queue.RetryFailedAsync([failed.JobId, failed.JobId, paused.JobId]));
        await WaitUntilAsync(() => downloader.InvocationCount == 1);
        Assert.Contains(1, queue.Jobs.Single(x => x.JobId == failed.JobId).CompletedChunkIndices);
        Assert.Equal(DownloadJobStatus.Paused, queue.Jobs.Single(x => x.JobId == paused.JobId).Status);
        Assert.Equal(DownloadJobStatus.Failed, queue.Jobs.Single(x => x.JobId == other.JobId).Status);
        downloader.Release.TrySetResult();
    }

    [Fact]
    public async Task Queue_PausesResumesAndPersistsCompletedJob()
    {
        using var temporary = new TempDirectory();
        var queuePath = Path.Combine(temporary.Path, "queue.json");
        var downloader = new BlockingDownloadService();
        await using (var queue = new DownloadQueueService(
                         new FakeCatalogService(),
                         downloader,
                         queuePath,
                         concurrentChunks: 4))
        {
            await queue.InitializeAsync();
            var job = await queue.EnqueueAsync(CreateItem(), Path.Combine(temporary.Path, "downloads"));
            Assert.Equal("queue test--123", Path.GetFileName(job.TargetDirectory));
            await WaitUntilAsync(() => downloader.InvocationCount >= 1);

            await queue.PauseAsync(job.JobId);
            await WaitUntilAsync(() => queue.Jobs.Single().Status == DownloadJobStatus.Paused);

            await queue.ResumeAsync(job.JobId);
            await WaitUntilAsync(() => downloader.InvocationCount >= 2);
            downloader.Release.TrySetResult();
            await WaitUntilAsync(() => queue.Jobs.Single().Status == DownloadJobStatus.Completed);
        }

        await using var restoredQueue = new DownloadQueueService(
            new FakeCatalogService(),
            new BlockingDownloadService { CompleteImmediately = true },
            queuePath);
        await restoredQueue.InitializeAsync();
        var restored = Assert.Single(restoredQueue.Jobs);
        Assert.Equal(DownloadJobStatus.Completed, restored.Status);
        Assert.Equal(4, restored.TotalBytes);
    }

    [Fact]
    public async Task Queue_RetryClearsFailureAndRunsAgain()
    {
        using var temporary = new TempDirectory();
        var downloader = new BlockingDownloadService { FailOnce = true, CompleteImmediately = true };
        await using var queue = new DownloadQueueService(
            new FakeCatalogService(),
            downloader,
            Path.Combine(temporary.Path, "queue.json"));
        await queue.InitializeAsync();
        var job = await queue.EnqueueAsync(CreateItem(), Path.Combine(temporary.Path, "downloads"));
        await WaitUntilAsync(() => queue.Jobs.Single().Status == DownloadJobStatus.Failed);

        await queue.RetryAsync(job.JobId);
        await WaitUntilAsync(() => queue.Jobs.Single().Status == DownloadJobStatus.Completed);

        Assert.Equal(1, queue.Jobs.Single().RetryCount);
        Assert.Equal(2, downloader.InvocationCount);
    }

    [Fact]
    public async Task Queue_CancelRemovesJobAndStaging()
    {
        using var temporary = new TempDirectory();
        var downloader = new BlockingDownloadService();
        await using var queue = new DownloadQueueService(
            new FakeCatalogService(),
            downloader,
            Path.Combine(temporary.Path, "queue.json"));
        await queue.InitializeAsync();
        var job = await queue.EnqueueAsync(CreateItem(), Path.Combine(temporary.Path, "downloads"));
        await WaitUntilAsync(() => downloader.InvocationCount == 1);

        await queue.CancelAsync(job.JobId);

        Assert.Empty(queue.Jobs);
        Assert.Equal(1, downloader.RemoveStagingCount);
    }

    [Fact]
    public async Task Queue_CancelRemovesCompletedJob()
    {
        using var temporary = new TempDirectory();
        var downloader = new BlockingDownloadService { CompleteImmediately = true };
        await using var queue = new DownloadQueueService(
            new FakeCatalogService(),
            downloader,
            Path.Combine(temporary.Path, "queue.json"));
        await queue.InitializeAsync();
        var job = await queue.EnqueueAsync(CreateItem(), Path.Combine(temporary.Path, "downloads"));
        await WaitUntilAsync(() => queue.Jobs.Single().Status == DownloadJobStatus.Completed);

        await queue.CancelAsync(job.JobId);

        Assert.Empty(queue.Jobs);
        Assert.Equal(1, downloader.RemoveStagingCount);
    }

    [Fact]
    public async Task Queue_CancelWaitsForWriterBeforeRemovingStaging()
    {
        using var temporary = new TempDirectory();
        var downloader = new CancellationIgnoringDownloadService();
        await using var queue = new DownloadQueueService(
            new FakeCatalogService(),
            downloader,
            Path.Combine(temporary.Path, "queue.json"));
        await queue.InitializeAsync();
        var job = await queue.EnqueueAsync(CreateItem(), Path.Combine(temporary.Path, "downloads"));
        await WaitUntilAsync(() => downloader.Started.Task.IsCompleted);

        var cancelling = queue.CancelAsync(job.JobId);
        await Task.Delay(100);
        Assert.False(cancelling.IsCompleted);
        Assert.Equal(0, downloader.RemoveStagingCount);

        downloader.Release.TrySetResult();
        await cancelling;
        Assert.Equal(1, downloader.RemoveStagingCount);
        Assert.Empty(queue.Jobs);
    }

    [Fact]
    public async Task Queue_CancelKeepsJobWhenStagingCleanupFails()
    {
        using var temporary = new TempDirectory();
        var queuePath = Path.Combine(temporary.Path, "queue.json");
        var downloader = new BlockingDownloadService
        {
            CompleteImmediately = true,
            FailStagingRemoval = true
        };
        await using var queue = new DownloadQueueService(
            new FakeCatalogService(),
            downloader,
            queuePath);
        await queue.InitializeAsync();
        var job = await queue.EnqueueAsync(CreateItem(), Path.Combine(temporary.Path, "downloads"));
        await WaitUntilAsync(() => queue.Jobs.Single().Status == DownloadJobStatus.Completed);

        await Assert.ThrowsAsync<IOException>(() => queue.CancelAsync(job.JobId));

        var retained = Assert.Single(queue.Jobs);
        Assert.Equal(job.JobId, retained.JobId);
        Assert.Equal(DownloadJobStatus.Completed, retained.Status);
        var persisted = await new WallpaperDownloader.Core.Storage.AtomicJsonStore<List<DownloadJob>>(
            queuePath,
            () => []).LoadAsync();
        var persistedJob = Assert.Single(persisted);
        Assert.Equal(job.JobId, persistedJob.JobId);
        Assert.Equal(DownloadJobStatus.Completed, persistedJob.Status);
    }

    [Fact]
    public async Task Queue_ReenqueuePreservesExistingLegacyDirectory()
    {
        using var temporary = new TempDirectory();
        var downloadRoot = Path.Combine(temporary.Path, "downloads");
        var legacyTarget = Path.Combine(downloadRoot, "123");
        Directory.CreateDirectory(legacyTarget);
        var queuePath = Path.Combine(temporary.Path, "queue.json");
        var store = new WallpaperDownloader.Core.Storage.AtomicJsonStore<List<DownloadJob>>(queuePath, () => []);
        await store.SaveAsync([
            new DownloadJob
            {
                PublishedFileId = 123,
                Title = "queue test",
                TargetDirectory = legacyTarget,
                Status = DownloadJobStatus.Completed
            }
        ]);
        await using var queue = new DownloadQueueService(
            new FakeCatalogService(),
            new BlockingDownloadService(),
            queuePath);
        await queue.InitializeAsync();

        var job = await queue.EnqueueAsync(CreateItem(), downloadRoot);

        Assert.Equal(legacyTarget, job.TargetDirectory);
    }

    [Theory]
    [InlineData("A<B>:C\"D/E\\F|G?H*", "A_B__C_D_E_F_G_H_")]
    [InlineData("", "未命名壁纸")]
    [InlineData("<>:*?", "未命名壁纸")]
    [InlineData("CON.txt", "_CON.txt")]
    [InlineData("ending. ", "ending")]
    public void DirectoryName_SanitizesTitle(string title, string expectedTitle)
    {
        var directoryName = WorkshopDirectoryName.Create(title, 123);

        Assert.Equal($"{expectedTitle}--123", directoryName);
    }

    [Fact]
    public void DirectoryName_TrimsLongTitleWithoutLosingId()
    {
        var directoryName = WorkshopDirectoryName.Create(new string('x', 500), ulong.MaxValue);

        Assert.Equal(WorkshopDirectoryName.MaxTitleLength, directoryName.LastIndexOf("--", StringComparison.Ordinal));
        Assert.EndsWith($"--{ulong.MaxValue}", directoryName, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Queue_ConcurrentInitAndDuplicateEnqueueUseOneWriter()
    {
        using var temp = new TempDirectory();
        var writer = new BlockingDownloadService();
        await using var queue = new DownloadQueueService(new FakeCatalogService(), writer, Path.Combine(temp.Path, "q.json"));
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => queue.InitializeAsync()));
        queue.SetChunkConcurrency(9);
        var job = await queue.EnqueueAsync(CreateItem(), temp.Path);
        await WaitUntilAsync(() => queue.Jobs.Single().Status == DownloadJobStatus.Downloading);
        var again = await queue.EnqueueAsync(CreateItem(), temp.Path);
        Assert.Equal(job.JobId, again.JobId);
        Assert.Equal(DownloadJobStatus.Downloading, again.Status);
        Assert.Equal(9, writer.ChunkCount);
        Assert.Equal(1, writer.InvocationCount);
        Assert.Single(queue.Jobs.Single().CompletedChunkIndices);
        Assert.Empty(queue.GetJobSummaries().Single().CompletedChunkIndices);
        writer.Release.TrySetResult();
        await WaitUntilAsync(() => queue.Jobs.Single().Status == DownloadJobStatus.Completed);
    }

    [Fact]
    public async Task Queue_ResumeBeforeCancellationCompletesIsNotLost()
    {
        using var temp = new TempDirectory();
        var writer = new CancellationIgnoringDownloadService();
        await using var queue = new DownloadQueueService(new FakeCatalogService(), writer, Path.Combine(temp.Path, "q.json"));
        await queue.InitializeAsync();
        var job = await queue.EnqueueAsync(CreateItem(), temp.Path);
        await writer.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await queue.PauseAsync(job.JobId);
        await queue.ResumeAsync(job.JobId);
        writer.Release.TrySetResult();
        await WaitUntilAsync(() => writer.InvocationCount == 2);
        await WaitUntilAsync(() => queue.Jobs.Single().Status == DownloadJobStatus.Failed);
        Assert.Equal(DownloadErrorType.Network, queue.Jobs.Single().ErrorType);
    }

    [Fact]
    public async Task Queue_ShutdownLeavesActiveJobReadyForRestart()
    {
        using var temp = new TempDirectory();
        var store = Path.Combine(temp.Path, "q.json");
        var writer = new BlockingDownloadService();
        await using (var queue = new DownloadQueueService(new FakeCatalogService(), writer, store))
        {
            await queue.InitializeAsync();
            await queue.EnqueueAsync(CreateItem(), temp.Path);
            await WaitUntilAsync(() => writer.InvocationCount == 1);
        }

        var jobs = await new WallpaperDownloader.Core.Storage.AtomicJsonStore<List<DownloadJob>>(store, () => []).LoadAsync();
        Assert.Equal(DownloadJobStatus.Queued, Assert.Single(jobs).Status);
    }

    [Fact]
    public async Task Queue_UpdatesSelectedFolderAfterHistoryWasClearedAndTitleChanged()
    {
        using var temp = new TempDirectory();
        var existing = Directory.CreateDirectory(Path.Combine(temp.Path, "old title--123")).FullName;
        var project = new LocalWallpaperProject(123, existing, "old title", "scene", null, null, 13, DateTimeOffset.UtcNow);
        await using var queue = new DownloadQueueService(new FakeCatalogService(), new BlockingDownloadService(),
            Path.Combine(temp.Path, "q.json"));
        await queue.InitializeAsync();
        var job = await queue.EnqueueUpdateAsync(CreateItem(), temp.Path, project);
        Assert.Equal(existing, job.TargetDirectory);
        Assert.Equal(13UL, job.ManifestId);
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await queue.EnqueueUpdateAsync(CreateItem() with { PublishedFileId = 999 }, temp.Path, project));
    }

    private static WallpaperItem CreateItem() => new()
    {
        PublishedFileId = 123,
        HContentFile = 456,
        Title = "queue test"
    };

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var timeout = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow >= timeout)
            {
                throw new TimeoutException("等待队列状态超时。");
            }

            await Task.Delay(20);
        }
    }

    private sealed class FakeCatalogService : IWorkshopCatalogService
    {
        public Uri BuildBrowseUri(WorkshopQuery query) => new("https://example.invalid/");

        public Task<WorkshopPage> BrowseAsync(WorkshopQuery query, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<WallpaperItem>> GetDetailsAsync(
            IEnumerable<ulong> publishedFileIds,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<WallpaperItem>>([CreateItem()]);

        public bool TryParsePublishedFileId(string input, out ulong publishedFileId)
        {
            publishedFileId = 0;
            return false;
        }
    }

    private sealed class BlockingDownloadService : IWorkshopDownloadService
    {
        private int _invocationCount;
        private int _removeStagingCount;

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ChunkCount { get; private set; }
        public bool CompleteImmediately { get; init; }
        public bool FailOnce { get; init; }
        public bool FailStagingRemoval { get; init; }
        public int InvocationCount => Volatile.Read(ref _invocationCount);
        public int RemoveStagingCount => Volatile.Read(ref _removeStagingCount);

        public async Task<DownloadResult> DownloadAsync(
            DownloadJob job,
            WallpaperItem item,
            int concurrentChunks,
            IProgress<DownloadProgress>? progress = null,
            Func<DownloadJob, CancellationToken, Task>? checkpoint = null,
            CancellationToken cancellationToken = default)
        {
            var invocation = Interlocked.Increment(ref _invocationCount);
            ChunkCount = concurrentChunks;
            lock (job)
            {
                job.CompletedChunkIndices.Add(0);
                job.Status = DownloadJobStatus.Downloading;
            }
            job.TotalBytes = 4;
            if (checkpoint is not null)
            {
                await checkpoint(job, cancellationToken);
            }

            if (FailOnce && invocation == 1)
            {
                throw new DownloadException(DownloadErrorType.RateLimited, "Steam 限流");
            }

            if (!CompleteImmediately)
            {
                await Release.Task.WaitAsync(cancellationToken);
            }

            job.BytesDownloaded = 4;
            job.ManifestId = item.HContentFile;
            job.Status = DownloadJobStatus.Completed;
            if (checkpoint is not null)
            {
                await checkpoint(job, cancellationToken);
            }

            return new DownloadResult(job.TargetDirectory, job.ManifestId, 4, false);
        }

        public Task RemoveStagingAsync(DownloadJob job, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _removeStagingCount);
            if (FailStagingRemoval)
            {
                throw new IOException("暂存目录仍被占用。");
            }

            return Task.CompletedTask;
        }
    }

    private sealed class CancellationIgnoringDownloadService : IWorkshopDownloadService
    {
        private int _removeStagingCount;
        public int InvocationCount;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int RemoveStagingCount => Volatile.Read(ref _removeStagingCount);

        public async Task<DownloadResult> DownloadAsync(
            DownloadJob job,
            WallpaperItem item,
            int concurrentChunks,
            IProgress<DownloadProgress>? progress = null,
            Func<DownloadJob, CancellationToken, Task>? checkpoint = null,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref InvocationCount);
            Started.TrySetResult();
            await Release.Task;
            throw new OperationCanceledException(cancellationToken);
        }

        public Task RemoveStagingAsync(DownloadJob job, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _removeStagingCount);
            return Task.CompletedTask;
        }
    }
}
