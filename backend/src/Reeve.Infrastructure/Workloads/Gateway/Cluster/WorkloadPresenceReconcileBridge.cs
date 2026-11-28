using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Workloads;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workloads.Gateway.Cluster;

public sealed class WorkloadPresenceReconcileBridge : IHostedService
{
    private readonly IWorkloadPresenceNotifier notifier;
    private readonly IWorkloadReconcileTrigger trigger;
    private readonly ILogger<WorkloadPresenceReconcileBridge> logger;
    private IDisposable? subscription;

    public WorkloadPresenceReconcileBridge(
        IWorkloadPresenceNotifier notifier,
        IWorkloadReconcileTrigger trigger,
        ILogger<WorkloadPresenceReconcileBridge> logger)
    {
        this.notifier = notifier;
        this.trigger = trigger;
        this.logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        subscription = notifier.Subscribe(async (presenceEvent, ct) =>
        {
            try
            {
                await trigger.RequestInstanceAsync(
                    presenceEvent.InstanceId, WorkloadReconcileReasons.Presence, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "Presence-driven reconcile nudge for {InstanceId} failed; the drift pass remains the backstop.",
                    presenceEvent.InstanceId);
            }
        });
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        subscription?.Dispose();
        subscription = null;
        return Task.CompletedTask;
    }
}
