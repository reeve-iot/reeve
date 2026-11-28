using Reeve.PluginAbstractions;

namespace Reeve.PluginDev.Observe;

internal sealed class ObserveRecordingConsumer(IAdapterObservationConsumer inner) : IAdapterObservationConsumer
{
    private readonly Lock _lock = new();
    private readonly Dictionary<ObservationGapReason, int> _gaps = [];
    private int _observations;
    private int _failed;

    public int Observations => Volatile.Read(ref _observations);

    public int Failed => Volatile.Read(ref _failed);

    public int Delivered => Observations + Failed;

    public IReadOnlyList<(ObservationGapReason Reason, int Count)> Gaps
    {
        get { lock (_lock) return [.. _gaps.OrderBy(g => g.Key).Select(g => (g.Key, g.Value))]; }
    }

    public IReadOnlySet<string> ObservedDataKinds => inner.ObservedDataKinds;

    public ObservedTelemetry ObservedTelemetry => inner.ObservedTelemetry;

    public ValueTask ObserveAsync(AdapterObservation observation, CancellationToken ct) => Apply(observation, ct);

    public ValueTask OnObservationGapAsync(AdapterObservationGap gap, CancellationToken ct)
    {
        lock (_lock) _gaps[gap.Reason] = _gaps.GetValueOrDefault(gap.Reason) + 1;
        return inner.OnObservationGapAsync(gap, ct);
    }

    private async ValueTask Apply(AdapterObservation observation, CancellationToken ct)
    {
        try
        {
            await inner.ObserveAsync(observation, ct);
        }
        catch (Exception)
        {
            Interlocked.Increment(ref _failed);
            throw;
        }

        Interlocked.Increment(ref _observations);
    }
}
