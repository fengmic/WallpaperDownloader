using System.Security.Cryptography;
using SteamKit2;
using SteamKit2.Authentication;
using SteamKit2.Internal;
using WallpaperDownloader.Core.Models;

namespace WallpaperDownloader.Core.Services;

public sealed class SteamSessionService : ISteamSessionService
{
    private readonly ITokenStore _tokenStore;
    private readonly SteamClient _client;
    private readonly CallbackManager _callbackManager;
    private readonly SteamUser _steamUser;
    private readonly SteamApps _steamApps;
    private readonly SteamContent _steamContent;
    private readonly uint _loginId = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly object _reconnectSync = new();
    private readonly List<IDisposable> _subscriptions = [];
    private readonly Task _callbackLoop;
    private Task? _reconnectTask;
    private TaskCompletionSource<bool>? _connectedCompletion;
    private TaskCompletionSource<SteamUser.LoggedOnCallback>? _loggedOnCompletion;
    private TaskCompletionSource<SteamApps.LicenseListCallback>? _licenseCompletion;
    private StoredSteamCredential? _activeCredential;
    private bool _connected;
    private bool _intentionalDisconnect;
    private bool _disposed;
    private uint _cellId;

    public SteamSessionService(ITokenStore tokenStore)
    {
        _tokenStore = tokenStore;
        _client = new SteamClient();
        _callbackManager = new CallbackManager(_client);
        _steamUser = _client.GetHandler<SteamUser>()
                     ?? throw new InvalidOperationException("SteamUser handler 不可用。");
        _steamApps = _client.GetHandler<SteamApps>()
                     ?? throw new InvalidOperationException("SteamApps handler 不可用。");
        _steamContent = _client.GetHandler<SteamContent>()
                        ?? throw new InvalidOperationException("SteamContent handler 不可用。");

        _subscriptions.Add(_callbackManager.Subscribe<SteamClient.ConnectedCallback>(_ => OnConnected()));
        _subscriptions.Add(_callbackManager.Subscribe<SteamClient.DisconnectedCallback>(OnDisconnected));
        _subscriptions.Add(_callbackManager.Subscribe<SteamUser.LoggedOnCallback>(OnLoggedOn));
        _subscriptions.Add(_callbackManager.Subscribe<SteamApps.LicenseListCallback>(OnLicenseList));
        _callbackLoop = Task.Run(() => RunCallbackLoop(_lifetime.Token));
    }

    public SteamSessionSnapshot Snapshot { get; private set; } = new(
        SteamSessionState.SignedOut,
        "",
        false,
        "未登录");

    public event EventHandler<SteamSessionSnapshot>? SessionChanged;
    public event EventHandler<QrLoginChallenge>? QrChallengeChanged;

    internal SteamClient Client => _client;
    internal SteamApps SteamApps => _steamApps;
    internal SteamContent SteamContent => _steamContent;
    internal uint CellId => _cellId;

    public async Task<bool> TryRestoreSessionAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var credential = await _tokenStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (credential is null)
        {
            return false;
        }

        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _activeCredential = credential;
            try
            {
                await ConnectAndLogOnAsync(credential, cancellationToken).ConfigureAwait(false);
                return Snapshot.State is SteamSessionState.SignedIn or SteamSessionState.LicenseMissing;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                UpdateSnapshot(
                    SteamSessionState.Reconnecting,
                    credential.AccountName,
                    false,
                    "Steam 自动登录暂时中断，正在重试...");
                StartReconnect(credential);
                return false;
            }
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public async Task SignInWithQrAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);
            UpdateSnapshot(SteamSessionState.WaitingForQrScan, "", false, "请使用 Steam 手机应用扫码确认登录。");

            var authSession = await _client.Authentication.BeginAuthSessionViaQRAsync(new AuthSessionDetails
            {
                IsPersistentSession = true,
                PlatformType = EAuthTokenPlatformType.k_EAuthTokenPlatformType_SteamClient,
                ClientOSType = EOSType.Win11,
                WebsiteID = "Client",
                DeviceFriendlyName = WallpaperConstants.AppName
            }).WaitAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);

            using var qrRefreshCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var refreshTask = PublishQrChangesAsync(authSession, qrRefreshCancellation.Token);
            AuthPollResult result;
            try
            {
                result = await authSession.PollingWaitForResultAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                qrRefreshCancellation.Cancel();
                await IgnoreCancellationAsync(refreshTask).ConfigureAwait(false);
            }

            var credential = new StoredSteamCredential(result.AccountName, result.RefreshToken);
            _activeCredential = credential;
            await _tokenStore.SaveAsync(credential, cancellationToken).ConfigureAwait(false);
            await LogOnAsync(credential, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            UpdateSnapshot(SteamSessionState.SignedOut, "", false, "已取消扫码登录。");
            throw;
        }
        catch (Exception exception)
        {
            UpdateSnapshot(SteamSessionState.Failed, "", false, FriendlyAuthenticationError(exception));
            throw;
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public async Task SignOutAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _activeCredential = null;
            _intentionalDisconnect = true;
            if (_connected)
            {
                _steamUser.LogOff();
                _client.Disconnect();
            }

            _connected = false;
            await _tokenStore.DeleteAsync(cancellationToken).ConfigureAwait(false);
            UpdateSnapshot(SteamSessionState.SignedOut, "", false, "已退出登录");
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _intentionalDisconnect = true;
        _lifetime.Cancel();
        if (_connected)
        {
            _client.Disconnect();
        }

        Task? reconnectTask;
        lock (_reconnectSync)
        {
            reconnectTask = _reconnectTask;
        }

        // Reconnect owns the operation gate and Steam handlers. Wait for it before
        // disposing those objects so shutdown cannot race a delayed retry.
        if (reconnectTask is not null)
        {
            await IgnoreCancellationAsync(reconnectTask).ConfigureAwait(false);
        }

        await IgnoreCancellationAsync(_callbackLoop).ConfigureAwait(false);
        foreach (var subscription in _subscriptions)
        {
            subscription.Dispose();
        }

        _operationGate.Dispose();
        _lifetime.Dispose();
    }

    private async Task ConnectAndLogOnAsync(
        StoredSteamCredential credential,
        CancellationToken cancellationToken)
    {
        await EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);
        await LogOnAsync(credential, cancellationToken).ConfigureAwait(false);
    }

    private async Task EnsureConnectedAsync(CancellationToken cancellationToken)
    {
        if (_connected)
        {
            return;
        }

        UpdateSnapshot(SteamSessionState.Connecting, Snapshot.AccountName, false, "正在连接 Steam...");
        _intentionalDisconnect = false;
        _connectedCompletion = NewCompletion<bool>();
        _client.Connect();
        await _connectedCompletion.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
    }

    private async Task LogOnAsync(StoredSteamCredential credential, CancellationToken cancellationToken)
    {
        UpdateSnapshot(SteamSessionState.SigningIn, credential.AccountName, false, "正在验证 Steam 账号...");
        _loggedOnCompletion = NewCompletion<SteamUser.LoggedOnCallback>();
        _licenseCompletion = NewCompletion<SteamApps.LicenseListCallback>();
        _steamUser.LogOn(new SteamUser.LogOnDetails
        {
            Username = credential.AccountName,
            AccessToken = credential.RefreshToken,
            ShouldRememberPassword = true,
            LoginID = _loginId,
            ClientOSType = EOSType.Win11,
            MachineName = WallpaperConstants.AppName
        });

        var loggedOn = await _loggedOnCompletion.Task
            .WaitAsync(TimeSpan.FromSeconds(45), cancellationToken)
            .ConfigureAwait(false);
        if (loggedOn.Result != EResult.OK)
        {
            throw new AuthenticationException($"Steam 登录失败: {loggedOn.Result}");
        }

        _cellId = loggedOn.CellID;
        await _licenseCompletion.Task
            .WaitAsync(TimeSpan.FromSeconds(30), cancellationToken)
            .ConfigureAwait(false);
        var ownsApp = await ValidateOwnershipAsync(cancellationToken).ConfigureAwait(false);
        UpdateSnapshot(
            ownsApp ? SteamSessionState.SignedIn : SteamSessionState.LicenseMissing,
            credential.AccountName,
            ownsApp,
            ownsApp ? "Steam 已连接" : "此账号未拥有 Wallpaper Engine，浏览仍可使用，但不能下载。");
    }

    private async Task<bool> ValidateOwnershipAsync(CancellationToken cancellationToken)
    {
        var ticket = await _steamApps.GetAppOwnershipTicket(WallpaperConstants.AppId)
            .ToTask()
            .WaitAsync(TimeSpan.FromSeconds(30), cancellationToken)
            .ConfigureAwait(false);
        return ticket.Result == EResult.OK && ticket.Ticket is { Length: > 0 };
    }

    private async Task PublishQrChangesAsync(QrAuthSession session, CancellationToken cancellationToken)
    {
        string? previous = null;
        while (!cancellationToken.IsCancellationRequested)
        {
            var current = session.ChallengeURL;
            if (!string.Equals(previous, current, StringComparison.Ordinal) &&
                Uri.TryCreate(current, UriKind.Absolute, out var uri))
            {
                previous = current;
                QrChallengeChanged?.Invoke(this, new QrLoginChallenge(uri, DateTimeOffset.UtcNow));
            }

            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
        }
    }

    private void RunCallbackLoop(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            _callbackManager.RunWaitCallbacks(TimeSpan.FromMilliseconds(500));
        }
    }

    private void OnConnected()
    {
        _connected = true;
        _connectedCompletion?.TrySetResult(true);
    }

    private void OnDisconnected(SteamClient.DisconnectedCallback callback)
    {
        _connected = false;
        var exception = new IOException("Steam 连接已断开。");
        _connectedCompletion?.TrySetException(exception);
        _loggedOnCompletion?.TrySetException(exception);
        _licenseCompletion?.TrySetException(exception);
        if (_intentionalDisconnect || callback.UserInitiated || _disposed)
        {
            return;
        }

        var credential = _activeCredential;
        if (credential is null)
        {
            UpdateSnapshot(SteamSessionState.SignedOut, "", false, "Steam 连接已断开。");
            return;
        }

        UpdateSnapshot(SteamSessionState.Reconnecting, credential.AccountName, false, "Steam 连接中断，正在重连...");
        StartReconnect(credential);
    }

    private void OnLoggedOn(SteamUser.LoggedOnCallback callback) =>
        _loggedOnCompletion?.TrySetResult(callback);

    private void OnLicenseList(SteamApps.LicenseListCallback callback) =>
        _licenseCompletion?.TrySetResult(callback);

    private async Task ReconnectAsync(StoredSteamCredential credential, CancellationToken cancellationToken)
    {
        Exception? lastException = null;
        foreach (var delay in new[] { 1, 3, 10 })
        {
            try
            {
                if (_disposed || _intentionalDisconnect || _activeCredential != credential)
                {
                    return;
                }

                await Task.Delay(TimeSpan.FromSeconds(delay), cancellationToken).ConfigureAwait(false);
                await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (_disposed || _intentionalDisconnect || _activeCredential != credential)
                    {
                        return;
                    }

                    if (_connected)
                    {
                        await LogOnAsync(credential, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await ConnectAndLogOnAsync(credential, cancellationToken).ConfigureAwait(false);
                    }

                    return;
                }
                finally
                {
                    _operationGate.Release();
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception exception)
            {
                lastException = exception;
                // Try the next bounded reconnect delay.
            }
        }

        if (!_disposed && !_intentionalDisconnect && _activeCredential == credential)
        {
            UpdateSnapshot(
                SteamSessionState.Failed,
                credential.AccountName,
                false,
                FriendlyReconnectError(lastException));
        }
    }

    private void StartReconnect(StoredSteamCredential credential)
    {
        lock (_reconnectSync)
        {
            if (_disposed || _intentionalDisconnect || _reconnectTask is { IsCompleted: false })
            {
                return;
            }

            _reconnectTask = Task.Run(() => ReconnectAsync(credential, _lifetime.Token));
        }
    }

    private void UpdateSnapshot(SteamSessionState state, string account, bool ownsApp, string message)
    {
        Snapshot = new SteamSessionSnapshot(state, account, ownsApp, message);
        SessionChanged?.Invoke(this, Snapshot);
    }

    private static TaskCompletionSource<T> NewCompletion<T>() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task IgnoreCancellationAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static string FriendlyAuthenticationError(Exception exception) => exception switch
    {
        TimeoutException => "连接 Steam 超时，请稍后重试。",
        AuthenticationException => exception.Message,
        HttpRequestException => "Steam 登录服务暂时不可用。",
        _ => "Steam 登录失败，请重新扫码。"
    };

    private static string FriendlyReconnectError(Exception? exception) => exception switch
    {
        AuthenticationException => $"{exception.Message} 登录信息已保留，可重新启动或扫码登录。",
        TimeoutException => "Steam 自动登录超时，登录信息已保留，请点击重新连接。",
        IOException => "Steam 连接已中断，登录信息已保留，请点击重新连接。",
        HttpRequestException => "Steam 登录服务暂时不可用，登录信息已保留。",
        _ => "无法重新连接 Steam，登录信息已保留，可重新启动或扫码登录。"
    };

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
