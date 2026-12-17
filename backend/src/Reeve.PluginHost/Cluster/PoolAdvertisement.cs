using System.Net;

namespace Reeve.PluginHost.Cluster;

public abstract record PoolAdvertisementChoice
{
    private PoolAdvertisementChoice()
    {
    }

    public abstract Advertised Require();

    public sealed record Advertised(IPAddress Address, int SiloPort, int GatewayPort) : PoolAdvertisementChoice
    {
        public override Advertised Require() => this;
    }

    public sealed record NoAddress : PoolAdvertisementChoice
    {
        public static readonly string Text =
            $"The pool host has no non-loopback IPv4 address to advertise to the other replicas of its pool. Give the container a network, or set {PoolSiloEndpointSettings.AdvertisedAddressVariable} to the address the other replicas and the backend reach it at.";

        public override Advertised Require() => throw new PoolSiloRefusedException(Text);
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
        address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !IPAddress.IsLoopback(address);
}
