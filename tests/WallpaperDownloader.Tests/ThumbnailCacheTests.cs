using System.Net;
using WallpaperDownloader.Core.Services;

namespace WallpaperDownloader.Tests;

public sealed class ThumbnailCacheTests
{
    [Fact]
    public async Task GetAsync_CoalescesConcurrentRequestsForTheSameImage()
    {
        using var temporary = new TempDirectory();
        using var handler = new CountingHandler(TimeSpan.FromMilliseconds(40));
        using var httpClient = new HttpClient(handler);
        var cache = new ThumbnailCacheService(httpClient, temporary.Path, 16L * 1024 * 1024);
        var source = new Uri("https://example.invalid/preview.jpg");

        var paths = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => cache.GetAsync(source)));

        Assert.Equal(1, handler.RequestCount);
        var path = Assert.Single(paths.Distinct(StringComparer.OrdinalIgnoreCase));
        Assert.NotNull(path);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task GetAsync_LimitsConcurrentThumbnailDownloads()
    {
        using var temporary = new TempDirectory();
        using var handler = new CountingHandler(TimeSpan.FromMilliseconds(40));
        using var httpClient = new HttpClient(handler);
        var cache = new ThumbnailCacheService(
            httpClient,
            temporary.Path,
            16L * 1024 * 1024,
            maxConcurrentDownloads: 3);

        await Task.WhenAll(Enumerable.Range(0, 12).Select(index =>
            cache.GetAsync(new Uri($"https://example.invalid/preview-{index}.jpg"))));

        Assert.Equal(12, handler.RequestCount);
        Assert.InRange(handler.MaximumConcurrentRequests, 2, 3);
    }

    [Fact]
    public async Task GetAsync_ReplacesCancelledSharedDownloadForANewSearch()
    {
        using var temporary = new TempDirectory();
        using var handler = new CancellationHoldingHandler();
        using var httpClient = new HttpClient(handler);
        var cache = new ThumbnailCacheService(httpClient, temporary.Path, 16L * 1024 * 1024);
        var source = new Uri("https://example.invalid/preview.jpg");
        using var firstCancellation = new CancellationTokenSource();
        var first = cache.GetAsync(source, firstCancellation.Token);
        await handler.FirstRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        firstCancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        var second = cache.GetAsync(source);
        await WaitUntilAsync(() => handler.RequestCount >= 2);
        handler.ReleaseFirstRequest.TrySetResult();

        var path = await second.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.NotNull(path);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task Cache_StopsStreamingOverLimitEvenWithoutLength()
    {
        using var temp = new TempDirectory();
        using var stream = new GeneratedStream(64 * 1024 * 1024);
        using var client = new HttpClient(new StreamHandler(stream));
        var cache = new ThumbnailCacheService(client, temp.Path, 128L * 1024 * 1024);
        Assert.Null(await cache.GetAsync(new Uri("https://example.invalid/large.jpg")));
        Assert.InRange(stream.BytesRead, 32 * 1024 * 1024, 33 * 1024 * 1024);
        Assert.Empty(Directory.GetFiles(temp.Path));
    }

    [Fact]
    public async Task Cache_RejectsEmptyAndRelativePreviews()
    {
        using var temp = new TempDirectory();
        using var client = new HttpClient(new StreamHandler(new MemoryStream()));
        var cache = new ThumbnailCacheService(client, temp.Path, 16L * 1024 * 1024);
        Assert.Null(await cache.GetAsync(new Uri("relative.png", UriKind.Relative)));
        Assert.Null(await cache.GetAsync(new Uri("https://example.invalid/empty.jpg")));
        Assert.Empty(Directory.GetFiles(temp.Path));
    }

    private sealed class StreamHandler(Stream stream) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) });
    }

    private sealed class GeneratedStream(int length) : Stream
    {
        public int BytesRead { get; private set; }
        public override bool CanSeek => false;
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = Math.Min(count, length - BytesRead);
            buffer.AsSpan(offset, read).Clear();
            BytesRead += read;
            return read;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var timeout = DateTime.UtcNow.AddSeconds(2);
        while (!condition())
        {
            if (DateTime.UtcNow >= timeout)
            {
                throw new TimeoutException("等待缩略图请求超时。");
            }

            await Task.Delay(10);
        }
    }

    private sealed class CountingHandler(TimeSpan delay) : HttpMessageHandler
    {
        private int _requestCount;
        private int _activeRequests;
        private int _maximumConcurrentRequests;

        public int RequestCount => Volatile.Read(ref _requestCount);
        public int MaximumConcurrentRequests => Volatile.Read(ref _maximumConcurrentRequests);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requestCount);
            var active = Interlocked.Increment(ref _activeRequests);
            UpdateMaximum(ref _maximumConcurrentRequests, active);
            try
            {
                await Task.Delay(delay, cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([1, 2, 3, 4, 5])
                };
            }
            finally
            {
                Interlocked.Decrement(ref _activeRequests);
            }
        }

        private static void UpdateMaximum(ref int maximum, int candidate)
        {
            var current = Volatile.Read(ref maximum);
            while (candidate > current)
            {
                var observed = Interlocked.CompareExchange(ref maximum, candidate, current);
                if (observed == current)
                {
                    return;
                }

                current = observed;
            }
        }
    }

    private sealed class CancellationHoldingHandler : HttpMessageHandler
    {
        private int _requestCount;

        public TaskCompletionSource FirstRequestStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirstRequest { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int RequestCount => Volatile.Read(ref _requestCount);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var requestNumber = Interlocked.Increment(ref _requestCount);
            if (requestNumber == 1)
            {
                FirstRequestStarted.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    await ReleaseFirstRequest.Task;
                    throw;
                }
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([1, 2, 3, 4, 5])
            };
        }
    }
}
