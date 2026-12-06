namespace Reeve.Infrastructure.Security;

internal static class EgressAlertSubject
{
    public static string Of(string subsystem, string? pluginTypeId, Guid? pluginInstanceId) =>
        pluginTypeId is { Length: > 0 } && pluginInstanceId is null ? $"{subsystem}:{pluginTypeId}" : subsystem;

    public static string Of(BlockedEgressSignal signal) => Of(signal.Subsystem, signal.PluginTypeId, signal.PluginInstanceId);
}
