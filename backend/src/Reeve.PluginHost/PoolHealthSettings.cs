using System.Diagnostics.CodeAnalysis;
using Reeve.PluginHost.Cluster;

namespace Reeve.PluginHost;

internal sealed record PoolHealthSettings(int Port)
{
    public const string PortVariable = "REEVE_POOL_HEALTH_PORT";

    public static bool TryRead(Func<string, string?> lookup, PoolSiloEndpointSettings silo, [NotNullWhen(true)] out PoolHealthSettings? settings, [NotNullWhen(false)] out string? error)
    {
        settings = null;
        if (!PoolSiloEndpointSettings.TryReadPort(lookup, PortVariable, required: true, out var port, out error))
        {
            return false;
        }

        if (port == silo.SiloPort || port == silo.GatewayPort)
        {
            error = $"{PortVariable} must name a port other than {PoolSiloEndpointSettings.SiloPortVariable} and {PoolSiloEndpointSettings.GatewayPortVariable}.";
            return false;
        }

        settings = new PoolHealthSettings(port!.Value);
        return true;
    }
}
