using System.Buffers;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using WallpaperDownloader.Core.Models;
using WallpaperDownloader.Core.Security;

namespace WallpaperDownloader.Core.Services;

public sealed class WorkshopDownloadService(IContentClient contentClient) : IWorkshopDownloadService
{
    private const string StagingDirectoryName = ".wallpaper-downloader";
    private const string OwnershipMarkerPrefix = "ownership-";
    private const string HashIndexFileName = "file-hashes.json";
    private readonly IContentClient _contentClient = contentClient;

    public async Task<DownloadResult> DownloadAsync(
        DownloadJob job,
        WallpaperItem item,
        int concurrentChunks,
        IProgress<DownloadProgress>? progress = null,
        Func<DownloadJob, CancellationToken, Task>? checkpoint = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(item);
        if (item.HContentFile == 0)
        {
            throw new DownloadException(DownloadErrorType.NotFound, "项目没有可下载的 Steam 内容清单。");
        }

        concurrentChunks = Math.Clamp(concurrentChunks, 1, 16);
        job.Status = DownloadJobStatus.Resolving;
        job.HContentFile = item.HContentFile;
        await CheckpointAsync(job, checkpoint, cancellationToken).ConfigureAwait(false);

        ContentManifest manifest;
        try
        {
            manifest = await _contentClient.ResolveManifestAsync(item, cancellationToken).ConfigureAwait(false);
        }
        catch (DownloadException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new DownloadException(DownloadErrorType.Network, "无法解析 Steam 内容清单。", exception);
        }

        var wasUpdate = job.ManifestId != 0 && job.ManifestId != manifest.ManifestId;
        if (job.ManifestId != manifest.ManifestId)
        {
            job.CompletedChunks.Clear();
            job.CompletedChunkIndices.Clear();
            job.BytesDownloaded = 0;
        }

        job.ManifestId = manifest.ManifestId;
        job.TotalBytes = manifest.TotalSize;
        try
        {
            ValidateManifestPaths(manifest, job.TargetDirectory);
        }
        catch (InvalidDataException exception)
        {
            throw new DownloadException(DownloadErrorType.UnsafePath, exception.Message, exception);
        }

        EnsureFreeSpace(job.TargetDirectory, manifest.TotalSize - job.BytesDownloaded);

        var stagingRoot = GetStagingRoot(job, manifest.ManifestId);
        EnsureStagingPath(job, stagingRoot);
        Directory.CreateDirectory(stagingRoot);
        SetHidden(Path.GetDirectoryName(stagingRoot)!);
        var hashIndex = await LocalFileHashIndex.LoadAsync(
            Path.Combine(Path.GetDirectoryName(stagingRoot)!, HashIndexFileName),
            cancellationToken).ConfigureAwait(false);
        if (wasUpdate && Directory.Exists(job.TargetDirectory))
        {
            await SeedUnchangedFilesAsync(
                job,
                manifest,
                stagingRoot,
                job.TargetDirectory,
                hashIndex,
                checkpoint,
                cancellationToken).ConfigureAwait(false);
            await TrySaveHashIndexAsync(hashIndex, cancellationToken).ConfigureAwait(false);
        }

        job.Status = DownloadJobStatus.Downloading;
        await CheckpointAsync(job, checkpoint, cancellationToken).ConfigureAwait(false);

        try
        {
            using var chunkSlots = new SemaphoreSlim(concurrentChunks, concurrentChunks);
            var filePlans = CreateFilePlans(manifest);
            await Parallel.ForEachAsync(
                filePlans,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = concurrentChunks,
                    CancellationToken = cancellationToken
                },
                async (plan, token) =>
                {
                    var file = plan.File;
                    var stagedFile = ManifestPath.ResolveUnderRoot(stagingRoot, file.Path);
                    var directory = Path.GetDirectoryName(stagedFile);
                    if (!string.IsNullOrEmpty(directory))
                    {
                        EnsureDirectoryTree(directory, stagingRoot);
                    }

                    await DownloadFileAsync(
                        job,
                        manifest,
                        file,
                        plan.FirstChunkIndex,
                        stagedFile,
                        concurrentChunks,
                        chunkSlots,
                        progress,
                        checkpoint,
                        token).ConfigureAwait(false);
                }).ConfigureAwait(false);

            job.Status = DownloadJobStatus.Verifying;
            await CheckpointAsync(job, checkpoint, cancellationToken).ConfigureAwait(false);
            EnsureNoReparsePoints(stagingRoot);
            foreach (var file in manifest.Files)
            {
                var stagedFile = ManifestPath.ResolveUnderRoot(stagingRoot, file.Path);
                await VerifyFileAsync(stagedFile, file, cancellationToken).ConfigureAwait(false);
            }

            EnsureNoReparsePoints(stagingRoot);

            var finalDirectory = job.TargetDirectory;
            await CommitAsync(stagingRoot, finalDirectory, job.PublishedFileId, cancellationToken).ConfigureAwait(false);
            hashIndex.ReplaceWithManifest(manifest, finalDirectory);
            await TrySaveHashIndexAsync(hashIndex, CancellationToken.None).ConfigureAwait(false);
            job.Status = DownloadJobStatus.Completed;
            job.BytesDownloaded = job.TotalBytes;
            job.ErrorType = DownloadErrorType.None;
            job.ErrorMessage = "";
            await CheckpointAsync(job, checkpoint, cancellationToken).ConfigureAwait(false);
            progress?.Report(new DownloadProgress(job.JobId, job.Status, job.BytesDownloaded, job.TotalBytes, ""));
            return new DownloadResult(finalDirectory, manifest.ManifestId, job.BytesDownloaded, wasUpdate);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (DownloadException)
        {
            throw;
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new DownloadException(DownloadErrorType.AccessDenied, "下载目录不可写。", exception);
        }
        catch (IOException exception) when (IsDiskFull(exception))
        {
            throw new DownloadException(DownloadErrorType.DiskFull, "磁盘空间不足。", exception);
        }
        catch (InvalidDataException exception)
        {
            throw new DownloadException(DownloadErrorType.UnsafePath, exception.Message, exception);
        }
        finally
        {
            _contentClient.ReleaseManifest(manifest.ManifestId);
        }
    }

    public Task RemoveStagingAsync(DownloadJob job, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        cancellationToken.ThrowIfCancellationRequested();
        var stagingParent = Path.Combine(
            Path.GetDirectoryName(job.TargetDirectory) ?? job.TargetDirectory,
            StagingDirectoryName,
            job.PublishedFileId.ToString());
        if (Directory.Exists(stagingParent))
        {
            EnsureNoReparsePoints(stagingParent);
            Directory.Delete(stagingParent, recursive: true);
        }

        return Task.CompletedTask;
    }

    private async Task DownloadFileAsync(
        DownloadJob job,
        ContentManifest manifest,
        ManifestFile file,
        int firstChunkIndex,
        string stagedFile,
        int concurrentChunks,
        SemaphoreSlim chunkSlots,
        IProgress<DownloadProgress>? progress,
        Func<DownloadJob, CancellationToken, Task>? checkpoint,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            stagedFile,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.Read,
            4096,
            FileOptions.Asynchronous | FileOptions.RandomAccess);
        stream.SetLength(file.Size);
        var handle = stream.SafeFileHandle;

        await Parallel.ForEachAsync(
            file.Chunks.Select((chunk, index) => new IndexedChunk(chunk, firstChunkIndex + index)),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = concurrentChunks,
                CancellationToken = cancellationToken
            },
            async (indexedChunk, token) =>
            {
                var chunk = indexedChunk.Chunk;
                await chunkSlots.WaitAsync(token).ConfigureAwait(false);
                var rented = ArrayPool<byte>.Shared.Rent(chunk.UncompressedLength);
                try
                {
                    var checkpointKey = $"{file.Path}|{chunk.Id}";
                    bool completed;
                    lock (job)
                    {
                        completed = job.CompletedChunkIndices.Contains(indexedChunk.Index) ||
                                    job.CompletedChunks.Contains(checkpointKey);
                    }

                    if (completed)
                    {
                        var existing = rented.AsMemory(0, chunk.UncompressedLength);
                        var read = await RandomAccess.ReadAsync(handle, existing, chunk.Offset, token).ConfigureAwait(false);
                        if (read == chunk.UncompressedLength && Adler32.Compute(existing.Span) == chunk.Checksum)
                        {
                            lock (job)
                            {
                                job.CompletedChunkIndices.Add(indexedChunk.Index);
                                job.CompletedChunks.Remove(checkpointKey);
                            }

                            return;
                        }

                        lock (job)
                        {
                            var removed = job.CompletedChunks.Remove(checkpointKey);
                            removed |= job.CompletedChunkIndices.Remove(indexedChunk.Index);
                            if (removed)
                            {
                                job.BytesDownloaded = Math.Max(0, job.BytesDownloaded - chunk.UncompressedLength);
                            }
                        }
                    }

                    var written = await _contentClient.DownloadChunkAsync(
                        manifest,
                        chunk,
                        rented,
                        token).ConfigureAwait(false);
                    if (written != chunk.UncompressedLength)
                    {
                        throw new DownloadException(
                            DownloadErrorType.ChecksumMismatch,
                            $"分块长度校验失败: {file.Path}");
                    }

                    var data = rented.AsMemory(0, written);
                    if (Adler32.Compute(data.Span) != chunk.Checksum)
                    {
                        throw new DownloadException(
                            DownloadErrorType.ChecksumMismatch,
                            $"分块校验失败: {file.Path}");
                    }

                    await RandomAccess.WriteAsync(handle, data, chunk.Offset, token).ConfigureAwait(false);
                    long downloadedBytes;
                    lock (job)
                    {
                        job.CompletedChunks.Remove(checkpointKey);
                        if (job.CompletedChunkIndices.Add(indexedChunk.Index))
                        {
                            job.BytesDownloaded += written;
                            job.UpdatedAt = DateTimeOffset.UtcNow;
                        }

                        downloadedBytes = job.BytesDownloaded;
                    }

                    await CheckpointAsync(job, checkpoint, token).ConfigureAwait(false);
                    progress?.Report(new DownloadProgress(
                        job.JobId,
                        job.Status,
                        downloadedBytes,
                        job.TotalBytes,
                        file.Path));
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented, clearArray: false);
                    chunkSlots.Release();
                }
            }).ConfigureAwait(false);

        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task VerifyFileAsync(
        string path,
        ManifestFile manifestFile,
        CancellationToken cancellationToken)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length != manifestFile.Size)
        {
            throw new DownloadException(DownloadErrorType.ChecksumMismatch, $"文件长度校验失败: {manifestFile.Path}");
        }

        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA1.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        if (!Convert.ToHexString(hash).Equals(manifestFile.Sha1, StringComparison.OrdinalIgnoreCase))
        {
            throw new DownloadException(DownloadErrorType.ChecksumMismatch, $"文件哈希校验失败: {manifestFile.Path}");
        }
    }

    private static async Task SeedUnchangedFilesAsync(
        DownloadJob job,
        ContentManifest manifest,
        string stagingRoot,
        string existingRoot,
        LocalFileHashIndex hashIndex,
        Func<DownloadJob, CancellationToken, Task>? checkpoint,
        CancellationToken cancellationToken)
    {
        foreach (var plan in CreateFilePlans(manifest))
        {
            var file = plan.File;
            cancellationToken.ThrowIfCancellationRequested();
            var existingFile = ManifestPath.ResolveUnderRoot(existingRoot, file.Path);
            var existingInfo = new FileInfo(existingFile);
            if (!existingInfo.Exists || existingInfo.Length != file.Size)
            {
                continue;
            }

            string existingHash;
            if (!hashIndex.TryGetHash(file.Path, existingInfo, out existingHash))
            {
                await using var existingStream = new FileStream(
                    existingFile,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    81920,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                existingHash = Convert.ToHexString(
                    await SHA1.HashDataAsync(existingStream, cancellationToken).ConfigureAwait(false));
                existingInfo.Refresh();
                hashIndex.Set(file.Path, existingInfo, existingHash);
            }

            if (!existingHash.Equals(file.Sha1, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var stagedFile = ManifestPath.ResolveUnderRoot(stagingRoot, file.Path);
            var directory = Path.GetDirectoryName(stagedFile);
            if (!string.IsNullOrEmpty(directory))
            {
                EnsureDirectoryTree(directory, stagingRoot);
            }

            File.Copy(existingFile, stagedFile, overwrite: true);
            lock (job)
            {
                for (var chunkIndex = 0; chunkIndex < file.Chunks.Count; chunkIndex++)
                {
                    var index = plan.FirstChunkIndex + chunkIndex;
                    job.CompletedChunkIndices.Add(index);
                    job.CompletedChunks.Remove($"{file.Path}|{file.Chunks[chunkIndex].Id}");
                }

                job.BytesDownloaded += file.Size;
            }

            await CheckpointAsync(job, checkpoint, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task TrySaveHashIndexAsync(
        LocalFileHashIndex hashIndex,
        CancellationToken cancellationToken)
    {
        try
        {
            await hashIndex.SaveIfChangedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // The hash index is only a performance hint; final file verification remains authoritative.
        }
    }

    private static async Task CommitAsync(
        string stagingRoot,
        string finalDirectory,
        ulong publishedFileId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var parent = Path.GetDirectoryName(finalDirectory)
                     ?? throw new InvalidOperationException("下载目录无效。");
        EnsureDirectoryTree(parent, Path.GetDirectoryName(parent) ?? parent);
        var stagingParent = Path.GetDirectoryName(stagingRoot)
                            ?? throw new InvalidOperationException("下载暂存目录无效。");
        EnsureDirectoryTree(stagingParent, Path.GetDirectoryName(stagingParent) ?? stagingParent);
        TryRunPendingCleanups(stagingParent);
        var backupDirectory = Path.Combine(
            stagingParent,
            $"backup-{publishedFileId}-{Guid.NewGuid():N}");
        var ownershipMarker = Path.Combine(
            Path.GetDirectoryName(stagingParent) ?? stagingParent,
            $"{OwnershipMarkerPrefix}{publishedFileId}.json");
        var hadExistingFinal = Directory.Exists(finalDirectory);
        var existingFinalIsOwned = hadExistingFinal && IsOwnedProject(ownershipMarker, finalDirectory);
        if (hadExistingFinal)
        {
            EnsureNoReparsePoints(finalDirectory);
            Directory.Move(finalDirectory, backupDirectory);
        }

        try
        {
            Directory.Move(stagingRoot, finalDirectory);
            TryWriteOwnershipMarker(ownershipMarker, finalDirectory);
            if (Directory.Exists(backupDirectory) && existingFinalIsOwned)
            {
                if (!TryDeleteDirectory(backupDirectory))
                {
                    ScheduleCleanup(stagingParent, backupDirectory);
                }
            }
        }
        catch
        {
            if (!Directory.Exists(finalDirectory) && Directory.Exists(backupDirectory))
            {
                Directory.Move(backupDirectory, finalDirectory);
            }

            throw;
        }

        await Task.CompletedTask;
    }

    private static string GetStagingRoot(DownloadJob job, ulong manifestId)
    {
        var downloadRoot = Path.GetDirectoryName(job.TargetDirectory)
                           ?? throw new InvalidOperationException("下载目录无效。");
        return Path.Combine(
            downloadRoot,
            StagingDirectoryName,
            job.PublishedFileId.ToString(),
            manifestId.ToString());
    }

    private static IReadOnlyList<FilePlan> CreateFilePlans(ContentManifest manifest)
    {
        var result = new List<FilePlan>(manifest.Files.Count);
        var nextChunkIndex = 0;
        foreach (var file in manifest.Files)
        {
            result.Add(new FilePlan(file, nextChunkIndex));
            nextChunkIndex += file.Chunks.Count;
        }

        return result;
    }

    private static void ValidateManifestPaths(ContentManifest manifest, string projectRoot)
    {
        var resolved = manifest.Files
            .Select(file => ManifestPath.ResolveUnderRoot(projectRoot, file.Path))
            .ToArray();
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in resolved)
        {
            if (!files.Add(path))
            {
                throw new InvalidDataException("清单包含规范化后冲突的文件路径。");
            }
        }

        var fullRoot = Path.GetFullPath(projectRoot);
        foreach (var path in resolved)
        {
            for (var parent = Path.GetDirectoryName(path);
                 parent is not null && !parent.Equals(fullRoot, StringComparison.OrdinalIgnoreCase);
                 parent = Path.GetDirectoryName(parent))
            {
                if (files.Contains(parent))
                {
                    throw new InvalidDataException("清单中的文件路径与目录路径冲突。");
                }
            }
        }
    }

    private static void EnsureStagingPath(DownloadJob job, string stagingRoot)
    {
        var downloadRoot = Path.GetDirectoryName(job.TargetDirectory)
                           ?? throw new InvalidOperationException("下载目录无效。");
        EnsureDirectoryTree(downloadRoot, Path.GetDirectoryName(downloadRoot) ?? downloadRoot);
        var stagingDirectory = Path.Combine(downloadRoot, StagingDirectoryName);
        EnsureDirectoryTree(stagingDirectory, downloadRoot);
        EnsureDirectoryTree(Path.Combine(stagingDirectory, job.PublishedFileId.ToString()), stagingDirectory);
        EnsureDirectoryTree(stagingRoot, stagingDirectory);
    }

    private static void EnsureDirectoryTree(string directory, string allowedParent)
    {
        var fullDirectory = Path.GetFullPath(directory);
        var fullParent = Path.GetFullPath(allowedParent);
        var parentPrefix = fullParent.EndsWith(Path.DirectorySeparatorChar)
            ? fullParent
            : fullParent + Path.DirectorySeparatorChar;
        if (!fullDirectory.Equals(fullParent, StringComparison.OrdinalIgnoreCase) &&
            !fullDirectory.StartsWith(parentPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("暂存目录越过允许的项目目录。");
        }

        var missing = new Stack<string>();
        var existing = fullDirectory;
        while (!Directory.Exists(existing))
        {
            if (File.Exists(existing))
            {
                throw new IOException("下载暂存目录被同名文件占用。");
            }

            missing.Push(existing);
            existing = Path.GetDirectoryName(existing)
                       ?? throw new InvalidDataException("暂存目录无效。");
        }

        var allowedBoundary = Path.GetFullPath(fullParent);
        for (var current = existing; current is not null; current = Path.GetDirectoryName(current))
        {
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidDataException("拒绝使用符号链接或目录联接作为下载暂存目录。");
            }

            if (current.Equals(allowedBoundary, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
        }

        while (missing.TryPop(out var pathToCreate))
        {
            Directory.CreateDirectory(pathToCreate);
            if ((File.GetAttributes(pathToCreate) & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidDataException("下载暂存目录不能是符号链接或目录联接。");
            }
        }
    }

    private static void EnsureNoReparsePoints(string root)
    {
        if (!Directory.Exists(root) || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException("项目目录不能是符号链接或目录联接。");
        }

        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            foreach (var child in Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.TopDirectoryOnly))
            {
                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new InvalidDataException("项目目录中包含符号链接或目录联接，拒绝替换。");
                }

                if (Directory.Exists(child))
                {
                    pending.Push(child);
                }
            }
        }
    }

    private static bool IsOwnedProject(string markerPath, string finalDirectory)
    {
        try
        {
            if (!File.Exists(markerPath))
            {
                return false;
            }

            var marker = File.ReadAllText(markerPath).Trim();
            return Path.GetFullPath(marker).Equals(
                Path.GetFullPath(finalDirectory),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void TryWriteOwnershipMarker(string path, string finalDirectory)
    {
        try
        {
            File.WriteAllText(path, Path.GetFullPath(finalDirectory));
            if (OperatingSystem.IsWindows())
            {
                File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Ownership bookkeeping must never make an already committed download fail.
        }
    }

    private static bool TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }

            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The new project is valid even when old-version cleanup is deferred.
            return false;
        }
    }

    private static void ScheduleCleanup(string stagingParent, string backupDirectory)
    {
        try
        {
            File.WriteAllText(
                Path.Combine(stagingParent, $"cleanup-{Guid.NewGuid():N}.pending"),
                Path.GetFullPath(backupDirectory));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryRunPendingCleanups(string stagingParent)
    {
        try
        {
            var prefix = Path.GetFullPath(stagingParent) + Path.DirectorySeparatorChar;
            foreach (var marker in Directory.EnumerateFiles(stagingParent, "cleanup-*.pending"))
            {
                var target = File.ReadAllText(marker).Trim();
                if (!Path.GetFullPath(target).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                    !Path.GetFileName(target).StartsWith("backup-", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (TryDeleteDirectory(target))
                {
                    File.Delete(marker);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
        }
    }

    private static void EnsureFreeSpace(string targetDirectory, long requiredBytes)
    {
        if (requiredBytes <= 0)
        {
            return;
        }

        var fullPath = Path.GetFullPath(targetDirectory);
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root))
        {
            return;
        }

        var drive = new DriveInfo(root);
        var reserve = Math.Max(64L * 1024 * 1024, requiredBytes / 20);
        if (drive.AvailableFreeSpace < requiredBytes + reserve)
        {
            throw new DownloadException(DownloadErrorType.DiskFull, "磁盘可用空间不足，无法开始下载。");
        }
    }

    private static async Task CheckpointAsync(
        DownloadJob job,
        Func<DownloadJob, CancellationToken, Task>? checkpoint,
        CancellationToken cancellationToken)
    {
        lock (job)
        {
            job.UpdatedAt = DateTimeOffset.UtcNow;
        }

        if (checkpoint is not null)
        {
            await checkpoint(job, cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool IsDiskFull(IOException exception) =>
        (exception.HResult & 0xFFFF) is 0x27 or 0x70;

    private static void SetHidden(string path)
    {
        if (!OperatingSystem.IsWindows() || !Directory.Exists(path))
        {
            return;
        }

        var attributes = File.GetAttributes(path);
        File.SetAttributes(path, attributes | FileAttributes.Hidden);
    }

    private sealed record FilePlan(ManifestFile File, int FirstChunkIndex);
    private sealed record IndexedChunk(ManifestChunk Chunk, int Index);
}

public sealed class DownloadException(
    DownloadErrorType errorType,
    string message,
    Exception? innerException = null) : Exception(message, innerException)
{
    public DownloadErrorType ErrorType { get; } = errorType;
}
