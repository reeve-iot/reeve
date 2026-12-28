using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.Grains;

internal sealed class StoredDeviceStates(GrainDeviceStates grains, IServiceScopeFactory scopes) : ILiveDeviceStates
{
    public async Task<IReadOnlyDictionary<Guid, DeviceReading>> ReadAsync(
        IReadOnlyCollection<AskedDevice> devices, CancellationToken cancellationToken)
    {
        var held = await grains.ReadAsync(devices, cancellationToken);
        if (held.Count == 0)
        {
            return held;
        }

        var stored = await ReadStoredAsync([.. held.Keys], cancellationToken);
        return held.ToDictionary(pair => pair.Key, pair => pair.Value with { Sources = [.. stored[pair.Key]] });
    }

    public UnwrittenDeviceStates Unwritten() => grains.Unwritten();

    public Task AcceptedAsync(Guid logicalDeviceId, AcceptedDeviceCommand command) =>
        grains.AcceptedAsync(logicalDeviceId, command);

    public Task ResetAsync(IReadOnlyCollection<Guid> logicalDeviceIds) => grains.ResetAsync(logicalDeviceIds);

    private async Task<ILookup<Guid, HeldSourceState>> ReadStoredAsync(Guid[] deviceIds, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var rows = await database.DeviceSources
            .AsNoTracking()
            .Where(source => source.LogicalDeviceId != null
                && deviceIds.Contains(source.LogicalDeviceId.Value)
                && source.CurrentState != null)
            .Select(source => new
            {
                DeviceId = source.LogicalDeviceId!.Value,
                source.Id,
                RawPayload = source.CurrentState!.RawPayloadJson,
                TypedState = source.CurrentState!.TypedStateJson,
                source.CurrentState!.CapturedAtUtc,
                ObservedAtUtc = source.CurrentState!.SourceObservedAtUtc,
                source.CurrentState!.StateVersion,
            })
            .ToListAsync(cancellationToken);

        return rows
            .Select(row =>
            {
                using var rawPayload = row.RawPayload;
                using var typedState = row.TypedState;
                return (row.DeviceId, State: new HeldSourceState(
                    row.Id, TextOf(rawPayload), TextOf(typedState), row.CapturedAtUtc, row.ObservedAtUtc, row.StateVersion));
            })
            .ToLookup(row => row.DeviceId, row => row.State);
    }

    private static string? TextOf(JsonDocument? document) => document?.RootElement.GetRawText();
}
