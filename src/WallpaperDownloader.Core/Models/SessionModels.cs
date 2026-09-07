namespace WallpaperDownloader.Core.Models;

public enum SteamSessionState
{
    SignedOut,
    Connecting,
    WaitingForQrScan,
    SigningIn,
    SignedIn,
    LicenseMissing,
    Reconnecting,
    Failed
}

public sealed record QrLoginChallenge(Uri ChallengeUri, DateTimeOffset CreatedAt);

public sealed record SteamSessionSnapshot(
    SteamSessionState State,
    string AccountName,
    bool OwnsWallpaperEngine,
    string Message);
