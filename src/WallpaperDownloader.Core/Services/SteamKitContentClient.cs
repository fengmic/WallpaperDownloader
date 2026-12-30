using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using SteamKit2;
using CDN = SteamKit2.CDN;
using WallpaperDownloader.Core.Models;

namespace WallpaperDownloader.Core.Services;

public sealed class SteamKitContentClient : IContentClient, IAsyncDisposable
{
    private const int MaximumDownloadAttempts = 4;
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(15);
    private readonly SteamSessionService _session;
    private readonly CDN.Client _cdnClient;
    private readonly ConcurrentDictionary<ulong, ManifestDownloadContext> _contexts = new();
    private readonly object _disposeSync = new();
    private uint? _workshopDepotId;
    private TaskCompletionSource<bool>? _operationsDrained;
    private Task? _disposeTask;
    private int _activeOperations;
    private bool _disposeStarted;

    public bool IsShutdownComplete { get; private set; }

    public SteamKitContentClient(SteamSessionService session)
    {
        _session = session;
        _cdnClient = new CDN.Client(session.Client);
    }

    public async Task<ContentManifest> ResolveManifestAsync(
        WallpaperItem item,
        CancellationToken cancellationToken = default)
    {
        using var operation = BeginOperation();
        EnsureDownloadAllowed();
        if (item.HContentFile == 0)
        {
            throw new DownloadException(DownloadErrorType.NotFound, "项目缺少 hcontent_file。");
        }

        var depotId = await GetWorkshopDepotIdAsync(cancellationToken).ConfigureAwait(false);
        var keyResponse = await _session.SteamApps.GetDepotDecryptionKey(depotId, WallpaperConstants.AppId)
            .ToTask()
            .WaitAsync(TimeSpan.FromSeconds(30), cancellationToken)
            .ConfigureAwait(false);
        if (keyResponse.Result != EResult.OK)
        {
            throw new DownloadException(DownloadErrorType.AccessDenied, "Steam 拒绝提供 workshop depot 密钥。");
        }

        var servers = (await _session.SteamContent.GetServersForSteamPipe(_session.CellId, 20)
                .WaitAsync(TimeSpan.FromSeconds(30), cancellationToken)
                .ConfigureAwait(false))
            .Where(server => !server.SteamChinaOnly && !server.UseAsProxy)
            .OrderBy(server => server.WeightedLoad)
            .ToArray();
        if (servers.Length == 0)
        {
            throw new DownloadException(DownloadErrorType.Network, "Steam 没有返回可用的 CDN 节点。");
        }

        var requestCode = await _session.SteamContent.GetManifestRequestCode(
                depotId,
                WallpaperConstants.AppId,
                item.HContentFile,
                "public",
                "")
            .WaitAsync(TimeSpan.FromSeconds(30), cancellationToken)
            .ConfigureAwait(false);
        var context = new ManifestDownloadContext(servers, keyResponse.DepotKey);
        PruneContexts();
        var nativeManifest = await DownloadManifestWithRetryAsync(
                depotId,
                item.HContentFile,
                requestCode,
                context,
                cancellationToken)
            .ConfigureAwait(false);

        if (nativeManifest.Files?.Any(file => file.Flags.HasFlag(EDepotFileFlag.Symlink)) == true)
        {
            throw new DownloadException(DownloadErrorType.UnsafePath, "不支持包含符号链接的 Steam 清单。");
        }

        var files = (nativeManifest.Files ?? [])
            .Where(file => !file.Flags.HasFlag(EDepotFileFlag.Directory))
            .Select(file => new ManifestFile(
                file.FileName,
                checked((long)file.TotalSize),
                Convert.ToHexString(file.FileHash ?? throw new InvalidDataException("Steam 清单缺少文件哈希。")),
                file.Chunks.Select(chunk => new ManifestChunk(
                    Convert.ToHexString(chunk.ChunkID ?? throw new InvalidDataException("Steam 清单缺少分块 ID。")),
                    chunk.Checksum,
                    checked((long)chunk.Offset),
                    checked((int)chunk.CompressedLength),
                    checked((int)chunk.UncompressedLength))).ToArray()))
            .ToArray();

        var manifest = new ContentManifest(depotId, nativeManifest.ManifestGID, item.HContentFile, files);
        _contexts[manifest.ManifestId] = context;
        return manifest;
    }

    public async Task<int> DownloadChunkAsync(
        ContentManifest manifest,
        ManifestChunk chunk,
        byte[] destination,
        CancellationToken cancellationToken = default)
    {
        using var operation = BeginOperation();
        EnsureDownloadAllowed();
        cancellationToken.ThrowIfCancellationRequested();
        if (!_contexts.TryGetValue(manifest.ManifestId, out var context))
        {
            throw new DownloadException(DownloadErrorType.ManifestChanged, "下载清单上下文已失效，请重新解析任务。");
        }

        Interlocked.Increment(ref context.ActiveRequests);
        try
        {
            var nativeChunk = new DepotManifest.ChunkData(
                Convert.FromHexString(chunk.Id),
                chunk.Checksum,
                checked((ulong)chunk.Offset),
                checked((uint)chunk.CompressedLength),
                checked((uint)chunk.UncompressedLength));
            Exception? lastError = null;
            for (var attempt = 0; attempt < MaximumDownloadAttempts; attempt++)
            {
                var server = SelectServer(context);
                var stopwatch = Stopwatch.StartNew();
                try
                {
                    var authToken = await GetAuthTokenAsync(manifest.DepotId, server, context, cancellationToken)
                        .ConfigureAwait(false);
                    var written = await _cdnClient.DownloadDepotChunkAsync(
                            manifest.DepotId,
                            nativeChunk,
                            server,
                            destination,
                            context.DepotKey,
                            proxyServer: null,
                            authToken)
                        .ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    context.Selector.RecordSuccess(server, stopwatch.Elapsed, written);
                    context.LastUsed = DateTimeOffset.UtcNow;
                    return written;
                }
                catch (Exception exception) when (
                    !cancellationToken.IsCancellationRequested && IsTransientDownloadFailure(exception))
                {
                    lastError = exception;
                    context.Selector.RecordFailure(server);
                    InvalidateAuthTokenOnAuthorizationFailure(server, context, exception);
                    if (attempt + 1 < MaximumDownloadAttempts)
                    {
                        await DelayBeforeRetryAsync(attempt, exception, cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            var error = GetDownloadErrorType(lastError);
            throw new DownloadException(error, "Steam CDN 分块下载失败。", lastError);
        }
        finally
        {
            Interlocked.Decrement(ref context.ActiveRequests);
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeSync)
        {
            if (_disposeTask is not null)
            {
                return new ValueTask(_disposeTask);
            }

            _disposeStarted = true;
            var operationsDrained = _activeOperations == 0
                ? Task.CompletedTask
                : _operationsDrained!.Task;
            _disposeTask = DisposeCoreAsync(operationsDrained);
            return new ValueTask(_disposeTask);
        }
    }

    public void ReleaseManifest(ulong manifestId) => _contexts.TryRemove(manifestId, out _);

    private async Task<DepotManifest> DownloadManifestWithRetryAsync(
        uint depotId,
        ulong manifestId,
        ulong requestCode,
        ManifestDownloadContext context,
        CancellationToken cancellationToken)
    {
        Exception? lastError = null;
        for (var attempt = 0; attempt < MaximumDownloadAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var server = SelectServer(context);
            var stopwatch = Stopwatch.StartNew();
            try
            {
                var authToken = await GetAuthTokenAsync(depotId, server, context, cancellationToken)
                    .ConfigureAwait(false);
                var manifest = await _cdnClient.DownloadManifestAsync(
                        depotId,
                        manifestId,
                        requestCode,
                        server,
                        context.DepotKey,
                        proxyServer: null,
                        authToken)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                context.Selector.RecordSuccess(server, stopwatch.Elapsed, 0);
                context.LastUsed = DateTimeOffset.UtcNow;
                return manifest;
            }
            catch (Exception exception) when (
                !cancellationToken.IsCancellationRequested && IsTransientDownloadFailure(exception))
            {
                lastError = exception;
                context.Selector.RecordFailure(server);
                InvalidateAuthTokenOnAuthorizationFailure(server, context, exception);
                if (attempt + 1 < MaximumDownloadAttempts)
                {
                    await DelayBeforeRetryAsync(attempt, exception, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        throw new DownloadException(
            GetDownloadErrorType(lastError),
            "Steam CDN 内容清单下载失败。",
            lastError);
    }

    private async Task<string?> GetAuthTokenAsync(
        uint depotId,
        CDN.Server server,
        ManifestDownloadContext context,
        CancellationToken cancellationToken)
    {
        var host = server.Host;
        if (string.IsNullOrWhiteSpace(host))
        {
            return null;
        }

        if (context.AuthTokens.TryGetValue(host, out var cached) &&
            cached.Expiration > DateTime.UtcNow.AddSeconds(30))
        {
            return cached.Token;
        }

        var gate = context.AuthTokenGates.GetOrAdd(host, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (context.AuthTokens.TryGetValue(host, out cached) &&
                cached.Expiration > DateTime.UtcNow.AddSeconds(30))
            {
                return cached.Token;
            }

            var response = await _session.SteamContent.GetCDNAuthToken(
                    WallpaperConstants.AppId,
                    depotId,
                    host)
                .WaitAsync(TimeSpan.FromSeconds(30), cancellationToken)
                .ConfigureAwait(false);
            if (response.Result == EResult.OK && !string.IsNullOrWhiteSpace(response.Token))
            {
                context.AuthTokens[host] = new AuthToken(response.Token, response.Expiration);
                return response.Token;
            }

            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    private static CDN.Server SelectServer(ManifestDownloadContext context) =>
        context.Selector.Select(context.Servers);

    private static void InvalidateAuthTokenOnAuthorizationFailure(
        CDN.Server server,
        ManifestDownloadContext context,
        Exception exception)
    {
        var statusCode = GetStatusCode(exception);
        if (statusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) ||
            string.IsNullOrWhiteSpace(server.Host))
        {
            return;
        }

        context.AuthTokens.TryRemove(server.Host, out _);
    }

    private static bool IsTransientDownloadFailure(Exception exception) =>
        exception is HttpRequestException or
            TaskCanceledException or
            IOException or
            InvalidDataException;

    private static DownloadErrorType GetDownloadErrorType(Exception? exception)
    {
        if (GetStatusCode(exception) == HttpStatusCode.TooManyRequests)
        {
            return DownloadErrorType.RateLimited;
        }

        return exception is InvalidDataException
            ? DownloadErrorType.ChecksumMismatch
            : DownloadErrorType.Network;
    }

    private static HttpStatusCode? GetStatusCode(Exception? exception) => exception switch
    {
        SteamKitWebRequestException steamKitException => steamKitException.StatusCode,
        HttpRequestException requestException => requestException.StatusCode,
        _ => null
    };

    private static Task DelayBeforeRetryAsync(
        int attempt,
        Exception exception,
        CancellationToken cancellationToken)
    {
        if (exception is SteamKitWebRequestException steamKitException &&
            steamKitException.Headers?.RetryAfter is { } retryAfter)
        {
            var delay = retryAfter.Delta ?? retryAfter.Date - DateTimeOffset.UtcNow;
            if (delay is { } requestedDelay && requestedDelay > TimeSpan.Zero)
            {
                return Task.Delay(
                    requestedDelay > TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : requestedDelay,
                    cancellationToken);
            }
        }

        var baseDelayMilliseconds = GetStatusCode(exception) == HttpStatusCode.TooManyRequests ? 1000 : 350;
        var exponentialDelay = baseDelayMilliseconds * (1 << Math.Min(attempt, 4));
        var jitter = Random.Shared.Next(75, 301);
        return Task.Delay(TimeSpan.FromMilliseconds(Math.Min(8000, exponentialDelay + jitter)), cancellationToken);
    }

    private void PruneContexts()
    {
        var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(30);
        foreach (var pair in _contexts)
        {
            if (pair.Value.LastUsed < cutoff && Volatile.Read(ref pair.Value.ActiveRequests) == 0)
            {
                _contexts.TryRemove(pair.Key, out _);
            }
        }
    }

    private async Task<uint> GetWorkshopDepotIdAsync(CancellationToken cancellationToken)
    {
        if (_workshopDepotId is { } cached)
        {
            return cached;
        }

        var responses = await _session.SteamApps.PICSGetProductInfo(
                new SteamApps.PICSRequest(WallpaperConstants.AppId),
                package: null,
                metaDataOnly: false)
            .ToTask()
            .WaitAsync(TimeSpan.FromSeconds(30), cancellationToken)
            .ConfigureAwait(false);
        foreach (var response in responses?.Results ?? [])
        {
            if (!response.Apps.TryGetValue(WallpaperConstants.AppId, out var appInfo))
            {
                continue;
            }

            var workshopDepot = FindValue(appInfo.KeyValues, "workshopdepot")?.AsUnsignedInteger();
            if (workshopDepot is > 0)
            {
                _workshopDepotId = workshopDepot.Value;
                return workshopDepot.Value;
            }
        }

        throw new DownloadException(DownloadErrorType.NotFound, "Steam AppInfo 中未找到 workshop depot。");
    }

    private static KeyValue? FindValue(KeyValue root, string name)
    {
        if (string.Equals(root.Name, name, StringComparison.OrdinalIgnoreCase))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            var match = FindValue(child, name);
            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }

    private void EnsureDownloadAllowed()
    {
        if (_session.Snapshot.State != SteamSessionState.SignedIn || !_session.Snapshot.OwnsWallpaperEngine)
        {
            var error = _session.Snapshot.State == SteamSessionState.LicenseMissing
                ? DownloadErrorType.NotOwned
                : DownloadErrorType.SessionExpired;
            throw new DownloadException(error, error == DownloadErrorType.NotOwned
                ? "当前账号缺少 Wallpaper Engine 许可。"
                : "Steam 会话不可用，请恢复连接后重试。");
        }
    }

    private OperationLease BeginOperation()
    {
        lock (_disposeSync)
        {
            ObjectDisposedException.ThrowIf(_disposeStarted, this);
            if (_activeOperations++ == 0)
            {
                _operationsDrained = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            }

            return new OperationLease(this);
        }
    }

    private void EndOperation()
    {
        TaskCompletionSource<bool>? operationsDrained = null;
        lock (_disposeSync)
        {
            if (--_activeOperations == 0)
            {
                operationsDrained = _operationsDrained;
                _operationsDrained = null;
            }
        }

        operationsDrained?.TrySetResult(true);
    }

    private async Task DisposeCoreAsync(Task operationsDrained)
    {
        try
        {
            await operationsDrained.WaitAsync(ShutdownTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Do not dispose SteamKit beneath an in-flight request. AppServices also
            // keeps its session dependencies alive until process exit in this case.
            return;
        }

        _contexts.Clear();
        _cdnClient.Dispose();
        IsShutdownComplete = true;
    }

    private sealed class OperationLease(SteamKitContentClient owner) : IDisposable
    {
        private SteamKitContentClient? _owner = owner;

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.EndOperation();
    }

    private sealed class ManifestDownloadContext(CDN.Server[] servers, byte[] depotKey)
    {
        public CDN.Server[] Servers { get; } = servers;
        public byte[] DepotKey { get; } = depotKey;
        public ConcurrentDictionary<string, AuthToken> AuthTokens { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, SemaphoreSlim> AuthTokenGates { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ICdnNodeSelector Selector { get; } = new CdnNodeSelector();
        public DateTimeOffset LastUsed { get; set; } = DateTimeOffset.UtcNow;
        public int ActiveRequests;
    }

    private sealed record AuthToken(string Token, DateTime Expiration);
}
