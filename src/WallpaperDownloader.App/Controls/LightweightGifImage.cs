using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WallpaperDownloader.App.Imaging;

namespace WallpaperDownloader.App.Controls;

public sealed class LightweightGifImage : Image
{
    private static readonly SemaphoreSlim DecodeSlots = new(3, 3);
    private readonly DispatcherTimer _timer;
    private CancellationTokenSource? _decodeCancellation;
    private IReadOnlyList<AnimationFrame> _frames = [];
    private int _frameIndex;

    public LightweightGifImage()
    {
        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(100)
        };
        _timer.Tick += OnFrameTick;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public static readonly DependencyProperty SourcePathProperty = DependencyProperty.Register(
        nameof(SourcePath),
        typeof(string),
        typeof(LightweightGifImage),
        new PropertyMetadata(null, OnAnimationPropertyChanged));

    public static readonly DependencyProperty DecodePixelSizeProperty = DependencyProperty.Register(
        nameof(DecodePixelSize),
        typeof(int),
        typeof(LightweightGifImage),
        new PropertyMetadata(160, OnAnimationPropertyChanged, CoercePositiveInt));

    public static readonly DependencyProperty MaximumFramesProperty = DependencyProperty.Register(
        nameof(MaximumFrames),
        typeof(int),
        typeof(LightweightGifImage),
        new PropertyMetadata(24, OnAnimationPropertyChanged, CoercePositiveInt));

    public string? SourcePath
    {
        get => (string?)GetValue(SourcePathProperty);
        set => SetValue(SourcePathProperty, value);
    }

    public int DecodePixelSize
    {
        get => (int)GetValue(DecodePixelSizeProperty);
        set => SetValue(DecodePixelSizeProperty, value);
    }

    public int MaximumFrames
    {
        get => (int)GetValue(MaximumFramesProperty);
        set => SetValue(MaximumFramesProperty, value);
    }

    private static object CoercePositiveInt(DependencyObject dependencyObject, object baseValue) =>
        Math.Clamp((int)baseValue, 1, 512);

    private static void OnAnimationPropertyChanged(
        DependencyObject dependencyObject,
        DependencyPropertyChangedEventArgs eventArgs)
    {
        if (dependencyObject is LightweightGifImage image && image.IsLoaded)
        {
            image.RestartDecode();
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e) => RestartDecode();

    private void OnUnloaded(object sender, RoutedEventArgs e) => ReleaseAnimation();

    private void RestartDecode()
    {
        ReleaseAnimation();
        var path = SourcePath;
        if (!GifImageSourceFactory.IsGifFile(path))
        {
            return;
        }

        var cancellation = new CancellationTokenSource();
        _decodeCancellation = cancellation;
        _ = LoadFramesAsync(path!, DecodePixelSize, MaximumFrames, cancellation);
    }

    private async Task LoadFramesAsync(
        string path,
        int decodePixelSize,
        int maximumFrames,
        CancellationTokenSource cancellation)
    {
        var slotAcquired = false;
        try
        {
            await DecodeSlots.WaitAsync(cancellation.Token).ConfigureAwait(false);
            slotAcquired = true;
            var frames = await Task.Run(
                    () => DecodeFrames(path, decodePixelSize, maximumFrames, cancellation.Token),
                    cancellation.Token)
                .ConfigureAwait(false);
            cancellation.Token.ThrowIfCancellationRequested();
            await Dispatcher.InvokeAsync(
                    () => StartAnimation(cancellation, frames),
                    DispatcherPriority.Background,
                    cancellation.Token)
                .Task
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is
            IOException or
            UnauthorizedAccessException or
            NotSupportedException or
            FileFormatException or
            ArgumentException or
            InvalidOperationException)
        {
        }
        finally
        {
            if (slotAcquired)
            {
                DecodeSlots.Release();
            }

            if (ReferenceEquals(_decodeCancellation, cancellation))
            {
                _decodeCancellation = null;
            }

            cancellation.Dispose();
        }
    }

    private void StartAnimation(
        CancellationTokenSource cancellation,
        IReadOnlyList<AnimationFrame> frames)
    {
        if (!ReferenceEquals(_decodeCancellation, cancellation) || !IsLoaded || frames.Count < 2)
        {
            return;
        }

        _frames = frames;
        _frameIndex = 0;
        Source = frames[0].Source;
        _timer.Interval = frames[0].Delay;
        _timer.Start();
    }

    private void OnFrameTick(object? sender, EventArgs e)
    {
        if (_frames.Count < 2 || !IsLoaded)
        {
            _timer.Stop();
            return;
        }

        _frameIndex = (_frameIndex + 1) % _frames.Count;
        var frame = _frames[_frameIndex];
        Source = frame.Source;
        _timer.Interval = frame.Delay;
    }

    private void ReleaseAnimation()
    {
        var cancellation = Interlocked.Exchange(ref _decodeCancellation, null);
        cancellation?.Cancel();
        _timer.Stop();
        _frames = [];
        _frameIndex = 0;
        Source = null;
    }

    private static IReadOnlyList<AnimationFrame> DecodeFrames(
        string path,
        int decodePixelSize,
        int maximumFrames,
        CancellationToken cancellationToken)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        var decoder = new GifBitmapDecoder(
            stream,
            BitmapCreateOptions.PreservePixelFormat,
            BitmapCacheOption.OnDemand);
        if (decoder.Frames.Count < 2)
        {
            return [];
        }

        var selectedIndices = SelectFrameIndices(decoder.Frames.Count, maximumFrames);
        var logicalWidth = ReadMetadataInt(decoder.Frames[0], "/logscrdesc/Width", decoder.Frames[0].PixelWidth);
        var logicalHeight = ReadMetadataInt(decoder.Frames[0], "/logscrdesc/Height", decoder.Frames[0].PixelHeight);
        if (logicalWidth <= 0 || logicalHeight <= 0 || (long)logicalWidth * logicalHeight > 16_000_000)
        {
            return [];
        }

        var selected = selectedIndices.ToHashSet();
        var canvas = new byte[checked(logicalWidth * logicalHeight * 4)];
        var result = new List<AnimationFrame>(selectedIndices.Length);
        BitmapSource? pendingSource = null;
        var pendingDelay = TimeSpan.Zero;
        var previousDisposal = 0;
        var previousLeft = 0;
        var previousTop = 0;
        var previousWidth = 0;
        var previousHeight = 0;
        byte[]? restoreCanvas = null;

        for (var frameIndex = 0; frameIndex < decoder.Frames.Count; frameIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ApplyPreviousDisposal(
                canvas,
                logicalWidth,
                logicalHeight,
                previousDisposal,
                previousLeft,
                previousTop,
                previousWidth,
                previousHeight,
                ref restoreCanvas);

            var frame = decoder.Frames[frameIndex];
            var (left, top, width, height) = ReadFrameBounds(frame, logicalWidth, logicalHeight);
            if (ReadFrameDisposal(frame) == 3)
            {
                restoreCanvas = (byte[])canvas.Clone();
            }

            DrawFrame(canvas, logicalWidth, logicalHeight, frame, left, top, width, height);
            var frameDelay = ReadFrameDelay(frame);
            if (pendingSource is not null)
            {
                pendingDelay += frameDelay;
            }

            if (selected.Contains(frameIndex))
            {
                if (pendingSource is not null)
                {
                    result.Add(new AnimationFrame(pendingSource, ClampAnimationDelay(pendingDelay)));
                }

                pendingSource = ResizeAndDetach(CreateCanvasSnapshot(canvas, logicalWidth, logicalHeight), decodePixelSize);
                pendingDelay = frameDelay;
            }

            previousDisposal = ReadFrameDisposal(frame);
            previousLeft = left;
            previousTop = top;
            previousWidth = width;
            previousHeight = height;
        }

        if (pendingSource is not null)
        {
            result.Add(new AnimationFrame(pendingSource, ClampAnimationDelay(pendingDelay)));
        }

        return result;
    }

    private static int[] SelectFrameIndices(int frameCount, int maximumFrames)
    {
        var selectedCount = Math.Min(frameCount, Math.Clamp(maximumFrames, 2, 64));
        if (selectedCount == frameCount)
        {
            return Enumerable.Range(0, frameCount).ToArray();
        }

        return Enumerable.Range(0, selectedCount)
            .Select(index => (int)Math.Floor(index * frameCount / (double)selectedCount))
            .Distinct()
            .ToArray();
    }

    private static TimeSpan ClampAnimationDelay(TimeSpan delay) =>
        TimeSpan.FromMilliseconds(Math.Clamp(delay.TotalMilliseconds, 20d, 30_000d));

    private static TimeSpan ReadFrameDelay(BitmapFrame frame)
    {
        try
        {
            if (frame.Metadata is BitmapMetadata metadata &&
                metadata.GetQuery("/grctlext/Delay") is ushort delay)
            {
                return TimeSpan.FromMilliseconds(Math.Max(20, delay * 10));
            }
        }
        catch (Exception exception) when (exception is NotSupportedException or InvalidOperationException or FormatException or OverflowException)
        {
        }

        return TimeSpan.FromMilliseconds(100);
    }

    private static int ReadFrameDisposal(BitmapFrame frame)
    {
        try
        {
            if (frame.Metadata is BitmapMetadata metadata &&
                metadata.GetQuery("/grctlext/Disposal") is not null)
            {
                return Convert.ToInt32(
                    metadata.GetQuery("/grctlext/Disposal"),
                    System.Globalization.CultureInfo.InvariantCulture);
            }
        }
        catch (Exception exception) when (exception is NotSupportedException or InvalidOperationException or FormatException or OverflowException)
        {
        }

        return 0;
    }

    private static (int Left, int Top, int Width, int Height) ReadFrameBounds(
        BitmapFrame frame,
        int logicalWidth,
        int logicalHeight)
    {
        var left = ReadMetadataInt(frame, "/imgdesc/Left", 0);
        var top = ReadMetadataInt(frame, "/imgdesc/Top", 0);
        var width = ReadMetadataInt(frame, "/imgdesc/Width", frame.PixelWidth);
        var height = ReadMetadataInt(frame, "/imgdesc/Height", frame.PixelHeight);
        left = Math.Clamp(left, 0, Math.Max(0, logicalWidth - 1));
        top = Math.Clamp(top, 0, Math.Max(0, logicalHeight - 1));
        width = Math.Clamp(width, 1, logicalWidth - left);
        height = Math.Clamp(height, 1, logicalHeight - top);
        return (left, top, width, height);
    }

    private static int ReadMetadataInt(BitmapFrame frame, string query, int fallback)
    {
        try
        {
            if (frame.Metadata is BitmapMetadata metadata && metadata.GetQuery(query) is not null)
            {
                return Convert.ToInt32(metadata.GetQuery(query), System.Globalization.CultureInfo.InvariantCulture);
            }
        }
        catch (Exception exception) when (exception is NotSupportedException or InvalidOperationException or FormatException)
        {
        }

        return fallback;
    }

    private static void ApplyPreviousDisposal(
        byte[] canvas,
        int logicalWidth,
        int logicalHeight,
        int disposal,
        int left,
        int top,
        int width,
        int height,
        ref byte[]? restoreCanvas)
    {
        if (disposal == 3 && restoreCanvas is not null)
        {
            Buffer.BlockCopy(restoreCanvas, 0, canvas, 0, canvas.Length);
            restoreCanvas = null;
            return;
        }

        if (disposal != 2)
        {
            return;
        }

        var right = Math.Min(logicalWidth, left + width);
        var bottom = Math.Min(logicalHeight, top + height);
        for (var y = Math.Max(0, top); y < bottom; y++)
        {
            Array.Clear(canvas, (y * logicalWidth + Math.Max(0, left)) * 4, (right - Math.Max(0, left)) * 4);
        }
    }

    private static void DrawFrame(
        byte[] canvas,
        int logicalWidth,
        int logicalHeight,
        BitmapFrame frame,
        int left,
        int top,
        int width,
        int height)
    {
        BitmapSource converted = frame.Format == PixelFormats.Bgra32
            ? frame
            : new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        var sourceStride = width * 4;
        var sourcePixels = GC.AllocateUninitializedArray<byte>(sourceStride * height);
        converted.CopyPixels(sourcePixels, sourceStride, 0);

        for (var y = 0; y < height; y++)
        {
            var targetY = top + y;
            if (targetY < 0 || targetY >= logicalHeight)
            {
                continue;
            }

            for (var x = 0; x < width; x++)
            {
                var targetX = left + x;
                if (targetX < 0 || targetX >= logicalWidth)
                {
                    continue;
                }

                var sourceOffset = (y * width + x) * 4;
                var alpha = sourcePixels[sourceOffset + 3];
                if (alpha == 0)
                {
                    continue;
                }

                var targetOffset = (targetY * logicalWidth + targetX) * 4;
                if (alpha == byte.MaxValue)
                {
                    Buffer.BlockCopy(sourcePixels, sourceOffset, canvas, targetOffset, 4);
                    continue;
                }

                var inverseAlpha = 255 - alpha;
                canvas[targetOffset] = (byte)((sourcePixels[sourceOffset] * alpha + canvas[targetOffset] * inverseAlpha) / 255);
                canvas[targetOffset + 1] = (byte)((sourcePixels[sourceOffset + 1] * alpha + canvas[targetOffset + 1] * inverseAlpha) / 255);
                canvas[targetOffset + 2] = (byte)((sourcePixels[sourceOffset + 2] * alpha + canvas[targetOffset + 2] * inverseAlpha) / 255);
                canvas[targetOffset + 3] = (byte)Math.Min(255, alpha + canvas[targetOffset + 3] * inverseAlpha / 255);
            }
        }
    }

    private static BitmapSource CreateCanvasSnapshot(byte[] canvas, int width, int height)
    {
        var snapshot = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
        snapshot.WritePixels(new Int32Rect(0, 0, width, height), canvas, width * 4, 0);
        snapshot.Freeze();
        return snapshot;
    }

    private static BitmapSource ResizeAndDetach(BitmapSource source, int decodePixelSize)
    {
        var maximumSize = Math.Clamp(decodePixelSize, 32, 512);
        var scale = Math.Min(
            1d,
            maximumSize / (double)Math.Max(1, Math.Max(source.PixelWidth, source.PixelHeight)));
        BitmapSource prepared = source;
        if (scale < 1d)
        {
            prepared = new TransformedBitmap(source, new ScaleTransform(scale, scale));
        }

        var detached = new WriteableBitmap(prepared);
        detached.Freeze();
        return detached;
    }

    private sealed record AnimationFrame(BitmapSource Source, TimeSpan Delay);
}
