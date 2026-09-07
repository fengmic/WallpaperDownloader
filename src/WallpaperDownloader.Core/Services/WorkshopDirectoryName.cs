using System.Globalization;
using System.Text;

namespace WallpaperDownloader.Core.Services;

internal static class WorkshopDirectoryName
{
    internal const int MaxTitleLength = 120;
    private const string FallbackTitle = "未命名壁纸";
    private const string InvalidCharacters = "<>:\"/\\|?*";
    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static string Create(string? title, ulong publishedFileId)
    {
        var safeTitle = SanitizeTitle(title);
        return string.Concat(
            safeTitle,
            "--",
            publishedFileId.ToString(CultureInfo.InvariantCulture));
    }

    public static bool TryParsePublishedFileId(string? directoryName, out ulong publishedFileId)
    {
        publishedFileId = 0;
        if (string.IsNullOrEmpty(directoryName))
        {
            return false;
        }

        if (TryParsePositiveId(directoryName.AsSpan(), out publishedFileId))
        {
            return true;
        }

        var separatorIndex = directoryName.LastIndexOf("--", StringComparison.Ordinal);
        if (separatorIndex <= 0 ||
            separatorIndex + 2 >= directoryName.Length ||
            directoryName.AsSpan(0, separatorIndex).Trim().IsEmpty)
        {
            publishedFileId = 0;
            return false;
        }

        return TryParsePositiveId(directoryName.AsSpan(separatorIndex + 2), out publishedFileId);
    }

    private static string SanitizeTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return FallbackTitle;
        }

        var builder = new StringBuilder(Math.Min(title.Length, MaxTitleLength));
        foreach (var character in title)
        {
            if (builder.Length >= MaxTitleLength)
            {
                break;
            }

            builder.Append(char.IsControl(character) || InvalidCharacters.Contains(character)
                ? '_'
                : character);
        }

        if (builder.Length > 0 && char.IsHighSurrogate(builder[^1]))
        {
            builder.Length--;
        }

        var safeTitle = builder.ToString().Trim().TrimEnd(' ', '.');
        if (string.IsNullOrWhiteSpace(safeTitle) ||
            safeTitle.All(character => character is '_' or '.' || char.IsWhiteSpace(character)))
        {
            return FallbackTitle;
        }

        var firstPeriod = safeTitle.IndexOf('.');
        var deviceStem = firstPeriod >= 0 ? safeTitle[..firstPeriod] : safeTitle;
        if (ReservedDeviceNames.Contains(deviceStem))
        {
            safeTitle = "_" + safeTitle;
        }

        return safeTitle;
    }

    private static bool TryParsePositiveId(ReadOnlySpan<char> value, out ulong publishedFileId) =>
        ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out publishedFileId) &&
        publishedFileId > 0;
}
