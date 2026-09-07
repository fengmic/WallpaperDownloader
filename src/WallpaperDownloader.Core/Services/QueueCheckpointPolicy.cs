using System.Diagnostics;

namespace WallpaperDownloader.Core.Services;

internal interface IQueueCheckpointPolicy
{
    void Reset();
    bool ShouldPersistProgress();
    bool ShouldNotifyProgress();
}

internal sealed class QueueCheckpointPolicy : IQueueCheckpointPolicy
{
    private readonly long _checkpointIntervalTicks;
    private readonly long _notificationIntervalTicks;
    private long _lastCheckpointTimestamp;
    private long _lastNotificationTimestamp;

    public QueueCheckpointPolicy(
        TimeSpan? checkpointInterval = null,
        TimeSpan? notificationInterval = null)
    {
        _checkpointIntervalTicks = ToStopwatchTicks(checkpointInterval ?? TimeSpan.FromSeconds(4));
        _notificationIntervalTicks = ToStopwatchTicks(notificationInterval ?? TimeSpan.FromMilliseconds(200));
    }

    public void Reset()
    {
        Interlocked.Exchange(ref _lastCheckpointTimestamp, 0);
        Interlocked.Exchange(ref _lastNotificationTimestamp, 0);
    }

    public bool ShouldPersistProgress() =>
        TryAdvance(ref _lastCheckpointTimestamp, _checkpointIntervalTicks);

    public bool ShouldNotifyProgress() =>
        TryAdvance(ref _lastNotificationTimestamp, _notificationIntervalTicks);

    private static bool TryAdvance(ref long timestamp, long minimumInterval)
    {
        var now = Stopwatch.GetTimestamp();
        while (true)
        {
            var previous = Volatile.Read(ref timestamp);
            if (previous != 0 && now - previous < minimumInterval)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref timestamp, now, previous) == previous)
            {
                return true;
            }
        }
    }

    private static long ToStopwatchTicks(TimeSpan value) =>
        Math.Max(1, (long)(value.TotalSeconds * Stopwatch.Frequency));
}
