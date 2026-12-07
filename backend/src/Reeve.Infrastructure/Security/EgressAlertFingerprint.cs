using System.Globalization;
using Reeve.Domain.Alerts;
using Reeve.PluginPackaging.Hosts;

namespace Reeve.Infrastructure.Security;

internal static class EgressAlertFingerprint
{
    public static AlertFingerprint? TryCreate(string subsystem, Guid? pluginInstanceId, string? host, int? port)
    {
        var name = string.IsNullOrWhiteSpace(host) ? string.Empty : DnsHostName.Normalize(host);
        if (name.Length == 0) return null;
        return AlertFingerprint.Create(AlertKindCatalog.All["egress.denied"], new Dictionary<string, string?>
        {
            ["subsystem"] = subsystem,
            ["pluginInstanceId"] = pluginInstanceId?.ToString("D"),
            ["host"] = name,
            ["port"] = port?.ToString(CultureInfo.InvariantCulture) ?? "unknown",
        });
    }

    public static AlertFingerprint? TryCreate(BlockedEgressSignal signal) =>
        TryCreate(EgressAlertSubject.Of(signal), signal.PluginInstanceId, signal.Host, signal.Port);
}
