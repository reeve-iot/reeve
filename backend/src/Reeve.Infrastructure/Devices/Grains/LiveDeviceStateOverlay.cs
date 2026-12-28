using System.Text.Json;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Devices.Grains;

internal static class LiveDeviceStateOverlay
{
    public static AskedDevice AsAsked(this LogicalDevice device) =>
        new(device.Id, [.. device.Sources.Select(source => source.Id)]);

    public static async Task<IReadOnlyDictionary<Guid, DeviceReading>> ShowLiveAsync(
        this ILiveDeviceStates states, IReadOnlyCollection<LogicalDevice> devices, CancellationToken cancellationToken)
    {
        var readings = await states.ReadAsync([.. devices.Select(AsAsked)], cancellationToken);
        foreach (var device in devices)
        {
            readings[device.Id].LayOn(device);
        }

        return readings;
    }

    public static async Task<DeviceReading> ShowLiveAsync(
        this ILiveDeviceStates states, LogicalDevice device, CancellationToken cancellationToken) =>
        (await states.ShowLiveAsync([device], cancellationToken))[device.Id];

    public static void LayOn(this DeviceReading reading, LogicalDevice device)
    {
        var held = reading.Sources.ToDictionary(state => state.SourceId);
        foreach (var source in device.Sources)
        {
            if (held.TryGetValue(source.Id, out var state))
            {
                Show(source, state.RawPayloadJson, state.TypedStateJson, state.CapturedAtUtc, state.ObservedAtUtc, state.StateVersion);
            }
        }
    }

    public static void ShowOn(this UnwrittenDeviceStates unwritten, IEnumerable<LogicalDevice> devices)
    {
        foreach (var device in devices)
        {
            foreach (var source in device.Sources)
            {
                if (unwritten.TryGet(source.Id, device.Id, out var row)
                    && (source.CurrentState is null || row.StateVersion > source.CurrentState.StateVersion))
                {
                    Show(source, row.RawPayloadJson, row.TypedStateJson, row.CapturedAtUtc, row.ObservedAtUtc, row.StateVersion);
                }
            }
        }
    }

    private static void Show(
        DeviceSource source, string? rawPayloadJson, string? typedStateJson,
        DateTimeOffset capturedAtUtc, DateTimeOffset? observedAtUtc, long stateVersion) =>
        source.ShowState(DocumentOf(rawPayloadJson), DocumentOf(typedStateJson), capturedAtUtc, observedAtUtc, stateVersion);

    private static JsonDocument? DocumentOf(string? json) => json is null ? null : JsonDocument.Parse(json);
}
