using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Devices.Grains;

internal sealed class StoredDeviceWakes(IServiceScopeFactory scopes, IMachineRunStore runs) : IDeviceWakeQuery
{
    public async Task<IReadOnlyDictionary<Guid, DeviceWake>> LoadAsync(IReadOnlyDictionary<Guid, DeviceWakeParts> asked)
    {
        await using var scope = scopes.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var sources = await SourcesAsync(database, [.. asked.Keys]);
        var waiting = await StoredWaitingRuns.ReadAsync(
            runs, database,
            [.. asked.Where(device => device.Value.HasFlag(DeviceWakeParts.WaitingRuns)).Select(device => device.Key)],
            CancellationToken.None);
        return asked.Keys.ToDictionary(
            deviceId => deviceId,
            deviceId => new DeviceWake([.. sources[deviceId]], waiting.GetValueOrDefault(deviceId, StoredDeviceRuns.None)));
    }

    private static async Task<ILookup<Guid, StoredDeviceSource>> SourcesAsync(ReeveDbContext database, Guid[] deviceIds)
    {
        Guid?[] ids = [.. deviceIds.Cast<Guid?>()];
        var stored = await database.DeviceSources
            .AsNoTracking()
            .Where(source => ids.Contains(source.LogicalDeviceId))
            .Select(source => new
            {
                source.LogicalDeviceId,
                source.Id,
                RawPayload = source.CurrentState!.RawPayloadJson,
                TypedState = source.CurrentState.TypedStateJson,
                CapturedAtUtc = (DateTimeOffset?)source.CurrentState.CapturedAtUtc,
                ObservedAtUtc = source.CurrentState.SourceObservedAtUtc,
                StateVersion = (long?)source.CurrentState.StateVersion,
            })
            .ToListAsync();

        return stored.ToLookup(
            row => row.LogicalDeviceId!.Value,
            row =>
            {
                using var rawPayload = row.RawPayload;
                using var typedState = row.TypedState;
                return new StoredDeviceSource(
                    row.Id, TextOf(rawPayload), TextOf(typedState), row.CapturedAtUtc, row.ObservedAtUtc, row.StateVersion ?? 0);
            });
    }

    private static string? TextOf(JsonDocument? document) => document?.RootElement.GetRawText();
}
