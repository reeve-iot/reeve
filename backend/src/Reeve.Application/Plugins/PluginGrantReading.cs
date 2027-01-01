using Reeve.Domain.Entities;

namespace Reeve.Application.Plugins;

public sealed record PluginGrantReading(string? Codes, string? DeviceTypes, string? Hosts)
{
    public static PluginGrantReading Of(PluginGrant? grant) =>
        new(grant?.GrantedCodesCsv, grant?.GrantedDeviceTypesCsv, grant?.GrantedHostsCsv);
}
