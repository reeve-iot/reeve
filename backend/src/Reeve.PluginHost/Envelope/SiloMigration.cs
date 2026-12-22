using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Runtime;
using Orleans.Runtime.Placement;
using Reeve.PluginHost.Cluster;
using Reeve.PluginHost.Protocol;

namespace Reeve.PluginHost.Envelope;

internal sealed partial class SiloMigration(
    LocalMigrants migrants,
    IClusterMembershipService membership,
    IClusterManifestProvider manifests,
    ILocalSiloDetails local,
    TimeProvider clock,
    ILoggerFactory loggers) : ILifecycleParticipant<ISiloLifecycle>
{
    private static readonly TimeSpan MoveShare = PoolSilo.StopBudget - PoolDeadlines.ShutdownTeardown;

    private readonly ILogger logger = loggers.CreateLogger<SiloMigration>();

    public void Participate(ISiloLifecycle lifecycle) =>
        lifecycle.Subscribe(nameof(SiloMigration), ServiceLifecycleStage.Active, _ => Task.CompletedTask, MigrateAsync);

    private async Task MigrateAsync(CancellationToken cancellationToken)
    {
        using var share = new CancellationTokenSource(MoveShare, clock);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, share.Token);
        var asked = new HashSet<IGrainContext>();
        await MoveAsync(migrant => migrant.GrainInstance is not PoolSupervisorGrain, asked, bound.Token, cancellationToken).ConfigureAwait(false);
        await MoveAsync(_ => true, asked, bound.Token, cancellationToken).ConfigureAwait(false);

        if (share.IsCancellationRequested)
        {
            LogNotAllMoved(logger, asked.Count(migrant => !migrant.Deactivated.IsCompleted), MoveShare);
        }
    }

    private async Task MoveAsync(Func<IGrainContext, bool> among, HashSet<IGrainContext> asked, CancellationToken bound, CancellationToken cancellationToken)
    {
        while (Targets() is { Count: > 0 } targets && migrants.Snapshot().Where(among).Where(asked.Add).ToList() is { Count: > 0 } next)
        {
            foreach (var migrant in next)
            {
                var target = targets[(int)(migrant.GrainId.GetUniformHashCode() % (uint)targets.Count)];
                migrant.Migrate(new Dictionary<string, object> { [IPlacementDirector.PlacementHintKey] = target }, cancellationToken);
            }

            await Task.WhenAll(next.Select(migrant => migrant.Deactivated))
                .WaitAsync(bound)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (bound.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private List<SiloAddress> Targets() => membership.CurrentSnapshot.Members.Values
        .Where(member => member.Status == SiloStatus.Active && !member.SiloAddress.Equals(local.SiloAddress) && manifests.Current.Silos.ContainsKey(member.SiloAddress))
        .Select(member => member.SiloAddress)
        .OrderBy(address => address.ToParsableString(), StringComparer.Ordinal)
        .ToList();

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} grains had not moved to another silo after {Share}; the silo stops without waiting for them.")]
    private static partial void LogNotAllMoved(ILogger logger, int count, TimeSpan share);
}
