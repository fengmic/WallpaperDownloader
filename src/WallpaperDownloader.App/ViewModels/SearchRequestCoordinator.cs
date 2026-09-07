namespace WallpaperDownloader.App.ViewModels;

internal interface ISearchRequestCoordinator : IDisposable
{
    SearchRequest Begin();
    bool IsCurrent(SearchRequest request);
    void Complete(SearchRequest request);
}

internal sealed record SearchRequest(long Version, CancellationTokenSource Cancellation)
{
    public CancellationToken Token => Cancellation.Token;
}

internal sealed class SearchRequestCoordinator : ISearchRequestCoordinator
{
    private readonly object _sync = new();
    private CancellationTokenSource? _activeCancellation;
    private long _version;

    public SearchRequest Begin()
    {
        lock (_sync)
        {
            _activeCancellation?.Cancel();
            _activeCancellation = new CancellationTokenSource();
            return new SearchRequest(++_version, _activeCancellation);
        }
    }

    public bool IsCurrent(SearchRequest request)
    {
        lock (_sync)
        {
            return request.Version == _version &&
                   ReferenceEquals(request.Cancellation, _activeCancellation);
        }
    }

    public void Complete(SearchRequest request)
    {
        lock (_sync)
        {
            if (ReferenceEquals(request.Cancellation, _activeCancellation))
            {
                _activeCancellation = null;
            }
        }

        request.Cancellation.Dispose();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _activeCancellation?.Cancel();
            _activeCancellation?.Dispose();
            _activeCancellation = null;
        }
    }
}
