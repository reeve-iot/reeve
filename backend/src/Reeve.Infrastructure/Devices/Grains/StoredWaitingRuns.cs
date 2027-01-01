using Microsoft.EntityFrameworkCore;
using Reeve.Application.Automations;
using Reeve.Application.Devices.Canonical;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workflows.Waking;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Devices.Grains;

internal static class StoredWaitingRuns
{
    public static async Task<IReadOnlyDictionary<Guid, StoredDeviceRuns>> ReadAsync(
        IMachineRunStore store, ReeveDbContext database, IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken)
    {
        if (deviceIds.Count == 0)
        {
            return new Dictionary<Guid, StoredDeviceRuns>();
        }

        var devices = deviceIds.ToDictionary(PropertyWaitKey.OfDevice);
        var onDevices = await store.FindWaitersAsync(devices.Keys, cancellationToken);
        if (onDevices.Count == 0)
        {
            return new Dictionary<Guid, StoredDeviceRuns>();
        }

        var waitedOn = onDevices.ToLookup(waiter => devices[waiter.Key], waiter => waiter.ExecutionId);
        Guid[] waitedIds = [.. waitedOn.Select(device => device.Key)];
        var declared = await DeclaredMemberKeysAsync(database, waitedIds, cancellationToken);
        var waiters = await store.FindWaitersAsync(
            [.. waitedIds.SelectMany(deviceId => PropertyTargets.CatalogueKeys
                .Concat(declared[deviceId])
                .Distinct(StringComparer.Ordinal)
                .Select(property => PropertyWaitKey.Of(deviceId, property)))],
            cancellationToken);
        var owners = await OwnersAsync(store, waiters.Select(waiter => waiter.ExecutionId).ToHashSet(), cancellationToken);
        var found = new HashSet<(Guid DeviceId, Guid ExecutionId)>();
        var runs = new List<(Guid DeviceId, WaitingRun Run)>(waiters.Count);
        foreach (var waiter in waiters)
        {
            if (!PropertyWaitKey.TryParse(waiter.Key, out var deviceId, out var property))
            {
                continue;
            }

            found.Add((deviceId, waiter.ExecutionId));
            if (owners.TryGetValue(waiter.ExecutionId, out var owner))
            {
                runs.Add((deviceId, new WaitingRun(waiter.ExecutionId, property, waiter.WaitSequence, owner)));
            }
        }

        var waiting = runs.ToLookup(run => run.DeviceId, run => run.Run);
        return waitedIds.ToDictionary(
            deviceId => deviceId,
            deviceId => new StoredDeviceRuns(
                [.. waiting[deviceId]],
                [.. waitedOn[deviceId].Distinct().Where(run => !found.Contains((deviceId, run)))]));
    }

    private static async Task<ILookup<Guid, string>> DeclaredMemberKeysAsync(
        ReeveDbContext database, Guid[] deviceIds, CancellationToken cancellationToken)
    {
        Guid?[] ids = [.. deviceIds.Cast<Guid?>()];
        var descriptors = await database.DeviceSources
            .AsNoTracking()
            .Where(source => ids.Contains(source.LogicalDeviceId))
            .Select(source => new { source.LogicalDeviceId, Descriptor = source.CurrentState!.CapabilityDescriptorJson })
            .ToListAsync(cancellationToken);

        var keys = new List<(Guid DeviceId, string Key)>();
        foreach (var row in descriptors)
        {
            using var json = row.Descriptor;
            if (DeviceProjection.DeserializeAvailabilityDescriptor(json) is { } descriptor)
            {
                keys.AddRange(descriptor.Capabilities
                    .SelectMany(ChannelMemberDeclarations.DeclaredMemberKeys)
                    .Select(member => (row.LogicalDeviceId!.Value, member.Key)));
            }
        }

        return keys.ToLookup(entry => entry.DeviceId, entry => entry.Key);
    }

    private static async Task<Dictionary<Guid, Guid>> OwnersAsync(
        IMachineRunStore store, IReadOnlyCollection<Guid> executionIds, CancellationToken cancellationToken)
    {
        var owners = new Dictionary<Guid, Guid>(executionIds.Count);
        foreach (var chunk in executionIds.Chunk(MachineRunQuery.MaxPageSize))
        {
            var page = await store.ListAsync(
                new MachineRunQuery { ExecutionIds = chunk, PageSize = MachineRunQuery.MaxPageSize }, cancellationToken);
            foreach (var row in page.Rows)
            {
                owners[row.ExecutionId] = row.OwnerUserId;
            }
        }

        return owners;
    }
}
