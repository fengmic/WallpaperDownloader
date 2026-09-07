using System.Text.Json;

namespace WallpaperDownloader.Core.Storage;

public sealed class AtomicJsonStore<T>(string path, Func<T> defaultFactory)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly SemaphoreSlim _gate = new(1, 1);

    public string Path { get; } = path;

    public async Task<T> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(T value, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var directory = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var temporaryPath = Path + ".tmp";
            var backupPath = Path + ".bak";
            await using (var stream = new FileStream(
                             temporaryPath,
                             FileMode.Create,
                             FileAccess.Write,
                             FileShare.None,
                             4096,
                             FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await JsonSerializer.SerializeAsync(stream, value, JsonOptions, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            if (File.Exists(Path))
            {
                File.Replace(temporaryPath, Path, backupPath, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(temporaryPath, Path);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<T> LoadCoreAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(Path))
        {
            return defaultFactory();
        }

        try
        {
            return await DeserializeAsync(Path, cancellationToken).ConfigureAwait(false) ?? defaultFactory();
        }
        catch (Exception exception) when (exception is JsonException or IOException or InvalidDataException)
        {
            PreserveCorruptFile(Path);
            var backupPath = Path + ".bak";
            if (File.Exists(backupPath))
            {
                try
                {
                    return await DeserializeAsync(backupPath, cancellationToken).ConfigureAwait(false) ?? defaultFactory();
                }
                catch (Exception backupException) when (backupException is JsonException or IOException or InvalidDataException)
                {
                    PreserveCorruptFile(backupPath);
                }
            }

            return defaultFactory();
        }
    }

    private static async Task<T?> DeserializeAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken).ConfigureAwait(false);
    }

    private static void PreserveCorruptFile(string path)
    {
        try
        {
            var preservedPath = $"{path}.corrupt-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}";
            File.Move(path, preservedPath, overwrite: false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A damaged settings file must never prevent the application from starting.
        }
    }
}
