using Reeve.Infrastructure.BusinessEvents;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Operations;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Pipeline;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Update;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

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
        switch (await CommitAsync(context.IntentId, pluginTypeId, cancellationToken).ConfigureAwait(false))
        {
            case Commit.Recorded(var repositoryId):
                _ = Task.Run(
                    () => artifactRetention.ReclaimAsync(repositoryId, pluginTypeId, context.ToVersion, context.FromVersion, CancellationToken.None),
                    CancellationToken.None);
                return StageOutcome.Done;
            case Commit.Refused(var reason):
                logger.LogError("The update of plugin '{PluginTypeId}' was not recorded: {Reason}", pluginTypeId, reason);
                return StageOutcome.Failed(reason);
            default:
                throw new InvalidOperationException($"{StageId} reached an unknown commit result.");
        }
    }

    public ValueTask<StageOutcome> DownAsync(WorkloadUpdateStageContext context, CancellationToken cancellationToken)
        => ValueTask.FromResult(StageOutcome.Failed(
            $"{StageId} cannot be undone: the new plugin version is committed and may already have migrated its data."));

    private async Task<Commit> CommitAsync(Guid intentId, string pluginTypeId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<ReeveDbContext>();
        await using var transaction = await PluginGrantWrites.LockAsync(db, pluginTypeId, cancellationToken).ConfigureAwait(false);

        var operation = await db.PluginOperations
            .Where(row => row.PluginTypeId == pluginTypeId)
            .OwningIntentAsync(intentId, cancellationToken)
            .ConfigureAwait(false);
        return operation switch
        {
            null => new Commit.Refused(
                $"No open operation of plugin '{pluginTypeId}' owns the container update {intentId}. The containers run the new "
                + "version, but the installation, its permissions and its consent stay at the old one. Install the version again."),
            { RepositoryId: null } => new Commit.Refused(
                $"The operation {operation.Id} of plugin '{pluginTypeId}' names no repository. Install the version again."),
            { CommittedUtc: not null, RepositoryId: { } committed } => new Commit.Recorded(committed),
            { Candidate: null } => new Commit.Refused(
                $"The operation {operation.Id} of plugin '{pluginTypeId}' holds no candidate. Install the version again."),
            { RepositoryId: { } repository, Candidate: { } candidate } =>
                await RecordAsync(services, db, transaction, operation, repository, candidate, cancellationToken).ConfigureAwait(false),
        };
    }

    private async Task<Commit> RecordAsync(
        IServiceProvider services, ReeveDbContext db, IDbContextTransaction? transaction, PluginOperation operation,
        Guid repositoryId, PluginOperationCandidate candidate, CancellationToken cancellationToken)
    {
        var pluginTypeId = operation.PluginTypeId;
        var audit = services.GetService<IAuditWriter>();
        var grant = await RecordGrantAsync(db, repositoryId, pluginTypeId, candidate, cancellationToken).ConfigureAwait(false);
        await PluginInstallationWriter.UpsertAsync(
            db, services.GetRequiredService<IBusinessEvents>(), repositoryId, grant.PluginTypeId, candidate.Version, operation.ActorUserId, clock.UtcNow, cancellationToken,
            candidate.SignatureStatus, candidate.VerifyingPublicKey, candidate.ArtifactSha256, candidate.ArtifactManifestJson, audit)
            .ConfigureAwait(false);
        await PluginInstallationWriter.RetireOtherGrantsAsync(db, repositoryId, grant.PluginTypeId, cancellationToken)
            .ConfigureAwait(false);
        operation.Commit(clock.UtcNow);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await PluginGrantWrites.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        await AnnounceAsync(services, audit, operation, grant, candidate).ConfigureAwait(false);
        return new Commit.Recorded(repositoryId);
    }

    private async Task<PluginGrant> RecordGrantAsync(
        ReeveDbContext db, Guid repositoryId, string pluginTypeId, PluginOperationCandidate candidate,
        CancellationToken cancellationToken)
    {
        var grant = DeploymentGrantPrecedence.ForSource(
            await db.PluginGrants.Where(row => row.RepositoryId == repositoryId && row.PluginTypeId == pluginTypeId)
                .ToListAsync(cancellationToken).ConfigureAwait(false),
            repositoryId, pluginTypeId);
        if (grant is null)
        {
            grant = new PluginGrant(
                repositoryId, pluginTypeId, candidate.GrantedCodes, candidate.GrantedDeviceTypes, candidate.GrantedHosts, clock.UtcNow);
            db.PluginGrants.Add(grant);
        }
        else
        {
            grant.SetGrants(candidate.GrantedCodes, candidate.GrantedDeviceTypes, candidate.GrantedHosts, clock.UtcNow);
        }

        grant.SetConsentedProfile(
            candidate.ConsentJson is { } consent ? ConsentColumnJson.DeserializeProfile(consent) : null, clock.UtcNow);
        grant.SetInstalledVersion(candidate.Version, clock.UtcNow);
        return grant;
    }

    private async Task AnnounceAsync(
        IServiceProvider services, IAuditWriter? audit, PluginOperation operation, PluginGrant grant,
        PluginOperationCandidate candidate)
    {
        try
        {
            if (audit is not null)
            {
                await audit.WriteAsync(
                    new AuditEntry(operation.ActorUserId, "plugin.permissions.granted", "PluginGrant", grant.Id, new
                    {
                        grant.PluginTypeId,
                        candidate.Version,
                        grantedCodes = candidate.GrantedCodes,
                        grantedDeviceTypes = candidate.GrantedDeviceTypes,
                        grantedHosts = candidate.GrantedHosts,
                    }),
                    CancellationToken.None).ConfigureAwait(false);
            }

            if (services.GetService<IClusterBus>() is { } bus)
            {
                await bus.PublishConsentChangedAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception,
                "Plugin '{PluginTypeId}' was committed, but its audit entry or the request to reconcile its workloads was lost.",
                grant.PluginTypeId);
        }
    }

    private abstract record Commit
    {
        public sealed record Recorded(Guid RepositoryId) : Commit;

        public sealed record Refused(string Reason) : Commit;
    }
}
