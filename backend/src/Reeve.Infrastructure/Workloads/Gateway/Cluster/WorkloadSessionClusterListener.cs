using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Cluster;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workloads.Gateway.Cluster;

public sealed class WorkloadSessionClusterListener(
    RedisWorkloadSessionRegistry registry,
    IWorkloadClusterBus bus,
    ILogger<WorkloadSessionClusterListener> logger) : IHostedService
{
    private readonly List<IDisposable> _subscriptions = new();

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Track(bus.Subscribe<WorkloadCommandNudge>(
            ClusterChannels.GatewayCommandNudge,
            (nudge, ct) => registry.OnCommandNudgeAsync(nudge, ct)));

        Track(bus.Subscribe<WorkloadCommandCompletedNudge>(
            ClusterChannels.GatewayCommandCompleted,
            (nudge, ct) => registry.OnCommandCompletedAsync(nudge, ct)));

        Track(bus.Subscribe<WorkloadSessionTerminateNudge>(
            ClusterChannels.GatewaySessionTerminate,
            (nudge, ct) => registry.OnTerminateNudgeAsync(nudge, ct)));

        Track(bus.Subscribe<WorkloadFrameNudge>(
            ClusterChannels.GatewayFrameNudge,
            (nudge, ct) => registry.OnFrameNudgeAsync(nudge, ct)));

        logger.LogInformation("Workload session cluster listener subscribed (command / completion / terminate / frame nudges).");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        IDisposable[] taken;
        lock (_subscriptions)
        {
            taken = [.. _subscriptions];
            _subscriptions.Clear();
        }

        foreach (var sub in taken)
        {
            try { sub.Dispose(); } catch { }
        }

        return Task.CompletedTask;
    }

    private void Track(IDisposable subscription)
    {
        lock (_subscriptions)
        {
            _subscriptions.Add(subscription);
        }
    }
}
