using Reeve.PluginAbstractions;

namespace Reeve.PluginObservation;

public sealed class ObserveRecordingConsumer(IAdapterObservationConsumer inner) : IAdapterObservationConsumer
{
    private int _observations;
    private int _failed;

    public int Observations => Volatile.Read(ref _observations);

    public int Failed => Volatile.Read(ref _failed);

    public int Delivered => Observations + Failed;

    public IReadOnlySet<string> ObservedDataKinds => inner.ObservedDataKinds;

    public ObservedTelemetry ObservedTelemetry => inner.ObservedTelemetry;

    public ValueTask ObserveAsync(AdapterObservation observation, CancellationToken ct) => Apply(observation, ct);

    public ValueTask OnObservationGapAsync(AdapterObservationGap gap, CancellationToken ct) =>
        inner.OnObservationGapAsync(gap, ct);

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
