using InfraDispatch = Reeve.Infrastructure.Workloads.Gateway.WorkloadCommandDispatch;
using Reeve.Adapters.Protocol;
using Reeve.Application.Generations;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Sessions;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using SdkDispatch = Reeve.PluginAbstractions.WorkloadCommandDispatch;

namespace Reeve.Infrastructure.Plugins;

internal sealed class WorkloadCommandSender(
    Guid pluginInstanceId,
    IConfigView<DeploymentState> deployments,
    IWorkloadInstanceRepository instanceRepository,
    IWorkloadSessionRegistry sessionRegistry) : IWorkloadCommandSender
{
    public async ValueTask<SdkDispatch> SendAdapterCommandAsync(
        string workloadId, AdapterCommand command, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workloadId);
        ArgumentNullException.ThrowIfNull(command);

        var targets = await OwnedInstancesAsync(workloadId, ct).ConfigureAwait(false);

        if (targets.Count == 0)
        {
            return SdkDispatch.NoTarget;
        }

        var delivered = 0;
        var failed = 0;

        foreach (var target in targets)
        {
            var outcome = await sessionRegistry.SendCommandAsync(target, command, ct).ConfigureAwait(false);
            switch (outcome)
            {
                case InfraDispatch.Delivered:
                    delivered++;
                    break;
                case InfraDispatch.SendFailed:
                    failed++;
                    break;
            }
        }

        var summary = Summarize(delivered, failed);
        return new SdkDispatch(summary, targets.Count, delivered, failed);
    }

    public async Task<WorkloadCommandAwaitResult> SendAdapterCommandAndAwaitAsync(
        string workloadId, AdapterCommand command, TimeSpan timeout, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workloadId);
        ArgumentNullException.ThrowIfNull(command);

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);

        if (command.CorrelationId == Guid.Empty)
        {
            throw new ArgumentException("A correlated command await requires a non-empty CorrelationId.", nameof(command));
        }

        var targets = await OwnedInstancesAsync(workloadId, ct).ConfigureAwait(false);
        if (targets.Count == 0)
        {
            return WorkloadCommandAwaitResult.NoTarget;
        }

        var outcome = await sessionRegistry
            .SendCommandAndAwaitAsync(targets[0], command, timeout, ct)
            .ConfigureAwait(false);

        return outcome.Status switch
        {
            WorkloadCommandAwaitStatus.Completed => WorkloadCommandAwaitResult.Completed(outcome.Response!),
            WorkloadCommandAwaitStatus.Timeout => WorkloadCommandAwaitResult.Timeout,
            WorkloadCommandAwaitStatus.SendFailed => WorkloadCommandAwaitResult.SendFailed,
            _ => WorkloadCommandAwaitResult.NoSession,
        };
    }

    public async ValueTask<WorkloadSessionOwnership> GetSessionOwnershipAsync(string workloadId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workloadId);

        var targets = await OwnedInstancesAsync(workloadId, ct).ConfigureAwait(false);

        if (targets.Count == 0)
        {
            return WorkloadSessionOwnership.NoTarget;
        }

        var sawRemote = false;
        var sawUnknown = false;

        foreach (var target in targets)
        {
            switch (await sessionRegistry.LocateAsync(target, ct).ConfigureAwait(false))
            {
                case AdapterSessionLocation.Here:
                    return WorkloadSessionOwnership.Local;
                case AdapterSessionLocation.At:
                    sawRemote = true;
                    break;
                case AdapterSessionLocation.NotKnownYet:
                    sawUnknown = true;
                    break;
            }
        }

        if (sawRemote) return WorkloadSessionOwnership.Remote;
        return sawUnknown ? WorkloadSessionOwnership.Unknown : WorkloadSessionOwnership.NoSession;
    }

    private async ValueTask<IReadOnlyList<Guid>> OwnedInstancesAsync(string workloadId, CancellationToken ct)
    {
        if (deployments.TryGet() is { } state)
        {
            Guid[] held = [.. state.WorkloadsOf(pluginInstanceId)
                .Where(workload => string.Equals(workload.WorkloadId, workloadId, StringComparison.Ordinal))
                .Select(workload => workload.Id)];
            if (held.Length > 0)
            {
                return held;
            }
        }

        var stored = await instanceRepository.ListByPluginInstanceAsync(pluginInstanceId, ct).ConfigureAwait(false);
        return [.. stored
            .Where(workload => string.Equals(workload.WorkloadId, workloadId, StringComparison.Ordinal))
            .Select(workload => workload.Id)];
    }

    private static WorkloadCommandDispatchOutcome Summarize(int delivered, int failed)
    {
        if (delivered > 0)
        {
            return failed > 0 ? WorkloadCommandDispatchOutcome.PartialDelivered : WorkloadCommandDispatchOutcome.Delivered;
        }

        if (failed > 0)
        {
            return WorkloadCommandDispatchOutcome.SendFailed;
        }

        return WorkloadCommandDispatchOutcome.NoSession;
    }
}
