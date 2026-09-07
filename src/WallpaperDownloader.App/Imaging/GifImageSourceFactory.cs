using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WallpaperDownloader.App.Imaging;

internal static class GifImageSourceFactory
{
    private const long MaximumFileBytes = 32L * 1024 * 1024;
    private const int MaximumFrames = 240;
    private const int MaximumDimension = 4096;
    private const int MaximumDecodeWidth = 640;
    private const long MaximumDecodedPixels = 24_000_000;

    public static ImageSource? Create(string? path, int decodePixelWidth = 0)
    {
        if (!IsGifFile(path) || !IsWithinAnimationLimits(path!, decodePixelWidth, out var safeDecodeWidth))
        {
            return null;
        }

        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreImageCache | BitmapCreateOptions.PreservePixelFormat;
            bitmap.DecodePixelWidth = safeDecodeWidth;
            bitmap.UriSource = new Uri(Path.GetFullPath(path!), UriKind.Absolute);
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception exception) when (exception is
            IOException or
            UnauthorizedAccessException or
            NotSupportedException or
            FileFormatException or
            ArgumentException or
            InvalidOperationException)
        {
            return null;
        }
    }

    public static bool IsGifFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return false;
        }

        try
        {
            Span<byte> header = stackalloc byte[6];
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            return stream.Read(header) == header.Length &&
                   (header.SequenceEqual("GIF87a"u8) || header.SequenceEqual("GIF89a"u8));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsWithinAnimationLimits(string path, int requestedDecodeWidth, out int safeDecodeWidth)
    {
        safeDecodeWidth = Math.Clamp(
            requestedDecodeWidth <= 0 ? MaximumDecodeWidth : requestedDecodeWidth,
            1,
            MaximumDecodeWidth);
        try
        {
            var file = new FileInfo(path);
            if (file.Length <= 0 || file.Length > MaximumFileBytes)
            {
                return false;
            }

            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var decoder = BitmapDecoder.Create(
                stream,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnDemand);
            if (decoder.Frames.Count is <= 1 or > MaximumFrames)
            {
                return false;
            }

            var frame = decoder.Frames[0];
            if (frame.PixelWidth is <= 0 or > MaximumDimension ||
                frame.PixelHeight is <= 0 or > MaximumDimension)
            {
                return false;
            }

            var scale = Math.Min(
                1d,
                Math.Min(
                    safeDecodeWidth / (double)frame.PixelWidth,
                    MaximumDecodeWidth / (double)frame.PixelHeight));
            var decodedWidth = Math.Max(1, (int)Math.Floor(frame.PixelWidth * scale));
            var decodedHeight = Math.Max(
                1,
                (int)Math.Ceiling(frame.PixelHeight * scale));
            safeDecodeWidth = decodedWidth;
            return (long)decodedWidth * decodedHeight * decoder.Frames.Count <= MaximumDecodedPixels;
        }
        catch (Exception exception) when (exception is
            IOException or
            UnauthorizedAccessException or
            NotSupportedException or
            FileFormatException or
            ArgumentException or
            InvalidOperationException)
        {
            return false;
        }
    }
}
