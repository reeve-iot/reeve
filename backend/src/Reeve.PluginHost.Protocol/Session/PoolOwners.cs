using System.Globalization;

namespace Reeve.PluginHost.Protocol.Session;

public static class PoolOwners
{
    public static string Instance(Guid instanceId) => "instance:" + instanceId.ToString("N", CultureInfo.InvariantCulture);

    public static string Type(string pluginTypeId)
    {
        ArgumentException.ThrowIfNullOrEmpty(pluginTypeId);
        return "type:" + pluginTypeId.ToLowerInvariant();
    }

    public static string Lane(Guid bindingId) => bindingId.ToString("N", CultureInfo.InvariantCulture);
}
