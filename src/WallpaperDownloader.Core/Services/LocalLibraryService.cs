using System.Text.Json;
using WallpaperDownloader.Core.Models;
using WallpaperDownloader.Core.Security;
using WallpaperDownloader.Core.Storage;

namespace WallpaperDownloader.Core.Services;

public sealed class LocalLibraryService
{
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
        if (string.IsNullOrWhiteSpace(downloadRoot) || !Directory.Exists(downloadRoot))
        {
            return await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
        }

        var jobsById = jobs
            .Where(job => job.Status == DownloadJobStatus.Completed)
            .GroupBy(job => job.PublishedFileId)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(job => job.UpdatedAt).First());
        var previousProjects = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
        var previous = previousProjects
            .GroupBy(project => project.PublishedFileId)
            .ToDictionary(
                group => group.Key,
                group => group.OrderByDescending(project => project.DownloadedAt).First());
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

            jobsById.TryGetValue(publishedFileId, out var job);
            previous.TryGetValue(publishedFileId, out var oldProject);
            var manifestId = job?.ManifestId ?? oldProject?.ManifestId ?? 0;
            var downloadedAt = job?.UpdatedAt ?? oldProject?.DownloadedAt ?? Directory.GetLastWriteTimeUtc(directory);
            var directoryWriteTime = Directory.GetLastWriteTimeUtc(directory);
            if (_parseCache.TryGetValue(directory, out var cached) &&
                cached.DirectoryWriteTimeUtc == directoryWriteTime &&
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
            _parseCache[directory] = new CachedProject(directoryWriteTime, parsed);
            projects.Add(parsed);
        }

        projects.Sort((left, right) => right.DownloadedAt.CompareTo(left.DownloadedAt));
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
                await using var stream = File.OpenRead(projectJson);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                var root = document.RootElement;
                title = ReadString(root, "title") ?? title;
                type = (ReadString(root, "type") ?? type).ToLowerInvariant();
                mainFile = ResolveOptionalFile(directory, ReadString(root, "file"));
                previewFile = ResolveOptionalFile(directory, ReadString(root, "preview"));
            }
            catch (Exception exception) when (exception is JsonException or IOException or InvalidDataException)
            {
                type = "unknown";
            }
        }

        previewFile ??= Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly)
            .FirstOrDefault(MediaFileTypes.IsImage);
        if (mainFile is null && type == "scene")
        {
            mainFile = Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly)
                .FirstOrDefault(path => Path.GetExtension(path).Equals(".pkg", StringComparison.OrdinalIgnoreCase));
        }

        mainFile ??= Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly)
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
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? ResolveOptionalFile(string root, string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return null;
        }

        var path = ManifestPath.ResolveUnderRoot(root, relativePath);
        return File.Exists(path) ? path : null;
    }

    private sealed record CachedProject(DateTime DirectoryWriteTimeUtc, LocalWallpaperProject Project);
}
