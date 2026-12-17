namespace Reeve.PluginHost.Grains.Envelope;

public static class HostRegistryTimings
{
    public static readonly TimeSpan RegisterInterval = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan Expiry = RegisterInterval * 3;
}
