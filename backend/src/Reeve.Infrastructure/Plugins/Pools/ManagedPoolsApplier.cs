using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Application.Configuration;
using Reeve.Domain.Entities;
using Reeve.EntityFrameworkCore.AdvisoryLocks;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Cluster;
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

        var boot = services.GetRequiredService<NativePluginBoot>();
        var loaded = boot.Factories.Keys.Concat(boot.InstancelessPluginTypeIds).ToHashSet(StringComparer.OrdinalIgnoreCase);
        using var scope = services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ManagedPoolsApplier>().ApplyAsync(config, loaded, cancellationToken);
    }

    public async Task ApplyAsync(PoolsConfig config, IReadOnlySet<string> loadedTypeIds, CancellationToken cancellationToken = default)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.AdvisoryXactLockAsync(AdvisoryLockKey.FromHashedText(ApplyLockName), cancellationToken: cancellationToken);
        var now = clock.UtcNow;
        var rows = await db.PluginPools.ToListAsync(cancellationToken);
        var assignments = await db.PluginPoolAssignments.ToListAsync(cancellationToken);
        var installed = await InstalledTypeIdsAsync(loadedTypeIds, cancellationToken);
        ManagedWasmPlacements.Refuse(config, await InstalledManifestsAsync(cancellationToken));
        var declared = config.Pools.ToDictionary(pool => pool.Id, StringComparer.Ordinal);
        var wanted = config.Pools
            .SelectMany(pool => pool.Types.Select(type => (Type: type, PoolId: pool.Id)))
            .ToDictionary(item => item.Type, item => item.PoolId, StringComparer.Ordinal);
        RefuseUndeclaredPoolsHoldingTypes(rows, assignments, declared, wanted, installed);
        var changes = ReconcileAssignments(assignments, wanted, now);
        changes += RemoveUndeclaredPools(rows, assignments, declared);
        changes += ReconcilePools(config, rows, now);
        changes += ClearUndeclaredDefaults(rows, declared);

        if (changes > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        if (SetDeclaredDefault(config))
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private async Task<List<(string PluginTypeId, string? ManifestJson)>> InstalledManifestsAsync(CancellationToken cancellationToken)
    {
        var rows = await db.PluginInstallations.AsNoTracking()
            .Select(installation => new { installation.PluginTypeId, installation.ArtifactManifestJson })
            .ToListAsync(cancellationToken);
        return rows.Select(row => (row.PluginTypeId, row.ArtifactManifestJson)).ToList();
    }

    private async Task<HashSet<string>> InstalledTypeIdsAsync(IReadOnlySet<string> loadedTypeIds, CancellationToken cancellationToken)
    {
        var installed = await db.PluginInstallations.AsNoTracking().Select(installation => installation.PluginTypeId).ToListAsync(cancellationToken);
        var folded = new HashSet<string>(StringComparer.Ordinal);
        foreach (var typeId in installed.Concat(loadedTypeIds))
        {
            folded.Add(PluginTypeState.Fold(typeId));
        }

        return folded;
    }

    private static void RefuseUndeclaredPoolsHoldingTypes(
        List<PluginPool> rows, List<PluginPoolAssignment> assignments, Dictionary<string, PoolConfig> declared,
        Dictionary<string, string> wanted, HashSet<string> installed)
    {
        foreach (var row in rows.Where(row => !declared.ContainsKey(row.Id)).OrderBy(row => row.Id, StringComparer.Ordinal))
        {
            var held = assignments
                .Where(assignment => assignment.PoolId == row.Id
                    && !wanted.ContainsKey(assignment.PluginTypeId)
                    && installed.Contains(PluginTypeState.Fold(assignment.PluginTypeId)))
                .Select(assignment => assignment.PluginTypeId)
                .Order(StringComparer.Ordinal)
                .ToList();
            if (held.Count > 0)
            {
                throw new ManagedPoolsRefusedException(
                    $"Managed:Pools no longer declares the pool '{row.Id}', which holds the plugin types {string.Join(", ", held)}. "
                    + "Declare the pool again, or list those types under a declared pool, and start again.");
            }
        }
    }

    private int ReconcileAssignments(List<PluginPoolAssignment> assignments, Dictionary<string, string> wanted, DateTimeOffset now)
    {
        var changes = 0;
        foreach (var assignment in assignments)
        {
            if (wanted.TryGetValue(assignment.PluginTypeId, out var target) && !string.Equals(assignment.PoolId, target, StringComparison.Ordinal))
            {
                var from = assignment.PoolId;
                assignment.MoveTo(target, now);
                RecordAssigned(assignment.PluginTypeId, from, target);
                changes++;
            }
        }

        var assigned = assignments.Select(assignment => assignment.PluginTypeId).ToHashSet(StringComparer.Ordinal);
        foreach (var (type, poolId) in wanted.Where(item => !assigned.Contains(item.Key)))
        {
            db.PluginPoolAssignments.Add(new PluginPoolAssignment(type, poolId, now));
            RecordAssigned(type, null, poolId);
            changes++;
        }

        return changes;
    }

    private int RemoveUndeclaredPools(List<PluginPool> rows, List<PluginPoolAssignment> assignments, Dictionary<string, PoolConfig> declared)
    {
        var changes = 0;
        foreach (var row in rows.Where(row => !declared.ContainsKey(row.Id)).ToList())
        {
            foreach (var left in assignments.Where(assignment => assignment.PoolId == row.Id))
            {
                db.PluginPoolAssignments.Remove(left);
                RecordAssigned(left.PluginTypeId, row.Id, null);
                changes++;
            }

            db.PluginPools.Remove(row);
            rows.Remove(row);
            Audit(PluginPoolService.DeletedAuditEvent, nameof(PluginPool), new { poolId = row.Id, name = row.Name, wasDefault = row.IsDefault });
            LogRemoved(logger, row.Id);
            changes++;
        }

        return changes;
    }

    private int ReconcilePools(PoolsConfig config, List<PluginPool> rows, DateTimeOffset now)
    {
        var changes = 0;
        var existing = rows.ToDictionary(row => row.Id, StringComparer.Ordinal);
        foreach (var pool in config.Pools)
        {
            changes += existing.TryGetValue(pool.Id, out var row) ? UpdatePool(row, pool) : CreatePool(pool, now);
        }

        return changes;
    }

    private int ClearUndeclaredDefaults(List<PluginPool> rows, Dictionary<string, PoolConfig> declared)
    {
        var changes = 0;
        foreach (var row in rows.Where(row => row.IsDefault && !declared[row.Id].IsDefault))
        {
            row.ClearDefault();
            Audit(PluginPoolService.DefaultClearedAuditEvent, nameof(PluginPool), new { poolId = row.Id });
            LogDefaultCleared(logger, row.Id);
            changes++;
        }

        return changes;
    }

    private bool SetDeclaredDefault(PoolsConfig config)
    {
        if (config.Pools.FirstOrDefault(pool => pool.IsDefault) is not { } declaredDefault)
        {
            return false;
        }

        var row = db.PluginPools.Local.Single(pool => pool.Id == declaredDefault.Id);
        if (row.IsDefault)
        {
            return false;
        }

        row.MakeDefault();
        Audit(PluginPoolService.DefaultSetAuditEvent, nameof(PluginPool), new { poolId = row.Id, fromPoolId = (string?)null });
        LogDefaultSet(logger, row.Id);
        return true;
    }

    private int CreatePool(PoolConfig pool, DateTimeOffset now)
    {
        db.PluginPools.Add(new PluginPool(pool.Id, pool.Name, pool.Token.Hash, now, pool.RequiredProcesses));
        Audit(
            PluginPoolService.CreatedAuditEvent, nameof(PluginPool),
            new { poolId = pool.Id, name = pool.Name, requiredProcesses = pool.RequiredProcesses });
        LogCreated(logger, pool.Id);
        return 1;
    }

    private int UpdatePool(PluginPool row, PoolConfig pool)
    {
        var changes = 0;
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

        return changes;
    }

    private void RecordAssigned(string pluginTypeId, string? fromPoolId, string? toPoolId)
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
    private static partial void LogAssigned(ILogger logger, string pluginTypeId, string? poolId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Managed:Pools made the pool {PoolId} the default.")]
    private static partial void LogDefaultSet(ILogger logger, string poolId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Managed:Pools cleared the default flag of the pool {PoolId}.")]
    private static partial void LogDefaultCleared(ILogger logger, string poolId);
}

public sealed class ManagedPoolsRefusedException(string message) : InvalidOperationException(message);
