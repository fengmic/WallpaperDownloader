using System.Net;
using System.Net.Http;
using WallpaperDownloader.Core.Models;
using WallpaperDownloader.Core.Services;
using WallpaperDownloader.Core.Storage;

namespace WallpaperDownloader.App;

public sealed class AppServices : IAsyncDisposable
{
    private readonly HttpClient _httpClient;
    private readonly SteamKitContentClient _contentClient;

    public AppServices(
        AppDataPaths paths,
        AtomicJsonStore<AppSettings> settingsStore,
        AppSettings settings)
    {
        Paths = paths;
        SettingsStore = settingsStore;
        Settings = settings;
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            EnableMultipleHttp2Connections = true,
            MaxConnectionsPerServer = 12,
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            UseCookies = true
        };
        _httpClient = new HttpClient(handler)
        {
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            Timeout = TimeSpan.FromSeconds(30)
        };
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) WallpaperDownloader/1.0");
        _httpClient.DefaultRequestHeaders.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9,en;q=0.8");

        SessionService = new SteamSessionService(new DpapiTokenStore(paths.CredentialFile));
        CatalogService = new WorkshopCatalogService(
            _httpClient,
            new SteamWorkshopCatalogClient(SessionService));
        _contentClient = new SteamKitContentClient(SessionService);
        DownloadService = new WorkshopDownloadService(_contentClient);
        QueueService = new DownloadQueueService(
            CatalogService,
            DownloadService,
            paths.QueueFile,
            settings.ConcurrentChunks);
        LibraryService = new LocalLibraryService(paths.LibraryFile);
        PackageExtractionService = new ScenePackageExtractionService(
            System.IO.Path.Combine(AppContext.BaseDirectory, "tools", "RePKG.exe"));
        RecycleBinService = new WindowsRecycleBinService();
        ThumbnailCache = new ThumbnailCacheService(
            _httpClient,
            paths.ThumbnailCache,
            settings.ThumbnailCacheLimitBytes);
    }

    public AppDataPaths Paths { get; }
    public AtomicJsonStore<AppSettings> SettingsStore { get; }
    public AppSettings Settings { get; }
    public IWorkshopCatalogService CatalogService { get; }
    public SteamSessionService SessionService { get; }
    public IWorkshopDownloadService DownloadService { get; }
    public DownloadQueueService QueueService { get; }
    public LocalLibraryService LibraryService { get; }
    public IPackageExtractionService PackageExtractionService { get; }
    public WindowsRecycleBinService RecycleBinService { get; }
    public ThumbnailCacheService ThumbnailCache { get; }

    public async ValueTask DisposeAsync()
    {
        await QueueService.DisposeAsync().ConfigureAwait(false);
        if (!QueueService.IsShutdownComplete)
        {
            return;
        }

        await _contentClient.DisposeAsync().ConfigureAwait(false);
        if (!_contentClient.IsShutdownComplete)
        {
            return;
        }

        await SessionService.DisposeAsync().ConfigureAwait(false);
        _httpClient.Dispose();
    }
}
