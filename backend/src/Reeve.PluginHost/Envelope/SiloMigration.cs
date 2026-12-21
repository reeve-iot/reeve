using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Core.Internal;
using Orleans.Runtime;
using Orleans.Runtime.Placement;

namespace Reeve.PluginHost.Envelope;

internal sealed partial class SiloMigration(
    LocalMigrants migrants,
    IGrainFactory grains,
    IClusterMembershipService membership,
    IClusterManifestProvider manifests,
    ILocalSiloDetails local,
    ILoggerFactory loggers) : ILifecycleParticipant<ISiloLifecycle>
{
    private readonly ILogger logger = loggers.CreateLogger<SiloMigration>();

    public void Participate(ISiloLifecycle lifecycle) =>
        lifecycle.Subscribe(nameof(SiloMigration), ServiceLifecycleStage.Active, _ => Task.CompletedTask, MigrateAsync);

    private async Task MigrateAsync(CancellationToken cancellationToken)
    {
        var targets = membership.CurrentSnapshot.Members.Values
            .Where(member => member.Status == SiloStatus.Active && !member.SiloAddress.Equals(local.SiloAddress) && manifests.Current.Silos.ContainsKey(member.SiloAddress))
            .Select(member => member.SiloAddress)
            .OrderBy(address => address.ToParsableString(), StringComparer.Ordinal)
            .ToList();
        if (targets.Count == 0)
        {
            return;
        }

        foreach (var id in migrants.Snapshot())
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            await MigrateAsync(id, targets[(int)(id.GetUniformHashCode() % (uint)targets.Count)], cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task MigrateAsync(GrainId id, SiloAddress target, CancellationToken cancellationToken)
    {
        RequestContext.Set(IPlacementDirector.PlacementHintKey, target);
        try
        {
            await grains.GetGrain(id).Cast<IGrainManagementExtension>().MigrateOnIdle(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogNotMigrated(logger, exception, id.ToString());
        }
        finally
        {
            RequestContext.Remove(IPlacementDirector.PlacementHintKey);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The grain {GrainId} could not be asked to move to another silo; it is deactivated with the silo.")]
    private static partial void LogNotMigrated(ILogger logger, Exception exception, string grainId);
}
