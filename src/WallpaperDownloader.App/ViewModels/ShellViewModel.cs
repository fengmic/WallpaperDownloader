using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using WallpaperDownloader.Core.Models;
using WallpaperDownloader.Core.Services;

namespace WallpaperDownloader.App.ViewModels;

public partial class ShellViewModel : ObservableObject, IDisposable
{
    private bool _disposed;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly AppServices _services;
    private readonly SemaphoreSlim _previewDecodeSlots = new(2, 2);
    private readonly DownloadQueueSummaryCalculator _queueSummaryCalculator = new();
    private readonly ISearchRequestCoordinator _searchCoordinator = new SearchRequestCoordinator();
    private CancellationTokenSource? _previewCancellation;
    private int _currentPage = 1;
    private int? _totalPages;
    private int _libraryPageNumber = 1;
    private int _libraryPageSize;
    private IReadOnlyList<LocalProjectViewModel> _allLibraryProjects = [];
    private IReadOnlySet<ulong> _updates = new HashSet<ulong>();
    private FilterOption<WorkshopSort> _appliedSort = null!;
    private FilterOption<WorkshopTimeRange> _appliedTime = null!;
    private bool _appliedExactSearch;
    private WallpaperType[] _appliedTypes = [];
    private string[] _appliedResolutions = [];
    private string[] _appliedGenres = [];
    private AgeRating[] _appliedAgeRatings = [];

    public ShellViewModel(AppServices services)
    {
        _services = services;
        DownloadRoot = services.Settings.DownloadRoot ?? "";
        SelectedChunkCount = Math.Clamp(services.Settings.ConcurrentChunks, 1, 16);
        SelectedCacheSize = (int)Math.Clamp(services.Settings.ThumbnailCacheLimitBytes / (1024 * 1024), 16, 4096);
        IsExactSearch = services.Settings.ExactSearch;
        SelectedTheme = ThemeOptions.FirstOrDefault(option => option.Value == services.Settings.Theme) ?? ThemeOptions[0];
        SelectedAgeRating = AgeOptions.FirstOrDefault(option => option.Value == services.Settings.AgeRating) ?? AgeOptions[0];
        SelectedLibraryPageSize = LibraryPageSizeOptions.FirstOrDefault(
            option => option.Value == services.Settings.LibraryPageSize) ?? LibraryPageSizeOptions[1];
        _libraryPageSize = SelectedLibraryPageSize.Value;
        SelectedSort = SortOptions.FirstOrDefault(option => option.Value == services.Settings.BrowseSort) ?? SortOptions[0];
        SelectedTime = TimeOptions.FirstOrDefault(option => option.Value == services.Settings.BrowseTimeRange) ?? TimeOptions[1];
        RestoreSelections(TypeFilterOptions, services.Settings.BrowseTypes);
        RestoreSelections(
            ResolutionFilterOptions,
            services.Settings.BrowseResolutions,
            StringComparer.OrdinalIgnoreCase);
        RestoreSelections(
            GenreFilterOptions,
            services.Settings.BrowseGenres,
            StringComparer.OrdinalIgnoreCase);
        RestoreSelections(
            AgeFilterOptions,
            services.Settings.BrowseAgeRatings ?? [SelectedAgeRating.Value]);
        CommitFilterDraft();

        _services.SessionService.SessionChanged += OnSessionChanged;
        _services.QueueService.JobsChanged += OnJobsChanged;
        _services.QueueService.PersistenceFailed += OnPersistenceFailed;
    }

    public ObservableCollection<WallpaperCardViewModel> Wallpapers { get; } = [];
    public ObservableCollection<DownloadJobViewModel> DownloadJobs { get; } = [];
    public ObservableCollection<LocalProjectViewModel> Library { get; } = [];

    public int[] ChunkOptions { get; } = Enumerable.Range(1, 16).ToArray();
    public int[] CacheOptions => new[] { 64, 128, 256, 512, 1024, 2048, 4096, SelectedCacheSize }.Distinct().Order().ToArray();

    [ObservableProperty]
    private int _selectedChunkCount;

    [ObservableProperty]
    private int _selectedCacheSize;

    public IReadOnlyList<FilterOption<WorkshopSort>> SortOptions { get; } =
    [
        new("热门", WorkshopSort.Popular),
        new("最新", WorkshopSort.MostRecent),
        new("订阅最多", WorkshopSort.MostSubscribed)
    ];

    public IReadOnlyList<FilterOption<WorkshopTimeRange>> TimeOptions { get; } =
    [
        new("今日", WorkshopTimeRange.Today),
        new("本周", WorkshopTimeRange.Week),
        new("三个月", WorkshopTimeRange.ThreeMonths),
        new("半年", WorkshopTimeRange.SixMonths),
        new("一年", WorkshopTimeRange.Year),
        new("全部时间", WorkshopTimeRange.AllTime)
    ];

    public IReadOnlyList<SelectableFilterOption<WallpaperType>> TypeFilterOptions { get; } =
    [
        new("场景", WallpaperType.Scene),
        new("视频", WallpaperType.Video),
        new("网页", WallpaperType.Web),
        new("应用", WallpaperType.Application)
    ];

    public IReadOnlyList<SelectableFilterOption<string>> ResolutionFilterOptions { get; } =
    [
        new("1920 x 1080", "1920 x 1080"),
        new("2560 x 1440", "2560 x 1440"),
        new("3840 x 2160", "3840 x 2160"),
        new("3440 x 1440", "3440 x 1440"),
        new("5120 x 1440", "5120 x 1440")
    ];

    public IReadOnlyList<SelectableFilterOption<string>> GenreFilterOptions { get; } =
    [
        new(WallpaperCardViewModel.TranslateTag("Anime"), "Anime"),
        new(WallpaperCardViewModel.TranslateTag("Cyberpunk"), "Cyberpunk"),
        new(WallpaperCardViewModel.TranslateTag("Nature"), "Nature"),
        new(WallpaperCardViewModel.TranslateTag("Relaxing"), "Relaxing"),
        new(WallpaperCardViewModel.TranslateTag("Sci-Fi"), "Sci-Fi"),
        new(WallpaperCardViewModel.TranslateTag("Abstract"), "Abstract"),
        new(WallpaperCardViewModel.TranslateTag("Game"), "Game")
    ];

    public IReadOnlyList<FilterOption<AgeRating>> AgeOptions { get; } =
    [
        new("所有人", AgeRating.Everyone),
        new("可能不适宜", AgeRating.Questionable),
        new("成人内容", AgeRating.Mature)
    ];

    public IReadOnlyList<SelectableFilterOption<AgeRating>> AgeFilterOptions { get; } =
    [
        new("所有人", AgeRating.Everyone),
        new("可能不适宜", AgeRating.Questionable),
        new("成人内容", AgeRating.Mature)
    ];

    public IReadOnlyList<FilterOption<AppThemeMode>> ThemeOptions { get; } =
    [
        new("跟随系统", AppThemeMode.System),
        new("浅色", AppThemeMode.Light),
        new("深色", AppThemeMode.Dark)
    ];

    public IReadOnlyList<FilterOption<int>> LibraryPageSizeOptions { get; } =
    [
        new("5 项 / 页", 5),
        new("10 项 / 页", 10),
        new("15 项 / 页", 15),
        new("20 项 / 页", 20),
        new("30 项 / 页", 30)
    ];

    public IReadOnlyList<FilterOption<DownloadJobViewKind>> DownloadViewOptions { get; } =
    [
        new("活动", DownloadJobViewKind.Active),
        new("失败", DownloadJobViewKind.Failed),
        new("全部", DownloadJobViewKind.All)
    ];

    [ObservableProperty]
    private string _searchText = "";

    [ObservableProperty]
    private bool _isExactSearch;

    [ObservableProperty]
    private string _directInput = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTimeFilterVisible))]
    private FilterOption<WorkshopSort> _selectedSort = null!;

    [ObservableProperty]
    private FilterOption<WorkshopTimeRange> _selectedTime = null!;

    public bool IsTimeFilterVisible => SelectedSort?.Value == WorkshopSort.Popular;

    [ObservableProperty]
    private FilterOption<AgeRating> _selectedAgeRating = null!;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedWallpaper))]
    private WallpaperCardViewModel? _selectedWallpaper;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedProject))]
    private LocalProjectViewModel? _selectedProject;

    [ObservableProperty]
    private bool _isCatalogBusy;

    [ObservableProperty]
    private string _catalogMessage = "";

    [ObservableProperty]
    private string _statusMessage = "";

    [ObservableProperty]
    private string _sessionStatus = "未登录";

    [ObservableProperty]
    private string _sessionMenuText = "Steam 未登录";

    [ObservableProperty]
    private string _accountName = "";

    [ObservableProperty]
    private bool _canDownload;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSignedOut))]
    private bool _isSignedIn;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSignedOut))]
    private bool _isSessionBusy;

    [ObservableProperty]
    private bool _canRetrySession;

    [ObservableProperty]
    private bool _canStartSignIn = true;

    [ObservableProperty]
    private string _downloadRoot = "";

    [ObservableProperty]
    private FilterOption<AppThemeMode> _selectedTheme = null!;

    [ObservableProperty]
    private FilterOption<int> _selectedLibraryPageSize = null!;

    [ObservableProperty]
    private string _pageText = "第 1 页";

    [ObservableProperty]
    private string _libraryPageText = "第 1 / 1 页";

    [ObservableProperty]
    private string _libraryTotalText = "0 项";

    [ObservableProperty]
    private bool _canGoPreviousLibraryPage;

    [ObservableProperty]
    private bool _canGoNextLibraryPage;

    [ObservableProperty]
    private int _downloadTaskCount;

    [ObservableProperty]
    private bool _hasDownloadTasks;

    [ObservableProperty]
    private double _downloadQueueProgress;

    [ObservableProperty]
    private bool _isDownloadProgressIndeterminate;

    [ObservableProperty]
    private string _downloadSpeedText = "0 B/s";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveFilters))]
    private int _activeFilterCount;

    [ObservableProperty]
    private FilterOption<DownloadJobViewKind> _selectedDownloadView =
        new("活动", DownloadJobViewKind.Active);

    [ObservableProperty]
    private int _failedDownloadCount;

    [ObservableProperty]
    private int _completedDownloadCount;

    public bool HasSelectedWallpaper => SelectedWallpaper is not null;
    public bool HasSelectedProject => SelectedProject is not null;
    public bool IsSignedOut => !IsSignedIn && !IsSessionBusy;
    public bool IsLibraryEmpty => _visibleProjects.Count == 0;
    public bool IsDownloadQueueEmpty => DownloadJobs.Count == 0;
    public bool HasActiveFilters => ActiveFilterCount > 0;

    public event EventHandler? SignInRequested;
    public event EventHandler<AppNotificationEventArgs>? NotificationRequested;
    public event Func<ConfirmationRequest, Task<bool>>? ConfirmationRequested;
    public event Func<LocalProjectViewModel, Task>? LibraryPreviewReleaseRequested;

    public async Task InitializeAsync()
    {
        try
        {
            await _services.SessionService.TryRestoreSessionAsync(_lifetime.Token);
        }
        catch (Exception exception)
        {
            StatusMessage = exception.Message;
        }

        if (_disposed)
        {
            return;
        }

        UpdateSession(_services.SessionService.Snapshot);
        await _services.QueueService.InitializeAsync();
        if (!_disposed)
        {
            RefreshDownloads();
            await Task.WhenAll(SearchAsync(), RefreshLibraryAsync());
        }
    }

    private void RequestNotification(string title, string message, AppNotificationKind kind) =>
        NotificationRequested?.Invoke(this, new AppNotificationEventArgs(title, message, kind));

    private Task<bool> RequestConfirmationAsync(ConfirmationRequest request) =>
        ConfirmationRequested?.Invoke(request) ?? Task.FromResult(false);

    private static void OnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            _ = dispatcher.InvokeAsync(action);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _lifetime.Cancel();
        _services.QueueService.PersistenceFailed -= OnPersistenceFailed;
        _services.SessionService.SessionChanged -= OnSessionChanged;
        _services.QueueService.JobsChanged -= OnJobsChanged;
        _searchCoordinator.Dispose();
        Interlocked.Exchange(ref _previewCancellation, null)?.Cancel();
    }
}
