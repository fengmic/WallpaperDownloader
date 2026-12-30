using System.Text;
using WallpaperDownloader.Core.Models;
using WallpaperDownloader.Core.Security;
using WallpaperDownloader.Core.Services;

namespace WallpaperDownloader.Tests;

public sealed class PackageExtractionTests
{
    private static readonly byte[] PixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    [Fact]
    public async Task Extraction_ReplacesPreviousOutputAndKeepsOnlyMedia()
    {
        using var temporary = new TempDirectory();
        var downloadRoot = Path.Combine(temporary.Path, "downloads");
        var projectDirectory = Path.Combine(downloadRoot, "Scene sample--1234");
        Directory.CreateDirectory(projectDirectory);
        var packagePath = Path.Combine(projectDirectory, "scene.pkg");
        await File.WriteAllBytesAsync(packagePath, [1, 2, 3]);
        var previousOutput = Path.Combine(projectDirectory, ScenePackageExtractionService.OutputDirectoryName);
        Directory.CreateDirectory(previousOutput);
        await File.WriteAllBytesAsync(Path.Combine(previousOutput, "old.jpg"), [4, 5, 6]);
        var service = new ScenePackageExtractionService(new WritingBackend());

        var result = await service.ExtractMediaAsync(CreateProject(projectDirectory, packagePath), downloadRoot);

        Assert.Equal(1, result.MediaFileCount);
        Assert.Equal(PixelPng.Length, result.TotalBytes);
        Assert.Equal("pkg提取", Path.GetFileName(result.OutputDirectory));
        Assert.True(File.Exists(Path.Combine(result.OutputDirectory, "assets", "pixel.png")));
        Assert.False(File.Exists(Path.Combine(result.OutputDirectory, "ignored.js")));
        Assert.False(File.Exists(Path.Combine(result.OutputDirectory, "old.jpg")));
    }

    [Fact]
    public async Task Extraction_FailureKeepsPreviousOutputAvailable()
    {
        using var temporary = new TempDirectory();
        var downloadRoot = Path.Combine(temporary.Path, "downloads");
        var projectDirectory = Path.Combine(downloadRoot, "Scene sample--1234");
        Directory.CreateDirectory(projectDirectory);
        var packagePath = Path.Combine(projectDirectory, "scene.pkg");
        await File.WriteAllBytesAsync(packagePath, [1, 2, 3]);
        var previousOutput = Path.Combine(projectDirectory, ScenePackageExtractionService.OutputDirectoryName);
        Directory.CreateDirectory(previousOutput);
        var previousFile = Path.Combine(previousOutput, "old.jpg");
        await File.WriteAllBytesAsync(previousFile, [4, 5, 6]);
        var service = new ScenePackageExtractionService(new NoMediaBackend());

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.ExtractMediaAsync(CreateProject(projectDirectory, packagePath), downloadRoot));

        Assert.Equal(new byte[] { 4, 5, 6 }, await File.ReadAllBytesAsync(previousFile));
    }

    [Fact]
    public async Task Extraction_FindsScenePackageBesidePreviewMainFile()
    {
        using var temporary = new TempDirectory();
        var downloadRoot = Path.Combine(temporary.Path, "downloads");
        var projectDirectory = Path.Combine(downloadRoot, "Scene sample--1234");
        Directory.CreateDirectory(projectDirectory);
        var previewPath = Path.Combine(projectDirectory, "preview.jpg");
        await File.WriteAllBytesAsync(previewPath, PixelPng);
        await File.WriteAllBytesAsync(Path.Combine(projectDirectory, "scene.pkg"), [1, 2, 3]);
        var project = CreateProject(projectDirectory, previewPath);
        var service = new ScenePackageExtractionService(new WritingBackend());

        var result = await service.ExtractMediaAsync(project, downloadRoot);

        Assert.Equal("pkg提取", Path.GetFileName(result.OutputDirectory));
        Assert.True(File.Exists(Path.Combine(result.OutputDirectory, "assets", "pixel.png")));
    }

    [Fact]
    public void PackageValidator_RejectsPathTraversal()
    {
        using var temporary = new TempDirectory();
        var packagePath = Path.Combine(temporary.Path, "unsafe.pkg");
        WritePackage(packagePath, "../escape.png", PixelPng);

        Assert.Throws<InvalidDataException>(() =>
            RePkgPackageValidator.Validate(packagePath, Path.Combine(temporary.Path, "output")));
    }

    [Fact]
    public void PackageValidator_RejectsEntryOutsideDataRange()
    {
        using var temporary = new TempDirectory();
        var packagePath = Path.Combine(temporary.Path, "corrupt.pkg");
        WritePackage(packagePath, "assets/pixel.png", PixelPng, declaredLength: PixelPng.Length + 100);

        Assert.Throws<InvalidDataException>(() =>
            RePkgPackageValidator.Validate(packagePath, Path.Combine(temporary.Path, "output")));
    }

    [Fact]
    public void ProjectDirectoryGuard_RejectsNestedAndOutsideDirectories()
    {
        using var temporary = new TempDirectory();
        var root = Path.Combine(temporary.Path, "downloads");
        var project = Path.Combine(root, "Scene--1");
        var nested = Path.Combine(project, "nested");
        var outside = Path.Combine(temporary.Path, "outside");
        Directory.CreateDirectory(nested);
        Directory.CreateDirectory(outside);

        Assert.Equal(Path.GetFullPath(project), ProjectDirectoryGuard.ResolveDirectChild(root, project));
        Assert.Throws<InvalidDataException>(() => ProjectDirectoryGuard.ResolveDirectChild(root, nested));
        Assert.Throws<InvalidDataException>(() => ProjectDirectoryGuard.ResolveDirectChild(root, outside));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(194)]
    public async Task BundledRePkg_ExtractsNormalImageFromValidPackage(int minimumRootLength)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var temporary = new TempDirectory();
        var toolPath = Path.Combine(AppContext.BaseDirectory, "tools", "RePKG.exe");
        Assert.True(File.Exists(toolPath), "测试输出缺少 RePKG.exe。");
        var downloadRoot = Path.Combine(temporary.Path, "downloads");
        if (downloadRoot.Length < minimumRootLength)
        {
            downloadRoot = downloadRoot.PadRight(minimumRootLength, 'x');
        }
        var projectDirectory = Path.Combine(downloadRoot, "Scene sample--1234");
        Directory.CreateDirectory(projectDirectory);
        var packagePath = Path.Combine(projectDirectory, "scene.pkg");
        WritePackage(packagePath, "assets/pixel.png", PixelPng);
        var service = new ScenePackageExtractionService(toolPath);

        var result = await service.ExtractMediaAsync(CreateProject(projectDirectory, packagePath), downloadRoot);

        Assert.Equal(1, result.MediaFileCount);
        Assert.Equal(PixelPng, await File.ReadAllBytesAsync(Path.Combine(result.OutputDirectory, "assets", "pixel.png")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(downloadRoot, ".wallpaper-downloader")));
    }

    private static LocalWallpaperProject CreateProject(string projectDirectory, string packagePath) =>
        new(
            1234,
            projectDirectory,
            "Scene sample",
            "scene",
            packagePath,
            null,
            1,
            DateTimeOffset.UtcNow);

    private static void WritePackage(
        string packagePath,
        string entryPath,
        byte[] data,
        int? declaredLength = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(packagePath)!);
        using var stream = File.Create(packagePath);
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: false);
        WriteSizedString(writer, "PKGV0005");
        writer.Write(1);
        WriteSizedString(writer, entryPath);
        writer.Write(0);
        writer.Write(declaredLength ?? data.Length);
        writer.Write(data);
    }

    private static void WriteSizedString(BinaryWriter writer, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    private sealed class WritingBackend : IRePkgExtractionBackend
    {
        public async Task ExtractAsync(
            string packagePath,
            string outputDirectory,
            CancellationToken cancellationToken = default)
        {
            var assets = Path.Combine(outputDirectory, "assets");
            Directory.CreateDirectory(assets);
            await File.WriteAllBytesAsync(Path.Combine(assets, "pixel.png"), PixelPng, cancellationToken);
            await File.WriteAllTextAsync(Path.Combine(outputDirectory, "ignored.js"), "alert(1)", cancellationToken);
        }
    }

    private sealed class NoMediaBackend : IRePkgExtractionBackend
    {
        public Task ExtractAsync(
            string packagePath,
            string outputDirectory,
            CancellationToken cancellationToken = default)
        {
            Directory.CreateDirectory(outputDirectory);
            return File.WriteAllTextAsync(
                Path.Combine(outputDirectory, "ignored.js"),
                "alert(1)",
                cancellationToken);
        }
    }
}
