using Reeve.Application.Helpers;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers.Reconciling;

namespace Reeve.Infrastructure.Helpers;

internal static class HelperStorageDevicesReading
{
    internal static async Task<HelperStorageDevices> ReadAsync(
        DeviceState deviceState,
        HelperState helperState,
        IReadOnlyCollection<HelperNameUse> uses,
        HelperDeviceVisibility visible,
        CancellationToken cancellationToken)
    {
        var devices = deviceState.Devices.Values.Where(device => device.RetiredAtUtc is null).ToList();
        var segments = uses.Select(DeviceOf).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var ids = segments.Select(HelperIdSegment.Of).OfType<Guid>().ToHashSet();
        var candidates = devices
            .Where(device => ids.Contains(device.Id) || segments.Contains(device.FriendlyName))
            .Select(device => device.Id)
            .ToList();
        var shown = candidates.Count == 0
            ? new HashSet<Guid>()
            : await visible(candidates, cancellationToken).ConfigureAwait(false);
        var attached = shown.Count == 0 || !uses.Any(use => use is HelperNameUse.OfDeviceHelper)
            ? []
            : helperState.Helpers.Values
                .Where(helper => helper.AttachedDeviceId is { } owner && shown.Contains(owner))
                .ToList();

        return new HelperStorageDevices(
            devices.Select(device => device.Id).ToHashSet(),
            shown,
            devices.Where(device => shown.Contains(device.Id))
                .ToLookup(device => device.FriendlyName, device => device.Id, StringComparer.Ordinal),
            attached.ToLookup(helper => (helper.AttachedDeviceId!.Value, helper.Name), helper => helper.Id),
            StandaloneByName(helperState));
    }

    private static Dictionary<string, Guid> StandaloneByName(HelperState helperState) =>
        helperState.Helpers.Values
            .Where(helper => helper.AttachedDeviceId is null
                && !(HelperIdSegment.Of(helper.Name) is { } id && helperState.Helpers.ContainsKey(id)))
            .ToDictionary(helper => helper.Name, helper => helper.Id, StringComparer.Ordinal);

    private static string? DeviceOf(HelperNameUse use) => use switch
    {
        HelperNameUse.OfDevice read => read.Device,
        HelperNameUse.OfDeviceHelper read => read.Device,
        HelperNameUse.OfStandalone => null,
        _ => throw new InvalidOperationException($"Unknown name use {use.GetType().Name}."),
    };
}
