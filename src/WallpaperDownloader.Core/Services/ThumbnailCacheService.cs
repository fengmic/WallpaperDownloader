using System.Buffers;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace WallpaperDownloader.Core.Services;

public sealed class ThumbnailCacheService
{
    private const long MaximumThumbnailBytes = 32L * 1024 * 1024;
    private const long TrimIntervalMilliseconds = 60_000;
    private static readonly TimeSpan AccessTimeRefreshInterval = TimeSpan.FromHours(6);
    private readonly HttpClient _httpClient;
    private readonly string _cacheDirectory;
    private long _sizeLimitBytes;

    public void SetSizeLimit(long bytes) =>
        Interlocked.Exchange(ref _sizeLimitBytes, Math.Max(16L * 1024 * 1024, bytes));
    private readonly SemaphoreSlim _downloadSlots;
    private readonly SemaphoreSlim _trimGate = new(1, 1);
    private static readonly TimeSpan FailureCacheDuration = TimeSpan.FromMinutes(2);
    private readonly ConcurrentDictionary<string, PendingDownload> _downloads =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _failedUntil =
        new(StringComparer.OrdinalIgnoreCase);
    private long _lastTrimTimestamp;

    public ThumbnailCacheService(
        HttpClient httpClient,
        string cacheDirectory,
        long sizeLimitBytes,
        int maxConcurrentDownloads = 6)
    {
        _httpClient = httpClient;
        _cacheDirectory = cacheDirectory;
        _sizeLimitBytes = Math.Max(16L * 1024 * 1024, sizeLimitBytes);
        var concurrency = Math.Clamp(maxConcurrentDownloads, 1, 16);
        _downloadSlots = new SemaphoreSlim(concurrency, concurrency);
    }

    public async Task<string?> GetAsync(Uri? source, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (source is not { IsAbsoluteUri: true } || source.Scheme is not ("https" or "http"))
        {
            return null;
        }

        var extension = Path.GetExtension(source.AbsolutePath).ToLowerInvariant();
        if (extension is not (".jpg" or ".jpeg" or ".png" or ".webp" or ".gif"))
        {
            extension = ".jpg";
        }

        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source.AbsoluteUri)));
        var path = Path.Combine(_cacheDirectory, key + extension);
        if (File.Exists(path))
        {
            TouchIfStale(path);
            return path;
        }

        if (_failedUntil.TryGetValue(path, out var failedUntil))
        {
            if (failedUntil > DateTimeOffset.UtcNow)
            {
                return null;
            }

            _failedUntil.TryRemove(path, out _);
        }

        PendingDownload pending;
        while (true)
        {
            pending = _downloads.GetOrAdd(
                path,
                _ => new PendingDownload(token => DownloadAndCacheAsync(source, path, token)));
            if (pending.TryAddWaiter())
            {
                break;
            }

            _downloads.TryRemove(new KeyValuePair<string, PendingDownload>(path, pending));
        }

        try
        {
            var result = await pending.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (result is null && !pending.IsCancelled)
            {
                if (_failedUntil.Count >= 2048)
                {
                    _failedUntil.Clear();
                }

                _failedUntil[path] = DateTimeOffset.UtcNow + FailureCacheDuration;
            }

            return result;
        }
        finally
        {
            if (pending.ReleaseWaiterAndStopAcceptingIfUnused() == 0)
            {
                _ = RemovePendingWhenCompleteAsync(path, pending);
            }
        }
    }

    private async Task RemovePendingWhenCompleteAsync(string path, PendingDownload pending)
    {
        try
        {
            await pending.Task.ConfigureAwait(false);
        }
        catch
        {
            // The foreground waiter receives the useful failure result. Cleanup must
            // still remove an unexpectedly faulted shared task from the dictionary.
        }
        finally
        {
            _downloads.TryRemove(new KeyValuePair<string, PendingDownload>(path, pending));
            pending.Dispose();
        }
    }

    public async Task TrimAsync(CancellationToken cancellationToken = default)
    {
        await _trimGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(_cacheDirectory))
            {
                return;
            }

            var directory = new DirectoryInfo(_cacheDirectory);
            foreach (var temporary in directory.EnumerateFiles("*.tmp"))
            {
                if (DateTime.UtcNow - temporary.LastWriteTimeUtc > TimeSpan.FromDays(1))
                {
                    TryDelete(temporary.FullName);
                }
            }

            var files = directory
                .EnumerateFiles()
                .Where(file => !file.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                .OrderBy(file => file.LastAccessTimeUtc)
                .ToList();
            var total = files.Sum(file => file.Length);
            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (total <= Volatile.Read(ref _sizeLimitBytes))
                {
                    break;
                }

                var length = file.Length;
                if (TryDelete(file.FullName))
                {
                    total -= length;
                }
            }
        }
        finally
        {
            _trimGate.Release();
        }
    }

    private async Task<string?> DownloadAndCacheAsync(
        Uri source,
        string path,
        CancellationToken cancellationToken)
    {
        var slotAcquired = false;
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await _downloadSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
            slotAcquired = true;
            if (File.Exists(path))
            {
                TouchIfStale(path);
                return path;
            }

            Directory.CreateDirectory(_cacheDirectory);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            cancellationToken = timeout.Token;
            using var response = await _httpClient.GetAsync(
                    source,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is > MaximumThumbnailBytes)
            {
                return null;
            }

            await using (var sourceStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var destination = new FileStream(
                             temporary,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             81920,
                             FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = ArrayPool<byte>.Shared.Rent(81920);
                try
                {
                    while (true)
                    {
                        var read = await sourceStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                        if (read == 0)
                        {
                            break;
                        }

                        if (destination.Position + read > MaximumThumbnailBytes)
                        {
                            return null;
                        }

                        await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    }

                    if (destination.Position == 0)
                    {
                        return null;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
            try
            {
                await TrimIfDueAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Cache maintenance should not hide an image that was downloaded successfully.
            }

            return path;
        }
        catch (Exception exception) when (exception is
            HttpRequestException or
            IOException or
            UnauthorizedAccessException or
            OperationCanceledException or
            ObjectDisposedException)
        {
            return null;
        }
        finally
        {
            TryDelete(temporary);
            if (slotAcquired)
            {
                _downloadSlots.Release();
            }
        }
    }

    private Task TrimIfDueAsync()
    {
        var now = Environment.TickCount64;
        while (true)
        {
            var previous = Volatile.Read(ref _lastTrimTimestamp);
            if (previous != 0 && now - previous < TrimIntervalMilliseconds)
            {
                return Task.CompletedTask;
            }

            if (Interlocked.CompareExchange(ref _lastTrimTimestamp, now, previous) == previous)
            {
                return TrimAsync();
            }
        }
    }

    private static void TouchIfStale(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (DateTime.UtcNow - info.LastAccessTimeUtc >= AccessTimeRefreshInterval)
            {
                info.LastAccessTimeUtc = DateTime.UtcNow;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private sealed class PendingDownload : IDisposable
    {
        private readonly object _sync = new();
        private readonly CancellationTokenSource _cancellation = new();
        private readonly Lazy<Task<string?>> _task;
        private int _waiters;
        private bool _acceptingWaiters = true;

        public PendingDownload(Func<CancellationToken, Task<string?>> factory)
        {
            _task = new Lazy<Task<string?>>(
                () => factory(_cancellation.Token),
                LazyThreadSafetyMode.ExecutionAndPublication);
        }

        public Task<string?> Task => _task.Value;
        public bool IsCancelled => _cancellation.IsCancellationRequested;

        public bool TryAddWaiter()
        {
            lock (_sync)
            {
                if (!_acceptingWaiters || _cancellation.IsCancellationRequested)
                {
                    return false;
                }

                _waiters++;
                return true;
            }
        }

        public int ReleaseWaiterAndStopAcceptingIfUnused()
        {
            var shouldCancel = false;
            int remaining;
            lock (_sync)
            {
                remaining = --_waiters;
                if (remaining == 0)
                {
                    _acceptingWaiters = false;
                    shouldCancel = !Task.IsCompleted;
                }
            }

            if (shouldCancel)
            {
                _cancellation.Cancel();
            }

            return remaining;
        }

        public void Dispose() => _cancellation.Dispose();
    }
}
