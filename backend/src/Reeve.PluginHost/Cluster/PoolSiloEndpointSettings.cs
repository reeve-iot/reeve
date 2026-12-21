using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;

namespace Reeve.PluginHost.Cluster;

internal sealed record PoolSiloEndpointSettings(int SiloPort, int GatewayPort, IPAddress? AdvertisedAddress, int? AdvertisedSiloPort, int? AdvertisedGatewayPort)
{
    public const string SiloPortVariable = "REEVE_POOL_SILO_PORT";
    public const string GatewayPortVariable = "REEVE_POOL_GATEWAY_PORT";
    public const string AdvertisedAddressVariable = "REEVE_POOL_ADVERTISED_ADDRESS";
    public const string AdvertisedSiloPortVariable = "REEVE_POOL_ADVERTISED_SILO_PORT";
    public const string AdvertisedGatewayPortVariable = "REEVE_POOL_ADVERTISED_GATEWAY_PORT";

    private const int LowestPort = 1;
    private const int HighestPort = 65535;

    public static bool TryRead(Func<string, string?> lookup, [NotNullWhen(true)] out PoolSiloEndpointSettings? settings, [NotNullWhen(false)] out string? error)
    {
        settings = null;
        if (!TryReadPort(lookup, SiloPortVariable, required: true, out var siloPort, out error)
            || !TryReadPort(lookup, GatewayPortVariable, required: true, out var gatewayPort, out error)
            || !TryReadPort(lookup, AdvertisedSiloPortVariable, required: false, out var advertisedSiloPort, out error)
            || !TryReadPort(lookup, AdvertisedGatewayPortVariable, required: false, out var advertisedGatewayPort, out error)
            || !TryReadAddress(lookup(AdvertisedAddressVariable), out var advertisedAddress, out error))
        {
            return false;
        }

        if (siloPort == gatewayPort)
        {
            error = $"{SiloPortVariable} and {GatewayPortVariable} must name two different ports.";
            return false;
        }

        if (advertisedAddress is null && (advertisedSiloPort is not null || advertisedGatewayPort is not null))
        {
            error = $"{AdvertisedSiloPortVariable} and {AdvertisedGatewayPortVariable} apply only with {AdvertisedAddressVariable}; set it or remove them.";
            return false;
        }

        settings = new PoolSiloEndpointSettings(siloPort!.Value, gatewayPort!.Value, advertisedAddress, advertisedSiloPort, advertisedGatewayPort);
        error = null;
        return true;
    }

    internal static bool TryReadPort(Func<string, string?> lookup, string variable, bool required, out int? port, [NotNullWhen(false)] out string? error)
    {
        port = null;
        var value = lookup(variable);
        if (value is null)
        {
            error = required
                ? $"{variable} must be set to the TCP port this pool listens on for the Orleans cluster of its pool, and its workload has to expose that port."
                : null;
            return !required;
        }

        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed is < LowestPort or > HighestPort)
        {
            error = $"{variable} must be a TCP port from {LowestPort} to {HighestPort}.";
            return false;
        }

        port = parsed;
        error = null;
        return true;
    }

    private static bool TryReadAddress(string? value, out IPAddress? address, [NotNullWhen(false)] out string? error)
    {
        address = null;
        error = null;
        if (value is null)
        {
            return true;
        }

        if (IPAddress.TryParse(value, out address) && string.Equals(address.ToString(), value, StringComparison.OrdinalIgnoreCase) && !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any))
        {
            return true;
        }

        error = $"{AdvertisedAddressVariable} must be an IP address written in full (such as 10.4.0.7) that the other replicas and the backend reach this pool at, not a host name, an abbreviated address or a wildcard address.";
        return false;
    }
}
