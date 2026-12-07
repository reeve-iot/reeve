using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;
using Reeve.Domain.Alerts;
using Reeve.PluginPackaging.Hosts;

namespace Reeve.Infrastructure.Security;

public sealed class OpenEgressAlerts
{
    private const int MaxQueuedClears = 1024;
    private const int UnknownPort = -1;

    private readonly TimeProvider _time;
    private readonly object _refreshGate = new();
    private readonly ConcurrentDictionary<AlertKey, long> _open = new();
    private int _count;
    private readonly Channel<ClearRequest> _clears = Channel.CreateBounded<ClearRequest>(new BoundedChannelOptions(MaxQueuedClears)
    {
        FullMode = BoundedChannelFullMode.Wait,
        SingleReader = true,
    });

    public OpenEgressAlerts() : this(TimeProvider.System)
    {
    }

    internal OpenEgressAlerts(TimeProvider time) => _time = time;

    internal int Count => Volatile.Read(ref _count);

    internal ChannelReader<ClearRequest> Clears => _clears.Reader;

    internal bool Contains(AlertFingerprint fingerprint) =>
        AlertKey.From(fingerprint.Parameters) is { } key && _open.ContainsKey(key);

    internal void MarkOpen(AlertFingerprint fingerprint)
    {
        if (AlertKey.From(fingerprint.Parameters) is { } key) Mark(key);
    }

    internal static long BeginRefresh() => Stopwatch.GetTimestamp();

    internal void Replace(IEnumerable<AlertKey> active, long readStartedAt)
    {
        var keep = active.ToHashSet();
        lock (_refreshGate)
        {
            foreach (var entry in _open)
            {
                if (entry.Value < readStartedAt && !keep.Contains(entry.Key) && _open.TryRemove(entry)) Interlocked.Decrement(ref _count);
            }

            foreach (var key in keep) Mark(key);
        }
    }

    internal void CallAllowed(string subsystem, Guid? pluginInstanceId, string? host, int? port)
    {
        if (Volatile.Read(ref _count) == 0 || string.IsNullOrWhiteSpace(host)) return;
        var key = new AlertKey(subsystem, pluginInstanceId, DnsHostName.Normalize(host), port ?? UnknownPort);
        if (!_open.ContainsKey(key)) return;
        if (EgressAlertFingerprint.TryCreate(subsystem, pluginInstanceId, host, port) is not { } fingerprint) return;
        var requestedAt = _time.GetUtcNow();
        if (!_open.TryRemove(key, out _)) return;
        Interlocked.Decrement(ref _count);
        if (!_clears.Writer.TryWrite(new ClearRequest(key, fingerprint.Hash, requestedAt))) Mark(key);
    }

    internal void Reopen(ClearRequest clear) => Mark(clear.Key);

    private void Mark(AlertKey key)
    {
        var stamp = Stopwatch.GetTimestamp();
        if (_open.TryAdd(key, stamp)) Interlocked.Increment(ref _count);
        else _open[key] = stamp;
    }

    internal readonly record struct AlertKey(string Subsystem, Guid? Instance, string Host, int Port)
    {
        public static AlertKey? From(IReadOnlyDictionary<string, string> parameters)
        {
            if (!parameters.TryGetValue("subsystem", out var subsystem) || !parameters.TryGetValue("host", out var host)) return null;
            Guid? instance = parameters.TryGetValue("pluginInstanceId", out var id) && Guid.TryParseExact(id, "D", out var parsed) ? parsed : null;
            var port = parameters.TryGetValue("port", out var text) && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                ? number : UnknownPort;
            return new AlertKey(subsystem, instance, host, port);
        }
    }

    internal readonly record struct ClearRequest(AlertKey Key, string Fingerprint, DateTimeOffset RequestedAt);
}
