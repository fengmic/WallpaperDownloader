using System.Diagnostics;
using SteamKit2;
using CDN = SteamKit2.CDN;

namespace WallpaperDownloader.Core.Services;

/// <summary>
/// Keeps a small amount of in-memory health data for one manifest download.
/// A bad CDN is cooled down instead of being selected on every retry.
/// </summary>
internal interface ICdnNodeSelector
{
    CDN.Server Select(IReadOnlyList<CDN.Server> servers);
    void RecordSuccess(CDN.Server server, TimeSpan elapsed, long bytes);
    void RecordFailure(CDN.Server server);
}

internal sealed class CdnNodeSelector : ICdnNodeSelector
{
    private sealed class NodeState
    {
        public double LatencyMilliseconds = 500;
        public double ThroughputBytesPerSecond = 1_000_000;
        public int ConsecutiveFailures;
        public DateTimeOffset CooldownUntil;
        public long LastUsedTicks;
    }

    private readonly Dictionary<string, NodeState> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _sync = new();

    public CDN.Server Select(IReadOnlyList<CDN.Server> servers)
    {
        if (servers.Count == 0)
        {
            throw new InvalidOperationException("没有可用的 Steam CDN 节点。");
        }

        lock (_sync)
        {
            var now = DateTimeOffset.UtcNow;
            var candidates = servers
                .Select(server => (Server: server, State: GetState(GetKey(server))))
                .Where(pair => pair.State.CooldownUntil <= now)
                .ToArray();
            if (candidates.Length == 0)
            {
                candidates = servers
                    .Select(server => (Server: server, State: GetState(GetKey(server))))
                    .OrderBy(pair => pair.State.CooldownUntil)
                    .Take(1)
                    .ToArray();
            }

            var selected = candidates
                .OrderBy(pair => Score(pair.State))
                .ThenBy(pair => pair.State.LastUsedTicks)
                .First()
                .Server;
            GetState(GetKey(selected)).LastUsedTicks = Stopwatch.GetTimestamp();
            return selected;
        }
    }

    public void RecordSuccess(CDN.Server server, TimeSpan elapsed, long bytes)
    {
        lock (_sync)
        {
            var state = GetState(GetKey(server));
            var milliseconds = Math.Max(1, elapsed.TotalMilliseconds);
            var throughput = bytes <= 0 ? state.ThroughputBytesPerSecond : bytes / elapsed.TotalSeconds;
            state.LatencyMilliseconds = Ewma(state.LatencyMilliseconds, milliseconds, 0.25);
            state.ThroughputBytesPerSecond = Ewma(state.ThroughputBytesPerSecond, Math.Max(1, throughput), 0.25);
            state.ConsecutiveFailures = 0;
            state.CooldownUntil = DateTimeOffset.UtcNow;
        }
    }

    public void RecordFailure(CDN.Server server)
    {
        lock (_sync)
        {
            var state = GetState(GetKey(server));
            state.ConsecutiveFailures = Math.Min(state.ConsecutiveFailures + 1, 8);
            var seconds = Math.Min(60, Math.Pow(2, state.ConsecutiveFailures - 1));
            state.CooldownUntil = DateTimeOffset.UtcNow.AddSeconds(seconds);
        }
    }

    private NodeState GetState(string key)
    {
        if (!_states.TryGetValue(key, out var state))
        {
            state = new NodeState();
            _states[key] = state;
        }

        return state;
    }

    private static string GetKey(CDN.Server server) =>
        string.IsNullOrWhiteSpace(server.Host) ? server.ToString() : server.Host;

    private static double Score(NodeState state)
    {
        var failurePenalty = 1 + state.ConsecutiveFailures * 4;
        var throughputPenalty = Math.Max(0.1, state.ThroughputBytesPerSecond / 1_000_000);
        return state.LatencyMilliseconds * failurePenalty / throughputPenalty;
    }

    private static double Ewma(double previous, double current, double weight) =>
        previous + (current - previous) * weight;
}
