namespace Reeve.PluginHost.Protocol.Plugins;

public static class DeviceTargets
{
    public const string Visible = "host.devices.visible";
    public const string Details = "host.devices.details";
    public const string Get = "host.devices.get";
    public const string MetadataGet = "host.devices.metadata.get";
    public const string MetadataSet = "host.devices.metadata.set";
    public const string MetadataDelete = "host.devices.metadata.delete";
    public const string MetadataAll = "host.devices.metadata.all";
    public const string Command = "host.devices.command";
    public const string RawProperties = "host.devices.raw-properties";
    public const string ContributeEvent = "host.devices.contribute-event";
}
