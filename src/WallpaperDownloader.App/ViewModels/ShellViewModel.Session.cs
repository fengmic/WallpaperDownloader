using CommunityToolkit.Mvvm.Input;
using WallpaperDownloader.Core.Models;

namespace WallpaperDownloader.App.ViewModels;

public partial class ShellViewModel
{
    public event EventHandler? SettingsRequested;

    public string DownloadAction => CanDownload
        ? string.IsNullOrWhiteSpace(DownloadRoot) ? "选择下载目录" : "加入下载队列"
        : IsSessionBusy ? "等待 Steam 授权…"
        : CanRetrySession ? "重新连接 Steam"
        : IsSignedIn ? "查看账号许可" : "前往扫码登录";

    public bool CanRequestDownload => !IsSessionBusy;
    public bool NeedsAuthorization => !CanDownload;
    public bool SessionWarning => !CanDownload && !IsSessionBusy;

    [RelayCommand]
    private void OpenSettings() => SettingsRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private async Task ResolveSessionAsync()
    {
        if (CanRetrySession)
        {
            await RetrySessionCommand.ExecuteAsync(null);
        }
        else if (!IsSessionBusy)
        {
            OpenSettings();
        }
    }

    partial void OnDownloadRootChanged(string value) => OnPropertyChanged(nameof(DownloadAction));

    [RelayCommand]
    private void RequestSignIn() => SignInRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private async Task RetrySessionAsync()
    {
        try
        {
            await _services.SessionService.TryRestoreSessionAsync();
        }
        catch (Exception exception)
        {
            StatusMessage = exception.Message;
        }

        UpdateSession(_services.SessionService.Snapshot);
    }

    [RelayCommand]
    private async Task SignOutAsync()
    {
        try
        {
            await _services.SessionService.SignOutAsync();
            StatusMessage = "已退出 Steam 账号。";
        }
        catch (Exception exception)
        {
            RequestNotification("退出账号失败", exception.Message, AppNotificationKind.Error);
        }
    }

    private void OnSessionChanged(object? sender, SteamSessionSnapshot snapshot) =>
        OnUi(() => UpdateSession(snapshot));

    private void UpdateSession(SteamSessionSnapshot snapshot)
    {
        SessionStatus = snapshot.Message;
        SessionMenuText = snapshot.State switch
        {
            SteamSessionState.SignedIn => "Steam 已连接",
            SteamSessionState.LicenseMissing => "账号缺少许可",
            SteamSessionState.Connecting or SteamSessionState.Reconnecting => "Steam 连接中",
            SteamSessionState.WaitingForQrScan or SteamSessionState.SigningIn => "等待 Steam 登录",
            SteamSessionState.Failed => "Steam 连接失败",
            _ => "Steam 未登录"
        };
        AccountName = snapshot.AccountName;
        CanDownload = snapshot.State == SteamSessionState.SignedIn && snapshot.OwnsWallpaperEngine;
        IsSignedIn = snapshot.State is SteamSessionState.SignedIn or SteamSessionState.LicenseMissing;
        IsSessionBusy = snapshot.State is SteamSessionState.Connecting or
            SteamSessionState.WaitingForQrScan or
            SteamSessionState.SigningIn or
            SteamSessionState.Reconnecting;
        CanRetrySession = snapshot.State == SteamSessionState.Failed &&
            !string.IsNullOrWhiteSpace(snapshot.AccountName);
        CanStartSignIn = snapshot.State == SteamSessionState.SignedOut ||
            snapshot.State == SteamSessionState.Failed && string.IsNullOrWhiteSpace(snapshot.AccountName);
        OnPropertyChanged(nameof(DownloadAction));
        OnPropertyChanged(nameof(CanRequestDownload));
        OnPropertyChanged(nameof(NeedsAuthorization));
        OnPropertyChanged(nameof(SessionWarning));
    }
}
