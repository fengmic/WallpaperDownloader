namespace WallpaperDownloader.Core.Models;

public sealed record PackageExtractionResult(
    string OutputDirectory,
    int MediaFileCount,
    long TotalBytes);
