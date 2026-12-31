using System.Security.Cryptography;
using System.Text.Json;
using Reeve.Application.Devices;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Infrastructure.Plugins;

internal sealed class RepeatedAnnouncements(IPluginDeviceOwnershipIndex? owners, DeviceIngestViewCache views)
{
    public async ValueTask<Announcement> OpenAsync(
        PluginDeviceRuntimeDiscoveryRequest request, CapabilityAvailabilityDescriptor? descriptor, CancellationToken cancellationToken)
    {
        if (owners is null || !owners.TryGet(request.PluginInstanceId, request.ExternalId, out var owned)
            || await views.GetAsync(owned.LogicalDeviceId, cancellationToken).ConfigureAwait(false) is not { } view)
        {
            return default;
        }

        return new Announcement(view, new AnnouncedSource(request.PluginInstanceId, request.ExternalId.Trim()), FingerprintOf(request, descriptor));
    }

    private static string FingerprintOf(PluginDeviceRuntimeDiscoveryRequest request, CapabilityAvailabilityDescriptor? descriptor) =>
        Convert.ToHexString(SHA256.HashData(
        [
            .. JsonSerializer.SerializeToUtf8Bytes(request),
            .. JsonSerializer.SerializeToUtf8Bytes(descriptor, CapabilityDescriptorSerialization.Options),
        ]));
}

internal readonly record struct Announcement(DeviceIngestView? View, AnnouncedSource Source, string Fingerprint)
{
    public PluginDeviceRuntimeResolution? AlreadyChecked => View?.CheckedAnnouncements.Find(Source, Fingerprint);

    public void Checked(PluginDeviceRuntimeResolution resolution)
    {
        if (View?.Id == resolution.LogicalDeviceId)
        {
            View.CheckedAnnouncements.Remember(Source, Fingerprint, resolution);
        }
    }
}
