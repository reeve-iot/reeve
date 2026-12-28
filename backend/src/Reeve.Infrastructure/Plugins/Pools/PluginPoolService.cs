using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orleans;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Application.Plugins;
using Reeve.Application.ReplicaStatus;
using Reeve.Domain.Entities;
using Reeve.Contracts;
using Reeve.Contracts.Applications;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.ClusterStore;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Python;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Workloads.Abstractions;
using ApplicationAuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Plugins.Pools;

public sealed partial class PluginPoolService(
    ReeveDbContext db,
    IAuthorizationService authorizationService,
    ISystemClock clock,
    PluginRegistry pluginRegistry,
    IConfigView<PluginConfig> pluginConfig,
    IDeploymentCapabilities deploymentCapabilities,
    IPoolPlacements placements,
    PoolFailures failures,
    IPooledPartsPlacement partsPlacement,
    IWorkloadApplicationService applications,
    PoolTokenProtector tokenProtector,
    IWorkloadInstanceRepository workloadInstances,
    IWorkloadOperationsService workloadOperations,
    IActiveWorkloadIntentProvider activeIntents,
    Func<Reeve.Infrastructure.Plugins.Pools.Clients.IPoolClientRoster> clients,
    IPoolClusterErasure erasure,
    PoolDeleteLimit deleteLimit,
    Reeve.Infrastructure.Plugins.Pools.Clients.IPoolMembership membership,
    TimeProvider timeProvider,
    PoolMembershipReadings membershipReadings,
    Func<IPoolSupervisors> supervisors,
    PoolEnsureSignal ensureSignal,
    PoolRuntimeReader runtimeReader,
    ILogger<PluginPoolService> logger) : IPluginPoolService
{
    public const string AssignedAuditEvent = "plugin.pool.assigned";
    public const string CreatedAuditEvent = "plugin.pool.created";
    public const string TokenRotatedAuditEvent = "plugin.pool.token-rotated";
    public const string DeletedAuditEvent = "plugin.pool.deleted";
    public const string DefaultSetAuditEvent = "plugin.pool.default-set";
    public const string DefaultClearedAuditEvent = "plugin.pool.default-cleared";
    public const string RequiredProcessesChangedAuditEvent = "plugin.pool.required-processes-changed";
    public const string ReplicasChangedAuditEvent = "plugin.pool.replicas-changed";
    public const string SpreadAuditEvent = "plugin.pool.spread";

    public async Task<PluginPoolView> DeployAsync(
        Guid actorUserId, PluginPoolDeployRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await EnsureMayChangeAsync(actorUserId, CapabilityCaller.Actor, "Deploying a pool is refused.", cancellationToken);
        var poolId = request.Id;
        if (!PluginPool.HasShape(poolId))
        {
            throw PoolRequestRefusals.PoolIdInvalid();
        }

        if (!PoolNames.TryNormalise(request.Name, out var trimmed))
        {
            throw PoolRequestRefusals.PoolNameInvalid();
        }

        var count = request.RequiredProcesses ?? PluginPool.DefaultRequiredProcesses;
        if (!PluginPool.IsRequiredProcesses(count))
        {
            throw PoolRequestRefusals.RequiredProcessesInvalid();
        }

        var replicas = request.Replicas ?? PluginPool.DefaultReplicas;
        if (!PluginPool.IsReplicas(replicas))
        {
            throw PoolRequestRefusals.ReplicasInvalid();
        }

        if (await db.PluginPools.AnyAsync(pool => pool.Id == poolId, cancellationToken))
        {
            throw PoolRequestRefusals.PoolExists(poolId);
        }

        await RefuseUnsupportedReplicasAsync(null, replicas, cancellationToken);
        var applicationId = Guid.NewGuid();
        var token = PoolTokens.Generate();
        var row = PluginPool.ForApplication(poolId, trimmed, token.Hash, tokenProtector.Protect(token), applicationId, clock.UtcNow);
        row.SetRequiredProcesses(count);
        row.SetReplicas(replicas);
        db.PluginPools.Add(row);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            throw PoolRequestRefusals.PoolExists(poolId);
        }

        try
        {
            await applications.DeployPluginPoolAsync(
                actorUserId,
                applicationId,
                new ApplicationDeployRequest
                {
                    DisplayName = row.Name,
                    Parameters = PluginPoolApplication.WithReplicas(request.Parameters, replicas),
                    RequirementsFingerprint = request.RequirementsFingerprint ?? string.Empty,
                },
                cancellationToken);
        }
        catch
        {
            await ForgetUndeployedAsync(actorUserId, poolId, applicationId);
            throw;
        }

        db.AuditEntries.Add(AuditEntryOf(
            actorUserId, CreatedAuditEvent, new { poolId, name = row.Name, requiredProcesses = row.RequiredProcesses, replicas = row.Replicas, applicationId }));
        await db.SaveChangesAsync(cancellationToken);
        var python = await PoolPython.ReadAsync(workloadInstances, row.Id, applicationId, cancellationToken);
        return ViewOf(row.Id, row.Name, false, [], row.RequiredProcesses, row.Replicas, 0, applicationId, python);
    }

    private async Task ForgetUndeployedAsync(Guid actorUserId, string poolId, Guid applicationId)
    {
        db.ChangeTracker.Clear();
        var row = await db.PluginPools.SingleOrDefaultAsync(
            pool => pool.Id == poolId && pool.ApplicationId == applicationId, CancellationToken.None);
        if (row is null || await db.PluginPoolAssignments.AnyAsync(assignment => assignment.PoolId == poolId, CancellationToken.None))
        {
            return;
        }

        if (await db.WorkloadApplications.AnyAsync(application => application.Id == applicationId, CancellationToken.None))
        {
            db.AuditEntries.Add(AuditEntryOf(
                actorUserId, CreatedAuditEvent, new { poolId, name = row.Name, requiredProcesses = row.RequiredProcesses, replicas = row.Replicas, applicationId }));
        }
        else
        {
            db.PluginPools.Remove(row);
        }

        try
        {
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
        }
    }

    public async Task UpdateAsync(
        Guid actorUserId, string poolId, int? requiredProcesses, int? replicas = null, CancellationToken cancellationToken = default)
    {
        await EnsureMayChangeAsync(actorUserId, CapabilityCaller.Actor, "Changing a pool is refused.", cancellationToken);
        var row = await FindRowAsync(poolId, cancellationToken);
        if (requiredProcesses is null && replicas is null)
        {
            throw PoolRequestRefusals.UpdateEmpty();
        }

        if (requiredProcesses is { } processes && !PluginPool.IsRequiredProcesses(processes))
        {
            throw PoolRequestRefusals.RequiredProcessesInvalid();
        }

        if (replicas is { } count && !PluginPool.IsReplicas(count))
        {
            throw PoolRequestRefusals.ReplicasInvalid();
        }

        var changed = false;
        if (requiredProcesses is { } wanted && row.RequiredProcesses != wanted)
        {
            var from = row.RequiredProcesses;
            row.SetRequiredProcesses(wanted);
            db.AuditEntries.Add(AuditEntryOf(
                actorUserId, RequiredProcessesChangedAuditEvent, new { poolId = row.Id, fromRequiredProcesses = from, toRequiredProcesses = wanted }));
            changed = true;
        }

        if (replicas is { } target)
        {
            await ChangeReplicasAsync(actorUserId, row, target, cancellationToken);
            changed = false;
        }

        if (changed)
        {
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task ChangeReplicasAsync(Guid actorUserId, PluginPool row, int replicas, CancellationToken cancellationToken)
    {
        if (row.ApplicationId is not { } applicationId)
        {
            throw PoolRequestRefusals.PoolNotDeployed(row.Id);
        }

        await RefuseUnsupportedReplicasAsync(applicationId, replicas, cancellationToken);
        await applications.SetPluginPoolReplicasAsync(
            actorUserId, applicationId, replicas, token => RecordReplicasAsync(actorUserId, row, replicas, token), cancellationToken);
    }

    private async Task RecordReplicasAsync(Guid actorUserId, PluginPool row, int replicas, CancellationToken cancellationToken)
    {
        var from = row.Replicas;
        row.SetReplicas(replicas);
        db.AuditEntries.Add(AuditEntryOf(
            actorUserId, ReplicasChangedAuditEvent, new { poolId = row.Id, fromReplicas = from, toReplicas = replicas }));
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            throw PoolRequestRefusals.PoolUnknown(row.Id);
        }
    }

    private async Task RefuseUnsupportedReplicasAsync(Guid? applicationId, int replicas, CancellationToken cancellationToken)
    {
        if (replicas <= PluginPool.DefaultReplicas)
        {
            return;
        }

        switch (await applications.PluginPoolReplicaSupportAsync(applicationId, cancellationToken))
        {
            case PoolReplicaSupport.NotOffered notOffered:
                throw PoolRequestRefusals.ReplicasUnsupported(notOffered.Provider);
            case PoolReplicaSupport.Offered:
                return;
        }
    }

    public async Task<int> SpreadAsync(Guid actorUserId, string poolId, CancellationToken cancellationToken = default)
    {
        await EnsureMayChangeAsync(actorUserId, CapabilityCaller.Actor, "Spreading the plugins of a pool is refused.", cancellationToken);
        var row = await FindRowAsync(poolId, cancellationToken);
        var pool = clients().Connected().FirstOrDefault(connected => string.Equals(connected.PoolId, row.Id, StringComparison.Ordinal))
            ?? throw PoolRequestRefusals.PoolNotConnected(row.Id);
        SpreadAnswer answer;
        try
        {
            answer = await supervisors().SpreadAsync(pool, cancellationToken);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            await AuditUnknownSpreadAsync(actorUserId, row.Id);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            LogSpreadUnanswered(logger, exception, row.Id);
            throw PoolRequestRefusals.SpreadUnanswered(row.Id);
        }

        switch (answer)
        {
            case SpreadAnswer.Moving moving:
                db.AuditEntries.Add(AuditEntryOf(actorUserId, SpreadAuditEvent, new { poolId = row.Id, movedInstances = moving.Instances }));
                await db.SaveChangesAsync(CancellationToken.None);
                if (moving.Instances > 0)
                {
                    ensureSignal.Notify();
                }

                return moving.Instances;
            case SpreadAnswer.Refused refused:
                throw new PluginPoolRefusedException(refused.Code, refused.Message);
            case SpreadAnswer.Unanswered:
                await AuditUnknownSpreadAsync(actorUserId, row.Id);
                LogSpreadUnanswered(logger, null, row.Id);
                throw PoolRequestRefusals.SpreadUnanswered(row.Id);
            default:
                throw new InvalidOperationException($"The spread answer {answer.GetType().Name} is not a known case.");
        }
    }

    private async Task AuditUnknownSpreadAsync(Guid actorUserId, string poolId)
    {
        db.AuditEntries.Add(AuditEntryOf(actorUserId, SpreadAuditEvent, new { poolId, outcome = "unknown" }));
        await db.SaveChangesAsync(CancellationToken.None);
    }

    public async Task RotateTokenAsync(Guid actorUserId, string poolId, CancellationToken cancellationToken = default)
    {
        await EnsureMayChangeAsync(actorUserId, CapabilityCaller.Actor, "Giving a pool a new token is refused.", cancellationToken);
        var row = await FindRowAsync(poolId, cancellationToken);
        if (row.ApplicationId is not { } applicationId)
        {
            throw PoolRequestRefusals.PoolNotDeployed(row.Id);
        }

        if (await activeIntents.GetActiveIntentIdAsync(applicationId, cancellationToken) is not null)
        {
            throw new ApplicationRefusedException(
                ApplicationRefusedException.Busy,
                $"The pool '{row.Id}' is being updated. Give it a new token once the update ends.");
        }

        var token = PoolTokens.Generate();
        row.ReplaceToken(token.Hash, tokenProtector.Protect(token));
        db.AuditEntries.Add(AuditEntryOf(actorUserId, TokenRotatedAuditEvent, new { poolId = row.Id }));
        await db.SaveChangesAsync(cancellationToken);
        var updateBegan = false;
        foreach (var workload in await workloadInstances.ListByPluginInstanceAsync(applicationId, CancellationToken.None))
        {
            var restart = await workloadOperations.RestartAsync(workload.Id, CancellationToken.None);
            updateBegan |= restart.Outcome == WorkloadOperationOutcome.Conflict;
        }

        if (updateBegan)
        {
            throw new ApplicationRefusedException(
                ApplicationRefusedException.Busy,
                $"The pool '{row.Id}' has a new token, but an update of the pool began before Reeve restarted it, so it was not restarted. Give it a new token again once the update ends.");
        }
    }

    public async Task DeleteAsync(Guid actorUserId, string poolId, CancellationToken cancellationToken = default)
    {
        await EnsureMayChangeAsync(actorUserId, CapabilityCaller.Actor, "Deleting a pool is refused.", cancellationToken);
        var row = await FindRowAsync(poolId, cancellationToken);
        var assigned = await AssignedTypesAsync(row.Id, cancellationToken);
        var held = HeldTypes(assigned.Held);
        if (held.Count > 0)
        {
            throw PoolRequestRefusals.PoolHasTypes(row.Id, held);
        }

        using var bound = deleteLimit.Start(cancellationToken);
        try
        {
            await RemoveWorkloadAndRowAsync(actorUserId, row, assigned.Left, bound.Token);
        }
        catch (OperationCanceledException) when (bound.Expired)
        {
            throw PoolRequestRefusals.PoolDeleteTimedOut(row.Id, PoolDeleteLimit.Span);
        }
    }

    private async Task RemoveWorkloadAndRowAsync(
        Guid actorUserId, PluginPool row, List<PluginPoolAssignment> left, CancellationToken cancellationToken)
    {
        if (row.ApplicationId is { } applicationId)
        {
            await applications.RemovePluginPoolAsync(
                actorUserId, applicationId, token => RemoveRowAsync(actorUserId, row, left, token), cancellationToken,
                token => RevokeAndEraseAsync(row, token));
        }
        else
        {
            await RevokeAndEraseAsync(row, cancellationToken);
            await RemoveRowAsync(actorUserId, row, left, cancellationToken);
        }
    }

    private async Task RevokeAndEraseAsync(PluginPool row, CancellationToken cancellationToken)
    {
        row.ReplaceTokenHash(PoolTokens.Generate().Hash);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            throw PoolRequestRefusals.PoolUnknown(row.Id);
        }

        await erasure.EraseAsync(row.Id, cancellationToken);
    }

    private async Task RemoveRowAsync(
        Guid actorUserId, PluginPool row, List<PluginPoolAssignment> left, CancellationToken cancellationToken)
    {
        foreach (var assignment in left)
        {
            db.PluginPoolAssignments.Remove(assignment);
            db.AuditEntries.Add(AuditEntryOf(
                actorUserId, AssignedAuditEvent, new { pluginTypeId = assignment.PluginTypeId, fromPoolId = row.Id, toPoolId = (string?)null }));
        }

        db.PluginPools.Remove(row);
        db.AuditEntries.Add(AuditEntryOf(actorUserId, DeletedAuditEvent, new { poolId = row.Id, name = row.Name, wasDefault = row.IsDefault }));
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            if (await db.PluginPools.AnyAsync(pool => pool.Id == row.Id, cancellationToken))
            {
                throw;
            }

            db.AuditEntries.Add(AuditEntryOf(actorUserId, DeletedAuditEvent, new { poolId = row.Id, name = row.Name, wasDefault = row.IsDefault }));
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException e) when (IsAssignmentPoolConstraint(e))
        {
            db.ChangeTracker.Clear();
            var again = await AssignedTypesAsync(row.Id, cancellationToken);
            throw PoolRequestRefusals.PoolAssignedWhileDeleting(row.Id, HeldTypes(again.Held.Concat(again.Left).ToList()));
        }
    }

    private static List<string> HeldTypes(List<PluginPoolAssignment> held) =>
        held.Select(assignment => assignment.PluginTypeId).Order(StringComparer.Ordinal).ToList();

    private async Task<(List<PluginPoolAssignment> Held, List<PluginPoolAssignment> Left)> AssignedTypesAsync(
        string poolId, CancellationToken cancellationToken)
    {
        var assigned = await db.PluginPoolAssignments
            .Where(assignment => assignment.PoolId == poolId)
            .ToListAsync(cancellationToken);
        var installations = (await db.PluginInstallations.AsNoTracking()
                .Select(installation => installation.PluginTypeId)
                .ToListAsync(cancellationToken))
            .Select(PluginTypeState.Fold)
            .ToHashSet(StringComparer.Ordinal);
        var held = assigned
            .Where(assignment => installations.Contains(PluginTypeState.Fold(assignment.PluginTypeId))
                || pluginRegistry.FindRegistered(assignment.PluginTypeId) is not null
                || pluginRegistry.IsInstanceless(assignment.PluginTypeId))
            .ToList();
        return (held, assigned.Except(held).ToList());
    }

    private bool IsAssignmentPoolConstraint(DbUpdateException exception) =>
        exception.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.ForeignKeyViolation or PostgresErrorCodes.RestrictViolation,
            ConstraintName: { } constraint,
        }
        && string.Equals(constraint, AssignmentPoolConstraint(), StringComparison.Ordinal);

    private string? AssignmentPoolConstraint() =>
        db.Model.FindEntityType(typeof(PluginPoolAssignment))!.GetForeignKeys()
            .Single(key => key.PrincipalEntityType.ClrType == typeof(PluginPool))
            .GetConstraintName();

    public async Task<IReadOnlyList<PluginPoolView>> ListAsync(Guid actorUserId, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsureMayViewIntegrationsAsync(actorUserId, cancellationToken);
        var rows = await db.PluginPools.AsNoTracking()
            .Select(pool => new { pool.Id, pool.Name, pool.RequiredProcesses, pool.Replicas, pool.IsDefault, pool.ApplicationId })
            .ToListAsync(cancellationToken);
        var types = (await TypesByPoolAsync(cancellationToken)).Placed;
        var views = new List<PluginPoolView>(rows.Count);
        foreach (var row in rows.OrderBy(row => row.Id, StringComparer.Ordinal))
        {
            views.Add(ViewOf(
                row.Id, row.Name, row.IsDefault, TypesOf(types, row.Id), row.RequiredProcesses, row.Replicas,
                await ActiveReplicasAsync(row.Id, cancellationToken), row.ApplicationId,
                await PoolPython.ReadAsync(workloadInstances, row.Id, row.ApplicationId, cancellationToken)));
        }

        return views;
    }

    public async Task<PluginPoolDetailsView> GetDetailsAsync(
        Guid actorUserId, string poolId, CancellationToken cancellationToken = default)
    {
        var access = await authorizationService.EnsureMayViewIntegrationsAsync(actorUserId, cancellationToken);
        var row = await FindRowAsync(poolId, cancellationToken);
        var types = TypesOf((await TypesByPoolAsync(cancellationToken)).Placed, row.Id);
        var table = await ReadMembershipAsync(row.Id, cancellationToken);
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var runtime = await runtimeReader.ReadAsync(
            row.Id, [.. types.SelectMany(type => type.View.Instances).Select(instance => instance.InstanceId)], cancellationToken);
        var python = await PoolPython.ReadAsync(workloadInstances, row.Id, row.ApplicationId, cancellationToken);
        var pool = ViewOf(row.Id, row.Name, row.IsDefault, types, row.RequiredProcesses, row.Replicas, ActiveCount(table, now), row.ApplicationId, python);
        return ShownTo(access, PoolDetailsComposition.Compose(pool, table, now, runtime));
    }

    private static PluginPoolDetailsView ShownTo(IntegrationAccess access, PluginPoolDetailsView details) => access switch
    {
        IntegrationAccess.Manage => details,
        _ => details with
        {
            Instances = [.. details.Instances.Select(instance => instance with { HealthMessage = null, FaultMessage = null })],
        },
    };

    public async Task<IReadOnlyList<PluginPoolTypeView>> ListUnplacedAsync(Guid actorUserId, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsureMayViewIntegrationsAsync(actorUserId, cancellationToken);
        return [.. (await TypesByPoolAsync(cancellationToken)).Unplaced.Select(type => type.View)];
    }

    public async Task SetDefaultAsync(Guid actorUserId, string poolId, CancellationToken cancellationToken = default)
    {
        await EnsureMayChangeAsync(actorUserId, CapabilityCaller.Actor, "Changing the default pool is refused.", cancellationToken);
        var target = await FindRowAsync(poolId, cancellationToken);
        if (target.IsDefault)
        {
            return;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var previous = await db.PluginPools.SingleOrDefaultAsync(pool => pool.IsDefault, cancellationToken);
            if (previous is not null && ReferenceEquals(previous, target))
            {
                return;
            }

            if (previous is not null)
            {
                previous.ClearDefault();
                await db.SaveChangesAsync(cancellationToken);
            }

            target.MakeDefault();
            db.AuditEntries.Add(AuditEntryOf(actorUserId, DefaultSetAuditEvent, new { poolId = target.Id, fromPoolId = previous?.Id }));
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException e)
        {
            throw PoolRequestRefusals.PoolUnknown(e.Entries.Select(entry => entry.Entity).OfType<PluginPool>().Select(pool => pool.Id).FirstOrDefault() ?? poolId);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            throw PoolRequestRefusals.PoolDefaultChanged();
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task ClearDefaultAsync(Guid actorUserId, string poolId, CancellationToken cancellationToken = default)
    {
        await EnsureMayChangeAsync(actorUserId, CapabilityCaller.Actor, "Changing the default pool is refused.", cancellationToken);
        var row = await FindRowAsync(poolId, cancellationToken);
        if (!row.IsDefault)
        {
            return;
        }

        row.ClearDefault();
        db.AuditEntries.Add(AuditEntryOf(actorUserId, DefaultClearedAuditEvent, new { poolId = row.Id }));
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw PoolRequestRefusals.PoolUnknown(poolId);
        }
    }

    private sealed record HeldType(PluginPoolTypeView View, PythonPlugin? Python);

    private async Task<Dictionary<string, PythonPlugin>> PythonByTypeAsync(CancellationToken cancellationToken)
    {
        var installations = await db.PluginInstallations.AsNoTracking().ToListAsync(cancellationToken);
        var python = new Dictionary<string, PythonPlugin>(StringComparer.Ordinal);
        foreach (var typeId in installations.Select(installation => PluginTypeState.Fold(installation.PluginTypeId)).Distinct(StringComparer.Ordinal))
        {
            if (await PythonOfAsync(installations, typeId, cancellationToken) is { } plugin)
            {
                python.Add(typeId, plugin);
            }
        }

        return python;
    }

    private async Task<PythonPlugin?> PythonOfAsync(
        IReadOnlyList<PluginInstallation> installations, string typeId, CancellationToken cancellationToken) =>
        (await PluginReleaseManifest.OfInstalledAsync(db, PluginInstallationPrecedence.Pick(installations, typeId), logger, cancellationToken))?.PythonPlugin;

    private static List<HeldType> TypesOf(Dictionary<string, List<HeldType>> types, string poolId) =>
        types.TryGetValue(poolId, out var held) ? held : [];

    private async Task<(Dictionary<string, List<HeldType>> Placed, List<HeldType> Unplaced)> TypesByPoolAsync(
        CancellationToken cancellationToken)
    {
        var assignments = (await db.PluginPoolAssignments.AsNoTracking()
                .Select(assignment => new { assignment.PluginTypeId, assignment.PoolId })
                .ToListAsync(cancellationToken))
            .ToDictionary(assignment => PluginTypeState.Fold(assignment.PluginTypeId), assignment => assignment.PoolId, StringComparer.Ordinal);
        var pooled = pluginRegistry.GetAll()
            .OfType<PooledPluginFactory>()
            .ToDictionary(factory => PluginTypeState.Fold(factory.PluginTypeId), StringComparer.Ordinal);

        var partsOnly = partsPlacement.Types()
            .Where(type => pluginRegistry.FindRegistered(type.PluginTypeId) is null
                && pluginRegistry.IsInstanceless(type.PluginTypeId))
            .ToDictionary(type => PluginTypeState.Fold(type.PluginTypeId), type => type.PluginTypeId, StringComparer.Ordinal);

        var typeIds = pooled.Values.Select(factory => factory.PluginTypeId).ToList();
        var instances = (await db.PluginInstances.AsNoTracking()
                .Where(instance => typeIds.Contains(instance.PluginTypeId))
                .Select(instance => new { instance.Id, instance.PluginTypeId, instance.DisplayName, instance.IsEnabled })
                .ToListAsync(cancellationToken))
            .ToLookup(instance => PluginTypeState.Fold(instance.PluginTypeId), StringComparer.Ordinal);
        var running = placements.RunningPools();

        var python = await PythonByTypeAsync(cancellationToken);

        var byPool = new Dictionary<string, List<HeldType>>(StringComparer.Ordinal);
        var unplaced = new List<HeldType>();
        HeldType Held(string folded, PluginPoolTypeView view)
        {
            var plugin = python.GetValueOrDefault(folded);
            return new HeldType(view with { Python = plugin?.Needed.ToString() }, plugin);
        }

        void Add(string poolId, HeldType type)
        {
            if (!byPool.TryGetValue(poolId, out var held))
            {
                byPool[poolId] = held = [];
            }

            held.Add(type);
        }

        foreach (var (folded, factory) in pooled)
        {
            var poolId = assignments.GetValueOrDefault(folded);
            var views = instances[folded]
                .OrderBy(instance => instance.DisplayName, StringComparer.Ordinal)
                .ThenBy(instance => instance.Id)
                .Select(instance => new PluginPoolInstanceView(instance.Id, instance.DisplayName, instance.IsEnabled, running.GetValueOrDefault(instance.Id)))
                .ToList();
            var view = Held(folded, new PluginPoolTypeView(factory.PluginTypeId, factory.DisplayName, views));
            if (poolId is null)
            {
                unplaced.Add(view);
            }
            else
            {
                Add(poolId, view);
            }
        }

        foreach (var (folded, typeId) in partsOnly)
        {
            var view = Held(folded, new PluginPoolTypeView(typeId, null, []));
            if (assignments.TryGetValue(folded, out var poolId))
            {
                Add(poolId, view);
            }
            else
            {
                unplaced.Add(view);
            }
        }

        foreach (var (folded, poolId) in assignments)
        {
            if (!pooled.ContainsKey(folded) && !partsOnly.ContainsKey(folded))
            {
                Add(poolId, Held(folded, new PluginPoolTypeView(folded, null, [])));
            }
        }

        foreach (var held in byPool.Values)
        {
            held.Sort((left, right) => string.CompareOrdinal(left.View.PluginTypeId, right.View.PluginTypeId));
        }

        unplaced.Sort((left, right) => string.CompareOrdinal(left.View.PluginTypeId, right.View.PluginTypeId));
        return (byPool, unplaced);
    }

    private async Task EnsureMayChangeAsync(Guid actorUserId, CapabilityCaller caller, string refusal, CancellationToken cancellationToken)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.PluginInstall, caller, refusal);
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);
    }

    private async Task<PluginPool> FindRowAsync(string poolId, CancellationToken cancellationToken) =>
        (PluginPool.HasShape(poolId)
            ? await db.PluginPools.SingleOrDefaultAsync(pool => pool.Id == poolId, cancellationToken)
            : null)
        ?? throw PoolRequestRefusals.PoolUnknown(poolId);

    private async Task<int?> ActiveReplicasAsync(string poolId, CancellationToken cancellationToken) =>
        ActiveCount(await ReadMembershipAsync(poolId, cancellationToken), timeProvider.GetUtcNow().UtcDateTime);

    private static int? ActiveCount(MembershipTableData? table, DateTime now) =>
        table?.Members.Count(member => PoolSiloLiveness.IsAlive(member.Item1, now));

    private async Task<MembershipTableData?> ReadMembershipAsync(string poolId, CancellationToken cancellationToken)
    {
        try
        {
            var table = await membership.ReadAllAsync(poolId, cancellationToken);
            membershipReadings.BecameReadable(poolId);
            return table;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogMembershipUnreadable(logger, membershipReadings.BecameUnreadable(poolId) ? LogLevel.Warning : LogLevel.Debug, poolId, exception);
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The pool '{PoolId}' did not answer the request to spread its plugins.")]
    private static partial void LogSpreadUnanswered(ILogger logger, Exception? exception, string poolId);

    [LoggerMessage(Message = "The silo membership of the pool '{PoolId}' cannot be read, so its active replica count is not shown.")]
    private static partial void LogMembershipUnreadable(ILogger logger, LogLevel level, string poolId, Exception exception);

    private PluginPoolView ViewOf(
        string poolId, string name, bool isDefault, IReadOnlyList<HeldType> types, int requiredProcesses,
        int replicas, int? activeReplicas, Guid? applicationId, PoolPython python)
    {
        var held = types
            .Select(type => type.Python is { } plugin ? type.View with { PythonRefusal = python.RefusalOf(plugin) } : type.View)
            .ToList();
        var roster = clients();
        var connected = roster.Connected().Any(pool => string.Equals(pool.PoolId, poolId, StringComparison.Ordinal));
        return new PluginPoolView(
            poolId, name, connected, roster.SinceOf(poolId), connected ? PoolBuild.Current : null, held, requiredProcesses, isDefault, applicationId, replicas, activeReplicas, python.Shown);
    }

    private Domain.Entities.AuditEntry AuditEntryOf(Guid actorUserId, string eventType, object metadata) =>
        Auditing.AuditWriter.Entity(
            new ApplicationAuditEntry(actorUserId, eventType, nameof(PluginPool), null, metadata), clock.UtcNow);

    public async Task AssignAsync(
        Guid actorUserId, string pluginTypeId, string poolId,
        CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        await EnsureMayChangeAsync(actorUserId, caller, "Assigning a plugin type to a pool is refused.", cancellationToken);
        ArgumentNullException.ThrowIfNull(poolId);

        var (typeId, factory) = FindAssignable(pluginTypeId, poolId);

        if (!PluginPool.HasShape(poolId))
        {
            throw PoolAssignmentRefusals.PoolUnknown(typeId, poolId);
        }

        if (!await db.PluginPools.AnyAsync(pool => pool.Id == poolId, cancellationToken))
        {
            throw PoolAssignmentRefusals.PoolUnknown(typeId, poolId);
        }

        var row = await db.PluginPoolAssignments.SingleOrDefaultAsync(assignment => assignment.PluginTypeId == typeId, cancellationToken);
        var current = row?.PoolId;
        if (current == poolId)
        {
            return;
        }

        await RefuseMissingEgressAsync(factory, typeId, poolId, cancellationToken);
        await RefusePythonAsync(typeId, poolId, cancellationToken);
        RequireConnected(typeId, poolId);
        await VerifyAsync(
            factory is null
                ? token => partsPlacement.VerifyInAsync(poolId, typeId, token)
                : token => factory.VerifyInAsync(poolId, token),
            typeId, poolId, cancellationToken);

        ApplyAssignment(row, typeId, poolId);

        await SaveAssignmentAsync(actorUserId, typeId, current, poolId, cancellationToken);
    }

    private async Task RefuseMissingEgressAsync(
        PooledPluginFactory? factory, string typeId, string poolId, CancellationToken cancellationToken)
    {
        var refusedForEgress = factory is not null
            ? await factory.WouldRefuseForMissingProxyAddressAsync(poolId, cancellationToken)
            : await partsPlacement.WouldRefuseForMissingProxyAddressAsync(typeId, poolId, cancellationToken);
        if (refusedForEgress)
        {
            throw PoolAssignmentRefusals.EgressProxyNotConfigured(typeId, poolId);
        }
    }

    private async Task RefusePythonAsync(string typeId, string poolId, CancellationToken cancellationToken)
    {
        var installations = await db.PluginInstallations.AsNoTracking().ToListAsync(cancellationToken);
        if (await PythonOfAsync(installations, typeId, cancellationToken) is not { } plugin)
        {
            return;
        }

        var pool = await PoolPython.ReadAsync(db, workloadInstances, poolId, cancellationToken);
        if (pool.RefusalOf(plugin) is { } unfit)
        {
            throw PoolAssignmentRefusals.PythonUnfit(unfit);
        }
    }

    private void RequireConnected(string typeId, string poolId)
    {
        if (!clients().Connected().Any(pool => string.Equals(pool.PoolId, poolId, StringComparison.Ordinal)))
        {
            throw PoolAssignmentRefusals.PoolNotConnected(typeId, poolId, failures.Absent(poolId));
        }
    }

    private void ApplyAssignment(PluginPoolAssignment? row, string typeId, string poolId)
    {
        if (row is null)
        {
            db.PluginPoolAssignments.Add(new PluginPoolAssignment(typeId, poolId, clock.UtcNow));
        }
        else
        {
            row.MoveTo(poolId, clock.UtcNow);
        }
    }

    private async Task SaveAssignmentAsync(
        Guid actorUserId, string typeId, string? current, string poolId, CancellationToken cancellationToken)
    {
        db.AuditEntries.Add(Auditing.AuditWriter.Entity(
            new ApplicationAuditEntry(
                actorUserId, AssignedAuditEvent, nameof(PluginPoolAssignment), null,
                new { pluginTypeId = typeId, fromPoolId = current, toPoolId = poolId }),
            clock.UtcNow));
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw PoolAssignmentRefusals.AssignmentChanged(typeId, poolId);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            throw PoolAssignmentRefusals.AssignmentChanged(typeId, poolId);
        }
        catch (DbUpdateException e) when (IsAssignmentPoolConstraint(e))
        {
            throw PoolAssignmentRefusals.PoolUnknown(typeId, poolId);
        }
    }

    private (string TypeId, PooledPluginFactory? Factory) FindAssignable(string pluginTypeId, string poolId)
    {
        if (!PluginTypeIdForm.IsCanonical(pluginTypeId))
        {
            throw new PluginTypeNotFoundException(pluginTypeId ?? string.Empty);
        }

        var registered = pluginRegistry.FindRegistered(pluginTypeId);
        if (registered is null)
        {
            return PartsOnlyTypeOf(pluginTypeId) is { } partsOnly
                ? (partsOnly.PluginTypeId, null)
                : throw (pluginConfig.TryGet()?.Types.Find(pluginTypeId) is { } entry
                    ? PoolAssignmentRefusals.TypeNotOffered(pluginTypeId.Trim(), entry.InstalledVersion)
                    : new PluginTypeNotFoundException(pluginTypeId.Trim()));
        }

        var factory = registered.Factory as PooledPluginFactory
            ?? throw PoolAssignmentRefusals.TypeNotPooled(pluginTypeId.Trim(), poolId);
        return (factory.PluginTypeId, factory);
    }

    private PooledPartsType? PartsOnlyTypeOf(string pluginTypeId) =>
        pluginRegistry.FindRegistered(pluginTypeId) is null && pluginRegistry.IsInstanceless(pluginTypeId)
            ? partsPlacement.Types().FirstOrDefault(type => string.Equals(type.PluginTypeId, pluginTypeId.Trim(), StringComparison.OrdinalIgnoreCase))
            : null;

    private static async Task VerifyAsync(
        Func<CancellationToken, Task> verify, string pluginTypeId, string poolId, CancellationToken cancellationToken)
    {
        try
        {
            await verify(cancellationToken);
        }
        catch (PooledPluginCallException verdict) when (verdict.IsVerificationVerdict)
        {
            throw PoolAssignmentRefusals.VerificationRefused(pluginTypeId, poolId, verdict.VerificationProblem!);
        }
        catch (PooledPluginCallException failure) when (failure.Code == PluginCallCodes.AssemblyNotLoadable)
        {
            throw new PluginFilesUnreadableException(failure.Message);
        }
        catch (PooledPluginCallException failure) when (failure.Code == PluginCallCodes.PythonUnfit)
        {
            throw PoolAssignmentRefusals.PythonUnfit(PoolCallLimits.CutMessage(failure.Message));
        }
        catch (PooledPluginCallException failure)
        {
            throw PoolAssignmentRefusals.PoolNotAnswering(pluginTypeId, poolId, PoolCallLimits.CutMessage(failure.VerificationProblem ?? failure.Message));
        }
    }
}
