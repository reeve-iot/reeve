using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Threading.Channels;
using Reeve.PluginPackaging.Hosts;

namespace Reeve.Infrastructure.Security;

public sealed class OpenTlsRejections
{
    private const int MaxQueuedClears = 1024;

    private readonly object _gate = new();
    private readonly ConcurrentDictionary<TlsKey, Entry> _open = new();
    private int _count;
    private readonly Channel<ClearRequest> _clears = Channel.CreateBounded<ClearRequest>(new BoundedChannelOptions(MaxQueuedClears)
    {
        FullMode = BoundedChannelFullMode.Wait,
        SingleReader = true,
    });

    internal bool Any => Volatile.Read(ref _count) > 0;

    internal ChannelReader<ClearRequest> Clears => _clears.Reader;

    internal bool Contains(string subsystem, string host, string fingerprint) =>
        _open.TryGetValue(new TlsKey(subsystem, DnsHostName.Normalize(host)), out var entry) && entry.Fingerprints.Contains(fingerprint);

    internal void MarkOpen(string subsystem, string host, string fingerprint) =>
        Mark(new TlsKey(subsystem, DnsHostName.Normalize(host)), fingerprint);

    internal static long BeginRefresh() => Stopwatch.GetTimestamp();

    internal void Replace(IEnumerable<(TlsKey Key, string Fingerprint)> active, long readStartedAt)
    {
        var keep = active.ToLookup(item => item.Key, item => item.Fingerprint);
        lock (_gate)
        {
            foreach (var (key, entry) in _open)
            {
                if (entry.Stamp >= readStartedAt) continue;
                var still = entry.Fingerprints.Intersect(keep[key]);
                if (still.IsEmpty) _open.TryRemove(key, out _);
                else _open[key] = entry with { Fingerprints = still };
            }

            foreach (var item in keep.SelectMany(group => group.Select(fingerprint => (group.Key, fingerprint)))) MarkLocked(item.Key, item.fingerprint);
            _count = _open.Count;
        }
    }

    internal void HandshakeAccepted(string subsystem, string host, DateTimeOffset now)
    {
        if (!Any) return;
        var key = new TlsKey(subsystem, DnsHostName.Normalize(host));
        if (!_open.ContainsKey(key)) return;
        Entry? taken;
        lock (_gate)
        {
            if (!_open.TryRemove(key, out var removed)) return;
            taken = removed;
            _count = _open.Count;
        }

        foreach (var fingerprint in taken.Fingerprints)
        {
            if (!_clears.Writer.TryWrite(new ClearRequest(key, fingerprint, now))) Mark(key, fingerprint);
        }
    }

    internal void Reopen(ClearRequest clear) => Mark(clear.Key, clear.Fingerprint);

    private void Mark(TlsKey key, string fingerprint)
    {
        lock (_gate)
        {
            MarkLocked(key, fingerprint);
            _count = _open.Count;
        }
    }

    private void MarkLocked(TlsKey key, string fingerprint)
    {
        var stamp = Stopwatch.GetTimestamp();
        _open[key] = _open.TryGetValue(key, out var entry)
            ? new Entry(entry.Fingerprints.Add(fingerprint), stamp)
            : new Entry([fingerprint], stamp);
    }

    internal readonly record struct TlsKey(string Subsystem, string Host);

    private sealed record Entry(ImmutableHashSet<string> Fingerprints, long Stamp);

    internal readonly record struct ClearRequest(TlsKey Key, string Fingerprint, DateTimeOffset RequestedAt);
}
