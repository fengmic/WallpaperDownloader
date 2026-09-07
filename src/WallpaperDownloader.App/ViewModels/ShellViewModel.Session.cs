using CommunityToolkit.Mvvm.Input;
using WallpaperDownloader.Core.Models;

namespace WallpaperDownloader.App.ViewModels;

public partial class ShellViewModel
{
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
        await _services.SessionService.SignOutAsync();
        StatusMessage = "已退出 Steam 账号。";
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
    }
}
