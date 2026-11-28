using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workloads.Gateway;

public sealed class KnownWorkloadInstanceIds(IServiceScopeFactory scopeFactory, TimeProvider time, ILogger<KnownWorkloadInstanceIds> logger)
{
    internal static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan MinRefreshInterval = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan FailureLogInterval = TimeSpan.FromMinutes(1);

    private sealed record Snapshot(HashSet<Guid> Ids, DateTimeOffset At);

    private readonly object gate = new();
    private readonly SemaphoreSlim refreshing = new(1, 1);
    private volatile Snapshot snapshot = new([], DateTimeOffset.MinValue);
    private DateTimeOffset lastAttempt = DateTimeOffset.MinValue;
    private DateTimeOffset lastFailureLog = DateTimeOffset.MinValue;

    public async Task<IReadOnlySet<Guid>> ReadAsync(CancellationToken cancellationToken)
    {
        var startedAt = time.GetUtcNow();
        using var scope = scopeFactory.CreateScope();
        var instances = scope.ServiceProvider.GetRequiredService<IWorkloadInstanceRepository>();
        var ids = (await instances.ListRefsAsync(cancellationToken).ConfigureAwait(false)).Select(instance => instance.Id).ToHashSet();
        ids.Add(MatterBridgeWellKnownIds.MatterBridge);
        lock (gate)
        {
            if (startedAt >= snapshot.At)
            {
                snapshot = new Snapshot(ids, startedAt);
            }
        }

        return ids;
    }

    public async Task<bool> IsKnownAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        if (instanceId == MatterBridgeWellKnownIds.MatterBridge)
        {
            return true;
        }

        var current = snapshot;
        if (time.GetUtcNow() - current.At < MaxAge && current.Ids.Contains(instanceId))
        {
            return true;
        }

        if (time.GetUtcNow() - lastAttempt < MinRefreshInterval || !await refreshing.WaitAsync(0, CancellationToken.None).ConfigureAwait(false))
        {
            return snapshot.Ids.Contains(instanceId);
        }

        try
        {
            if (time.GetUtcNow() - lastAttempt >= MinRefreshInterval)
            {
                lastAttempt = time.GetUtcNow();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(LookupTimeout);
                try
                {
                    await ReadAsync(timeout.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    LogLookupFailure(ex);
                }
            }

            return snapshot.Ids.Contains(instanceId);
        }
        finally
        {
            refreshing.Release();
        }
    }

    private void LogLookupFailure(Exception exception)
    {
        var now = time.GetUtcNow();
        if (now - lastFailureLog < FailureLogInterval)
        {
            return;
        }

        lastFailureLog = now;
        logger.LogWarning(exception, "Could not list workload instances for gateway diagnostics; ids outside the last list are not recorded.");
    }
}
