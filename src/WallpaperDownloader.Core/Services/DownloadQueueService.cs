using WallpaperDownloader.Core.Models;
using WallpaperDownloader.Core.Storage;

namespace WallpaperDownloader.Core.Services;

public sealed class DownloadQueueService : IDownloadQueueService
{
    private readonly IWorkshopCatalogService _catalogService;
    private readonly IWorkshopDownloadService _downloadService;
    private readonly AtomicJsonStore<List<DownloadJob>> _store;
    private readonly int _concurrentChunks;
    private readonly IQueueCheckpointPolicy _checkpointPolicy = new QueueCheckpointPolicy();
    private readonly object _sync = new();
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly SemaphoreSlim _persistGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private List<DownloadJob> _jobs = [];
    private CancellationTokenSource? _activeJobCancellation;
    private Guid? _activeJobId;
    private TaskCompletionSource<bool>? _activeJobCompletion;
    private Task? _worker;
    private bool _initialized;
    private DownloadJobStatus? _lastCheckpointStatus;
    private ulong _lastCheckpointManifestId;

    public bool IsShutdownComplete { get; private set; }

    public DownloadQueueService(
        IWorkshopCatalogService catalogService,
        IWorkshopDownloadService downloadService,
        string queuePath,
        int concurrentChunks = WallpaperConstants.DefaultChunkConcurrency)
    {
        _catalogService = catalogService;
        _downloadService = downloadService;
        _store = new AtomicJsonStore<List<DownloadJob>>(queuePath, () => []);
        _concurrentChunks = Math.Clamp(concurrentChunks, 1, 16);
    }

    public IReadOnlyList<DownloadJob> Jobs
    {
        get
        {
            lock (_sync)
            {
                return _jobs.Select(CloneJob).ToArray();
            }
        }
    }

    public event EventHandler? JobsChanged;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized)
        {
            return;
        }

        var loaded = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
        lock (_sync)
        {
            _jobs = loaded;
            foreach (var job in _jobs.Where(job => job.Status is
                         DownloadJobStatus.Resolving or
                         DownloadJobStatus.Downloading or
                         DownloadJobStatus.Verifying))
            {
                job.Status = DownloadJobStatus.Queued;
                job.ErrorMessage = "应用上次在下载中退出，已准备继续。";
            }

            _initialized = true;
            _worker = Task.Run(() => WorkerLoopAsync(_lifetime.Token));
        }

        await PersistAsync(cancellationToken).ConfigureAwait(false);
        SignalWorker();
        RaiseJobsChanged();
    }

    public async Task<DownloadJob> EnqueueAsync(
        WallpaperItem item,
        string downloadRoot,
        CancellationToken cancellationToken = default)
    {
        EnsureInitialized();
        ArgumentNullException.ThrowIfNull(item);
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadRoot);
        var targetDirectory = Path.Combine(
            downloadRoot,
            WorkshopDirectoryName.Create(item.Title, item.PublishedFileId));
        DownloadJob job;
        lock (_sync)
        {
            var existingJob = _jobs.FirstOrDefault(existing => existing.PublishedFileId == item.PublishedFileId);
            job = existingJob ?? new DownloadJob
            {
                PublishedFileId = item.PublishedFileId,
                TargetDirectory = targetDirectory
            };
            if (existingJob is null)
            {
                _jobs.Add(job);
            }
            else if (!HasExistingDownloadState(job))
            {
                job.TargetDirectory = targetDirectory;
            }

            job.Title = item.Title;
            job.HContentFile = item.HContentFile;
            job.Status = DownloadJobStatus.Queued;
            job.ErrorType = DownloadErrorType.None;
            job.ErrorMessage = "";
            job.UpdatedAt = DateTimeOffset.UtcNow;
        }

        await PersistAsync(cancellationToken).ConfigureAwait(false);
        SignalWorker();
        RaiseJobsChanged();
        return CloneJob(job);
    }

    public async Task PauseAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        EnsureInitialized();
        lock (_sync)
        {
            var job = FindJob(jobId);
            if (job.Status is DownloadJobStatus.Completed or DownloadJobStatus.Failed)
            {
                return;
            }

            job.Status = DownloadJobStatus.Paused;
            job.UpdatedAt = DateTimeOffset.UtcNow;
            if (_activeJobId == jobId)
            {
                _activeJobCancellation?.Cancel();
            }
        }

        await PersistAsync(cancellationToken).ConfigureAwait(false);
        RaiseJobsChanged();
    }

    public async Task ResumeAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        EnsureInitialized();
        lock (_sync)
        {
            var job = FindJob(jobId);
            if (job.Status != DownloadJobStatus.Paused)
            {
                return;
            }

            job.Status = DownloadJobStatus.Queued;
            job.ErrorMessage = "";
            job.UpdatedAt = DateTimeOffset.UtcNow;
        }

        await PersistAsync(cancellationToken).ConfigureAwait(false);
        SignalWorker();
        RaiseJobsChanged();
    }

    public async Task RetryAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        EnsureInitialized();
        lock (_sync)
        {
            var job = FindJob(jobId);
            if (job.Status != DownloadJobStatus.Failed)
            {
                return;
            }

            job.Status = DownloadJobStatus.Queued;
            job.ErrorType = DownloadErrorType.None;
            job.ErrorMessage = "";
            job.RetryCount++;
            job.UpdatedAt = DateTimeOffset.UtcNow;
        }

        await PersistAsync(cancellationToken).ConfigureAwait(false);
        SignalWorker();
        RaiseJobsChanged();
    }

    public async Task CancelAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        EnsureInitialized();
        DownloadJob job;
        Task? activeCompletion = null;
        lock (_sync)
        {
            job = FindJob(jobId);
            if (_activeJobId == jobId)
            {
                _activeJobCancellation?.Cancel();
                activeCompletion = _activeJobCompletion?.Task;
            }
        }

        if (activeCompletion is not null)
        {
            await activeCompletion.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        await _downloadService.RemoveStagingAsync(job, cancellationToken).ConfigureAwait(false);
        lock (_sync)
        {
            _jobs.Remove(job);
        }

        await PersistAsync(cancellationToken).ConfigureAwait(false);
        RaiseJobsChanged();
    }

    public async Task ClearCompletedAsync(CancellationToken cancellationToken = default)
    {
        EnsureInitialized();
        lock (_sync)
        {
            _jobs.RemoveAll(job => job.Status == DownloadJobStatus.Completed);
        }

        await PersistAsync(cancellationToken).ConfigureAwait(false);
        RaiseJobsChanged();
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        _activeJobCancellation?.Cancel();
        SignalWorker();
        var workerStopped = true;
        if (_worker is not null)
        {
            try
            {
                await _worker.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (TimeoutException)
            {
                workerStopped = false;
            }
        }

        Task? activeCompletion;
        lock (_sync)
        {
            activeCompletion = _activeJobCompletion?.Task;
        }

        if (activeCompletion is not null)
        {
            try
            {
                await activeCompletion.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // The worker has already been asked to stop. Keep the process alive
                // until its own cancellation path completes instead of deleting staging.
            }
        }

        if (workerStopped)
        {
            _activeJobCancellation?.Dispose();
            _lifetime.Dispose();
            _signal.Dispose();
            _persistGate.Dispose();
            IsShutdownComplete = true;
        }
    }

    private async Task WorkerLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            DownloadJob? job;
            lock (_sync)
            {
                job = _jobs
                    .Where(candidate => candidate.Status == DownloadJobStatus.Queued)
                    .OrderBy(candidate => candidate.CreatedAt)
                    .FirstOrDefault();
            }

            if (job is null)
            {
                await _signal.WaitAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            using var jobCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lock (_sync)
            {
                _activeJobId = job.JobId;
                _activeJobCancellation = jobCancellation;
                _activeJobCompletion = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            }

            _checkpointPolicy.Reset();
            _lastCheckpointStatus = null;
            _lastCheckpointManifestId = 0;

            try
            {
                var details = await _catalogService.GetDetailsAsync([job.PublishedFileId], jobCancellation.Token)
                    .ConfigureAwait(false);
                var item = details.SingleOrDefault()
                           ?? throw new DownloadException(DownloadErrorType.NotFound, "项目可能已删除、设为私有或无权访问。");
                if (item.HContentFile == 0)
                {
                    throw new DownloadException(DownloadErrorType.NotFound, "项目没有可下载内容。");
                }

                await _downloadService.DownloadAsync(
                        job,
                        item,
                        _concurrentChunks,
                        new InlineProgress<DownloadProgress>(_ => NotifyProgressChanged()),
                        CheckpointAsync,
                        jobCancellation.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                lock (_sync)
                {
                    if (_jobs.Contains(job) && job.Status != DownloadJobStatus.Paused)
                    {
                        job.Status = DownloadJobStatus.Paused;
                    }
                }
            }
            catch (DownloadException exception)
            {
                SetFailed(job, exception.ErrorType, exception.Message);
            }
            catch (WorkshopCatalogException exception)
            {
                SetFailed(job, DownloadErrorType.Network, exception.Message);
            }
            catch (Exception exception)
            {
                SetFailed(job, DownloadErrorType.Unknown, exception.Message);
            }
            finally
            {
                TaskCompletionSource<bool>? completion;
                lock (_sync)
                {
                    _activeJobId = null;
                    _activeJobCancellation = null;
                    completion = _activeJobCompletion;
                    _activeJobCompletion = null;
                }

                await PersistAsync(CancellationToken.None).ConfigureAwait(false);
                completion?.TrySetResult(true);
                RaiseJobsChanged();
            }
        }
    }

    private async Task CheckpointAsync(DownloadJob job, CancellationToken cancellationToken)
    {
        NotifyProgressChanged();
        var criticalStateChanged = false;
        lock (_sync)
        {
            if (_lastCheckpointStatus != job.Status || _lastCheckpointManifestId != job.ManifestId)
            {
                _lastCheckpointStatus = job.Status;
                _lastCheckpointManifestId = job.ManifestId;
                criticalStateChanged = true;
            }
        }

        var progressCheckpointDue = _checkpointPolicy.ShouldPersistProgress();
        if (!criticalStateChanged && !progressCheckpointDue)
        {
            return;
        }

        await PersistAsync(cancellationToken).ConfigureAwait(false);
    }

    private void NotifyProgressChanged()
    {
        if (_checkpointPolicy.ShouldNotifyProgress())
        {
            RaiseJobsChanged();
        }
    }

    private async Task PersistAsync(CancellationToken cancellationToken)
    {
        await _persistGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            List<DownloadJob> snapshot;
            lock (_sync)
            {
                snapshot = _jobs.Select(CloneJob).ToList();
            }

            await _store.SaveAsync(snapshot, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _persistGate.Release();
        }
    }

    private void SetFailed(DownloadJob job, DownloadErrorType errorType, string message)
    {
        lock (_sync)
        {
            if (!_jobs.Contains(job))
            {
                return;
            }

            job.Status = DownloadJobStatus.Failed;
            job.ErrorType = errorType;
            job.ErrorMessage = message;
            job.UpdatedAt = DateTimeOffset.UtcNow;
        }
    }

    private DownloadJob FindJob(Guid jobId) =>
        _jobs.FirstOrDefault(job => job.JobId == jobId)
        ?? throw new KeyNotFoundException("下载任务不存在。");

    private void SignalWorker()
    {
        if (_signal.CurrentCount == 0)
        {
            _signal.Release();
        }
    }

    private void RaiseJobsChanged() => JobsChanged?.Invoke(this, EventArgs.Empty);

    private void EnsureInitialized()
    {
        if (!_initialized)
        {
            throw new InvalidOperationException("下载队列尚未初始化。");
        }
    }

    private static bool HasExistingDownloadState(DownloadJob job)
    {
        if (string.IsNullOrWhiteSpace(job.TargetDirectory))
        {
            return false;
        }

        if (job.Status is DownloadJobStatus.Queued or
            DownloadJobStatus.Resolving or
            DownloadJobStatus.Downloading or
            DownloadJobStatus.Paused or
            DownloadJobStatus.Verifying)
        {
            return true;
        }

        if (Directory.Exists(job.TargetDirectory))
        {
            return true;
        }

        var downloadRoot = Path.GetDirectoryName(job.TargetDirectory);
        return !string.IsNullOrEmpty(downloadRoot) && Directory.Exists(Path.Combine(
            downloadRoot,
            ".wallpaper-downloader",
            job.PublishedFileId.ToString()));
    }

    private static DownloadJob CloneJob(DownloadJob job)
    {
        lock (job)
        {
            return new DownloadJob
            {
                JobId = job.JobId,
                PublishedFileId = job.PublishedFileId,
                Title = job.Title,
                TargetDirectory = job.TargetDirectory,
                HContentFile = job.HContentFile,
                ManifestId = job.ManifestId,
                Status = job.Status,
                CompletedChunks = new HashSet<string>(job.CompletedChunks, StringComparer.OrdinalIgnoreCase),
                CompletedChunkIndices = new HashSet<int>(job.CompletedChunkIndices),
                BytesDownloaded = job.BytesDownloaded,
                TotalBytes = job.TotalBytes,
                ErrorType = job.ErrorType,
                ErrorMessage = job.ErrorMessage,
                RetryCount = job.RetryCount,
                CreatedAt = job.CreatedAt,
                UpdatedAt = job.UpdatedAt
            };
        }
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
