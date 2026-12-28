using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

public sealed partial class DeviceIngestViewInvalidationInterceptor : ISaveChangesInterceptor, IDbTransactionInterceptor
{
    private const string LogicalDeviceIdColumn = "LogicalDeviceId";

    private readonly DeviceIngestViewPending pending;
    private readonly Func<DeviceIngestViewCache> cache;

    private readonly Func<ILiveDeviceStates> liveStates;
    private readonly ILogger<DeviceIngestViewInvalidationInterceptor> logger;

    public DeviceIngestViewInvalidationInterceptor(
        DeviceIngestViewPending pending,
        Func<DeviceIngestViewCache> cache,
        Func<ILiveDeviceStates> liveStates,
        ILogger<DeviceIngestViewInvalidationInterceptor> logger)
    {
        this.pending = pending;
        this.cache = cache;
        this.liveStates = liveStates;
        this.logger = logger;
    }

    public InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Collect(eventData.Context);
        return result;
    }

    public ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Collect(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        if (!InTransaction(eventData.Context))
        {
            _ = ResetAsync(Invalidate(eventData.Context));
        }

        return result;
    }

    public async ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData,
        int result,
        CancellationToken cancellationToken = default)
    {
        if (!InTransaction(eventData.Context))
        {
            await ResetAsync(Invalidate(eventData.Context));
        }

        return result;
    }

    public void SaveChangesFailed(DbContextErrorEventData eventData) => DropUnlessInTransaction(eventData.Context);

    public Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        DropUnlessInTransaction(eventData.Context);
        return Task.CompletedTask;
    }

    public void SaveChangesCanceled(DbContextEventData eventData) => DropUnlessInTransaction(eventData.Context);

    public Task SaveChangesCanceledAsync(DbContextEventData eventData, CancellationToken cancellationToken = default)
    {
        DropUnlessInTransaction(eventData.Context);
        return Task.CompletedTask;
    }

    public void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) =>
        _ = ResetAsync(Invalidate(eventData.Context));

    public Task TransactionCommittedAsync(
        DbTransaction transaction,
        TransactionEndEventData eventData,
        CancellationToken cancellationToken = default) =>
        ResetAsync(Invalidate(eventData.Context));

    public void TransactionFailed(DbTransaction transaction, TransactionErrorEventData eventData) =>
        Invalidate(eventData.Context);

    public Task TransactionFailedAsync(
        DbTransaction transaction,
        TransactionErrorEventData eventData,
        CancellationToken cancellationToken = default)
    {
        Invalidate(eventData.Context);
        return Task.CompletedTask;
    }

    public void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) =>
        Invalidate(eventData.Context);

    public Task TransactionRolledBackAsync(
        DbTransaction transaction,
        TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        Invalidate(eventData.Context);
        return Task.CompletedTask;
    }

    private void Collect(DbContext? context)
    {
        if (context is not ReeveDbContext db || !TracksCarriedEntity(db.ChangeTracker))
        {
            return;
        }

        Dictionary<Guid, Guid>? deviceOfSource = null;
        List<Guid>? descriptorSources = null;
        foreach (var entry in db.ChangeTracker.Entries())
        {
            RecordSourceOwner(entry, ref deviceOfSource);
            CollectChange(db, entry, ref descriptorSources);
        }

        if (descriptorSources is null)
        {
            return;
        }

        foreach (var sourceId in descriptorSources)
        {
            if (deviceOfSource is not null && deviceOfSource.TryGetValue(sourceId, out var deviceId))
            {
                pending.Add(db, deviceId);
            }
            else
            {
                pending.AddSource(db, sourceId);
            }
        }
    }

    private static void RecordSourceOwner(EntityEntry entry, ref Dictionary<Guid, Guid>? deviceOfSource)
    {
        if (entry.Entity is DeviceSource tracked
            && entry.State != EntityState.Detached
            && entry.Property(LogicalDeviceIdColumn).CurrentValue is Guid owner
            && owner != Guid.Empty)
        {
            (deviceOfSource ??= [])[tracked.Id] = owner;
        }
    }

    private void CollectChange(ReeveDbContext db, EntityEntry entry, ref List<Guid>? descriptorSources)
    {
        if (entry.State is EntityState.Unchanged or EntityState.Detached)
        {
            return;
        }

        switch (entry.Entity)
        {
            case LogicalDevice device:
                CollectLogicalDevice(db, entry, device);
                break;
            case DeviceSource source:
                CollectSource(db, entry, source);
                break;
            case DeviceChannelLabel label:
                pending.Add(db, label.LogicalDeviceId);
                break;
            case DeviceCurrentState state when DescriptorChanged(entry):
                (descriptorSources ??= []).Add(state.DeviceSourceId);
                break;
        }
    }

    private void CollectLogicalDevice(ReeveDbContext db, EntityEntry entry, LogicalDevice device)
    {
        if (entry.State == EntityState.Deleted)
        {
            pending.AddReset(db, device.Id);
        }

        if (CarriedFieldChanged(entry, LogicalDeviceStructureFields))
        {
            pending.AddLocal(db, device.Id);
        }

        if (IsModified(entry, nameof(LogicalDevice.LastActiveSourceId)))
        {
            pending.Add(db, device.Id);
        }
    }

    private void CollectSource(ReeveDbContext db, EntityEntry entry, DeviceSource source)
    {
        var owner = entry.Property(LogicalDeviceIdColumn);
        var left = entry.State == EntityState.Deleted
            || (IsModified(entry, LogicalDeviceIdColumn) && !Equals(owner.OriginalValue, owner.CurrentValue));
        if (left && owner.OriginalValue is Guid previous && previous != Guid.Empty)
        {
            pending.AddReset(db, previous);
        }

        if (CarriedFieldChanged(entry, SourceStructureFields))
        {
            AddDevice(db, source.Id, entry.Property(LogicalDeviceIdColumn), published: false);
        }

        if (IsModified(entry, nameof(DeviceSource.Health)))
        {
            AddDevice(db, source.Id, entry.Property(LogicalDeviceIdColumn), published: true);
        }
    }

    private static bool TracksCarriedEntity(ChangeTracker tracker)
    {
        var detect = tracker.AutoDetectChangesEnabled;
        tracker.AutoDetectChangesEnabled = false;
        try
        {
            foreach (var entry in tracker.Entries())
            {
                if (entry.Entity is LogicalDevice or DeviceSource or DeviceChannelLabel or DeviceCurrentState)
                {
                    return true;
                }
            }

            return false;
        }
        finally
        {
            tracker.AutoDetectChangesEnabled = detect;
        }
    }

    private static readonly string[] LogicalDeviceStructureFields =
    [
        nameof(LogicalDevice.DeviceType),
        nameof(LogicalDevice.FreshnessTtlSecondsOverride),
        nameof(LogicalDevice.CriticalCapabilityKeysJson),
        nameof(LogicalDevice.FailoverPolicy),
    ];

    private static readonly string[] SourceStructureFields =
    [
        nameof(DeviceSource.ExternalId),
        nameof(DeviceSource.Priority),
        LogicalDeviceIdColumn,
    ];

    private static bool CarriedFieldChanged(EntityEntry entry, string[] fields)
    {
        if (entry.State != EntityState.Modified)
        {
            return true;
        }

        foreach (var field in fields)
        {
            if (entry.Property(field).IsModified)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsModified(EntityEntry entry, string field) =>
        entry.State == EntityState.Modified && entry.Property(field).IsModified;

    private static bool DescriptorChanged(EntityEntry entry) =>
        entry.State switch
        {
            EntityState.Modified => entry.Property(nameof(DeviceCurrentState.CapabilityDescriptorJson)).IsModified,
            EntityState.Added => ((DeviceCurrentState)entry.Entity).CapabilityDescriptorJson is not null,
            _ => true,
        };

    private void AddDevice(DbContext context, Guid sourceId, PropertyEntry deviceId, bool published)
    {
        var named = false;
        foreach (var id in new[] { deviceId.CurrentValue, deviceId.OriginalValue })
        {
            if (id is Guid value && value != Guid.Empty)
            {
                if (published)
                {
                    pending.Add(context, value);
                }
                else
                {
                    pending.AddLocal(context, value);
                }

                named = true;
            }
        }

        if (!named)
        {
            pending.AddSource(context, sourceId);
        }
    }

    private static bool InTransaction(DbContext? context) => context?.Database.CurrentTransaction is not null;

    private void DropUnlessInTransaction(DbContext? context)
    {
        if (!InTransaction(context))
        {
            Invalidate(context);
        }
    }

    private Guid[] Invalidate(DbContext? context)
    {
        if (context is null || !pending.TryTake(context, out var devices, out var sources, out var localOnly, out var resets))
        {
            return [];
        }

        var shared = cache();
        shared.Invalidate(devices, sources);
        shared.EvictLocal(localOnly);
        return resets;
    }

    private async Task ResetAsync(Guid[] logicalDeviceIds)
    {
        if (logicalDeviceIds.Length == 0)
        {
            return;
        }

        try
        {
            await liveStates().ResetAsync(logicalDeviceIds);
        }
        catch (Exception exception)
        {
            LogResetFailed(logger, exception, logicalDeviceIds.Length);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The change is stored, but {Count} device grain(s) could not be reset.")]
    private static partial void LogResetFailed(ILogger logger, Exception exception, int count);
}
