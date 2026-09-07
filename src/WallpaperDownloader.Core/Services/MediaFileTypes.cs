namespace WallpaperDownloader.Core.Services;

public static class MediaFileTypes
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp"
    };

    private static readonly HashSet<string> NativeVideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".wmv"
    };

    private static readonly HashSet<string> KnownVideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".webm", ".m4v", ".mov", ".avi", ".wmv", ".mkv"
    };

    public static bool IsImage(string? path) =>
        !string.IsNullOrWhiteSpace(path) && ImageExtensions.Contains(Path.GetExtension(path));

    public static bool IsGif(string? path) =>
        !string.IsNullOrWhiteSpace(path) &&
        Path.GetExtension(path).Equals(".gif", StringComparison.OrdinalIgnoreCase);

    public static bool IsNativeVideo(string? path) =>
        !string.IsNullOrWhiteSpace(path) && NativeVideoExtensions.Contains(Path.GetExtension(path));

    public static bool IsKnownVideo(string? path) =>
        !string.IsNullOrWhiteSpace(path) && KnownVideoExtensions.Contains(Path.GetExtension(path));

    public static bool IsExtractableMedia(string? path) => IsImage(path) || IsKnownVideo(path);
}
