using Reeve.Application.Devices;

namespace Reeve.Infrastructure.Plugins;

internal readonly record struct AnnouncedSource(Guid PluginInstanceId, string ExternalId);

internal sealed class CheckedAnnouncements
{
    private readonly Lock gate = new();
    private Dictionary<AnnouncedSource, Checked>? bySource;

    public PluginDeviceRuntimeResolution? Find(AnnouncedSource source, string fingerprint)
    {
        lock (gate)
        {
            return bySource is not null && bySource.TryGetValue(source, out var held) && held.Fingerprint == fingerprint
                ? held.Resolution
                : null;
        }
    }

    public void Remember(AnnouncedSource source, string fingerprint, PluginDeviceRuntimeResolution resolution)
    {
        lock (gate)
        {
            (bySource ??= [])[source] = new Checked(fingerprint, resolution);
        }
    }

    private readonly record struct Checked(string Fingerprint, PluginDeviceRuntimeResolution Resolution);
}
