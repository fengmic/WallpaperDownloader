using WallpaperDownloader.Core.Models;
using WallpaperDownloader.Core.Security;
using WallpaperDownloader.Core.Storage;

namespace WallpaperDownloader.Core.Services;

internal sealed class LocalFileHashIndex
{
    private const int CurrentVersion = 1;
    private readonly AtomicJsonStore<FileHashIndexDocument> _store;
    private Dictionary<string, FileHashIndexEntry> _entries;
    private bool _changed;

    private LocalFileHashIndex(
        AtomicJsonStore<FileHashIndexDocument> store,
        FileHashIndexDocument document)
    {
        _store = store;
        _entries = document.Version == CurrentVersion
            ? new Dictionary<string, FileHashIndexEntry>(
                document.Files ?? [],
                StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, FileHashIndexEntry>(StringComparer.OrdinalIgnoreCase);
        _changed = document.Version != CurrentVersion;
    }

    public static async Task<LocalFileHashIndex> LoadAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        var store = new AtomicJsonStore<FileHashIndexDocument>(
            path,
            () => new FileHashIndexDocument());
        var document = await store.LoadAsync(cancellationToken).ConfigureAwait(false);
        return new LocalFileHashIndex(store, document);
    }

    public bool TryGetHash(string manifestPath, FileInfo file, out string sha1)
    {
        var key = NormalizePath(manifestPath);
        if (_entries.TryGetValue(key, out var entry) &&
            entry.Length == file.Length &&
            entry.LastWriteTimeUtcTicks == file.LastWriteTimeUtc.Ticks &&
            !string.IsNullOrWhiteSpace(entry.Sha1))
        {
            sha1 = entry.Sha1;
            return true;
        }

        sha1 = "";
        return false;
    }

    public void Set(string manifestPath, FileInfo file, string sha1)
    {
        _entries[NormalizePath(manifestPath)] = new FileHashIndexEntry
        {
            Length = file.Length,
            LastWriteTimeUtcTicks = file.LastWriteTimeUtc.Ticks,
            Sha1 = sha1
        };
        _changed = true;
    }

    public void ReplaceWithManifest(ContentManifest manifest, string projectRoot)
    {
        var replacement = new Dictionary<string, FileHashIndexEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in manifest.Files)
        {
            var path = ManifestPath.ResolveUnderRoot(projectRoot, file.Path);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length != file.Size)
            {
                continue;
            }

            replacement[NormalizePath(file.Path)] = new FileHashIndexEntry
            {
                Length = info.Length,
                LastWriteTimeUtcTicks = info.LastWriteTimeUtc.Ticks,
                Sha1 = file.Sha1
            };
        }

        _entries = replacement;
        _changed = true;
    }

    public async Task SaveIfChangedAsync(CancellationToken cancellationToken = default)
    {
        if (!_changed)
        {
            return;
        }

        await _store.SaveAsync(new FileHashIndexDocument
        {
            Version = CurrentVersion,
            Files = new Dictionary<string, FileHashIndexEntry>(_entries, StringComparer.OrdinalIgnoreCase)
        }, cancellationToken).ConfigureAwait(false);
        _changed = false;
    }

    private static string NormalizePath(string path) => path.Replace('\\', '/');

    internal sealed class FileHashIndexDocument
    {
        public int Version { get; set; } = CurrentVersion;
        public Dictionary<string, FileHashIndexEntry>? Files { get; set; } =
            new(StringComparer.OrdinalIgnoreCase);
    }

    internal sealed class FileHashIndexEntry
    {
        public long Length { get; set; }
        public long LastWriteTimeUtcTicks { get; set; }
        public string Sha1 { get; set; } = "";
    }
}
