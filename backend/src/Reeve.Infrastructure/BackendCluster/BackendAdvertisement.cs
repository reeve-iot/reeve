using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Reeve.Infrastructure.BackendCluster;

internal abstract record BackendAdvertisementChoice
{
    private BackendAdvertisementChoice()
    {
    }

    public sealed record Advertised(IPAddress Address) : BackendAdvertisementChoice;

    public sealed record NoAddress : BackendAdvertisementChoice
    {
        public const string Text =
            "This replica has no non-loopback, non-link-local IPv4 address to advertise to the other replicas of the backend cluster. "
            + $"Give the container a network, or set {BackendClusterOptions.AdvertisedAddressSetting} to the address the other replicas reach this replica at.";
    }
}

internal static class BackendAdvertisement
{
    public static BackendAdvertisementChoice Choose(IPAddress? configured, IEnumerable<IPAddress> hostAddresses) =>
        configured is not null
            ? new BackendAdvertisementChoice.Advertised(configured)
            : hostAddresses.Where(IsUsable).MinBy(AsNumber) is { } found
                ? new BackendAdvertisementChoice.Advertised(found)
                : new BackendAdvertisementChoice.NoAddress();

    public static IReadOnlyList<IPAddress> ReadHostAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(network => network.OperationalStatus == OperationalStatus.Up)
            .SelectMany(network => network.GetIPProperties().UnicastAddresses)
            .Select(unicast => unicast.Address)
            .ToList();

    private static uint AsNumber(IPAddress address) => BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());

    private static bool IsUsable(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address) && !IsLinkLocal(address);

    private static bool IsLinkLocal(IPAddress address)
    {
        var octets = address.GetAddressBytes();
        return octets[0] == 169 && octets[1] == 254;
    }
}
