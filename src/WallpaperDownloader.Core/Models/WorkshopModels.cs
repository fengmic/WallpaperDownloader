using WallpaperDownloader.Core.Formatting;

namespace WallpaperDownloader.Core.Models;

public enum WorkshopSort
{
    Popular,
    MostRecent,
    MostSubscribed
}

public enum WorkshopTimeRange
{
    Today,
    Week,
    ThreeMonths,
    SixMonths,
    Year,
    AllTime
}

public enum WallpaperType
{
    Any,
    Scene,
    Video,
    Web,
    Application
}

public enum AgeRating
{
    Everyone,
    Questionable,
    Mature
}

public sealed record WorkshopQuery(
    string SearchText = "",
    bool ExactSearch = false,
    WorkshopSort Sort = WorkshopSort.Popular,
    WorkshopTimeRange TimeRange = WorkshopTimeRange.Week,
    IReadOnlyList<WallpaperType>? Types = null,
    IReadOnlyList<string>? Resolutions = null,
    IReadOnlyList<string>? Genres = null,
    IReadOnlyList<AgeRating>? AgeRatings = null,
    int Page = 1);

public sealed record WallpaperItem
{
    public required ulong PublishedFileId { get; init; }
    public ulong HContentFile { get; init; }
    public string Title { get; init; } = "";
    public string Author { get; init; } = "";
    public string Description { get; init; } = "";
    public IReadOnlyList<string> Tags { get; init; } = [];
    public Uri? PreviewUri { get; init; }
    public ulong FileSize { get; init; }
    public ulong LifetimeSubscriptions { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    public Uri? WorkshopUri { get; init; }
    public bool IsDownloadable => HContentFile != 0;

    public string FileSizeText => ByteSizeFormatter.Format(FileSize);
}

public sealed record WorkshopPage(
    IReadOnlyList<WallpaperItem> Items,
    int CurrentPage,
    int? TotalPages,
    Uri RequestUri)
{
    /// <summary>Whether Steam applied all filters on the server.</summary>
    public bool ServerFiltered { get; init; } = true;

    /// <summary>Whether the HTML fallback had to filter only the current page.</summary>
    public bool ClientFiltered { get; init; }

    public bool FilteredPageEmpty { get; init; }
    public bool SourceExhausted { get; init; }
    public bool CanContinue => !SourceExhausted && (Items.Count > 0 || FilteredPageEmpty) &&
                               (!TotalPages.HasValue || CurrentPage < TotalPages);
}

public enum WorkshopCatalogError
{
    InvalidIdentifier,
    WrongApp,
    MissingContent,
    PrivateOrDeleted,
    ServiceUnavailable,
    PageStructureChanged
}

public sealed class WorkshopCatalogException(
    WorkshopCatalogError error,
    string message,
    Exception? innerException = null) : Exception(message, innerException)
{
    public WorkshopCatalogError Error { get; } = error;
}
