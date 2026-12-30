using System.Text.Json;
using WallpaperDownloader.Core.Models;
using WallpaperDownloader.Core.Security;
using WallpaperDownloader.Core.Storage;

namespace WallpaperDownloader.Core.Services;

public sealed class LocalLibraryService
{
    private readonly SemaphoreSlim _scanGate = new(1, 1);
    private readonly AtomicJsonStore<List<LocalWallpaperProject>> _store;
    private readonly Dictionary<string, CachedProject> _parseCache = new(StringComparer.OrdinalIgnoreCase);

    public LocalLibraryService(string libraryPath)
    {
        _store = new AtomicJsonStore<List<LocalWallpaperProject>>(libraryPath, () => []);
    }

    public async Task<IReadOnlyList<LocalWallpaperProject>> ScanAsync(
        string downloadRoot,
        IEnumerable<DownloadJob> jobs,
        CancellationToken cancellationToken = default)
    {
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ScanCoreAsync(downloadRoot, jobs, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    private async Task<IReadOnlyList<LocalWallpaperProject>> ScanCoreAsync(
        string downloadRoot, IEnumerable<DownloadJob> jobs, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(downloadRoot) || !Directory.Exists(downloadRoot))
        {
            return [];
        }

        downloadRoot = Path.GetFullPath(downloadRoot);
        var jobsByPath = jobs
            .Where(job => job.Status == DownloadJobStatus.Completed)
            .GroupBy(job => job.TargetDirectory, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.MaxBy(job => job.UpdatedAt), StringComparer.OrdinalIgnoreCase);
        var previousProjects = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
        var previous = previousProjects
            .Where(project => !string.IsNullOrEmpty(project?.Directory))
            .GroupBy(project => project.Directory, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.MaxBy(project => project.DownloadedAt), StringComparer.OrdinalIgnoreCase);
        var projects = new List<LocalWallpaperProject>();
        foreach (var directory in Directory.EnumerateDirectories(downloadRoot))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!WorkshopDirectoryName.TryParsePublishedFileId(
                    Path.GetFileName(directory),
                    out var publishedFileId))
            {
                continue;
            }

            try
            {
                ProjectDirectoryGuard.ResolveDirectChild(downloadRoot, directory);
                jobsByPath.TryGetValue(directory, out var job);
                previous.TryGetValue(directory, out var oldProject);
                var manifestId = job?.ManifestId ?? oldProject?.ManifestId ?? 0;
                var downloadedAt = job?.UpdatedAt ?? oldProject?.DownloadedAt ?? Directory.GetLastWriteTimeUtc(directory);
                var directoryWriteTime = Directory.GetLastWriteTimeUtc(directory);
                var metadata = new FileInfo(Path.Combine(directory, "project.json"));
                var metadataTime = metadata.LastWriteTimeUtc;
                var metadataSize = metadata.Exists ? metadata.Length : -1;
                if (_parseCache.TryGetValue(directory, out var cached) &&
                    cached.DirectoryWriteTimeUtc == directoryWriteTime &&
                    cached.MetadataTime == metadataTime && cached.MetadataSize == metadataSize &&
                    IsAvailable(directory, cached.Project.MainFile) && IsAvailable(directory, cached.Project.PreviewFile) &&
                    cached.Project.ManifestId == manifestId &&
                    cached.Project.DownloadedAt == downloadedAt)
                {
                    projects.Add(cached.Project);
                    continue;
                }

                var parsed = await ParseProjectAsync(
                    directory,
                    publishedFileId,
                    manifestId,
                    downloadedAt,
                    cancellationToken).ConfigureAwait(false);
                _parseCache[directory] = new CachedProject(directoryWriteTime, metadataTime, metadataSize, parsed);
                projects.Add(parsed);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // A moved, unreadable or linked folder must not hide other projects.
                _parseCache.Remove(directory);
            }
        }

        projects.Sort((left, right) =>
        {
            var byDate = right.DownloadedAt.CompareTo(left.DownloadedAt);
            return byDate != 0 ? byDate : StringComparer.OrdinalIgnoreCase.Compare(left.Directory, right.Directory);
        });
        if (!projects.SequenceEqual(previousProjects))
        {
            await _store.SaveAsync(projects, cancellationToken).ConfigureAwait(false);
        }

        var activeDirectories = projects.Select(project => project.Directory).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var stale in _parseCache.Keys.Where(path => !activeDirectories.Contains(path)).ToArray())
        {
            _parseCache.Remove(stale);
        }

        return projects;
    }

    public async Task<IReadOnlySet<ulong>> FindUpdatesAsync(
        IEnumerable<LocalWallpaperProject> projects,
        IWorkshopCatalogService catalogService,
        CancellationToken cancellationToken = default)
    {
        var projectArray = projects.ToArray();
        var details = await catalogService.GetDetailsAsync(
            projectArray.Select(project => project.PublishedFileId),
            cancellationToken).ConfigureAwait(false);
        var manifests = details.ToDictionary(item => item.PublishedFileId, item => item.HContentFile);
        return projectArray
            .Where(project => manifests.TryGetValue(project.PublishedFileId, out var manifest) &&
                              manifest != 0 &&
                              manifest != project.ManifestId)
            .Select(project => project.PublishedFileId)
            .ToHashSet();
    }

    private static async Task<LocalWallpaperProject> ParseProjectAsync(
        string directory,
        ulong publishedFileId,
        ulong manifestId,
        DateTimeOffset downloadedAt,
        CancellationToken cancellationToken)
    {
        var title = publishedFileId.ToString();
        var type = "unknown";
        string? mainFile = null;
        string? previewFile = null;
        var projectJson = Path.Combine(directory, "project.json");
        if (File.Exists(projectJson))
        {
            try
            {
                await using var stream = File.OpenRead(ProjectDirectoryGuard.ResolveFileUnderProject(directory, projectJson));
                if (stream.Length > 8 * 1024 * 1024)
                {
                    throw new InvalidDataException("项目元数据过大。");
                }
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                var root = document.RootElement;
                title = ReadString(root, "title") ?? title;
                type = (ReadString(root, "type") ?? type).ToLowerInvariant();
                mainFile = ResolveOptionalFile(directory, ReadString(root, "file"));
                previewFile = ResolveOptionalFile(directory, ReadString(root, "preview"));
            }
            catch (Exception exception) when (exception is JsonException or IOException or InvalidDataException or UnauthorizedAccessException)
            {
                type = "unknown";
            }
        }

        IEnumerable<string> TopFiles() => Directory.EnumerateFiles(directory, "*", new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true
        });

        previewFile ??= TopFiles()
            .FirstOrDefault(MediaFileTypes.IsImage);
        if (mainFile is null && type == "scene")
        {
            mainFile = TopFiles()
                .FirstOrDefault(path => Path.GetExtension(path).Equals(".pkg", StringComparison.OrdinalIgnoreCase));
        }

        mainFile ??= TopFiles()
            .FirstOrDefault(path => MediaFileTypes.IsImage(path) || MediaFileTypes.IsKnownVideo(path));
        if (type == "unknown" && mainFile is not null)
        {
            type = MediaFileTypes.IsKnownVideo(mainFile) ? "video" : "image";
        }

        return new LocalWallpaperProject(
            publishedFileId,
            directory,
            title,
            type,
            mainFile,
            previewFile,
            manifestId,
            downloadedAt);
    }

    private static string? ReadString(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? ResolveOptionalFile(string root, string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return null;
        }

        var path = ManifestPath.ResolveUnderRoot(root, relativePath);
        return File.Exists(path) ? ProjectDirectoryGuard.ResolveFileUnderProject(root, path) : null;
    }

    private static bool IsAvailable(string directory, string? file) =>
        file is null || File.Exists(ProjectDirectoryGuard.ResolveFileUnderProject(directory, file));

    private sealed record CachedProject(
        DateTime DirectoryWriteTimeUtc, DateTime MetadataTime, long MetadataSize, LocalWallpaperProject Project);
}
