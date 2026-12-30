using System.Collections.Concurrent;
using System.Security.Cryptography;
using WallpaperDownloader.Core.Models;
using WallpaperDownloader.Core.Security;
using WallpaperDownloader.Core.Services;

namespace WallpaperDownloader.Tests;

public sealed class WorkshopDownloadTests
{
    [Fact]
    public async Task DownloadAsync_AssemblesOutOfOrderChunksAndVerifiesFile()
    {
        using var temporary = new TempDirectory();
        var bytes = Enumerable.Range(0, 32_000).Select(index => (byte)(index % 251)).ToArray();
        var manifest = BuildManifest(100, ("assets/data.bin", bytes, 4096));
        var client = new FakeContentClient(manifest) { DelayOutOfOrder = true };
        var service = new WorkshopDownloadService(client);
        var job = CreateJob(temporary.Path, 42);

        var result = await service.DownloadAsync(job, CreateItem(42, 100), 4);

        Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(result.ProjectDirectory, "assets", "data.bin")));
        Assert.Equal(DownloadJobStatus.Completed, job.Status);
        Assert.Equal(job.TotalBytes, job.BytesDownloaded);
        Assert.Equal(manifest.Files[0].Chunks.Count, job.CompletedChunkIndices.Count);
        Assert.Empty(job.CompletedChunks);
    }

    [Fact]
    public async Task DownloadAsync_UsesChunkConcurrencyAcrossMultipleSmallFiles()
    {
        using var temporary = new TempDirectory();
        var files = Enumerable.Range(0, 8)
            .Select(index => (
                $"assets/file-{index}.bin",
                Enumerable.Repeat((byte)(index + 1), 2048).ToArray(),
                2048))
            .ToArray();
        var manifest = BuildManifest(106, files);
        var client = new FakeContentClient(manifest)
        {
            ArtificialDelay = TimeSpan.FromMilliseconds(40)
        };
        var service = new WorkshopDownloadService(client);
        var job = CreateJob(temporary.Path, 47);

        await service.DownloadAsync(job, CreateItem(47, 106), 4);

        Assert.True(client.MaximumConcurrentDownloads >= 3);
        foreach (var file in files)
        {
            Assert.Equal(
                file.Item2,
                await File.ReadAllBytesAsync(Path.Combine(job.TargetDirectory, file.Item1.Replace('/', Path.DirectorySeparatorChar))));
        }
    }

    [Fact]
    public async Task DownloadAsync_ChecksumFailureDoesNotCommitProject()
    {
        using var temporary = new TempDirectory();
        var bytes = Enumerable.Range(0, 1024).Select(index => (byte)index).ToArray();
        var manifest = BuildManifest(101, ("data.bin", bytes, 512));
        var client = new FakeContentClient(manifest)
        {
            CorruptChunkId = manifest.Files[0].Chunks[0].Id
        };
        var service = new WorkshopDownloadService(client);
        var job = CreateJob(temporary.Path, 43);

        var exception = await Assert.ThrowsAsync<DownloadException>(() =>
            service.DownloadAsync(job, CreateItem(43, 101), 1));

        Assert.Equal(DownloadErrorType.ChecksumMismatch, exception.ErrorType);
        Assert.False(Directory.Exists(job.TargetDirectory));
    }

    [Fact]
    public async Task DownloadAsync_RejectsManifestPathTraversal()
    {
        using var temporary = new TempDirectory();
        var bytes = new byte[] { 1, 2, 3, 4 };
        var manifest = BuildManifest(102, ("../escape.bin", bytes, 4));
        var service = new WorkshopDownloadService(new FakeContentClient(manifest));
        var job = CreateJob(temporary.Path, 44);

        var exception = await Assert.ThrowsAsync<DownloadException>(() =>
            service.DownloadAsync(job, CreateItem(44, 102), 1));

        Assert.Equal(DownloadErrorType.UnsafePath, exception.ErrorType);
        Assert.False(File.Exists(Path.Combine(temporary.Path, "escape.bin")));
    }

    [Theory]
    [InlineData("assets/file.bin", "assets/FILE.bin")]
    [InlineData("assets/file.bin", "assets/file.bin/child.dat")]
    public async Task DownloadAsync_RejectsNormalizedManifestPathConflicts(string first, string second)
    {
        using var temporary = new TempDirectory();
        var manifest = BuildManifest(
            109,
            (first, new byte[] { 1, 2 }, 2),
            (second, new byte[] { 3, 4 }, 2));
        var service = new WorkshopDownloadService(new FakeContentClient(manifest));
        var job = CreateJob(temporary.Path, 49);

        var exception = await Assert.ThrowsAsync<DownloadException>(() =>
            service.DownloadAsync(job, CreateItem(49, 109), 1));

        Assert.Equal(DownloadErrorType.UnsafePath, exception.ErrorType);
    }

    [Fact]
    public async Task DownloadAsync_ContinuesAfterInterruptionWithoutRepeatingCompletedChunk()
    {
        using var temporary = new TempDirectory();
        var bytes = Enumerable.Range(0, 3000).Select(index => (byte)(index % 239)).ToArray();
        var manifest = BuildManifest(103, ("resume.bin", bytes, 1000));
        using var firstCancellation = new CancellationTokenSource();
        var client = new FakeContentClient(manifest)
        {
            CancelOnInvocation = 2,
            CancelAction = firstCancellation.Cancel
        };
        var service = new WorkshopDownloadService(client);
        var job = CreateJob(temporary.Path, 45);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.DownloadAsync(job, CreateItem(45, 103), 1, cancellationToken: firstCancellation.Token));
        var firstChunk = manifest.Files[0].Chunks[0];
        Assert.Contains(0, job.CompletedChunkIndices);
        Assert.Empty(job.CompletedChunks);
        Assert.Equal(1, client.DownloadCounts[firstChunk.Id]);

        client.CancelOnInvocation = null;
        client.CancelAction = null;
        await service.DownloadAsync(job, CreateItem(45, 103), 1);

        Assert.Equal(1, client.DownloadCounts[firstChunk.Id]);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(job.TargetDirectory, "resume.bin")));
    }

    [Fact]
    public async Task DownloadAsync_UpdateReusesFilesWithMatchingHash()
    {
        using var temporary = new TempDirectory();
        var unchanged = Enumerable.Repeat((byte)7, 2048).ToArray();
        var oldChanged = Enumerable.Repeat((byte)8, 1024).ToArray();
        var newChanged = Enumerable.Repeat((byte)9, 1024).ToArray();
        var firstManifest = BuildManifest(
            104,
            ("unchanged.bin", unchanged, 1024),
            ("changed.bin", oldChanged, 512));
        var client = new FakeContentClient(firstManifest);
        var service = new WorkshopDownloadService(client);
        var job = CreateJob(temporary.Path, 46);
        await service.DownloadAsync(job, CreateItem(46, 104), 2);
        var unchangedChunkIds = firstManifest.Files[0].Chunks.Select(chunk => chunk.Id).ToArray();
        var countsBeforeUpdate = unchangedChunkIds.Distinct().ToDictionary(id => id, id => client.DownloadCounts[id]);

        var secondManifest = BuildManifest(
            105,
            ("unchanged.bin", unchanged, 1024),
            ("changed.bin", newChanged, 512));
        client.SetManifest(secondManifest);
        var result = await service.DownloadAsync(job, CreateItem(46, 105), 2);

        Assert.True(result.WasUpdate);
        Assert.Equal(newChanged, await File.ReadAllBytesAsync(Path.Combine(job.TargetDirectory, "changed.bin")));
        foreach (var chunkId in unchangedChunkIds)
        {
            Assert.Equal(countsBeforeUpdate[chunkId], client.DownloadCounts[chunkId]);
        }

        var hashIndexPath = Path.Combine(
            temporary.Path,
            "downloads",
            ".wallpaper-downloader",
            "46",
            "file-hashes.json");
        Assert.True(File.Exists(hashIndexPath));
        Assert.Contains("unchanged.bin", await File.ReadAllTextAsync(hashIndexPath));
    }

    [Fact]
    public async Task DownloadAsync_FailedUpdateKeepsPreviouslyCommittedProject()
    {
        using var temporary = new TempDirectory();
        var oldBytes = Enumerable.Repeat((byte)3, 1024).ToArray();
        var newBytes = Enumerable.Repeat((byte)9, 1024).ToArray();
        var firstManifest = BuildManifest(201, ("data.bin", oldBytes, 512));
        var client = new FakeContentClient(firstManifest);
        var service = new WorkshopDownloadService(client);
        var job = CreateJob(temporary.Path, 51);
        await service.DownloadAsync(job, CreateItem(51, 201), 1);

        var secondManifest = BuildManifest(202, ("data.bin", newBytes, 512));
        client.SetManifest(secondManifest);
        client.CorruptChunkId = secondManifest.Files[0].Chunks[0].Id;

        await Assert.ThrowsAsync<DownloadException>(() =>
            service.DownloadAsync(job, CreateItem(51, 202), 1));

        Assert.Equal(oldBytes, await File.ReadAllBytesAsync(Path.Combine(job.TargetDirectory, "data.bin")));
        Assert.False(Directory.Exists(job.TargetDirectory + ".old"));
    }

    [Fact]
    public async Task CancelAfterUpdate_PreservesBackupWithPersonalFiles()
    {
        using var temp = new TempDirectory();
        var client = new FakeContentClient(BuildManifest(301, ("data.bin", new byte[] { 1 }, 1)));
        var service = new WorkshopDownloadService(client);
        var job = CreateJob(temp.Path, 70);
        await service.DownloadAsync(job, CreateItem(70, 301), 1);
        await File.WriteAllTextAsync(Path.Combine(job.TargetDirectory, "notes.txt"), "keep");
        client.SetManifest(BuildManifest(302, ("data.bin", new byte[] { 2 }, 1)));
        await service.DownloadAsync(job, CreateItem(70, 302), 1);
        var parent = Path.Combine(temp.Path, "downloads", ".wallpaper-downloader", "70");
        Directory.CreateDirectory(Path.Combine(parent, "303"));

        await service.RemoveStagingAsync(job);

        Assert.False(Directory.Exists(Path.Combine(parent, "303")));
        var backup = Assert.Single(Directory.GetDirectories(parent, "backup-*"));
        Assert.Equal("keep", await File.ReadAllTextAsync(Path.Combine(backup, "notes.txt")));
        Assert.True(File.Exists(Path.Combine(parent, "file-hashes.json")));
    }

    [Fact]
    public async Task DownloadAsync_RejectsUnlistedStagingFilesBeforeWriting()
    {
        using var temp = new TempDirectory();
        var client = new FakeContentClient(BuildManifest(304, ("data.bin", new byte[] { 1 }, 1)));
        var job = CreateJob(temp.Path, 71);
        var stage = Directory.CreateDirectory(Path.Combine(temp.Path, "downloads", ".wallpaper-downloader", "71", "304"));
        await File.WriteAllTextAsync(Path.Combine(stage.FullName, "extra.txt"), "unexpected");
        var error = await Assert.ThrowsAsync<DownloadException>(() =>
            new WorkshopDownloadService(client).DownloadAsync(job, CreateItem(71, 304), 1));

        Assert.Equal(DownloadErrorType.UnsafePath, error.ErrorType);
        Assert.Empty(client.DownloadCounts);
        Assert.Equal(1, client.Releases);
        Assert.False(Directory.Exists(job.TargetDirectory));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task DownloadAsync_RejectsOverlapsAndGaps(int secondOffset)
    {
        using var temp = new TempDirectory();
        var manifest = BuildManifest(305, ("data.bin", new byte[] { 1, 2, 3 }, 1));
        var file = manifest.Files.Single();
        var chunks = file.Chunks.ToArray();
        chunks[1] = chunks[1] with { Offset = secondOffset };
        var client = new FakeContentClient(manifest with { Files = [file with { Chunks = chunks }] });
        var error = await Assert.ThrowsAsync<DownloadException>(() =>
            new WorkshopDownloadService(client).DownloadAsync(CreateJob(temp.Path, 72), CreateItem(72, 305), 1));
        Assert.Equal(DownloadErrorType.UnsupportedContent, error.ErrorType);
        Assert.Empty(client.DownloadCounts);
        Assert.Equal(1, client.Releases);
    }

    [Fact]
    public async Task DownloadAsync_ReusesSameManifestWithoutRequestingChunksAgain()
    {
        using var temp = new TempDirectory();
        var client = new FakeContentClient(BuildManifest(307, ("data.bin", new byte[] { 2, 3 }, 1)));
        var job = CreateJob(temp.Path, 73);
        var service = new WorkshopDownloadService(client);
        await service.DownloadAsync(job, CreateItem(73, 307), 1);
        await service.DownloadAsync(job, CreateItem(73, 307), 1);
        Assert.Equal(2, client.DownloadCounts.Values.Sum());
        Assert.Equal(2, client.Releases);
        Assert.Equal(2, job.BytesDownloaded);
    }

    private static DownloadJob CreateJob(string root, ulong id) => new()
    {
        PublishedFileId = id,
        Title = "test",
        TargetDirectory = Path.Combine(root, "downloads", id.ToString())
    };

    private static WallpaperItem CreateItem(ulong id, ulong content) => new()
    {
        PublishedFileId = id,
        HContentFile = content,
        Title = "test"
    };

    private static ContentManifest BuildManifest(
        ulong manifestId,
        params (string Path, byte[] Bytes, int ChunkSize)[] sourceFiles)
    {
        var files = sourceFiles.Select(source =>
        {
            SourceRegistry.Add(manifestId, source.Path, source.Bytes);
            var chunks = new List<ManifestChunk>();
            for (var offset = 0; offset < source.Bytes.Length; offset += source.ChunkSize)
            {
                var size = Math.Min(source.ChunkSize, source.Bytes.Length - offset);
                var data = source.Bytes.AsSpan(offset, size);
                var id = Convert.ToHexString(SHA1.HashData(data));
                chunks.Add(new ManifestChunk(id, Adler32.Compute(data), offset, size, size));
            }

            return new ManifestFile(
                source.Path,
                source.Bytes.Length,
                Convert.ToHexString(SHA1.HashData(source.Bytes)),
                chunks);
        }).ToArray();
        return new ContentManifest(431960, manifestId, manifestId, files);
    }

    private sealed class FakeContentClient : IContentClient
    {
        private ContentManifest _manifest = null!;
        private readonly ConcurrentDictionary<string, byte[]> _chunks = new();
        private int _invocations;
        private int _activeDownloads;
        private int _maximumConcurrentDownloads;

        public FakeContentClient(ContentManifest manifest) => SetManifest(manifest);

        public int Releases { get; private set; }
        public void ReleaseManifest(ulong manifestId) => Releases++;

        public bool DelayOutOfOrder { get; init; }
        public string? CorruptChunkId { get; set; }
        public int? CancelOnInvocation { get; set; }
        public Action? CancelAction { get; set; }
        public TimeSpan ArtificialDelay { get; init; }
        public int MaximumConcurrentDownloads => Volatile.Read(ref _maximumConcurrentDownloads);
        public ConcurrentDictionary<string, int> DownloadCounts { get; } = new();

        public void SetManifest(ContentManifest manifest)
        {
            _manifest = manifest;
            foreach (var file in manifest.Files)
            {
                foreach (var chunk in file.Chunks)
                {
                    var fullFile = GetSourceBytes(manifest, file.Path);
                    _chunks[chunk.Id] = fullFile.AsSpan((int)chunk.Offset, chunk.UncompressedLength).ToArray();
                }
            }
        }

        public Task<ContentManifest> ResolveManifestAsync(
            WallpaperItem item,
            CancellationToken cancellationToken = default) => Task.FromResult(_manifest);

        public async Task<int> DownloadChunkAsync(
            ContentManifest manifest,
            ManifestChunk chunk,
            byte[] destination,
            CancellationToken cancellationToken = default)
        {
            var invocation = Interlocked.Increment(ref _invocations);
            var active = Interlocked.Increment(ref _activeDownloads);
            UpdateMaximum(ref _maximumConcurrentDownloads, active);
            DownloadCounts.AddOrUpdate(chunk.Id, 1, (_, count) => count + 1);
            try
            {
                if (CancelOnInvocation == invocation)
                {
                    CancelAction?.Invoke();
                    cancellationToken.ThrowIfCancellationRequested();
                }

                if (ArtificialDelay > TimeSpan.Zero)
                {
                    await Task.Delay(ArtificialDelay, cancellationToken);
                }

                if (DelayOutOfOrder)
                {
                    await Task.Delay((int)(20 - chunk.Offset % 20), cancellationToken);
                }

                var data = _chunks[chunk.Id].ToArray();
                if (chunk.Id == CorruptChunkId)
                {
                    data[0] ^= 0xFF;
                }

                data.CopyTo(destination, 0);
                return data.Length;
            }
            finally
            {
                Interlocked.Decrement(ref _activeDownloads);
            }
        }

        private static void UpdateMaximum(ref int maximum, int candidate)
        {
            var current = Volatile.Read(ref maximum);
            while (candidate > current)
            {
                var observed = Interlocked.CompareExchange(ref maximum, candidate, current);
                if (observed == current)
                {
                    return;
                }

                current = observed;
            }
        }

        private static byte[] GetSourceBytes(ContentManifest manifest, string path)
        {
            return SourceRegistry.Get(manifest.ManifestId, path);
        }
    }

    private static class SourceRegistry
    {
        private static readonly ConcurrentDictionary<(ulong Manifest, string Path), byte[]> Data = new();

        public static void Add(ulong manifest, string path, byte[] data) => Data[(manifest, path)] = data;
        public static byte[] Get(ulong manifest, string path) => Data[(manifest, path)];
    }
}
