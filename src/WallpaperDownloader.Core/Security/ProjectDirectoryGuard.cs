namespace WallpaperDownloader.Core.Security;

public static class ProjectDirectoryGuard
{
    public static string ResolveDirectChild(string downloadRoot, string projectDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectDirectory);

        var fullRoot = TrimEndingSeparator(Path.GetFullPath(downloadRoot));
        var fullProject = TrimEndingSeparator(Path.GetFullPath(projectDirectory));
        if (!Directory.Exists(fullRoot))
        {
            throw new DirectoryNotFoundException("下载根目录不存在。");
        }

        if (!Directory.Exists(fullProject))
        {
            throw new DirectoryNotFoundException("壁纸目录不存在，可能已被移动或删除。");
        }

        var parent = Directory.GetParent(fullProject)?.FullName;
        if (parent is null ||
            !TrimEndingSeparator(Path.GetFullPath(parent)).Equals(fullRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("拒绝操作下载根目录之外的壁纸文件夹。");
        }

        if ((File.GetAttributes(fullRoot) & FileAttributes.ReparsePoint) != 0 ||
            (File.GetAttributes(fullProject) & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException("拒绝操作符号链接或目录联接指向的壁纸文件夹。");
        }

        return fullProject;
    }

    public static string ResolveFileUnderProject(string projectDirectory, string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        var fullProject = TrimEndingSeparator(Path.GetFullPath(projectDirectory));
        var fullFile = Path.GetFullPath(filePath);
        var prefix = fullProject + Path.DirectorySeparatorChar;
        if (!fullFile.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("文件路径越过了壁纸项目目录。");
        }

        var parent = Path.GetDirectoryName(fullFile);
        while (parent is not null && !parent.Equals(fullProject, StringComparison.OrdinalIgnoreCase))
        {
            if (!parent.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("文件路径越过了壁纸项目目录。");
            }

            if (Directory.Exists(parent) &&
                (File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidDataException("文件路径包含符号链接或目录联接。");
            }

            parent = Path.GetDirectoryName(parent);
        }

        if ((File.GetAttributes(fullProject) & FileAttributes.ReparsePoint) != 0 ||
            (File.Exists(fullFile) && (File.GetAttributes(fullFile) & FileAttributes.ReparsePoint) != 0))
        {
            throw new InvalidDataException("拒绝读取符号链接或目录联接指向的文件。");
        }

        return fullFile;
    }

    private static string TrimEndingSeparator(string path) =>
        Path.TrimEndingDirectorySeparator(path);
}
