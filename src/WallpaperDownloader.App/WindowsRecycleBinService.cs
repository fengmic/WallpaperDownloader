using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using WallpaperDownloader.Core.Security;

namespace WallpaperDownloader.App;

public sealed class WindowsRecycleBinService
{
    private const uint DeleteOperation = 3;
    private const ushort SilentRecycleFlags = 0x0004 | 0x0010 | 0x0040 | 0x0400;
    private const int SharingViolation = 32;
    private const int LockViolation = 33;

    public async Task MoveProjectToRecycleBinAsync(
        string projectDirectory,
        string downloadRoot,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("回收站删除仅支持 Windows。");
        }

        var validatedDirectory = ProjectDirectoryGuard.ResolveDirectChild(downloadRoot, projectDirectory);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await Task.Run(() => MoveToRecycleBin(validatedDirectory), cancellationToken)
                .ConfigureAwait(false);
            if (result.ErrorCode == 0 && !result.WasAborted)
            {
                return;
            }

            if (result.WasAborted)
            {
                throw new OperationCanceledException("回收站操作已取消。", cancellationToken);
            }

            if (result.ErrorCode is not (SharingViolation or LockViolation) || attempt == 2)
            {
                throw new IOException(
                    $"无法将项目移入回收站：{new Win32Exception(result.ErrorCode).Message}",
                    new Win32Exception(result.ErrorCode));
            }

            await Task.Delay(TimeSpan.FromMilliseconds(150 * (attempt + 1)), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static RecycleResult MoveToRecycleBin(string directory)
    {
        var operation = new ShellFileOperation
        {
            Operation = DeleteOperation,
            From = directory + '\0',
            Flags = SilentRecycleFlags
        };
        var errorCode = SHFileOperation(ref operation);
        return new RecycleResult(errorCode, operation.WasAborted);
    }

    private readonly record struct RecycleResult(int ErrorCode, bool WasAborted);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileOperation
    {
        public nint WindowHandle;
        public uint Operation;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string From;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string? To;

        public ushort Flags;

        [MarshalAs(UnmanagedType.Bool)]
        public bool WasAborted;

        public nint NameMappings;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string? ProgressTitle;
    }

    [DllImport("shell32.dll", EntryPoint = "SHFileOperationW", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref ShellFileOperation operation);
}
