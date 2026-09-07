using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using WallpaperDownloader.Core.Models;
using WallpaperDownloader.Core.Security;

namespace WallpaperDownloader.Core.Services;

public sealed class ScenePackageExtractionService : IPackageExtractionService
{
    public const string OutputDirectoryName = "pkg提取";

    private const long ExtractionReserveBytes = 64L * 1024 * 1024;
    private const int MaximumOutputFileCount = 100_000;
    private const long MaximumOutputBytes = 20L * 1024 * 1024 * 1024;
    private const long MaximumSingleOutputFileBytes = 4L * 1024 * 1024 * 1024;
    private readonly IRePkgExtractionBackend _backend;

    public ScenePackageExtractionService(string toolPath)
        : this(new RePkgCliExtractionBackend(toolPath))
    {
    }

    internal ScenePackageExtractionService(IRePkgExtractionBackend backend)
    {
        _backend = backend;
    }

    public async Task<PackageExtractionResult> ExtractMediaAsync(
        LocalWallpaperProject project,
        string downloadRoot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        var projectDirectory = ProjectDirectoryGuard.ResolveDirectChild(downloadRoot, project.Directory);
        var discoveredPackage = FindPackageFile(project);
        if (discoveredPackage is null)
        {
            throw new InvalidOperationException("这个壁纸没有可提取的 PKG 场景包。");
        }

        var packagePath = ProjectDirectoryGuard.ResolveFileUnderProject(projectDirectory, discoveredPackage);
        if (!File.Exists(packagePath))
        {
            throw new FileNotFoundException("场景包不存在，可能已被移动或删除。", packagePath);
        }

        if ((File.GetAttributes(packagePath) & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException("拒绝提取符号链接指向的场景包。");
        }

        var stagingRoot = Path.Combine(downloadRoot, ".wallpaper-downloader");
        var stagingParent = Path.Combine(stagingRoot, "extraction");
        EnsureDirectoryIsNotReparsePoint(stagingRoot);
        EnsureDirectoryIsNotReparsePoint(stagingParent);
        EnsureFreeSpace(stagingParent, new FileInfo(packagePath).Length);
        Directory.CreateDirectory(stagingParent);
        EnsureDirectoryIsNotReparsePoint(stagingRoot);
        EnsureDirectoryIsNotReparsePoint(stagingParent);
        TryMarkHidden(stagingRoot);

        var stagingDirectory = Path.Combine(
            stagingParent,
            $"{project.PublishedFileId}-{Guid.NewGuid():N}");
        var rawOutputDirectory = Path.Combine(stagingDirectory, "raw");
        Directory.CreateDirectory(rawOutputDirectory);

        try
        {
            await _backend.ExtractAsync(packagePath, rawOutputDirectory, cancellationToken).ConfigureAwait(false);
            EnsureNoReparsePoints(rawOutputDirectory);
            ValidateOutputBounds(rawOutputDirectory);
            var mediaFiles = KeepMediaFilesOnly(rawOutputDirectory, cancellationToken);
            if (mediaFiles.Count == 0)
            {
                throw new InvalidDataException("这个场景包中没有可转换为普通图片或视频的资源。");
            }

            var totalBytes = mediaFiles.Sum(file => file.Length);
            var outputDirectory = Path.Combine(projectDirectory, OutputDirectoryName);
            CommitOutput(rawOutputDirectory, outputDirectory);
            return new PackageExtractionResult(outputDirectory, mediaFiles.Count, totalBytes);
        }
        finally
        {
            TryDeleteDirectory(stagingDirectory);
        }
    }

    public static string? FindPackageFile(LocalWallpaperProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (!string.IsNullOrWhiteSpace(project.MainFile) &&
            Path.GetExtension(project.MainFile).Equals(".pkg", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(project.MainFile))
        {
            return project.MainFile;
        }

        if (!Directory.Exists(project.Directory))
        {
            return null;
        }

        try
        {
            return Directory.EnumerateFiles(project.Directory, "*", SearchOption.TopDirectoryOnly)
                .Where(path => Path.GetExtension(path).Equals(".pkg", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(path => Path.GetFileName(path).Equals(
                    "scene.pkg",
                    StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(path => new FileInfo(path).Length)
                .FirstOrDefault();
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static List<FileInfo> KeepMediaFilesOnly(string outputDirectory, CancellationToken cancellationToken)
    {
        var mediaFiles = new List<FileInfo>();
        foreach (var path in Directory.EnumerateFiles(outputDirectory, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (MediaFileTypes.IsExtractableMedia(path))
            {
                mediaFiles.Add(new FileInfo(path));
            }
            else
            {
                File.Delete(path);
            }
        }

        return mediaFiles;
    }

    private static void ValidateOutputBounds(string outputDirectory)
    {
        var fileCount = 0;
        long totalBytes = 0;
        foreach (var path in Directory.EnumerateFiles(outputDirectory, "*", SearchOption.AllDirectories))
        {
            var info = new FileInfo(path);
            fileCount++;
            if (fileCount > MaximumOutputFileCount || info.Length > MaximumSingleOutputFileBytes ||
                totalBytes > MaximumOutputBytes - info.Length)
            {
                throw new InvalidDataException("PKG 提取结果超过安全大小限制。");
            }

            totalBytes += info.Length;
        }
    }

    private static void CommitOutput(string preparedDirectory, string outputDirectory)
    {
        if (File.Exists(outputDirectory))
        {
            throw new IOException("提取目录被同名文件占用。");
        }

        if (Directory.Exists(outputDirectory) &&
            (File.GetAttributes(outputDirectory) & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException("拒绝覆盖符号链接或目录联接指向的提取目录。");
        }

        if (Directory.Exists(outputDirectory))
        {
            EnsureNoReparsePoints(outputDirectory);
        }

        var projectDirectory = Directory.GetParent(outputDirectory)?.FullName
                               ?? throw new InvalidDataException("无法确定壁纸项目目录。");
        var backupDirectory = Path.Combine(
            projectDirectory,
            $".{OutputDirectoryName}-backup-{Guid.NewGuid():N}");
        var hadExistingOutput = Directory.Exists(outputDirectory);
        if (hadExistingOutput)
        {
            Directory.Move(outputDirectory, backupDirectory);
        }

        try
        {
            Directory.Move(preparedDirectory, outputDirectory);
            TryDeleteDirectory(backupDirectory);
        }
        catch
        {
            if (!Directory.Exists(outputDirectory) && Directory.Exists(backupDirectory))
            {
                Directory.Move(backupDirectory, outputDirectory);
            }

            throw;
        }
    }

    private static void EnsureFreeSpace(string targetDirectory, long packageBytes)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(targetDirectory));
        if (string.IsNullOrWhiteSpace(root))
        {
            return;
        }

        var required = packageBytes > (long.MaxValue - ExtractionReserveBytes) / 4
            ? long.MaxValue
            : packageBytes * 4 + ExtractionReserveBytes;
        var drive = new DriveInfo(root);
        if (drive.IsReady && drive.AvailableFreeSpace < required)
        {
            throw new IOException("磁盘空间不足，无法安全提取这个场景包。");
        }
    }

    internal static void EnsureNoReparsePoints(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            foreach (var child in Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.TopDirectoryOnly))
            {
                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new InvalidDataException("提取目录中包含符号链接或目录联接，拒绝覆盖。");
                }

                if (Directory.Exists(child))
                {
                    pending.Push(child);
                }
            }
        }
    }

    private static void EnsureDirectoryIsNotReparsePoint(string directory)
    {
        if (File.Exists(directory))
        {
            throw new IOException("媒体提取阶段目录被同名文件占用。");
        }

        if (Directory.Exists(directory) &&
            (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException("媒体提取阶段目录不能是符号链接或目录联接。");
        }
    }

    private static void TryMarkHidden(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                File.SetAttributes(directory, File.GetAttributes(directory) | FileAttributes.Hidden);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteDirectory(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

internal interface IRePkgExtractionBackend
{
    Task ExtractAsync(
        string packagePath,
        string outputDirectory,
        CancellationToken cancellationToken = default);
}

internal interface IPackageProcessLimiter
{
    TimeSpan Timeout { get; }
    int MaximumDiagnosticCharacters { get; }
}

internal sealed class PackageProcessLimiter : IPackageProcessLimiter
{
    public TimeSpan Timeout { get; } = TimeSpan.FromMinutes(10);
    public int MaximumDiagnosticCharacters { get; } = 1_000_000;
}

internal sealed class RePkgCliExtractionBackend : IRePkgExtractionBackend
{
    internal const string ExpectedSha256 = "B5E0D603BAD5BE7C6605C31B96DDFB8BC2391658F777872A56F283AB2038ACF1";
    private const string ExtractableExtensions =
        "tex,jpg,jpeg,png,bmp,gif,webp,mp4,webm,m4v,mov,avi,wmv,mkv";

    private readonly string _toolPath;
    private readonly IPackageProcessLimiter _limiter;
    private readonly SemaphoreSlim _toolVerificationGate = new(1, 1);
    private long _verifiedToolLength = -1;
    private DateTime _verifiedToolWriteTimeUtc;

    public RePkgCliExtractionBackend(string toolPath)
        : this(toolPath, new PackageProcessLimiter())
    {
    }

    internal RePkgCliExtractionBackend(string toolPath, IPackageProcessLimiter limiter)
    {
        _toolPath = Path.GetFullPath(toolPath);
        _limiter = limiter;
    }

    public async Task ExtractAsync(
        string packagePath,
        string outputDirectory,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("PKG 媒体提取仅支持 Windows。");
        }

        RePkgPackageValidator.Validate(packagePath, outputDirectory);
        await VerifyToolAsync(cancellationToken).ConfigureAwait(false);
        Directory.CreateDirectory(outputDirectory);

        var startInfo = new ProcessStartInfo
        {
            FileName = _toolPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = outputDirectory
        };
        startInfo.ArgumentList.Add("extract");
        startInfo.ArgumentList.Add(packagePath);
        startInfo.ArgumentList.Add("--output");
        startInfo.ArgumentList.Add(outputDirectory);
        startInfo.ArgumentList.Add("--onlyexts");
        startInfo.ArgumentList.Add(ExtractableExtensions);
        startInfo.ArgumentList.Add("--overwrite");

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException("无法启动 PKG 提取组件。");
        }

        using var timeoutCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCancellation.CancelAfter(_limiter.Timeout);
        var standardOutput = ReadOutputAsync(
            process.StandardOutput,
            _limiter.MaximumDiagnosticCharacters,
            timeoutCancellation.Token);
        var standardError = ReadOutputAsync(
            process.StandardError,
            _limiter.MaximumDiagnosticCharacters,
            timeoutCancellation.Token);
        try
        {
            await process.WaitForExitAsync(timeoutCancellation.Token).ConfigureAwait(false);
            var output = await standardOutput.ConfigureAwait(false);
            var error = await standardError.ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                var detail = LastDiagnosticLine(error, output);
                throw new InvalidDataException(string.IsNullOrEmpty(detail)
                    ? "PKG 提取组件无法解析这个场景包。"
                    : $"PKG 提取失败：{detail}");
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await StopProcessAsync(process).ConfigureAwait(false);
            throw new TimeoutException("PKG 提取超时，已终止 RePKG 进程。");
        }
        catch (OperationCanceledException)
        {
            await StopProcessAsync(process).ConfigureAwait(false);
            throw;
        }
    }

    private async Task VerifyToolAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_toolPath))
        {
            throw new FileNotFoundException("缺少 PKG 提取组件 RePKG.exe。", _toolPath);
        }

        var info = new FileInfo(_toolPath);
        await _toolVerificationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            info.Refresh();
            if (info.Length == _verifiedToolLength && info.LastWriteTimeUtc == _verifiedToolWriteTimeUtc)
            {
                return;
            }

            await using var stream = new FileStream(
                _toolPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
            if (!hash.Equals(ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("PKG 提取组件校验失败，请重新解压应用发布包。");
            }

            _verifiedToolLength = info.Length;
            _verifiedToolWriteTimeUtc = info.LastWriteTimeUtc;
        }
        finally
        {
            _toolVerificationGate.Release();
        }
    }

    private static async Task<string> ReadOutputAsync(
        StreamReader reader,
        int maximumCharacters,
        CancellationToken cancellationToken)
    {
        var buffer = new char[8192];
        var builder = new StringBuilder(capacity: 1024);
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (builder.Length < maximumCharacters)
            {
                builder.Append(buffer, 0, Math.Min(read, maximumCharacters - builder.Length));
            }
        }

        return builder.ToString();
    }

    private static async Task StopProcessAsync(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (InvalidOperationException)
        {
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }

    private static string LastDiagnosticLine(params string[] values)
    {
        return values
            .SelectMany(value => value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            .Select(line => line.Trim())
            .LastOrDefault(line => line.Length > 0) is { } line
            ? line[..Math.Min(line.Length, 300)]
            : "";
    }
}

internal static class RePkgPackageValidator
{
    private const int MaximumEntryCount = 100_000;
    private const int MaximumPathBytes = 255;
    private const long MaximumDeclaredOutputBytes = 20L * 1024 * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static void Validate(string packagePath, string outputRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packagePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputRoot);

        try
        {
            if ((File.GetAttributes(packagePath) & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidDataException("拒绝提取符号链接指向的 PKG 文件。");
            }

            using var stream = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
            var magic = ReadString(reader, 32, "PKG 标识");
            if (magic.Length != 8 ||
                !magic.StartsWith("PKGV", StringComparison.Ordinal) ||
                !magic.AsSpan(4).ToString().All(char.IsAsciiDigit))
            {
                throw new InvalidDataException("文件不是受支持的 Wallpaper Engine PKG 场景包。");
            }

            var entryCount = reader.ReadInt32();
            if (entryCount < 0 || entryCount > MaximumEntryCount)
            {
                throw new InvalidDataException("PKG 文件条目数量无效。");
            }

            var entries = new List<(int Offset, int Length)>(entryCount);
            var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long declaredOutputBytes = 0;
            for (var index = 0; index < entryCount; index++)
            {
                var entryPath = ReadString(reader, MaximumPathBytes, "PKG 条目路径");
                if (entryPath.EndsWith('/') || entryPath.EndsWith('\\'))
                {
                    throw new InvalidDataException($"PKG 包含无效文件路径: {entryPath}");
                }

                var destination = ManifestPath.ResolveUnderRoot(outputRoot, entryPath);
                if (!destinations.Add(destination))
                {
                    throw new InvalidDataException($"PKG 包含重复文件路径: {entryPath}");
                }

                var offset = reader.ReadInt32();
                var length = reader.ReadInt32();
                if (offset < 0 || length < 0)
                {
                    throw new InvalidDataException($"PKG 条目范围无效: {entryPath}");
                }

                if (declaredOutputBytes > MaximumDeclaredOutputBytes - length)
                {
                    throw new InvalidDataException("PKG 声明的提取内容超过安全大小限制。");
                }

                declaredOutputBytes += length;

                entries.Add((offset, length));
            }

            var dataLength = stream.Length - stream.Position;
            foreach (var entry in entries)
            {
                if (entry.Offset > dataLength || entry.Length > dataLength - entry.Offset)
                {
                    throw new InvalidDataException("PKG 文件条目超出了包的数据范围。");
                }
            }
        }
        catch (EndOfStreamException exception)
        {
            throw new InvalidDataException("PKG 文件已损坏或不完整。", exception);
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException("PKG 文件包含无效的 UTF-8 路径。", exception);
        }
    }

    private static string ReadString(BinaryReader reader, int maximumBytes, string fieldName)
    {
        var byteCount = reader.ReadInt32();
        if (byteCount <= 0 || byteCount > maximumBytes)
        {
            throw new InvalidDataException($"{fieldName}长度无效。");
        }

        var bytes = reader.ReadBytes(byteCount);
        if (bytes.Length != byteCount)
        {
            throw new EndOfStreamException();
        }

        return StrictUtf8.GetString(bytes);
    }
}
