using WallpaperDownloader.Core.Models;

namespace WallpaperDownloader.Core.Storage;

public sealed class AppSettingsStore(AtomicJsonStore<AppSettings> store, AppSettings initial)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public AppSettings Current { get; private set; } = initial;

    public async Task UpdateAsync(Func<AppSettings, AppSettings> update)
    {
        // Serialize the whole read/modify/write so concurrent filter and settings saves merge.
        await _gate.WaitAsync();
        try
        {
            var next = update(Current);
            await store.SaveAsync(next);
            Current = next;
        }
        finally
        {
            _gate.Release();
        }
    }
}
