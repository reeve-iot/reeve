using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using ApplicationAuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Plugins.Pools;

public sealed class PluginPoolService(
    ReeveDbContext db,
    IAuthorizationService authorizationService,
    ISystemClock clock,
    PluginRegistry pluginRegistry,
    IPoolReplicas replicas,
    IConfigView<PluginTypeState> pluginTypeStateView,
    IDeploymentCapabilities deploymentCapabilities) : IPluginPoolService
{
    public const string AssignedAuditEvent = "plugin.pool.assigned";

    public async Task AssignAsync(
        Guid actorUserId, string pluginTypeId, string poolId,
        CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.PluginInstall, caller, "Assigning a plugin type to a pool is refused.");
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);
        ArgumentNullException.ThrowIfNull(poolId);

        var factory = FindPooledFactory(pluginTypeId, poolId);
        var typeId = factory.PluginTypeId;
        var folded = PluginTypeState.Fold(typeId);

        if (!PluginPool.HasShape(poolId))
        {
            throw PoolAssignmentRefusals.PoolUnknown(typeId, poolId);
        }

        if (poolId != PoolIds.Default && !await db.PluginPools.AnyAsync(pool => pool.Id == poolId, cancellationToken))
        {
            throw PoolAssignmentRefusals.PoolUnknown(typeId, poolId);
        }

        var row = await db.PluginPoolAssignments.SingleOrDefaultAsync(assignment => assignment.PluginTypeId == folded, cancellationToken);
        var current = row?.PoolId ?? PoolIds.Default;
        if (current == poolId)
        {
            return;
        }

        if (replicas.TryGetLocal(poolId) is not { } replica)
        {
            throw PoolAssignmentRefusals.PoolNotConnected(typeId, poolId);
        }

        await VerifyAsync(factory, replica, typeId, poolId, cancellationToken);

        if (poolId == PoolIds.Default)
        {
            db.PluginPoolAssignments.Remove(row!);
        }
        else if (row is null)
        {
            db.PluginPoolAssignments.Add(new PluginPoolAssignment(folded, poolId, clock.UtcNow));
        }
        else
        {
            row.MoveTo(poolId, clock.UtcNow);
        }

        db.AuditEntries.Add(Auditing.AuditWriter.Entity(
            new ApplicationAuditEntry(
                actorUserId, AssignedAuditEvent, nameof(PluginPoolAssignment), null,
                new { pluginTypeId = typeId, fromPoolId = current, toPoolId = poolId }),
            clock.UtcNow));
        await db.SaveChangesAsync(cancellationToken);
    }

    private PooledPluginFactory FindPooledFactory(string pluginTypeId, string poolId)
    {
        if (string.IsNullOrWhiteSpace(pluginTypeId))
        {
            throw new PluginTypeNotFoundException(string.Empty);
        }

        var entry = pluginTypeStateView.TryGet()?.Types.GetValueOrDefault(PluginTypeState.Fold(pluginTypeId));
        var registered = pluginRegistry.FindRegistered(pluginTypeId);
        if (registered is null || PluginTypeState.Uninstalled(entry) || !PluginTypeState.Offers(entry, registered))
        {
            throw new PluginTypeNotFoundException(pluginTypeId.Trim());
        }

        return registered.Factory as PooledPluginFactory
            ?? throw PoolAssignmentRefusals.TypeNotPooled(pluginTypeId.Trim(), poolId);
    }

    private static async Task VerifyAsync(
        PooledPluginFactory factory, PoolReplica replica, string pluginTypeId, string poolId, CancellationToken cancellationToken)
    {
        try
        {
            await factory.VerifyInAsync(replica, cancellationToken);
        }
        catch (PooledPluginCallException verdict) when (verdict.IsVerificationVerdict)
        {
            throw PoolAssignmentRefusals.VerificationRefused(pluginTypeId, poolId, verdict.VerificationProblem!);
        }
        catch (PooledPluginCallException failure) when (failure.Code != PluginCallCodes.AssemblyNotLoadable)
        {
            throw PoolAssignmentRefusals.PoolNotAnswering(pluginTypeId, poolId, PoolCallLimits.CutMessage(failure.VerificationProblem ?? failure.Message)!);
        }
    }
}
