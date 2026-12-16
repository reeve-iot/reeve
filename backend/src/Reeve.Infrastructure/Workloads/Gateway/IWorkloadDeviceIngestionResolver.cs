using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Workloads.Gateway;

public interface IWorkloadDeviceIngestionResolver
{
    ValueTask<IDeviceEventSink?> ResolveAsync(Guid workloadInstanceId, CancellationToken cancellationToken = default);

    ValueTask RetirePluginInstanceAsync(Guid moduleInstanceId, bool blockFutureResolutions = true) => ValueTask.CompletedTask;

    ValueTask ActivatePluginInstanceAsync(Guid moduleInstanceId) => ValueTask.CompletedTask;

    ValueTask<bool> TryActivatePluginInstanceAsync(Guid moduleInstanceId) => ValueTask.FromResult(false);

    long LifecycleGenerationOf(Guid moduleInstanceId);

    ValueTask ForgetPluginInstanceAsync(Guid moduleInstanceId) => ValueTask.CompletedTask;

    ValueTask<Guid?> FindStoppedOwnerAsync(Guid workloadInstanceId, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<Guid?>(null);

    async ValueTask<WorkloadIngestionTarget?> ResolveTargetAsync(Guid workloadInstanceId, CancellationToken cancellationToken = default)
    {
        var sink = await ResolveAsync(workloadInstanceId, cancellationToken).ConfigureAwait(false);
        return sink is null ? null : new WorkloadIngestionTarget(sink, Guid.Empty, string.Empty, string.Empty);
    }
}

public readonly record struct WorkloadIngestionTarget(IDeviceEventSink Sink, Guid ModuleInstanceId, string ModuleId, string WorkloadId);
