using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Auditing;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Pipeline;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Update;

namespace Reeve.Infrastructure.Workloads;

public sealed class PluginVersionCommitStage(
    IServiceScopeFactory scopes,
    IPluginArtifactRetention artifactRetention,
    IWorkloadClock clock,
    ILogger<PluginVersionCommitStage> logger) : IStage<WorkloadUpdateStageContext>
{
    public const string StageId = "stage.host.plugin-roll";

    public string Id => StageId;

    public StagePlacement Placement => StagePlacement.After(WorkloadUpdateStages.CommitVersion);

    public StageReversibility Reversibility =>
        StageReversibility.IrreversibleOnceEntered("a certified N+1 may have forward-migrated data");

    public StageBudget Budget => StageBudget.None;

    public async ValueTask<StageOutcome> UpAsync(WorkloadUpdateStageContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (string.Equals(context.SourceKey, ApplicationManifestSource.SourceKey, StringComparison.Ordinal))
        {
            return StageOutcome.Done;
        }

        var pluginTypeId = context.GroupId;
        if (!Guid.TryParse(context.SourceKey, out var repositoryId))
        {
            throw new InvalidOperationException(
                $"Plugin '{pluginTypeId}' is recorded under source key '{context.SourceKey}', which is not a repository id; nothing was committed.");
        }

        await CommitAsync(repositoryId, pluginTypeId, context.ToVersion, cancellationToken).ConfigureAwait(false);
        _ = Task.Run(
            () => artifactRetention.ReclaimAsync(repositoryId, pluginTypeId, context.ToVersion, context.FromVersion, CancellationToken.None),
            CancellationToken.None);
        return StageOutcome.Done;
    }

    public ValueTask<StageOutcome> DownAsync(WorkloadUpdateStageContext context, CancellationToken cancellationToken)
        => ValueTask.FromResult(StageOutcome.Failed(
            $"{StageId} cannot be undone: the new plugin version is committed and may already have migrated its data."));

    private async Task CommitAsync(
        Guid repositoryId, string pluginTypeId, string targetVersion, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var grant = DeploymentGrantPrecedence.ForSource(
            await db.PluginGrants.Where(row => row.RepositoryId == repositoryId).ToListAsync(cancellationToken).ConfigureAwait(false),
            repositoryId, pluginTypeId);
        if (grant is null)
        {
            logger.LogWarning(
                "Plugin version commit: no grant for '{PluginTypeId}' from repository {RepositoryId}; {TargetVersion} is committed without recording it on the grant.",
                pluginTypeId, repositoryId, targetVersion);
        }

        var installation = PluginInstallationPrecedence.Pick(
            await db.PluginInstallations.Where(row => row.RepositoryId == repositoryId)
                .ToListAsync(cancellationToken).ConfigureAwait(false),
            pluginTypeId);
        if (string.Equals(installation?.InstalledVersion, targetVersion, StringComparison.Ordinal)
            && (grant is null || string.Equals(grant.InstalledVersion, targetVersion, StringComparison.Ordinal)))
        {
            return;
        }

        if (installation is null
            && grant is null
            && await PluginInstallationWriter.HoldsOtherSourceAsync(db, repositoryId, pluginTypeId, cancellationToken).ConfigureAwait(false))
        {
            logger.LogWarning(
                "Plugin version commit: '{PluginTypeId}' is installed from another repository now; {TargetVersion} from repository {RepositoryId} is not recorded.",
                pluginTypeId, targetVersion, repositoryId);
            return;
        }

        var release = await db.PluginRepositoryReleases.AsNoTracking()
            .FirstOrDefaultAsync(row => row.RepositoryId == repositoryId && row.Version == targetVersion, cancellationToken)
            .ConfigureAwait(false);
        if (release is null || !PluginArtifactStore.TryNormalizeDigest(release.Sha256, out _))
        {
            throw new InvalidOperationException(
                $"Plugin '{pluginTypeId}' version {targetVersion} has no release with an artifact digest in repository {repositoryId}; nothing was committed.");
        }

        var recordedTypeId = grant?.PluginTypeId ?? pluginTypeId;
        grant?.SetInstalledVersion(targetVersion, clock.UtcNow);
        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, recordedTypeId, targetVersion, Guid.Empty, clock.UtcNow,
            cancellationToken, artifactSha256: release.Sha256, artifactManifestJson: release.ManifestJson,
            audit: scope.ServiceProvider.GetService<IAuditWriter>())
            .ConfigureAwait(false);
        await PluginInstallationWriter.RetireOtherSourcesAsync(db, repositoryId, recordedTypeId, cancellationToken)
            .ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
