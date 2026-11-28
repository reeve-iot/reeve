using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Adapters.Protocol.Session.Client;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workloads.Gateway.Cluster;

public interface IPluginInstanceRoster
{
    Task<IReadOnlyList<Guid>> ListEnabledAsync(CancellationToken cancellationToken);
}

public sealed class EfPluginInstanceRoster(ReeveDbContext db) : IPluginInstanceRoster
{
    public async Task<IReadOnlyList<Guid>> ListEnabledAsync(CancellationToken cancellationToken) =>
        await db.PluginInstances.AsNoTracking().Where(i => i.IsEnabled).Select(i => i.Id).ToListAsync(cancellationToken);
}

public interface ISessionOutagePass
{
    void Reset();

    Task RunAsync(CancellationToken cancellationToken);
}

public sealed class SessionOutagePass(
    IServiceScopeFactory scopes,
    IWorkloadClock clock,
    ISystemClock systemClock,
    IOptions<WorkloadGatewayOptions> options,
    ILogger<SessionOutagePass> logger) : ISessionOutagePass
{
    private readonly SessionOutageStreaks _streaks = new(GraceFor(options.Value));

    internal static TimeSpan GraceFor(WorkloadGatewayOptions gateway) =>
        gateway.InstallFenceMaxHold + ReconnectBackoff.DefaultMaxDelay + gateway.PresenceSweepInterval;

    public void Reset() => _streaks.Reset();

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<Guid> enabled;
        try
        {
            await using var rosterScope = scopes.CreateAsyncScope();
            enabled = await rosterScope.ServiceProvider.GetRequiredService<IPluginInstanceRoster>()
                .ListEnabledAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _streaks.Retain([]);
            throw;
        }

        _streaks.Retain(enabled);
        foreach (var instanceId in enabled)
        {
            await JudgeAsync(instanceId, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task JudgeAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var presence = scope.ServiceProvider.GetRequiredService<IAdapterSessionPresence>();
        var now = clock.UtcNow;
        var readAtUtc = systemClock.UtcNow;

        AdapterSessionReading reading;
        try
        {
            reading = await presence.ReadAsync(instanceId, cancellationToken).ConfigureAwait(false);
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
