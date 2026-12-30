using System.Security.Cryptography;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using WallpaperDownloader.Core.Models;
using WallpaperDownloader.Core.Services;

namespace WallpaperDownloader.Core.Storage;

[SupportedOSPlatform("windows")]
public sealed class DpapiTokenStore(string credentialPath) : ITokenStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("WallpaperDownloader.Steam.RefreshToken.v1");
    private readonly AtomicJsonStore<ProtectedCredential?> _store = new(credentialPath, () => null, keepBackup: false);

    public async Task<StoredSteamCredential?> LoadAsync(CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        var protectedCredential = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (protectedCredential is null || string.IsNullOrWhiteSpace(protectedCredential.AccountName) ||
            string.IsNullOrWhiteSpace(protectedCredential.ProtectedRefreshToken))
        {
            return null;
        }

        try
        {
            var encrypted = Convert.FromBase64String(protectedCredential.ProtectedRefreshToken);
            var clearBytes = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
            try
            {
                return new StoredSteamCredential(
                    protectedCredential.AccountName,
                    Encoding.UTF8.GetString(clearBytes));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(clearBytes);
            }
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or JsonException)
        {
            await DeleteAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }
    }

    public async Task SaveAsync(StoredSteamCredential credential, CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        ArgumentException.ThrowIfNullOrWhiteSpace(credential.AccountName);
        ArgumentException.ThrowIfNullOrWhiteSpace(credential.RefreshToken);
        var clearBytes = Encoding.UTF8.GetBytes(credential.RefreshToken);
        try
        {
            var encrypted = ProtectedData.Protect(clearBytes, Entropy, DataProtectionScope.CurrentUser);
            await _store.SaveAsync(
                new ProtectedCredential(credential.AccountName, Convert.ToBase64String(encrypted)),
                cancellationToken).ConfigureAwait(false);
            File.Delete(_store.Path + ".bak");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clearBytes);
        }
    }

    public Task DeleteAsync(CancellationToken cancellationToken = default)
    {
        if (File.Exists(_store.Path))
        {
            File.Delete(_store.Path);
        }

        if (File.Exists(_store.Path + ".bak"))
        {
            File.Delete(_store.Path + ".bak");
        }

        return Task.CompletedTask;
    }

    private static void EnsureWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Steam 登录令牌仅能使用 Windows DPAPI 保存。");
        }
    }

    private sealed record ProtectedCredential(string AccountName, string ProtectedRefreshToken);
}
