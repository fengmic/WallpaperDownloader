using System.Text.Json;

namespace WallpaperDownloader.Core.Storage;

public sealed class AtomicJsonStore<T>(string path, Func<T> defaultFactory, bool keepBackup = true)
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
        var temporaryPath = $"{Path}.{Guid.NewGuid():N}.tmp";
        try
        {
            var directory = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var backupPath = Path + ".bak";
            await using (var stream = new FileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             4096,
                             FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await JsonSerializer.SerializeAsync(stream, value, JsonOptions, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(Path))
            {
                File.Replace(temporaryPath, Path, keepBackup ? backupPath : null, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(temporaryPath, Path);
            }
        }
        finally
        {
            _gate.Release();
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Do not mask the original write failure.
            }
        }
    }

    private async Task<T> LoadCoreAsync(CancellationToken cancellationToken)
    {
        string[] candidates = keepBackup ? [Path, Path + ".bak"] : [Path];
        foreach (var candidate in candidates)
        {
            try
            {
                var value = await DeserializeAsync(candidate, cancellationToken).ConfigureAwait(false);
                if (value is not null)
                {
                    return value;
                }

                PreserveCorruptFile(candidate);
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                // A crash or an earlier recovery may have left only the backup.
            }
            catch (Exception exception) when (exception is JsonException or InvalidDataException)
            {
                PreserveCorruptFile(candidate);
            }
        }

        return defaultFactory();
    }

    private static async Task<T?> DeserializeAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read | FileShare.Delete,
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
