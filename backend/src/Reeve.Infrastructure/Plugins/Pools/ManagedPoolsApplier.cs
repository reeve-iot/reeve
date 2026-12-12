using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Application.Configuration;
using Reeve.Domain.Entities;
using Reeve.EntityFrameworkCore.AdvisoryLocks;
using Reeve.Infrastructure.Persistence;
using ApplicationAuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Plugins.Pools;

public sealed partial class ManagedPoolsApplier(ReeveDbContext db, ISystemClock clock, ILogger<ManagedPoolsApplier> logger)
{
    public const string RenamedAuditEvent = "plugin.pool.renamed";

    private const string ApplyLockName = "managed-pools-apply";

    public static async Task ApplyAtBootAsync(IServiceProvider services, CancellationToken cancellationToken = default)
    {
        var features = services.GetRequiredService<IFeatureConfig<PoolsConfig>>();
        if (!features.IsManaged || features.TryGet() is not { } config)
        {
            return;
        }

        if (services.GetRequiredService<ISafeModeState>().IsActive)
        {
            var bootLogger = services.GetRequiredService<ILogger<ManagedPoolsApplier>>();
            LogNotAppliedInSafeMode(bootLogger);
            return;
        }

        using var scope = services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ManagedPoolsApplier>().ApplyAsync(config, cancellationToken);
    }

    public async Task ApplyAsync(PoolsConfig config, CancellationToken cancellationToken = default)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.AdvisoryXactLockAsync(AdvisoryLockKey.FromHashedText(ApplyLockName), cancellationToken: cancellationToken);
        var now = clock.UtcNow;
        var rows = await db.PluginPools.ToListAsync(cancellationToken);
        var assignments = await db.PluginPoolAssignments.ToListAsync(cancellationToken);
        var declared = config.Pools.ToDictionary(pool => pool.Id, StringComparer.Ordinal);
        var wanted = config.Pools
            .SelectMany(pool => pool.Types.Select(type => (Type: type, PoolId: pool.Id)))
            .ToDictionary(item => item.Type, item => item.PoolId, StringComparer.Ordinal);
        var changes = 0;

        foreach (var assignment in assignments)
        {
            if (!wanted.TryGetValue(assignment.PluginTypeId, out var poolId))
            {
                db.PluginPoolAssignments.Remove(assignment);
                RecordAssigned(assignment.PluginTypeId, assignment.PoolId, PoolIds.Default);
                changes++;
            }
            else if (!string.Equals(assignment.PoolId, poolId, StringComparison.Ordinal))
            {
                var from = assignment.PoolId;
                assignment.MoveTo(poolId, now);
                RecordAssigned(assignment.PluginTypeId, from, poolId);
                changes++;
            }
        }

        var assigned = assignments.Select(assignment => assignment.PluginTypeId).ToHashSet(StringComparer.Ordinal);
        foreach (var (type, poolId) in wanted.Where(item => !assigned.Contains(item.Key)))
        {
            db.PluginPoolAssignments.Add(new PluginPoolAssignment(type, poolId, now));
            RecordAssigned(type, PoolIds.Default, poolId);
            changes++;
        }

        foreach (var row in rows.Where(row => !declared.ContainsKey(row.Id)))
        {
            db.PluginPools.Remove(row);
            Audit(PluginPoolService.DeletedAuditEvent, nameof(PluginPool), new { poolId = row.Id, name = row.Name });
            LogRemoved(logger, row.Id);
            changes++;
        }

        var existing = rows.ToDictionary(row => row.Id, StringComparer.Ordinal);
        foreach (var pool in config.Pools)
        {
            if (!existing.TryGetValue(pool.Id, out var row))
            {
                db.PluginPools.Add(new PluginPool(pool.Id, pool.Name, pool.Token.Hash, now, pool.RequiredProcesses));
                Audit(
                    PluginPoolService.CreatedAuditEvent, nameof(PluginPool),
                    new { poolId = pool.Id, name = pool.Name, requiredProcesses = pool.RequiredProcesses });
                LogCreated(logger, pool.Id);
                changes++;
                continue;
            }

            if (!string.Equals(row.TokenHash, pool.Token.Hash, StringComparison.Ordinal))
            {
                row.ReplaceTokenHash(pool.Token.Hash);
                Audit(PluginPoolService.TokenRotatedAuditEvent, nameof(PluginPool), new { poolId = row.Id });
                LogTokenReplaced(logger, row.Id);
                changes++;
            }

            if (!string.Equals(row.Name, pool.Name, StringComparison.Ordinal))
            {
                var from = row.Name;
                row.Rename(pool.Name);
                Audit(RenamedAuditEvent, nameof(PluginPool), new { poolId = row.Id, fromName = from, toName = pool.Name });
                LogRenamed(logger, row.Id);
                changes++;
            }

            if (row.RequiredProcesses != pool.RequiredProcesses)
            {
                var from = row.RequiredProcesses;
                row.SetRequiredProcesses(pool.RequiredProcesses);
                Audit(
                    PluginPoolService.RequiredProcessesChangedAuditEvent, nameof(PluginPool),
                    new { poolId = row.Id, fromRequiredProcesses = from, toRequiredProcesses = pool.RequiredProcesses });
                LogRequiredProcessesChanged(logger, row.Id);
                changes++;
            }
        }

        if (changes > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private void RecordAssigned(string pluginTypeId, string fromPoolId, string toPoolId)
    {
        Audit(
            PluginPoolService.AssignedAuditEvent, nameof(PluginPoolAssignment),
            new { pluginTypeId, fromPoolId, toPoolId });
        LogAssigned(logger, pluginTypeId, toPoolId);
    }

    private void Audit(string eventType, string entityType, object metadata) =>
        db.AuditEntries.Add(Auditing.AuditWriter.Entity(
            new ApplicationAuditEntry(null, eventType, entityType, null, metadata), clock.UtcNow));

    [LoggerMessage(Level = LogLevel.Information, Message = "Managed:Pools is validated and not applied: safe mode runs no plugin.")]
    private static partial void LogNotAppliedInSafeMode(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Managed:Pools created the pool {PoolId}.")]
    private static partial void LogCreated(ILogger logger, string poolId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Managed:Pools replaced the token of the pool {PoolId}.")]
    private static partial void LogTokenReplaced(ILogger logger, string poolId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Managed:Pools renamed the pool {PoolId}.")]
    private static partial void LogRenamed(ILogger logger, string poolId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Managed:Pools changed the required process count of the pool {PoolId}.")]
    private static partial void LogRequiredProcessesChanged(ILogger logger, string poolId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Managed:Pools removed the pool {PoolId}.")]
    private static partial void LogRemoved(ILogger logger, string poolId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Managed:Pools assigned the plugin type {PluginTypeId} to the pool {PoolId}.")]
    private static partial void LogAssigned(ILogger logger, string pluginTypeId, string poolId);
}
