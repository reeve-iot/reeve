using System.Net;

namespace Reeve.PluginHost.Cluster;

internal abstract record PoolAdvertisementChoice
{
    private PoolAdvertisementChoice()
    {
    }

    public sealed record Advertised(IPAddress Address, int SiloPort, int GatewayPort) : PoolAdvertisementChoice;

    public sealed record NoAddress : PoolAdvertisementChoice
    {
        public const string Text =
            $"The pool process has no non-loopback, non-link-local IPv4 address to advertise to the other replicas of its pool. Give the container a network, or set {PoolSiloEndpointSettings.AdvertisedAddressVariable} to the address the other replicas and the backend reach it at.";
    }
}

internal static class PoolAdvertisement
{
    public static PoolAdvertisementChoice Choose(PoolSiloEndpointSettings settings, IEnumerable<IPAddress> hostAddresses) =>
        settings.AdvertisedAddress is { } overridden
            ? new PoolAdvertisementChoice.Advertised(
                overridden,
                settings.AdvertisedSiloPort ?? settings.SiloPort,
                settings.AdvertisedGatewayPort ?? settings.GatewayPort)
            : hostAddresses.FirstOrDefault(IsContainerAddress) is { } container
                ? new PoolAdvertisementChoice.Advertised(container, settings.SiloPort, settings.GatewayPort)
                : new PoolAdvertisementChoice.NoAddress();

    public static IReadOnlyList<IPAddress> ReadHostAddresses() =>
        System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .Where(network => network.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
            .SelectMany(network => network.GetIPProperties().UnicastAddresses)
            .Select(unicast => unicast.Address)
            .ToList();

    private static bool IsContainerAddress(IPAddress address) =>
        address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !IPAddress.IsLoopback(address) && !IsLinkLocal(address);

    private static bool IsLinkLocal(IPAddress address)
    {
        var octets = address.GetAddressBytes();
        return octets[0] == 169 && octets[1] == 254;
    }
}
