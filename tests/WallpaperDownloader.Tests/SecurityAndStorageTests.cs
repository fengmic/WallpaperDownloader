using System.Text;
using System.Security.Cryptography;
using WallpaperDownloader.Core.Models;
using WallpaperDownloader.Core.Security;
using WallpaperDownloader.Core.Services;
using WallpaperDownloader.Core.Storage;

namespace WallpaperDownloader.Tests;

public sealed class SecurityAndStorageTests
{
    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("folder/../../outside.txt")]
    [InlineData("C:\\Windows\\system.ini")]
    [InlineData("/etc/passwd")]
    [InlineData("folder/./file.txt")]
    [InlineData("assets/CON.png")]
    [InlineData("assets/com1.txt")]
    [InlineData("assets/file.txt:stream")]
    [InlineData("assets/trailing. ")]
    [InlineData("assets/trailing.")]
    public void ManifestPath_RejectsTraversalAndAbsolutePaths(string path)
    {
        using var temporary = new TempDirectory();

        Assert.Throws<InvalidDataException>(() => ManifestPath.ResolveUnderRoot(temporary.Path, path));
    }

    [Fact]
    public void ManifestPath_NormalizesSafeNestedPath()
    {
        using var temporary = new TempDirectory();

        var result = ManifestPath.ResolveUnderRoot(temporary.Path, "assets/images/preview.png");

        Assert.StartsWith(Path.GetFullPath(temporary.Path), result, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(Path.Combine("assets", "images", "preview.png"), result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AtomicJsonStore_UsesBackupAndPreservesCorruptFile()
    {
        using var temporary = new TempDirectory();
        var path = Path.Combine(temporary.Path, "settings.json");
        var store = new AtomicJsonStore<AppSettings>(path, () => new AppSettings());
        await store.SaveAsync(new AppSettings { DownloadRoot = "first" });
        await store.SaveAsync(new AppSettings { DownloadRoot = "second" });
        await File.WriteAllTextAsync(path, "{ broken json");

        var loaded = await store.LoadAsync();

        Assert.Equal("first", loaded.DownloadRoot);
        Assert.NotEmpty(Directory.GetFiles(temporary.Path, "settings.json.corrupt-*"));
    }

    [Fact]
    public async Task AtomicJsonStore_RoundTripsBrowseFilterSelections()
    {
        using var temporary = new TempDirectory();
        var store = new AtomicJsonStore<AppSettings>(
            Path.Combine(temporary.Path, "settings.json"),
            () => new AppSettings());
        var settings = new AppSettings
        {
            BrowseSort = WorkshopSort.MostRecent,
            BrowseTimeRange = WorkshopTimeRange.SixMonths,
            BrowseTypes = [WallpaperType.Scene, WallpaperType.Video],
            BrowseResolutions = ["1920 x 1080", "3840 x 2160"],
            BrowseGenres = ["Anime", "Game"],
            BrowseAgeRatings = [AgeRating.Everyone, AgeRating.Mature],
            LibraryPageSize = 20
        };

        await store.SaveAsync(settings);
        var restored = await store.LoadAsync();

        Assert.Equal(settings.BrowseSort, restored.BrowseSort);
        Assert.Equal(settings.BrowseTimeRange, restored.BrowseTimeRange);
        Assert.Equal(settings.BrowseTypes, restored.BrowseTypes);
        Assert.Equal(settings.BrowseResolutions, restored.BrowseResolutions);
        Assert.Equal(settings.BrowseGenres, restored.BrowseGenres);
        Assert.Equal(settings.BrowseAgeRatings, restored.BrowseAgeRatings);
        Assert.Equal(settings.LibraryPageSize, restored.LibraryPageSize);
    }

    [Fact]
    public void ChunkRangeCodec_RoundTripsCompactRanges()
    {
        var encoded = ChunkRangeCodec.Encode([0, 1, 2, 4, 7, 8]);

        Assert.Equal("0-2,4,7-8", encoded);
        Assert.Equal([0, 1, 2, 4, 7, 8], ChunkRangeCodec.Decode(encoded).Order());
    }

    [Fact]
    public void ChunkRangeCodec_RejectsRangesThatWouldExhaustMemory()
    {
        var encoded = $"0-{ChunkRangeCodec.MaxDecodedIndices}";

        Assert.Throws<InvalidDataException>(() => ChunkRangeCodec.Decode(encoded));
    }

    [Fact]
    public async Task AtomicJsonStore_TreatsInvalidChunkRangesAsCorruptData()
    {
        using var temporary = new TempDirectory();
        var path = Path.Combine(temporary.Path, "queue.json");
        await File.WriteAllTextAsync(
            path,
            $$"""
            [{"publishedFileId":123,"completedChunkRanges":"0-{{ChunkRangeCodec.MaxDecodedIndices}}"}]
            """);
        var store = new AtomicJsonStore<List<DownloadJob>>(path, () => []);

        var loaded = await store.LoadAsync();

        Assert.Empty(loaded);
        Assert.NotEmpty(Directory.GetFiles(temporary.Path, "queue.json.corrupt-*"));
    }

    [Fact]
    public async Task DownloadJob_ReadsLegacyChunksAndWritesCompactRanges()
    {
        using var temporary = new TempDirectory();
        var path = Path.Combine(temporary.Path, "queue.json");
        await File.WriteAllTextAsync(path, """
        [{"publishedFileId":123,"completedChunks":["a|one","b|two"]}]
        """);
        var store = new AtomicJsonStore<List<DownloadJob>>(path, () => []);

        var loaded = Assert.Single(await store.LoadAsync());
        Assert.Equal(2, loaded.CompletedChunks.Count);
        loaded.CompletedChunkIndices = [0, 1, 2, 5];
        await store.SaveAsync([loaded]);
        var json = await File.ReadAllTextAsync(path);

        Assert.Contains("\"completedChunkRanges\": \"0-2,5\"", json);
        Assert.Contains("a|one", json);

        loaded.CompletedChunks.Clear();
        await store.SaveAsync([loaded]);
        json = await File.ReadAllTextAsync(path);
        Assert.DoesNotContain("completedChunks", json);
    }

    [Fact]
    public async Task DpapiTokenStore_RoundTripsAndDeletesCredential()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var temporary = new TempDirectory();
        var path = Path.Combine(temporary.Path, "credential.json");
        var store = new DpapiTokenStore(path);
        var credential = new StoredSteamCredential("account", "sensitive-refresh-token");

        try
        {
            await store.SaveAsync(credential);
        }
        catch (CryptographicException)
        {
            // Some isolated test hosts do not load a Windows user profile. The desktop app does.
            return;
        }
        var raw = await File.ReadAllTextAsync(path);
        var loaded = await store.LoadAsync();

        Assert.DoesNotContain(credential.RefreshToken, raw, StringComparison.Ordinal);
        Assert.Equal(credential, loaded);
        await store.DeleteAsync();
        Assert.Null(await store.LoadAsync());
    }

    [Theory]
    [InlineData("1234")]
    [InlineData("Scene sample--1234")]
    public async Task LocalLibrary_ParsesLegacyAndNamedProjectDirectories(string directoryName)
    {
        using var temporary = new TempDirectory();
        var root = Path.Combine(temporary.Path, "downloads");
        var projectDirectory = Path.Combine(root, directoryName);
        Directory.CreateDirectory(projectDirectory);
        await File.WriteAllTextAsync(
            Path.Combine(projectDirectory, "project.json"),
            """{"title":"Scene sample","type":"scene","file":"scene.pkg","preview":"preview.jpg"}""");
        await File.WriteAllBytesAsync(Path.Combine(projectDirectory, "scene.pkg"), [1, 2, 3]);
        await File.WriteAllBytesAsync(Path.Combine(projectDirectory, "preview.jpg"), [4, 5, 6]);
        var service = new LocalLibraryService(Path.Combine(temporary.Path, "library.json"));

        var projects = await service.ScanAsync(root, []);

        var project = Assert.Single(projects);
        Assert.Equal("Scene sample", project.Title);
        Assert.Equal("scene", project.Type);
        Assert.EndsWith("scene.pkg", project.MainFile, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LocalLibrary_UsesSidecarScenePackageWhenSceneJsonIsPacked()
    {
        using var temporary = new TempDirectory();
        var root = Path.Combine(temporary.Path, "downloads");
        var projectDirectory = Path.Combine(root, "Scene sample--1234");
        Directory.CreateDirectory(projectDirectory);
        await File.WriteAllTextAsync(
            Path.Combine(projectDirectory, "project.json"),
            """{"title":"Scene sample","type":"scene","file":"scene.json","preview":"preview.jpg"}""");
        await File.WriteAllBytesAsync(Path.Combine(projectDirectory, "scene.pkg"), [1, 2, 3]);
        await File.WriteAllBytesAsync(Path.Combine(projectDirectory, "preview.jpg"), [4, 5, 6]);
        var service = new LocalLibraryService(Path.Combine(temporary.Path, "library.json"));

        var projects = await service.ScanAsync(root, []);

        var project = Assert.Single(projects);
        Assert.EndsWith("scene.pkg", project.MainFile, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Scene sample-1234")]
    [InlineData("Scene sample--")]
    [InlineData("Scene sample--12x4")]
    [InlineData("--1234")]
    [InlineData("0")]
    public async Task LocalLibrary_IgnoresMalformedProjectDirectoryNames(string directoryName)
    {
        using var temporary = new TempDirectory();
        var root = Path.Combine(temporary.Path, "downloads");
        Directory.CreateDirectory(Path.Combine(root, directoryName));
        var service = new LocalLibraryService(Path.Combine(temporary.Path, "library.json"));

        var projects = await service.ScanAsync(root, []);

        Assert.Empty(projects);
    }

    [Fact]
    public void Adler32_IsStableForSteamChunkData()
    {
        var bytes = Encoding.ASCII.GetBytes("Wallpaper Engine");

        Assert.Equal(0x3427061EU, Adler32.Compute(bytes));
    }

    [Theory]
    [InlineData("preview.gif", true)]
    [InlineData("PREVIEW.GIF", true)]
    [InlineData("preview.png", false)]
    [InlineData(null, false)]
    public void MediaFileTypes_RecognizesGif(string? path, bool expected)
    {
        Assert.Equal(expected, MediaFileTypes.IsGif(path));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(5551)]
    [InlineData(5552)]
    [InlineData(5553)]
    [InlineData(1_048_576)]
    public void Adler32_OptimizedImplementationMatchesReference(int length)
    {
        var bytes = new byte[length];
        new Random(431960 + length).NextBytes(bytes);

        Assert.Equal(ComputeReferenceAdler32(bytes), Adler32.Compute(bytes));
    }

    private static uint ComputeReferenceAdler32(ReadOnlySpan<byte> bytes)
    {
        const uint modulus = 65521;
        uint a = 0;
        uint b = 0;
        foreach (var value in bytes)
        {
            a = (a + value) % modulus;
            b = (b + a) % modulus;
        }

        return a | (b << 16);
    }
}

internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "WallpaperDownloader.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public void Dispose()
    {
        if (Directory.Exists(Path))
        {
            Directory.Delete(Path, recursive: true);
        }
    }
}
