using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Devices.CommandLog;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Devices.Grains;

internal sealed class StoredDeviceWakes(IServiceScopeFactory scopes, IMachineRunStore runs) : IDeviceWakeQuery
{
    public async Task<IReadOnlyDictionary<Guid, DeviceWake>> LoadAsync(IReadOnlyDictionary<Guid, DeviceWakeParts> asked)
    {
        await using var scope = scopes.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var sources = await SourcesAsync(database, Asking(asked, DeviceWakeParts.Sources));
        var commands = (await StoredCommandLogs.NewestAsync(
                database, Asking(asked, DeviceWakeParts.Commands), CancellationToken.None))
            .ToLookup(row => row.LogicalDeviceId, FinishedDeviceCommand.Of);
        var waiting = await StoredWaitingRuns.ReadAsync(
            runs, database, Asking(asked, DeviceWakeParts.WaitingRuns), CancellationToken.None);
        return asked.Keys.ToDictionary(
            deviceId => deviceId,
            deviceId => new DeviceWake(
                [.. sources[deviceId]], waiting.GetValueOrDefault(deviceId, StoredDeviceRuns.None), [.. commands[deviceId]]));
    }

    private static Guid[] Asking(IReadOnlyDictionary<Guid, DeviceWakeParts> asked, DeviceWakeParts part) =>
        [.. asked.Where(device => device.Value.HasFlag(part)).Select(device => device.Key)];

    private static async Task<ILookup<Guid, StoredDeviceSource>> SourcesAsync(ReeveDbContext database, Guid[] deviceIds)
    {
        Guid?[] ids = [.. deviceIds.Cast<Guid?>()];
        if (ids.Length == 0)
        {
            return Array.Empty<StoredDeviceSource>().ToLookup(source => source.SourceId);
        }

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
