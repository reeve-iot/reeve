using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.BackendCluster;

public sealed class BackendClusterOptions
{
    public const string SectionName = "BackendCluster";

    public const string SiloPortSetting = SectionName + ":SiloPort";

    public const string AdvertisedAddressSetting = SectionName + ":AdvertisedAddress";

    public const int DefaultSiloPort = 11111;

    public int SiloPort { get; set; } = DefaultSiloPort;

    public string? AdvertisedAddress { get; set; }

    public IPAddress? ParsedAdvertisedAddress() =>
        string.IsNullOrWhiteSpace(AdvertisedAddress) || !TryParseAddress(AdvertisedAddress, out var address) ? null : address;

    internal static bool TryParseAddress(string value, out IPAddress address) =>
        IPAddress.TryParse(value, out address!)
        && string.Equals(address.ToString(), value, StringComparison.OrdinalIgnoreCase)
        && !address.Equals(IPAddress.Any)
        && !address.Equals(IPAddress.IPv6Any)
        && address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6;
}

internal sealed class BackendClusterOptionsValidator : IValidateOptions<BackendClusterOptions>
{
    public ValidateOptionsResult Validate(string? name, BackendClusterOptions options)
    {
        var failures = new List<string>();
        if (options.SiloPort is < 1 or > 65535)
        {
            failures.Add($"{BackendClusterOptions.SiloPortSetting} must be a TCP port from 1 to 65535.");
        }

        if (!string.IsNullOrWhiteSpace(options.AdvertisedAddress) && !BackendClusterOptions.TryParseAddress(options.AdvertisedAddress, out _))
        {
            failures.Add(
                $"{BackendClusterOptions.AdvertisedAddressSetting} must be an IP address written in full (such as 10.4.0.7) that the other replicas reach this replica at, "
                + "not a host name, an abbreviated address or a wildcard address.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
