namespace WallpaperDownloader.Core.Models;

public enum AppThemeMode
{
    System,
    Light,
    Dark
}

public sealed record AppSettings
{
    public string DownloadRoot { get; init; } = "";
    public AppThemeMode Theme { get; init; } = AppThemeMode.System;
    public AgeRating AgeRating { get; init; } = AgeRating.Everyone;
    public bool ExactSearch { get; init; }
    public WorkshopSort BrowseSort { get; init; } = WorkshopSort.Popular;
    public WorkshopTimeRange BrowseTimeRange { get; init; } = WorkshopTimeRange.Week;
    public WallpaperType[] BrowseTypes { get; init; } = [];
    public string[] BrowseResolutions { get; init; } = [];
    public string[] BrowseGenres { get; init; } = [];
    public AgeRating[]? BrowseAgeRatings { get; init; }
    public int LibraryPageSize { get; init; } = 10;
    public long ThumbnailCacheLimitBytes { get; init; } = WallpaperConstants.DefaultThumbnailCacheBytes;
    public int ConcurrentChunks { get; init; } = WallpaperConstants.DefaultChunkConcurrency;
}

public sealed record StoredSteamCredential(string AccountName, string RefreshToken);

public sealed record LocalWallpaperProject(
    ulong PublishedFileId,
    string Directory,
    string Title,
    string Type,
    string? MainFile,
    string? PreviewFile,
    ulong ManifestId,
    DateTimeOffset DownloadedAt);
