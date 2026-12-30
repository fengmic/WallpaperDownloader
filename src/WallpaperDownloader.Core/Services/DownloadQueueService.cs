using WallpaperDownloader.Core.Models;
using WallpaperDownloader.Core.Security;
using WallpaperDownloader.Core.Storage;

namespace WallpaperDownloader.Core.Services;

public sealed class DownloadQueueService : IDownloadQueueService
{
    private readonly IWorkshopCatalogService _catalogService;
    private readonly IWorkshopDownloadService _downloadService;
    private readonly AtomicJsonStore<List<DownloadJob>> _store;
    private bool _authorized = true;
    private int _concurrentChunks;

    // A login in progress must not turn every restored job into a permanent failure.
    public void SetAuthorized(bool authorized)
    {
        lock (_sync)
        {
            _authorized = authorized;
        }

        if (authorized)
        {
            SignalWorker();
        }
    }
    private readonly HashSet<Guid> _removing = [];
    private readonly SemaphoreSlim _initializeGate = new(1, 1);
    private DownloadJobStatus? _requestedStatus;

    public void SetChunkConcurrency(int concurrency) =>
        Volatile.Write(ref _concurrentChunks, Math.Clamp(concurrency, 1, 16));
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

    public IReadOnlyList<DownloadJob> GetJobSummaries()
    {
        lock (_sync)
        {
            return _jobs.Select(job => CloneJob(job, includeChunks: false)).ToArray();
        }
    }

    public event EventHandler? JobsChanged;
    public event EventHandler<string>? PersistenceFailed;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _initializeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await InitializeCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _initializeGate.Release();
        }
    }

    private async Task InitializeCoreAsync(CancellationToken cancellationToken)
    {
        if (_initialized)
        {
            return;
        }

        var loaded = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
        lock (_sync)
        {
            _jobs = loaded.Where(job => job is not null && job.PublishedFileId != 0 &&
                    Path.IsPathFullyQualified(job.TargetDirectory ?? "") &&
                    WorkshopDirectoryName.TryParsePublishedFileId(Path.GetFileName(job.TargetDirectory), out var id) &&
                    id == job.PublishedFileId)
                .DistinctBy(job => job.JobId).ToList();
            foreach (var job in _jobs.Where(job => job.Status is
                         DownloadJobStatus.Resolving or
                         DownloadJobStatus.Downloading or
                         DownloadJobStatus.Verifying))
            {
                job.Status = DownloadJobStatus.Queued;
                job.ErrorMessage = "应用上次在下载中退出，已准备继续。";
            }
        }

        await PersistAsync(cancellationToken).ConfigureAwait(false);
        lock (_sync)
        {
            _initialized = true;
            _worker = Task.Run(() => WorkerLoopAsync(_lifetime.Token));
        }

        SignalWorker();
        RaiseJobsChanged();
    }

    public Task<DownloadJob> EnqueueAsync(
        WallpaperItem item, string downloadRoot, CancellationToken cancellationToken = default) =>
        EnqueueCoreAsync(item, downloadRoot, null, cancellationToken);

    public Task<DownloadJob> EnqueueUpdateAsync(
        WallpaperItem item, string downloadRoot, LocalWallpaperProject project,
        CancellationToken cancellationToken = default)
    {
        var directory = ProjectDirectoryGuard.ResolveDirectChild(downloadRoot, project.Directory);
        if (!WorkshopDirectoryName.TryParsePublishedFileId(Path.GetFileName(directory), out var id) ||
            id != project.PublishedFileId || id != item.PublishedFileId)
        {
            throw new InvalidDataException("本地目录与工坊项目 ID 不匹配。");
        }

        return EnqueueCoreAsync(item, downloadRoot, project with { Directory = directory }, cancellationToken);
    }

    private async Task<DownloadJob> EnqueueCoreAsync(
        WallpaperItem item,
        string downloadRoot,
        LocalWallpaperProject? project,
        CancellationToken cancellationToken)
    {
        EnsureInitialized();
        ArgumentNullException.ThrowIfNull(item);
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadRoot);
        cancellationToken.ThrowIfCancellationRequested();
        var targetDirectory = project?.Directory ?? Path.Combine(
            Path.GetFullPath(downloadRoot),
            WorkshopDirectoryName.Create(item.Title, item.PublishedFileId));
        DownloadJob job;
        lock (_sync)
        {
            var existingJob = _jobs.FirstOrDefault(existing => existing.PublishedFileId == item.PublishedFileId);
            if (existingJob is not null)
            {
                EnsureNotRemoving(existingJob.JobId);
                if (project is not null && existingJob.Status != DownloadJobStatus.Completed &&
                    !string.Equals(existingJob.TargetDirectory, targetDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("此项目在另一目录已有任务，请先处理该任务。");
                }
                if ((_activeJobId == existingJob.JobId && _activeJobCancellation is not null) ||
                    existingJob.Status is DownloadJobStatus.Queued or
                    DownloadJobStatus.Resolving or DownloadJobStatus.Downloading or DownloadJobStatus.Verifying)
                {
                    return CloneJob(existingJob);
                }
            }

            job = existingJob ?? new DownloadJob
            {
                PublishedFileId = item.PublishedFileId,
                TargetDirectory = targetDirectory
            };
            if (existingJob is null)
            {
                _jobs.Add(job);
            }
            else if (!HasExistingDownloadState(job) ||
                     (project is not null && !string.Equals(job.TargetDirectory, targetDirectory, StringComparison.OrdinalIgnoreCase)) ||
                     (job.Status == DownloadJobStatus.Completed &&
                     !string.Equals(Path.GetDirectoryName(job.TargetDirectory), Path.GetDirectoryName(targetDirectory),
                         StringComparison.OrdinalIgnoreCase)))
            {
                job.TargetDirectory = targetDirectory;
                job.ManifestId = 0;
                job.BytesDownloaded = job.TotalBytes = 0;
                job.CompletedChunkIndices.Clear();
                job.CompletedChunks.Clear();
            }

            if (project is not null && job.ManifestId == 0)
            {
                job.ManifestId = project.ManifestId;
            }

            job.Title = item.Title;
            job.HContentFile = item.HContentFile;
            job.Status = DownloadJobStatus.Queued;
            job.ErrorType = DownloadErrorType.None;
            job.ErrorMessage = "";
            job.UpdatedAt = DateTimeOffset.UtcNow;
        }

        try
        {
            await PersistAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            lock (_sync)
            {
                if (job.Status == DownloadJobStatus.Queued)
                {
                    job.Status = DownloadJobStatus.Paused;
                    job.ErrorMessage = "队列保存失败，任务已暂停。";
                }
            }

            RaiseJobsChanged();
            throw;
        }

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
            EnsureNotRemoving(jobId);
            if (job.Status is DownloadJobStatus.Completed or DownloadJobStatus.Failed)
            {
                return;
            }

            job.Status = DownloadJobStatus.Paused;
            job.UpdatedAt = DateTimeOffset.UtcNow;
            if (_activeJobId == jobId)
            {
                _requestedStatus = DownloadJobStatus.Paused;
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
            EnsureNotRemoving(jobId);
            if (job.Status != DownloadJobStatus.Paused && !(_activeJobId == jobId && _requestedStatus == DownloadJobStatus.Paused))
            {
                return;
            }

            if (_activeJobId == jobId)
            {
                _requestedStatus = DownloadJobStatus.Queued;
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
            EnsureNotRemoving(jobId);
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

    public async Task<int> RetryFailedAsync(IEnumerable<Guid> ids, CancellationToken cancellationToken = default)
    {
        EnsureInitialized();
        var selected = ids.ToHashSet();
        int count = 0;
        lock (_sync)
        {
            if (!_authorized)
            {
                throw new InvalidOperationException("请先恢复 Steam 连接并确认许可。");
            }

            foreach (var job in _jobs.Where(job => selected.Contains(job.JobId) &&
                         job.Status == DownloadJobStatus.Failed && !_removing.Contains(job.JobId)))
            {
                job.Status = DownloadJobStatus.Queued;
                job.ErrorType = DownloadErrorType.None;
                job.ErrorMessage = "";
                job.RetryCount++;
                job.UpdatedAt = DateTimeOffset.UtcNow;
                count++;
            }
        }

        if (count > 0)
        {
            try
            {
                await PersistAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                SignalWorker();
                RaiseJobsChanged();
            }
        }

        return count;
    }

    public async Task CancelAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        EnsureInitialized();
        DownloadJob job;
        Task? activeCompletion = null;
        lock (_sync)
        {
            job = FindJob(jobId);
            EnsureNotRemoving(jobId);
            cancellationToken.ThrowIfCancellationRequested();
            _removing.Add(jobId);
            if (_activeJobId == jobId)
            {
                _requestedStatus = DownloadJobStatus.Paused;
                _activeJobCancellation?.Cancel();
                activeCompletion = _activeJobCompletion?.Task;
            }
            if (job.Status == DownloadJobStatus.Queued)
            {
                job.Status = DownloadJobStatus.Paused;
            }
        }

        try
        {
            if (activeCompletion is not null)
            {
                await activeCompletion.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            await _downloadService.RemoveStagingAsync(job, cancellationToken).ConfigureAwait(false);
            lock (_sync)
            {
                _jobs.Remove(job);
            }
        }
        finally
        {
            lock (_sync)
            {
                _removing.Remove(jobId);
            }
            RaiseJobsChanged();
        }

        await PersistAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private void EnsureNotRemoving(Guid jobId)
    {
        if (_removing.Contains(jobId))
        {
            throw new InvalidOperationException("正在移除该任务，请稍后重试。");
        }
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
            using var jobCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lock (_sync)
            {
                job = !_authorized ? null : _jobs.Where(candidate => candidate.Status == DownloadJobStatus.Queued &&
                        !_removing.Contains(candidate.JobId))
                    .MinBy(candidate => candidate.CreatedAt);
                if (job is not null)
                {
                    job.Status = DownloadJobStatus.Resolving;
                    _activeJobId = job.JobId;
                    _activeJobCancellation = jobCancellation;
                    _activeJobCompletion = new TaskCompletionSource<bool>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }

            if (job is null)
            {
                await _signal.WaitAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            _checkpointPolicy.Reset();
            _lastCheckpointStatus = null;
            _lastCheckpointManifestId = 0;

            try
            {
                RaiseJobsChanged();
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
                        Volatile.Read(ref _concurrentChunks),
                        new InlineProgress<DownloadProgress>(_ => NotifyProgressChanged()),
                        CheckpointAsync,
                        jobCancellation.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (jobCancellation.IsCancellationRequested)
            {
                // The final status is chosen under the queue lock after the writer stops.
            }
            catch (OperationCanceledException)
            {
                SetFailed(job, DownloadErrorType.Network, "下载请求超时，请重试。");
            }
            catch (DownloadException exception)
            {
                lock (_sync)
                {
                    if (!_authorized && exception.ErrorType == DownloadErrorType.SessionExpired)
                    {
                        job.Status = DownloadJobStatus.Queued;
                        job.ErrorMessage = "";
                        job.ErrorType = DownloadErrorType.None;
                    }
                    else
                    {
                        SetFailed(job, exception.ErrorType, exception.Message);
                    }
                }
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
                lock (_sync)
                {
                    if (jobCancellation.IsCancellationRequested && job.Status != DownloadJobStatus.Completed)
                    {
                        job.Status = _requestedStatus ?? DownloadJobStatus.Queued;
                        job.ErrorType = DownloadErrorType.None;
                        job.ErrorMessage = "";
                    }

                    // Keep the job registered until the final disk write completes.
                    // A concurrent removal must also wait for the writer's final snapshot.
                    _activeJobCancellation = null;
                }

                try
                {
                    await PersistAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    PersistenceFailed?.Invoke(this, exception.Message);
                }
                finally
                {
                    lock (_sync)
                    {
                        _requestedStatus = null;
                        _activeJobId = null;
                        _activeJobCompletion?.TrySetResult(true);
                        _activeJobCompletion = null;
                    }

                    RaiseJobsChanged();
                }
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

        if (job.Status != DownloadJobStatus.Completed)
        {
            // Completion is saved in the worker's finally block, after the file commit.
            await PersistAsync(cancellationToken).ConfigureAwait(false);
        }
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
        lock (_sync)
        {
            if (_signal.CurrentCount == 0)
            {
                _signal.Release();
            }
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

    private static DownloadJob CloneJob(DownloadJob job) => CloneJob(job, includeChunks: true);

    private static DownloadJob CloneJob(DownloadJob job, bool includeChunks)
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
                CompletedChunks = includeChunks
                    ? new HashSet<string>(job.CompletedChunks, StringComparer.OrdinalIgnoreCase)
                    : new(StringComparer.OrdinalIgnoreCase),
                CompletedChunkIndices = includeChunks ? new HashSet<int>(job.CompletedChunkIndices) : [],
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
