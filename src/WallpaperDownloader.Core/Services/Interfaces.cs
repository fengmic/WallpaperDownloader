using WallpaperDownloader.Core.Models;

namespace WallpaperDownloader.Core.Services;

public interface ISteamSessionService : IAsyncDisposable
{
    SteamSessionSnapshot Snapshot { get; }
    event EventHandler<SteamSessionSnapshot>? SessionChanged;
    event EventHandler<QrLoginChallenge>? QrChallengeChanged;

    Task<bool> TryRestoreSessionAsync(CancellationToken cancellationToken = default);
    Task SignInWithQrAsync(CancellationToken cancellationToken = default);
    Task SignOutAsync(CancellationToken cancellationToken = default);
}

public interface IWorkshopCatalogService
{
    Uri BuildBrowseUri(WorkshopQuery query);
    Task<WorkshopPage> BrowseAsync(WorkshopQuery query, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<WallpaperItem>> GetDetailsAsync(
        IEnumerable<ulong> publishedFileIds,
        CancellationToken cancellationToken = default);
    bool TryParsePublishedFileId(string input, out ulong publishedFileId);
}

public interface IWorkshopProtocolCatalogClient
{
    Task<WorkshopPage?> TryBrowseAsync(
        WorkshopQuery query,
        CancellationToken cancellationToken = default);
}

public interface IContentClient
{
    Task<ContentManifest> ResolveManifestAsync(
        WallpaperItem item,
        CancellationToken cancellationToken = default);

    Task<int> DownloadChunkAsync(
        ContentManifest manifest,
        ManifestChunk chunk,
        byte[] destination,
        CancellationToken cancellationToken = default);

    void ReleaseManifest(ulong manifestId) { }
}

public interface IWorkshopDownloadService
{
    Task<DownloadResult> DownloadAsync(
        DownloadJob job,
        WallpaperItem item,
        int concurrentChunks,
        IProgress<DownloadProgress>? progress = null,
        Func<DownloadJob, CancellationToken, Task>? checkpoint = null,
        CancellationToken cancellationToken = default);

    Task RemoveStagingAsync(DownloadJob job, CancellationToken cancellationToken = default);
}

public interface IDownloadQueueService : IAsyncDisposable
{
    IReadOnlyList<DownloadJob> Jobs { get; }
    event EventHandler? JobsChanged;

    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<DownloadJob> EnqueueAsync(WallpaperItem item, string downloadRoot, CancellationToken cancellationToken = default);
    Task PauseAsync(Guid jobId, CancellationToken cancellationToken = default);
    Task ResumeAsync(Guid jobId, CancellationToken cancellationToken = default);
    Task RetryAsync(Guid jobId, CancellationToken cancellationToken = default);
    Task CancelAsync(Guid jobId, CancellationToken cancellationToken = default);
    Task ClearCompletedAsync(CancellationToken cancellationToken = default);
}

public interface IPackageExtractionService
{
    Task<PackageExtractionResult> ExtractMediaAsync(
        LocalWallpaperProject project,
        string downloadRoot,
        CancellationToken cancellationToken = default);
}

public interface ITokenStore
{
    Task<StoredSteamCredential?> LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(StoredSteamCredential credential, CancellationToken cancellationToken = default);
    Task DeleteAsync(CancellationToken cancellationToken = default);
}
