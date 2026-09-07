using System.Text.Json.Serialization;

namespace WallpaperDownloader.Core.Models;

public enum DownloadJobStatus
{
    Queued,
    Resolving,
    Downloading,
    Paused,
    Verifying,
    Completed,
    UpdateAvailable,
    Failed
}

public enum DownloadErrorType
{
    None,
    SessionExpired,
    NotOwned,
    AccessDenied,
    NotFound,
    DiskFull,
    RateLimited,
    Network,
    ChecksumMismatch,
    UnsafePath,
    ManifestChanged,
    UnsupportedContent,
    Unknown
}

public sealed class DownloadJob
{
    public Guid JobId { get; init; } = Guid.NewGuid();
    public ulong PublishedFileId { get; init; }
    public string Title { get; set; } = "";
    public string TargetDirectory { get; set; } = "";
    public ulong HContentFile { get; set; }
    public ulong ManifestId { get; set; }
    public DownloadJobStatus Status { get; set; } = DownloadJobStatus.Queued;
    [JsonIgnore]
    public HashSet<string> CompletedChunks { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("completedChunks")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HashSet<string>? LegacyCompletedChunks
    {
        get => CompletedChunks.Count == 0 ? null : CompletedChunks;
        set => CompletedChunks = value is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(value, StringComparer.OrdinalIgnoreCase);
    }
    [JsonIgnore]
    public HashSet<int> CompletedChunkIndices { get; set; } = [];

    [JsonPropertyName("completedChunkRanges")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CompletedChunkRanges
    {
        get => CompletedChunkIndices.Count == 0 ? null : ChunkRangeCodec.Encode(CompletedChunkIndices);
        set => CompletedChunkIndices = ChunkRangeCodec.Decode(value);
    }
    public long BytesDownloaded { get; set; }
    public long TotalBytes { get; set; }
    public DownloadErrorType ErrorType { get; set; }
    public string ErrorMessage { get; set; } = "";
    public int RetryCount { get; set; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public double Progress => TotalBytes <= 0
        ? 0
        : Math.Clamp(BytesDownloaded / (double)TotalBytes * 100, 0, 100);
}

public sealed record DownloadProgress(
    Guid JobId,
    DownloadJobStatus Status,
    long BytesDownloaded,
    long TotalBytes,
    string CurrentFile)
{
    public double Percentage => TotalBytes <= 0
        ? 0
        : Math.Clamp(BytesDownloaded / (double)TotalBytes * 100, 0, 100);
}

public sealed record DownloadResult(
    string ProjectDirectory,
    ulong ManifestId,
    long BytesWritten,
    bool WasUpdate);

public sealed record ManifestChunk(
    string Id,
    uint Checksum,
    long Offset,
    int CompressedLength,
    int UncompressedLength);

public sealed record ManifestFile(
    string Path,
    long Size,
    string Sha1,
    IReadOnlyList<ManifestChunk> Chunks);

public sealed record ContentManifest(
    uint DepotId,
    ulong ManifestId,
    ulong HContentFile,
    IReadOnlyList<ManifestFile> Files)
{
    public long TotalSize => Files.Sum(file => file.Size);
}
