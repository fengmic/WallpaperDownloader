namespace WallpaperDownloader.Core.Storage;

public sealed class AppDataPaths
{
    public AppDataPaths(string? root = null)
    {
        Root = root ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WallpaperDownloader");
    }

    public string Root { get; }
    public string SettingsFile => Path.Combine(Root, "settings.json");
    public string QueueFile => Path.Combine(Root, "download-queue.json");
    public string LibraryFile => Path.Combine(Root, "library.json");
    public string CredentialFile => Path.Combine(Root, "steam-credential.json");
    public string ThumbnailCache => Path.Combine(Root, "thumbnails");
}
