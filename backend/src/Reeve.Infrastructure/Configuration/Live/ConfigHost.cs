using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Generations;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster;

namespace Reeve.Infrastructure.Configuration.Live;

public sealed partial class ConfigHost(
    IEnumerable<IConfigSnapshot> snapshots,
    IClusterBus bus,
    IAlertRegistry alerts,
    IReplicaIdentity replica,
    TimeProvider time,
    ILogger<ConfigHost> logger) : BackgroundService, IHostedLifecycleService
{
    public const string AlertKind = "configuration.not_loaded";

    private const int FailedLoadsToAlert = 2;
    private const int RetriesPerFullReload = 12;

    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);

    public Task StartingAsync(CancellationToken cancellationToken) => ReloadAsync(snapshots, cancellationToken);

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var messages = bus.Subscribe<string>(
            ClusterChannels.ConfigurationChanged,
            (name, ct) => ReloadAsync(snapshots.Where(snapshot => snapshot.Group.ToString() == name), ct),
            ct => ReloadAsync(snapshots, ct));
        await Task.WhenAll(snapshots.Select(snapshot => FollowAsync(snapshot, stoppingToken))).ConfigureAwait(false);
    }

    private static async Task ReloadAsync(IEnumerable<IConfigSnapshot> snapshots, CancellationToken cancellationToken) =>
        await Task.WhenAll(snapshots.Select(snapshot => snapshot.ReloadAsync(cancellationToken)))
            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    private async Task FollowAsync(IConfigSnapshot snapshot, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(RetryInterval, time);
        bool? alerted = null;
        for (var tick = 1; ; tick++)
        {
            alerted = await SettleAlertAsync(snapshot, alerted, cancellationToken).ConfigureAwait(false);
            await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false);
            if (snapshot.Status.FailedLoads > 0 || tick % RetriesPerFullReload == 0)
            {
                await ReloadAsync([snapshot], cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<bool?> SettleAlertAsync(IConfigSnapshot snapshot, bool? alerted, CancellationToken cancellationToken)
    {
        var failedLoads = snapshot.Status.FailedLoads;
        var failing = failedLoads >= FailedLoadsToAlert;
        if (failing == alerted || (!failing && failedLoads > 0))
        {
            return alerted;
        }

        var kind = AlertKindCatalog.All[AlertKind];
        var group = snapshot.Group.ToString();
        var fingerprint = AlertFingerprint.Create(kind, new Dictionary<string, string?> { ["group"] = group });
        try
        {
            if (failing)
            {
                var message = AlertMessages.Fill(kind.MessageTemplate, new Dictionary<string, string> { ["group"] = group, ["replica"] = replica.ReplicaId });
                var severity = snapshot.Group is ConfigGroup.Access or ConfigGroup.Plugins ? IssueSeverity.Critical : IssueSeverity.Warning;
                await alerts.RaiseAsync(
                    new AlertRaiseRequest(fingerprint, severity, new AlertPayload(message, null, null, kind.DocumentationPath, null), time.GetUtcNow()),
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await alerts.ClearAsync(fingerprint.Hash, time.GetUtcNow(), cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            return failing;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogAlertFailed(logger, exception, snapshot.Group);
            return alerted;
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "The alert of the configuration group {Group} was not written; it is tried again.")]
    private static partial void LogAlertFailed(ILogger logger, Exception exception, ConfigGroup group);
}
