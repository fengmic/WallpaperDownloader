using WallpaperDownloader.Core.Services;

namespace WallpaperDownloader.Tests;

public sealed class PaginationTests
{
    [Fact]
    public void Create_ReturnsRequestedPageWithoutDuplicatingItems()
    {
        var source = Enumerable.Range(1, 23).ToArray();

        var page = Pagination.Create(source, requestedPageNumber: 2, pageSize: 10);

        Assert.Equal(2, page.PageNumber);
        Assert.Equal(3, page.TotalPages);
        Assert.Equal(23, page.TotalItems);
        Assert.Equal(Enumerable.Range(11, 10), page.Items);
    }

    [Fact]
    public void Create_ClampsPageAfterLastItemIsRemoved()
    {
        var source = Enumerable.Range(1, 20).ToArray();

        var page = Pagination.Create(source, requestedPageNumber: 3, pageSize: 10);

        Assert.Equal(2, page.PageNumber);
        Assert.Equal(2, page.TotalPages);
        Assert.Equal(Enumerable.Range(11, 10), page.Items);
    }

    [Fact]
    public void Create_UsesFirstEmptyPageForEmptySource()
    {
        var page = Pagination.Create(Array.Empty<int>(), requestedPageNumber: 9, pageSize: 10);

        Assert.Equal(1, page.PageNumber);
        Assert.Equal(1, page.TotalPages);
        Assert.Empty(page.Items);
    }
}
