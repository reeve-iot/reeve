using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workloads.Gateway;

internal sealed partial class WorkloadSessionReloadGuard(
    WorkloadRegistrationFence fence,
    IWorkloadLocalSessionEvacuator evacuator,
    ObservationLocalSessions localSessions,
    IServiceScopeFactory scopeFactory,
    IOptions<WorkloadGatewayOptions> options,
    IPluginRollFenceCheck fenceCheck,
    ILogger<WorkloadSessionReloadGuard> logger,
    TimeProvider time)
{
    public async ValueTask<IAsyncDisposable> BeginAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        await fenceCheck.CheckBeforeFenceAsync(cancellationToken).ConfigureAwait(false);
        var workloads = await ResolveWorkloadInstanceIdsAsync(instanceId, cancellationToken).ConfigureAwait(false);
        if (workloads.Count == 0)
        {
            return NothingToFence.Instance;
        }

        var reason = $"the plugin instance {instanceId} is being reloaded on this replica";

        await fenceCheck.CheckBeforeFenceAsync(cancellationToken).ConfigureAwait(false);

        var hold = fence.Hold(workloads, reason, options.Value.InstallFenceMaxHold);
        try
        {
            foreach (var workload in workloads)
            {
                await evacuator.EvacuateLocalAsync(workload, reason, cancellationToken).ConfigureAwait(false);
            }

            await WaitForLocalLoopsAsync(workloads, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            hold.Dispose();
            throw;
        }

        LogInstancesFenced(logger, workloads.Count, instanceId);
        return new Bracket(hold, instanceId, logger);
    }

    private async Task WaitForLocalLoopsAsync(IReadOnlyList<Guid> workloads, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(options.Value.InstallEvacuationTimeout, time);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);

        foreach (var workload in workloads)
        {
            try
            {
                await localSessions.WhenOldLoopsExitedAsync(workload, Guid.Empty, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(
                    "Reloading with workload instance {WorkloadInstanceId} still live after {Timeout}: its session "
                    + "did not finish closing, so the reloaded plugin may not be told what the old one held.",
                    workload, options.Value.InstallEvacuationTimeout);
            }
        }
    }

    private async Task<IReadOnlyList<Guid>> ResolveWorkloadInstanceIdsAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var repository = scope.ServiceProvider.GetRequiredService<IWorkloadInstanceRepository>();
            var instances = await repository.ListByPluginInstanceAsync(instanceId, cancellationToken).ConfigureAwait(false);
            return [.. instances.Select(instance => instance.Id)];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(
                ex,
                "Reloading plugin instance {InstanceId} WITHOUT fencing its workload sessions: its workload "
                + "instances could not be resolved, so this reload may leave an owner untold.",
                instanceId);
            return [];
        }
    }

    private sealed class NothingToFence : IAsyncDisposable
    {
        public static readonly NothingToFence Instance = new();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Bracket(IWorkloadFenceHold hold, Guid instanceId, ILogger logger) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            if (hold.Expired)
            {
                logger.LogWarning(
                    "The registration fence for plugin instance {InstanceId} expired before its reload finished; "
                    + "sessions that reconnected after it lifted may be bound to the outgoing plugin.",
                    instanceId);
            }

            hold.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Fenced {WorkloadCount} workload instance(s) of plugin instance {InstanceId} for its reload.")]
    private static partial void LogInstancesFenced(ILogger logger, int workloadCount, Guid instanceId);
}
