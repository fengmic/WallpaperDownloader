using System.Globalization;
using System.Windows.Data;
using WallpaperDownloader.App.Imaging;

namespace WallpaperDownloader.App.Converters;

public sealed class LocalGifSourceConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var decodePixelWidth = parameter is string widthText &&
                               int.TryParse(widthText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var width)
            ? Math.Max(0, width)
            : 0;
        return value is string path
            ? GifImageSourceFactory.Create(path, decodePixelWidth)
            : null;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
