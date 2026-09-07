namespace WallpaperDownloader.Core.Services;

public sealed record PageSlice<T>(
    IReadOnlyList<T> Items,
    int PageNumber,
    int TotalPages,
    int TotalItems);

public static class Pagination
{
    public static PageSlice<T> Create<T>(
        IReadOnlyList<T> source,
        int requestedPageNumber,
        int pageSize)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (pageSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize), "Page size must be positive.");
        }

        var totalPages = Math.Max(1, (int)Math.Ceiling(source.Count / (double)pageSize));
        var pageNumber = Math.Clamp(requestedPageNumber, 1, totalPages);
        var startIndex = (pageNumber - 1) * pageSize;
        var items = source.Skip(startIndex).Take(pageSize).ToArray();
        return new PageSlice<T>(items, pageNumber, totalPages, source.Count);
    }
}
