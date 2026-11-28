using System.Collections.Concurrent;

namespace Reeve.Infrastructure.Plugins;

internal readonly record struct TelemetrySeriesKey(Guid DeviceSourceId, string MetricName);

internal readonly record struct TelemetryLastValue(string Value, DateTimeOffset RecordedAtUtc, DateTimeOffset? RefreshedAtUtc = null)
{
    public DateTimeOffset WrittenAtUtc => RefreshedAtUtc is { } refreshed && refreshed > RecordedAtUtc ? refreshed : RecordedAtUtc;
}

internal readonly record struct TelemetryCopyKey(TelemetrySeriesKey Series, string? Predecessor, string Value);

internal readonly record struct TelemetryAdvance(TelemetrySeriesKey Series, TelemetryLastValue Next, TelemetryLastValue? Expected);

internal interface ITelemetryLastValueStore
{
    bool ClaimsCopies { get; }

    TimeSpan? RecordRefreshAge { get; }

    Task<IReadOnlyDictionary<TelemetrySeriesKey, TelemetryLastValue>> ReadAsync(
        IReadOnlyCollection<TelemetrySeriesKey> series, CancellationToken cancellationToken);

    Task<IReadOnlySet<TelemetryCopyKey>> ClaimAsync(
        IReadOnlyCollection<TelemetryCopyKey> copies, TimeSpan window, CancellationToken cancellationToken);

    Task ReleaseAsync(IReadOnlyCollection<TelemetryCopyKey> claims, CancellationToken cancellationToken);

    Task SettleAsync(IReadOnlyCollection<TelemetryCopyKey> claims, DateTimeOffset expiresAtUtc, CancellationToken cancellationToken);

    Task AdvanceAsync(IReadOnlyCollection<TelemetryAdvance> advances, CancellationToken cancellationToken);
}

internal sealed class TelemetryStreamPredecessors
{
    private readonly ConcurrentDictionary<TelemetrySeriesKey, string> previous = new();

    public string? Advance(TelemetrySeriesKey series, string value, string? clusterValue)
    {
        string? before = null;
        previous.AddOrUpdate(series, value, (_, current) =>
        {
            before = current;
            return value;
        });
        return before ?? (clusterValue == value ? null : clusterValue);
    }

    public void Forget(IReadOnlyCollection<Guid> deviceSourceIds)
    {
        foreach (var key in previous.Keys.Where(k => deviceSourceIds.Contains(k.DeviceSourceId)))
        {
            previous.TryRemove(key, out _);
        }
    }
}
