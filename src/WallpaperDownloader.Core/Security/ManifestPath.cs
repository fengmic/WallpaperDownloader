namespace WallpaperDownloader.Core.Security;

public static class ManifestPath
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static string ResolveUnderRoot(string root, string manifestPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestPath);

        if (manifestPath.IndexOf('\0') >= 0 || Path.IsPathRooted(manifestPath))
        {
            throw new InvalidDataException($"清单包含不安全路径: {manifestPath}");
        }

        var segments = manifestPath
            .Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(segment => segment is "." or ".."))
        {
            throw new InvalidDataException($"清单包含不安全路径: {manifestPath}");
        }

        var invalidChars = Path.GetInvalidFileNameChars();
        if (segments.Any(segment => IsUnsafeSegment(segment, invalidChars)))
        {
            throw new InvalidDataException($"清单包含无效文件名: {manifestPath}");
        }

        var fullRoot = Path.GetFullPath(root);
        var candidate = Path.GetFullPath(Path.Combine([fullRoot, .. segments]));
        var rootPrefix = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        if (!PathComparer.Equals(candidate[..Math.Min(candidate.Length, rootPrefix.Length)], rootPrefix) ||
            candidate.Length < rootPrefix.Length)
        {
            throw new InvalidDataException($"清单路径越过项目目录: {manifestPath}");
        }

        return candidate;
    }

    private static bool IsUnsafeSegment(string segment, char[] invalidChars)
    {
        if (segment.Length == 0 || segment.IndexOfAny(invalidChars) >= 0)
        {
            return true;
        }

        // A colon in a relative component creates an NTFS alternate data stream.
        if (segment.IndexOf(':') >= 0)
        {
            return true;
        }

        // Windows silently trims these characters, which can make two manifest
        // entries resolve to the same file. Reject them instead of guessing.
        if (segment.EndsWith(' ') || segment.EndsWith('.'))
        {
            return true;
        }

        var normalized = segment.TrimEnd(' ', '.');
        var baseName = normalized.Split('.', 2)[0];
        if (baseName.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            baseName.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            baseName.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            baseName.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            IsNumberedDeviceName(baseName, "COM") ||
            IsNumberedDeviceName(baseName, "LPT"))
        {
            return true;
        }

        return false;
    }

    private static bool IsNumberedDeviceName(string value, string prefix) =>
        value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
        value.Length == prefix.Length + 1 &&
        value[^1] is >= '1' and <= '9';
}
