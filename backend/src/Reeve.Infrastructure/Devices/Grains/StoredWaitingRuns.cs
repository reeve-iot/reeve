using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Automations;
using Reeve.Application.Devices.Canonical;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workflows.Waking;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Devices.Grains;

internal static partial class StoredWaitingRuns
{
    public static async Task<IReadOnlyList<WaitingRun>> ReadAsync(
        IMachineRunStore store, IApplicationScopes scopes, Guid deviceId, ILogger logger, CancellationToken cancellationToken)
    {
        var onDevice = await store.FindWaitersAsync([PropertyWaitKey.OfDevice(deviceId)], cancellationToken);
        if (onDevice.Count == 0)
        {
            return [];
        }

        var properties = PropertyTargets.CatalogueKeys
            .Concat(await DeclaredMemberKeysAsync(scopes, deviceId, cancellationToken))
            .ToHashSet(StringComparer.Ordinal);
        var waiters = await store.FindWaitersAsync(
            [.. properties.Select(property => PropertyWaitKey.Of(deviceId, property))], cancellationToken);
        var found = waiters.Select(waiter => waiter.ExecutionId).ToHashSet();
        foreach (var run in onDevice.Select(waiter => waiter.ExecutionId).Distinct().Where(run => !found.Contains(run)))
        {
            LogPropertyNotDeclared(logger, run, deviceId);
        }

        var owners = await OwnersAsync(store, found, cancellationToken);
        var runs = new List<WaitingRun>(waiters.Count);
        foreach (var waiter in waiters)
        {
            if (owners.TryGetValue(waiter.ExecutionId, out var owner)
                && PropertyWaitKey.TryParse(waiter.Key, out _, out var property))
            {
                runs.Add(new WaitingRun(waiter.ExecutionId, property, waiter.WaitSequence, owner));
            }
        }

        return runs;
    }

    private static async Task<IReadOnlyList<string>> DeclaredMemberKeysAsync(
        IApplicationScopes scopes, Guid deviceId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.Open();
        var descriptors = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().DeviceSources
            .AsNoTracking()
            .Where(source => source.LogicalDeviceId == deviceId)
            .Select(source => source.CurrentState!.CapabilityDescriptorJson)
            .ToListAsync(cancellationToken);

        var keys = new List<string>();
        foreach (var json in descriptors)
        {
            using (json)
            {
                if (DeviceProjection.DeserializeAvailabilityDescriptor(json) is { } descriptor)
                {
                    keys.AddRange(descriptor.Capabilities
                        .SelectMany(ChannelMemberDeclarations.DeclaredMemberKeys)
                        .Select(member => member.Key));
                }
            }
        }

        return keys;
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "The workflow run {ExecutionId} waits on a property of device {DeviceId} that is not declared any more; it ends at its timeout.")]
    private static partial void LogPropertyNotDeclared(ILogger logger, Guid executionId, Guid deviceId);
}
