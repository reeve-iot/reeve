using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Generations;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workloads.Gateway.Outage;

public interface ISessionOutagePass
{
    void Reset();

    Task RunAsync(CancellationToken cancellationToken);
}

public sealed class SessionOutagePass(
    IServiceScopeFactory scopes,
    IConfigView<PluginConfig> plugins,
    IConfigView<DeploymentState> deployments,
    IWorkloadClock clock,
    ISystemClock systemClock,
    ILogger<SessionOutagePass> logger) : ISessionOutagePass
{
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(90);

    private readonly SessionOutageStreaks _streaks = new(Grace);

    public void Reset() => _streaks.Reset();

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (plugins.TryGet() is not { } config || deployments.TryGet() is not { } deployment)
        {
            _streaks.Retain([]);
            return;
        }

        List<Guid> enabled = [.. config.Instances.Rows.Where(row => row.Value.IsEnabled).Select(row => row.Key)];
        _streaks.Retain(enabled);
        foreach (var instanceId in enabled)
        {
            await JudgeAsync(deployment, instanceId, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task JudgeAsync(DeploymentState deployment, Guid instanceId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var presence = scope.ServiceProvider.GetRequiredService<IAdapterSessionPresence>();
        var now = clock.UtcNow;
        var readAtUtc = systemClock.UtcNow;

        AdapterSessionReading reading;
        try
        {
            reading = await presence.ReadRememberedAsync(deployment, instanceId, cancellationToken).ConfigureAwait(false);
            if (_streaks.Observe(instanceId, reading, now).Record)
            {
                reading = await presence.ReadAsync(instanceId, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (!IsOurCancellation(ex, cancellationToken))
        {
            _streaks.Break(instanceId);
            logger.LogWarning(ex, "Reading the adapter session of plugin instance {InstanceId} failed; nothing is recorded.", instanceId);
            return;
        }

        if (!_streaks.Observe(instanceId, reading, now).Record)
        {
            return;
        }

        try
        {
            var outage = scope.ServiceProvider.GetRequiredService<IPluginInstanceOutage>();
            var marked = await outage.RecordSessionAbsentAsync(instanceId, readAtUtc, cancellationToken).ConfigureAwait(false);
            if (marked.Count == 0)
            {
                return;
            }

            if (await presence.ReadAsync(instanceId, cancellationToken).ConfigureAwait(false) == AdapterSessionReading.Present)
            {
                await outage.LiftAsync(instanceId, marked, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (!IsOurCancellation(ex, cancellationToken))
        {
            logger.LogWarning(ex, "Recording the absent adapter session of plugin instance {InstanceId} failed; the next tick retries.", instanceId);
        }
    }

    private static bool IsOurCancellation(Exception ex, CancellationToken cancellationToken) =>
        ex is OperationCanceledException && cancellationToken.IsCancellationRequested;
}
