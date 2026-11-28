using InfraDispatch = Reeve.Infrastructure.Workloads.Gateway.WorkloadCommandDispatch;
using Reeve.Adapters.Protocol;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using SdkDispatch = Reeve.PluginAbstractions.WorkloadCommandDispatch;

namespace Reeve.Infrastructure.Plugins;

internal sealed class WorkloadCommandSender(
    Guid pluginInstanceId,
    IWorkloadInstanceRepository instanceRepository,
    IWorkloadSessionRegistry sessionRegistry) : IWorkloadCommandSender
{
    public async ValueTask<SdkDispatch> SendAdapterCommandAsync(
        string workloadId, AdapterCommand command, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workloadId);
        ArgumentNullException.ThrowIfNull(command);

        var owned = await instanceRepository.ListByPluginInstanceAsync(pluginInstanceId, ct).ConfigureAwait(false);

        var targets = owned
            .Where(i => string.Equals(i.WorkloadId, workloadId, StringComparison.Ordinal))
            .ToList();

        if (targets.Count == 0)
        {
            return SdkDispatch.NoTarget;
        }

        var delivered = 0;
        var failed = 0;
        var noSession = 0;

        foreach (var target in targets)
        {
            var outcome = await sessionRegistry.SendCommandAsync(target.Id, command, ct).ConfigureAwait(false);
            switch (outcome)
            {
                case InfraDispatch.Delivered:
                    delivered++;
                    break;
                case InfraDispatch.SendFailed:
                    failed++;
                    break;
                default:
                    noSession++;
                    break;
            }
        }

        var summary = Summarize(delivered, failed, noSession);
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

        var owned = await instanceRepository.ListByPluginInstanceAsync(pluginInstanceId, ct).ConfigureAwait(false);
        var target = owned.FirstOrDefault(i => string.Equals(i.WorkloadId, workloadId, StringComparison.Ordinal));
        if (target is null)
        {
            return WorkloadCommandAwaitResult.NoTarget;
        }

        var outcome = await sessionRegistry
            .SendCommandAndAwaitAsync(target.Id, command, timeout, ct)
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

        var owned = await instanceRepository.ListByPluginInstanceAsync(pluginInstanceId, ct).ConfigureAwait(false);
        var targets = owned
            .Where(i => string.Equals(i.WorkloadId, workloadId, StringComparison.Ordinal))
            .ToList();

        if (targets.Count == 0)
        {
            return WorkloadSessionOwnership.NoTarget;
        }

        var sawRemote = false;
        var sawUnknown = false;

        foreach (var target in targets)
        {
            var locality = await sessionRegistry.GetLocalityAsync(target.Id, ct).ConfigureAwait(false);
            switch (locality)
            {
                case WorkloadSessionLocality.Local:
                    return WorkloadSessionOwnership.Local;
                case WorkloadSessionLocality.Remote:
                    sawRemote = true;
                    break;
                case WorkloadSessionLocality.Unknown:
                    sawUnknown = true;
                    break;
                default:
                    break;
            }
        }

        if (sawRemote) return WorkloadSessionOwnership.Remote;
        return sawUnknown ? WorkloadSessionOwnership.Unknown : WorkloadSessionOwnership.NoSession;
    }

    private static WorkloadCommandDispatchOutcome Summarize(int delivered, int failed, int noSession)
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
