using Microsoft.EntityFrameworkCore;
using Npgsql;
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
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Workloads.Abstractions;
using ApplicationAuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Plugins.Pools;

public sealed class PluginPoolService(
    ReeveDbContext db,
    IAuthorizationService authorizationService,
    ISystemClock clock,
    PluginRegistry pluginRegistry,
    IPoolReplicas replicas,
    IConfigView<PluginTypeState> pluginTypeStateView,
    IDeploymentCapabilities deploymentCapabilities,
    IPoolPresence presence,
    IExternalPoolSessions sessions,
    IOwnershipCoordinationMode coordinationMode,
    IPoolPlacements placements,
    PoolFailures failures,
    IReplicaIdentity replicaIdentity,
    Func<IPoolHostTable> hostTable,
    Func<IPoolHostRefusals> hostRefusals,
    Func<IPoolAssignmentForward> assignmentForward,
    IPooledPartsPlacement partsPlacement,
    IWorkloadApplicationService applications,
    PoolTokenProtector tokenProtector,
    IWorkloadInstanceRepository workloadInstances,
    IWorkloadOperationsService workloadOperations,
    IActiveWorkloadIntentProvider activeIntents,
    Func<Reeve.Infrastructure.Plugins.Pools.Clients.IPoolClientRoster>? clients = null) : IPluginPoolService
{
    public const string AssignedAuditEvent = "plugin.pool.assigned";
    public const string CreatedAuditEvent = "plugin.pool.created";
    public const string TokenRotatedAuditEvent = "plugin.pool.token-rotated";
    public const string DeletedAuditEvent = "plugin.pool.deleted";
    public const string DefaultSetAuditEvent = "plugin.pool.default-set";
    public const string DefaultClearedAuditEvent = "plugin.pool.default-cleared";
    public const string RequiredProcessesChangedAuditEvent = "plugin.pool.required-processes-changed";
    public const string TokenRotatedCloseReason = "its token was rotated";
    public const string DeletedCloseReason = "the pool was deleted";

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

        if (await db.PluginPools.AnyAsync(pool => pool.Id == poolId, cancellationToken))
        {
            throw PoolRequestRefusals.PoolExists(poolId);
        }

        var applicationId = Guid.NewGuid();
        var token = PoolTokens.Generate();
        var row = PluginPool.ForApplication(poolId, trimmed, token.Hash, tokenProtector.Protect(token), applicationId, clock.UtcNow);
        row.SetRequiredProcesses(count);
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
                    Parameters = request.Parameters,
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
            actorUserId, CreatedAuditEvent, new { poolId, name = row.Name, requiredProcesses = row.RequiredProcesses, applicationId }));
        await db.SaveChangesAsync(cancellationToken);
        return ViewOf(row.Id, row.Name, false, [], row.RequiredProcesses, null, applicationId);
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
                actorUserId, CreatedAuditEvent, new { poolId, name = row.Name, requiredProcesses = row.RequiredProcesses, applicationId }));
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

    public async Task UpdateAsync(Guid actorUserId, string poolId, int? requiredProcesses, CancellationToken cancellationToken = default)
    {
        await EnsureMayRevokeAsync(actorUserId, cancellationToken);
        var row = await FindRowAsync(poolId, cancellationToken);
        if (requiredProcesses is not { } count || !PluginPool.IsRequiredProcesses(count))
        {
            throw PoolRequestRefusals.RequiredProcessesInvalid();
        }

        if (row.RequiredProcesses == count)
        {
            return;
        }

        var from = row.RequiredProcesses;
        row.SetRequiredProcesses(count);
        db.AuditEntries.Add(AuditEntryOf(
            actorUserId, RequiredProcessesChangedAuditEvent, new { poolId = row.Id, fromRequiredProcesses = from, toRequiredProcesses = count }));
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task RotateTokenAsync(Guid actorUserId, string poolId, CancellationToken cancellationToken = default)
    {
        await EnsureMayRevokeAsync(actorUserId, cancellationToken);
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
        await sessions.CloseAsync(row.Id, TokenRotatedCloseReason);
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
        await EnsureMayRevokeAsync(actorUserId, cancellationToken);
        var row = await FindRowAsync(poolId, cancellationToken);
        var assigned = await AssignedTypesAsync(row.Id, cancellationToken);
        var held = HeldTypes(assigned.Held);
        if (held.Count > 0)
        {
            throw PoolRequestRefusals.PoolHasTypes(row.Id, held);
        }

        if (row.ApplicationId is { } applicationId)
        {
            await applications.RemovePluginPoolAsync(
                actorUserId, applicationId, token => RemoveRowAsync(actorUserId, row, assigned.Left, token), cancellationToken);
        }
        else
        {
            await RemoveRowAsync(actorUserId, row, assigned.Left, cancellationToken);
        }

        await sessions.CloseAsync(row.Id, DeletedCloseReason);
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
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);
        var rows = await db.PluginPools.AsNoTracking()
            .Select(pool => new { pool.Id, pool.Name, pool.RequiredProcesses, pool.IsDefault, pool.ApplicationId })
            .ToListAsync(cancellationToken);
        var hosts = coordinationMode.IsClustered ? await hostTable().ReadAsync(cancellationToken) : null;
        if (hosts is { Known: false } && ConnectingPoolsHostedElsewhere(rows.Select(row => row.Id)))
        {
            throw PoolRequestRefusals.PoolHostsUnreadable();
        }

        var types = (await TypesByPoolAsync(hosts, cancellationToken)).Placed;
        return rows.OrderBy(row => row.Id, StringComparer.Ordinal)
            .Select(row => ViewOf(row.Id, row.Name, row.IsDefault, TypesOf(types, row.Id), row.RequiredProcesses, hosts, row.ApplicationId))
            .ToList();
    }

    public async Task<IReadOnlyList<PluginPoolTypeView>> ListUnplacedAsync(Guid actorUserId, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);
        var hosts = coordinationMode.IsClustered ? await hostTable().ReadAsync(cancellationToken) : null;
        return (await TypesByPoolAsync(hosts, cancellationToken)).Unplaced;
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
        await EnsureMayRevokeAsync(actorUserId, cancellationToken);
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

    private bool ConnectingPoolsHostedElsewhere(IEnumerable<string> rowIds) =>
        rowIds.Any(poolId => presence.Of(poolId).Replica is null);

    private static List<PluginPoolTypeView> TypesOf(Dictionary<string, List<PluginPoolTypeView>> types, string poolId) =>
        types.TryGetValue(poolId, out var held) ? held : [];

    private async Task<(Dictionary<string, List<PluginPoolTypeView>> Placed, List<PluginPoolTypeView> Unplaced)> TypesByPoolAsync(
        PoolHosts? hosts, CancellationToken cancellationToken)
    {
        var assignments = (await db.PluginPoolAssignments.AsNoTracking()
                .Select(assignment => new { assignment.PluginTypeId, assignment.PoolId })
                .ToListAsync(cancellationToken))
            .ToDictionary(assignment => PluginTypeState.Fold(assignment.PluginTypeId), assignment => assignment.PoolId, StringComparer.Ordinal);
        var state = pluginTypeStateView.TryGet();
        var pooled = PluginTypeState.OfferedFactories(pluginRegistry, state)
            .OfType<PooledPluginFactory>()
            .ToDictionary(factory => PluginTypeState.Fold(factory.PluginTypeId), StringComparer.Ordinal);

        var partsOnly = partsPlacement.Types()
            .Where(type => pluginRegistry.FindRegistered(type.PluginTypeId) is null
                && pluginRegistry.IsInstanceless(type.PluginTypeId)
                && PartsOnlyOffers(state?.Types.GetValueOrDefault(PluginTypeState.Fold(type.PluginTypeId)), type))
            .ToDictionary(type => PluginTypeState.Fold(type.PluginTypeId), type => type.PluginTypeId, StringComparer.Ordinal);

        var typeIds = pooled.Values.Select(factory => factory.PluginTypeId).ToList();
        var instances = (await db.PluginInstances.AsNoTracking()
                .Where(instance => typeIds.Contains(instance.PluginTypeId))
                .Select(instance => new { instance.Id, instance.PluginTypeId, instance.DisplayName, instance.IsEnabled })
                .ToListAsync(cancellationToken))
            .ToLookup(instance => PluginTypeState.Fold(instance.PluginTypeId), StringComparer.Ordinal);
        var running = RunningPoolsOf(hosts);

        var byPool = new Dictionary<string, List<PluginPoolTypeView>>(StringComparer.Ordinal);
        var unplaced = new List<PluginPoolTypeView>();
        void Add(string poolId, PluginPoolTypeView type)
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
                .Select(instance =>
                {
                    var runningIn = running.GetValueOrDefault(instance.Id);
                    var refusal = poolId is not null && runningIn is not null && !string.Equals(runningIn, poolId, StringComparison.Ordinal)
                        ? placements.MoveRefusalOf(instance.Id, poolId)
                        : null;
                    return new PluginPoolInstanceView(instance.Id, instance.DisplayName, instance.IsEnabled, runningIn, refusal);
                })
                .ToList();
            var view = new PluginPoolTypeView(factory.PluginTypeId, factory.DisplayName, views);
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
            var view = new PluginPoolTypeView(typeId, null, []);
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
                Add(poolId, new PluginPoolTypeView(folded, null, []));
            }
        }

        foreach (var held in byPool.Values)
        {
            held.Sort((left, right) => string.CompareOrdinal(left.PluginTypeId, right.PluginTypeId));
        }

        unplaced.Sort((left, right) => string.CompareOrdinal(left.PluginTypeId, right.PluginTypeId));
        return (byPool, unplaced);
    }

    private async Task EnsureMayRevokeAsync(Guid actorUserId, CancellationToken cancellationToken)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);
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

    private Dictionary<Guid, string> RunningPoolsOf(PoolHosts? hosts)
    {
        var running = new Dictionary<Guid, string>(placements.RunningPools());
        if (hosts is { Known: true })
        {
            foreach (var host in hosts.All.Where(host => !IsThisReplica(host)))
            {
                foreach (var instance in host.Instances)
                {
                    running.TryAdd(instance.InstanceId, host.PoolId);
                }
            }
        }

        return running;
    }

    private bool IsThisReplica(PoolHost host) =>
        string.Equals(host.HostReplicaId, replicaIdentity.ReplicaId, StringComparison.Ordinal);

    private PluginPoolView ViewOf(
        string poolId, string name, bool isDefault, IReadOnlyList<PluginPoolTypeView> types, int requiredProcesses, PoolHosts? hosts,
        Guid? applicationId)
    {
        var state = presence.Of(poolId);
        if (state.Replica is null && hosts is { Known: true } && hosts.HostOf(poolId) is { } host && !IsThisReplica(host))
        {
            return new PluginPoolView(
                poolId, name, true, host.SinceUtc, host.PoolReplicaId, host.Build, types, requiredProcesses, host.HostReplicaId, isDefault,
                applicationId);
        }

        var connected = state.Replica is not null;
        return new PluginPoolView(
            poolId, name, connected,
            state.EverPublished ? state.Since : null, state.Replica?.ReplicaId.Value,
            connected ? PoolBuild.Current : null, types, requiredProcesses,
            coordinationMode.IsClustered && connected ? replicaIdentity.ReplicaId : null, isDefault, applicationId);
    }

    private Domain.Entities.AuditEntry AuditEntryOf(Guid actorUserId, string eventType, object metadata) =>
        Auditing.AuditWriter.Entity(
            new ApplicationAuditEntry(actorUserId, eventType, nameof(PluginPool), null, metadata), clock.UtcNow);

    public Task AssignAsync(
        Guid actorUserId, string pluginTypeId, string poolId,
        CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default) =>
        AssignAsync(actorUserId, pluginTypeId, poolId, caller, mayForward: true, cancellationToken);

    public Task AssignHereAsync(
        Guid actorUserId, string pluginTypeId, string poolId, CapabilityCaller caller, CancellationToken cancellationToken) =>
        AssignAsync(actorUserId, pluginTypeId, poolId, caller, mayForward: false, cancellationToken);

    private async Task AssignAsync(
        Guid actorUserId, string pluginTypeId, string poolId, CapabilityCaller caller, bool mayForward, CancellationToken cancellationToken)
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

        var supervisedOnly = await SupervisedOnlyAsync(poolId, cancellationToken);
        if (!supervisedOnly && mayForward && await assignmentForward().ForwardAsync(actorUserId, caller, typeId, poolId, cancellationToken))
        {
            return;
        }

        if (current is not null && sessions.IsInGrace(current))
        {
            throw PoolAssignmentRefusals.PoolInGrace(current, sessions.Grace);
        }

        await RefuseMissingEgressAsync(factory, typeId, poolId, cancellationToken);
        if (!supervisedOnly)
        {
            var replica = await ReachableReplicaAsync(typeId, poolId, cancellationToken);
            await VerifyAsync(
                factory is null
                    ? token => partsPlacement.VerifyInAsync(replica, typeId, token)
                    : token => factory.VerifyInAsync(replica, token),
                typeId, poolId, cancellationToken);
        }

        ApplyAssignment(row, typeId, poolId);

        await SaveAssignmentAsync(actorUserId, typeId, current, poolId, cancellationToken);
    }

    private async Task<bool> SupervisedOnlyAsync(string poolId, CancellationToken cancellationToken)
    {
        if (replicas.TryGetLocal(poolId) is not null || clients is null || !clients().Connected().Any(pool => pool.PoolId == poolId))
        {
            return false;
        }

        if (!coordinationMode.IsClustered)
        {
            return true;
        }

        var hosts = await hostTable().ReadAsync(cancellationToken);
        return hosts.Known && hosts.HostOf(poolId) is null;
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

    private async Task<PoolReplica> ReachableReplicaAsync(string typeId, string poolId, CancellationToken cancellationToken)
    {
        if (replicas.TryGetLocal(poolId) is not { } replica)
        {
            if (await hostRefusals().ForAssignmentAsync(typeId, poolId, cancellationToken) is { } notHost)
            {
                throw PoolAssignmentRefusals.NotPoolHost(notHost);
            }

            throw PoolAssignmentRefusals.PoolNotConnected(typeId, poolId, failures.Absent(poolId));
        }

        return replica;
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

        var entry = pluginTypeStateView.TryGet()?.Types.GetValueOrDefault(PluginTypeState.Fold(pluginTypeId));
        var registered = pluginRegistry.FindRegistered(pluginTypeId);
        var partsOnly = PartsOnlyTypeOf(pluginTypeId);
        if (PluginTypeState.Uninstalled(entry) || (entry is null && registered is null && partsOnly is null))
        {
            throw new PluginTypeNotFoundException(pluginTypeId.Trim());
        }

        if (registered is null && partsOnly is not null)
        {
            return PartsOnlyOffers(entry, partsOnly)
                ? (partsOnly.PluginTypeId, null)
                : throw PoolAssignmentRefusals.TypeNotOffered(pluginTypeId.Trim(), entry!.InstalledVersion!);
        }

        if (registered is null || !PluginTypeState.Offers(entry, registered))
        {
            throw PoolAssignmentRefusals.TypeNotOffered(pluginTypeId.Trim(), entry!.InstalledVersion!);
        }

        var factory = registered.Factory as PooledPluginFactory
            ?? throw PoolAssignmentRefusals.TypeNotPooled(pluginTypeId.Trim(), poolId);
        return (factory.PluginTypeId, factory);
    }

    private PooledPartsType? PartsOnlyTypeOf(string pluginTypeId) =>
        pluginRegistry.FindRegistered(pluginTypeId) is null && pluginRegistry.IsInstanceless(pluginTypeId)
            ? partsPlacement.Types().FirstOrDefault(type => string.Equals(type.PluginTypeId, pluginTypeId.Trim(), StringComparison.OrdinalIgnoreCase))
            : null;

    private static bool PartsOnlyOffers(PluginTypeEntry? entry, PooledPartsType type) =>
        entry is null
        || (entry.IsInstalled && (type.Version is null || string.Equals(type.Version, entry.InstalledVersion, StringComparison.Ordinal)));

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
        catch (PooledPluginCallException failure)
        {
            throw PoolAssignmentRefusals.PoolNotAnswering(pluginTypeId, poolId, PoolCallLimits.CutMessage(failure.VerificationProblem ?? failure.Message));
        }
    }
}
