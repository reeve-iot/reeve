using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workloads.Gateway.Sessions;

internal sealed partial class AdapterSessionReconcile(
    IWorkloadSessionRegistry registry, IWorkloadReconcileNudge reconcile, ILogger<AdapterSessionReconcile> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        registry.LocalSessionOpened += OnChanged;
        registry.LocalSessionClosed += OnChanged;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        registry.LocalSessionOpened -= OnChanged;
        registry.LocalSessionClosed -= OnChanged;
        return Task.CompletedTask;
    }

    private void OnChanged(WorkloadSessionInfo session) => _ = NudgeAsync(session.InstanceId);

    private async Task NudgeAsync(Guid instanceId)
    {
        try
        {
            await reconcile.NudgeInstanceAsync(instanceId, WorkloadReconcileReasons.Presence).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogReconcileFailed(logger, exception, instanceId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The session change of workload {InstanceId} could not ask for a reconcile; the periodic pass repairs it.")]
    private static partial void LogReconcileFailed(ILogger logger, Exception exception, Guid instanceId);
}
