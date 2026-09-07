namespace WallpaperDownloader.Core.Models;

public enum AppThemeMode
{
    System,
    Light,
    Dark
}

public sealed class AppSettings
{
    public string DownloadRoot { get; set; } = "";
    public AppThemeMode Theme { get; set; } = AppThemeMode.System;
    public AgeRating AgeRating { get; set; } = AgeRating.Everyone;
    public bool ExactSearch { get; set; }
    public WorkshopSort BrowseSort { get; set; } = WorkshopSort.Popular;
    public WorkshopTimeRange BrowseTimeRange { get; set; } = WorkshopTimeRange.Week;
    public WallpaperType[] BrowseTypes { get; set; } = [];
    public string[] BrowseResolutions { get; set; } = [];
    public string[] BrowseGenres { get; set; } = [];
    public AgeRating[]? BrowseAgeRatings { get; set; }
    public int LibraryPageSize { get; set; } = 10;
    public long ThumbnailCacheLimitBytes { get; set; } = WallpaperConstants.DefaultThumbnailCacheBytes;
    public int ConcurrentChunks { get; set; } = WallpaperConstants.DefaultChunkConcurrency;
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
