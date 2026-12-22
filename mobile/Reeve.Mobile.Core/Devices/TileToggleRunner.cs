using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Core.Devices;

public sealed class TileToggleRunner
{
    private sealed class Tap(
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? before,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? echo)
    {
        public IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? Before { get; set; } = before;

        public IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? Echo { get; } = echo;
    }

    private readonly IReeveApiClient apiClient;
    private readonly Func<Guid, TypedDeviceSummaryResponse?> find;
    private readonly Action<TypedDeviceSummaryResponse> apply;
    private readonly Action<string> report;
    private readonly Dictionary<Guid, List<Tap>> inFlight = [];
    private readonly Dictionary<Guid, int> tickets = [];

    public TileToggleRunner(
        IReeveApiClient apiClient,
        Func<Guid, TypedDeviceSummaryResponse?> find,
        Action<TypedDeviceSummaryResponse> apply,
        Action<string> report)
    {
        this.apiClient = apiClient;
        this.find = find;
        this.apply = apply;
        this.report = report;
    }

    public async Task RunAsync(Guid deviceId)
    {
        var device = find(deviceId);
        if (device is null || DeviceReachability.IsUnreachable(device) || TileToggle.Build(device) is not { } command)
        {
            return;
        }

        var ticket = tickets[deviceId] = tickets.GetValueOrDefault(deviceId) + 1;
        report(string.Empty);
        var echoed = TileToggle.Echo(device, command);
        var tap = new Tap(device.CanonicalState, echoed.CanonicalState);
        if (!inFlight.TryGetValue(deviceId, out var taps))
        {
            inFlight[deviceId] = taps = [];
        }

        taps.Add(tap);
        apply(echoed);

        var kept = false;
        var notice = string.Empty;
        try
        {
            var response = await apiClient.SendCanonicalCommandAsync(deviceId, command);
            kept = string.IsNullOrEmpty(response.FailureReason);
            if (!kept)
            {
                notice = $"Could not switch {device.FriendlyName}.";
            }
        }
        catch (Exception exception)
        {
            notice = exception is ApiException { StatusCode: not 502 } ? exception.Message : $"Could not switch {device.FriendlyName}.";
        }

        Settle(deviceId, taps, tap, kept);
        if (notice.Length > 0)
        {
            report(notice);
        }

        if (tickets[deviceId] == ticket)
        {
            await RereadAsync(deviceId, ticket);
        }
    }

    private void Settle(Guid deviceId, List<Tap> taps, Tap tap, bool kept)
    {
        var index = taps.IndexOf(tap);
        taps.RemoveAt(index);
        if (kept)
        {
            return;
        }

        if (index < taps.Count)
        {
            taps[index].Before = tap.Before;
        }
        else if (find(deviceId) is { } current && ReferenceEquals(current.CanonicalState, tap.Echo))
        {
            apply(current with { CanonicalState = tap.Before });
        }
    }

    private async Task RereadAsync(Guid deviceId, int ticket)
    {
        try
        {
            var before = find(deviceId);
            var read = await apiClient.GetDeviceAsync(deviceId);
            if (before is not null && tickets[deviceId] == ticket
                && find(deviceId) is { } current && ReferenceEquals(current, before))
            {
                apply(DeviceSummaryPatch.Apply(current, read));
            }
        }
        catch (Exception)
        {
        }
    }
}
