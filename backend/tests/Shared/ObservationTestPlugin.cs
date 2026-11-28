using Reeve.PluginAbstractions;

namespace Reeve.Tests.Shared;

public static class ObservationTestPlugin
{
    public static IReevePlugin Of(IAdapterObservationConsumer consumer, IAdapterObservationCheckpointSource? checkpoints = null) =>
        checkpoints is null ? new ConsumerOnly(consumer) : new ConsumerAndCheckpoints(consumer, checkpoints);

    private class ConsumerOnly(IAdapterObservationConsumer consumer) : IReevePlugin, IAdapterObservationConsumer
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public IReadOnlySet<string> ObservedDataKinds => consumer.ObservedDataKinds;
        public ObservedTelemetry ObservedTelemetry => consumer.ObservedTelemetry;
        public ValueTask ObserveAsync(AdapterObservation observation, CancellationToken ct) =>
            consumer.ObserveAsync(observation, ct);
        public ValueTask OnObservationGapAsync(AdapterObservationGap gap, CancellationToken ct) =>
            consumer.OnObservationGapAsync(gap, ct);
    }

    private sealed class ConsumerAndCheckpoints(IAdapterObservationConsumer consumer, IAdapterObservationCheckpointSource checkpoints)
        : ConsumerOnly(consumer), IAdapterObservationCheckpointSource
    {
        public ValueTask<AdapterObservationCheckpoint?> CreateCheckpointAsync(WorkloadInstanceRef instance, CancellationToken ct) =>
            checkpoints.CreateCheckpointAsync(instance, ct);
        public ValueTask RestoreCheckpointAsync(WorkloadInstanceRef instance, string checkpointJson, CancellationToken ct) =>
            checkpoints.RestoreCheckpointAsync(instance, checkpointJson, ct);
    }
}
