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
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (DownloadException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new DownloadException(DownloadErrorType.Network, "无法解析 Steam 内容清单。", exception);
        }

        try
        {
            ValidateManifestPaths(manifest, job.TargetDirectory);
            ValidateLayout(manifest, item);
            var wasUpdate = job.ManifestId != 0 && job.ManifestId != manifest.ManifestId;
            var stagingRoot = GetStagingRoot(job, manifest.ManifestId);
            EnsureStagingPath(job, stagingRoot);
            EnsureNoReparsePoints(stagingRoot);
            ValidateStagedFiles(stagingRoot, manifest, cancellationToken);
            var stagingParent = Path.GetDirectoryName(stagingRoot)!;
            SetHidden(stagingParent);

            var emptyStaging = !Directory.EnumerateFileSystemEntries(stagingRoot).Any();
            lock (job)
            {
                if (job.ManifestId != manifest.ManifestId || emptyStaging)
                {
                    job.CompletedChunks.Clear();
                    job.CompletedChunkIndices.Clear();
                    job.BytesDownloaded = 0;
                }

                job.ManifestId = manifest.ManifestId;
                job.TotalBytes = manifest.TotalSize;
            }

            EnsureFreeSpace(job.TargetDirectory, job.TotalBytes - job.BytesDownloaded);
            var hashIndex = await LocalFileHashIndex.LoadAsync(
                Path.Combine(stagingParent, HashIndexFileName), cancellationToken).ConfigureAwait(false);
            if (Directory.Exists(job.TargetDirectory))
            {
                EnsureNoReparsePoints(job.TargetDirectory);
                await SeedUnchangedFilesAsync(
                    job, manifest, stagingRoot, job.TargetDirectory, hashIndex, checkpoint, cancellationToken)
                    .ConfigureAwait(false);
            }

            job.Status = DownloadJobStatus.Downloading;
            await CheckpointAsync(job, checkpoint, cancellationToken).ConfigureAwait(false);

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

            ValidateStagedFiles(stagingRoot, manifest, cancellationToken);
            var finalDirectory = job.TargetDirectory;
            Commit(stagingRoot, finalDirectory, job.PublishedFileId, hashIndex, cancellationToken);
            await TrySaveHashIndexAsync(hashIndex, manifest, finalDirectory).ConfigureAwait(false);
            job.Status = DownloadJobStatus.Completed;
            job.BytesDownloaded = job.TotalBytes;
            job.ErrorType = DownloadErrorType.None;
            job.ErrorMessage = "";
            await CheckpointAsync(job, checkpoint, CancellationToken.None).ConfigureAwait(false);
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
            // Backups may contain an unrelated pre-existing project. Only remove
            // manifest directories, never the backup or the project's hash index.
            EnsureDirectoryTree(stagingParent, Path.GetDirectoryName(job.TargetDirectory)!);
            foreach (var directory in Directory.EnumerateDirectories(stagingParent))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = Path.GetFileName(directory);
                if (ulong.TryParse(name, out var id) && id > 0 && name == id.ToString())
                {
                    EnsureNoReparsePoints(directory);
                    Directory.Delete(directory, recursive: true);
                }
            }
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

            if (File.Exists(stagedFile))
            {
                // Keep any partial data for the per-chunk verification pass.
                continue;
            }

            await using (var source = File.OpenRead(existingFile))
            await using (var target = new FileStream(stagedFile, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
            }

            lock (job)
            {
                for (var chunkIndex = 0; chunkIndex < file.Chunks.Count; chunkIndex++)
                {
                    var index = plan.FirstChunkIndex + chunkIndex;
                    if (job.CompletedChunkIndices.Add(index) &&
                        !job.CompletedChunks.Contains($"{file.Path}|{file.Chunks[chunkIndex].Id}"))
                    {
                        job.BytesDownloaded += file.Chunks[chunkIndex].UncompressedLength;
                    }
                    job.CompletedChunks.Remove($"{file.Path}|{file.Chunks[chunkIndex].Id}");
                }
            }

            await CheckpointAsync(job, checkpoint, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task TrySaveHashIndexAsync(
        LocalFileHashIndex hashIndex, ContentManifest manifest, string finalDirectory)
    {
        try
        {
            hashIndex.ReplaceWithManifest(manifest, finalDirectory);
            await hashIndex.SaveIfChangedAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // The hash index is only a performance hint; final file verification remains authoritative.
        }
    }

    private static void Commit(
        string stagingRoot,
        string finalDirectory,
        ulong publishedFileId,
        LocalFileHashIndex hashIndex,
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
            // Preserve a backup if the old project contains user files (including extracted media).
            if (existingFinalIsOwned)
            {
                foreach (var file in Directory.EnumerateFiles(finalDirectory, "*", SearchOption.AllDirectories))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!hashIndex.TryGetHash(Path.GetRelativePath(finalDirectory, file), new FileInfo(file), out _))
                    {
                        existingFinalIsOwned = false;
                        break;
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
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

    private static void ValidateLayout(ContentManifest manifest, WallpaperItem item)
    {
        if (manifest.ManifestId == 0 || manifest.HContentFile != item.HContentFile ||
            manifest.Files.Count == 0)
        {
            throw new DownloadException(DownloadErrorType.ManifestChanged, "清单为空或版本不匹配，请重新获取项目。");
        }

        long total = 0;
        long count = 0;
        foreach (var file in manifest.Files)
        {
            count += file.Chunks.Count;
            if (file.Size < 0 || file.Size > long.MaxValue - total || count > ChunkRangeCodec.MaxDecodedIndices)
            {
                throw new DownloadException(DownloadErrorType.UnsupportedContent, "清单大小或分块数超出支持范围。");
            }

            total += file.Size;
            long offset = 0;
            foreach (var chunk in file.Chunks.OrderBy(chunk => chunk.Offset))
            {
                if (chunk.Offset != offset || chunk.UncompressedLength is <= 0 or > 32 * 1024 * 1024 ||
                    chunk.CompressedLength is <= 0 or > 64 * 1024 * 1024 ||
                    chunk.UncompressedLength > file.Size - offset)
                {
                    throw new DownloadException(DownloadErrorType.UnsupportedContent, "清单包含无效或重叠的分块。");
                }

                offset += chunk.UncompressedLength;
            }

            if (offset != file.Size)
            {
                throw new DownloadException(DownloadErrorType.UnsupportedContent, "清单分块不完整。");
            }
        }
    }

    private static void ValidateStagedFiles(string root, ContentManifest manifest, CancellationToken token)
    {
        var expected = manifest.Files.Select(file => ManifestPath.ResolveUnderRoot(root, file.Path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            token.ThrowIfCancellationRequested();
            if (!expected.Contains(path))
            {
                throw new InvalidDataException("暂存目录存在清单外文件，请检查暂存目录后重试。");
            }
        }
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

            if ((File.GetAttributes(markerPath) & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }

            var marker = File.ReadAllText(markerPath).Trim();
            if (!Path.IsPathFullyQualified(marker))
            {
                return false;
            }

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
            if (File.Exists(path))
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                {
                    return;
                }

                // FileMode.Create cannot overwrite a hidden file on Windows.
                File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.Hidden);
            }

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
            foreach (var marker in Directory.EnumerateFiles(stagingParent, "cleanup-*.pending"))
            {
                var target = Path.GetFullPath(File.ReadAllText(marker).Trim());
                if (!string.Equals(Path.GetDirectoryName(target), stagingParent, StringComparison.OrdinalIgnoreCase) ||
                    !Path.GetFileName(target).StartsWith("backup-", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (Directory.Exists(target))
                {
                    EnsureNoReparsePoints(target);
                }

                if (TryDeleteDirectory(target))
                {
                    File.Delete(marker);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException)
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
        if (drive.AvailableFreeSpace - reserve < requiredBytes)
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
