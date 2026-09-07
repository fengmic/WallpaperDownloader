using System.Globalization;

namespace WallpaperDownloader.Core.Formatting;

public static class ByteSizeFormatter
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB"];

    public static string Format(long bytes) => Format((ulong)Math.Max(0, bytes));

    public static string Format(ulong bytes)
    {
        var value = (double)bytes;
        var unitIndex = 0;
        while (value >= 1024 && unitIndex < Units.Length - 1)
        {
            value /= 1024;
            unitIndex++;
        }

        return string.Create(CultureInfo.CurrentCulture, $"{value:0.#} {Units[unitIndex]}");
    }
}
