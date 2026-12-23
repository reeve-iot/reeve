using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.PluginHost.Protocol;

namespace Reeve.Infrastructure.Plugins.Pools;

public sealed class PluginPoolsOptions
{
    public const string SectionName = "Plugins:Pools";

    public PoolEgressProxyOptions? EgressProxy { get; set; }
}

public sealed class PoolEgressProxyOptions
{
    public string? ListenAddress { get; set; }

    public int? Port { get; set; }

    public string? AdvertisedHost { get; set; }

    public bool IsSet => ListenAddress is not null || Port is not null || AdvertisedHost is not null;
}

internal sealed class PluginPoolsOptionsValidator(IConfiguration configuration) : IValidateOptions<PluginPoolsOptions>
{
    internal const string LeftoverDefaultSettingsText =
        "Plugins:Pools:Default:Token and Plugins:Pools:Default:RequiredProcesses are not read: every plugin pool, the default one included, "
        + "is created in Extensions > Plugins > Pools, and which pool is the default is chosen there. "
        + "Remove these settings (and Plugins__Pools__Default__Token_FILE) and start again. "
        + "Then deploy a pool in Extensions > Plugins > Pools, make it the default, and assign the native plugin types the start lists.";

    internal const string LeftoverManagedPoolsText =
        "Managed:Pools is not read: Reeve deploys every plugin pool itself, from Extensions > Plugins > Pools, and keeps its token. "
        + "Remove the Managed:Pools section (and every Managed__Pools__ variable) and start again, then deploy the pools you need in the panel.";

    internal const string LeftoverHeartbeatText =
        "Plugins:Pools:HeartbeatSeconds is not read: a pool and the backend are one Orleans cluster, whose membership decides when a pool is gone. "
        + "Remove the setting (and Plugins__Pools__HeartbeatSeconds) and start again.";

    private const string HeartbeatKey = PluginPoolsOptions.SectionName + ":HeartbeatSeconds";

    private const string ManagedPoolsSection = "Managed:Pools";

    private const string KeyPrefix = PluginPoolsOptions.SectionName + ":Default:";
    private const string EgressKeyPrefix = PluginPoolsOptions.SectionName + ":EgressProxy:";
    private const int MaxHostLength = 253;

    public ValidateOptionsResult Validate(string? name, PluginPoolsOptions options)
    {
        var failures = new List<string>();
        if (HasLeftoverDefaultSettings())
        {
            failures.Add(LeftoverDefaultSettingsText);
        }

        if (configuration[HeartbeatKey] is not null)
        {
            failures.Add(LeftoverHeartbeatText);
        }

        if (configuration.GetSection(ManagedPoolsSection).Exists())
        {
            failures.Add(LeftoverManagedPoolsText);
        }

        ValidateEgressProxy(failures, options.EgressProxy);

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private bool HasLeftoverDefaultSettings() =>
        configuration[KeyPrefix + "Token"] is not null || configuration[KeyPrefix + "RequiredProcesses"] is not null;

    private static void ValidateEgressProxy(List<string> failures, PoolEgressProxyOptions? section)
    {
        if (section is null || !section.IsSet)
        {
            return;
        }

        var missing = new List<string>();
        if (section.ListenAddress is null)
        {
            missing.Add(nameof(PoolEgressProxyOptions.ListenAddress));
        }

        if (section.Port is null)
        {
            missing.Add(nameof(PoolEgressProxyOptions.Port));
        }

        if (section.AdvertisedHost is null)
        {
            missing.Add(nameof(PoolEgressProxyOptions.AdvertisedHost));
        }

        if (missing.Count > 0)
        {
            var keys = string.Join(", ", missing.Select(key => EgressKeyPrefix + key));
            failures.Add($"{EgressKeyPrefix.TrimEnd(':')} must set all of ListenAddress, Port and AdvertisedHost or none of them; missing: {keys}.");
        }

        if (section.ListenAddress is not null && !IsAddressLiteral(section.ListenAddress))
        {
            failures.Add($"{EgressKeyPrefix}{nameof(PoolEgressProxyOptions.ListenAddress)} must be an IP address literal such as 0.0.0.0.");
        }

        if (section.Port is < 0 or > 65535)
        {
            failures.Add($"{EgressKeyPrefix}{nameof(PoolEgressProxyOptions.Port)} must be between 1 and 65535, or 0 on a loopback ListenAddress.");
        }
        else if (section is { Port: 0, ListenAddress: not null } && IsAddressLiteral(section.ListenAddress) && !IPAddress.IsLoopback(IPAddress.Parse(section.ListenAddress)))
        {
            failures.Add($"{EgressKeyPrefix}{nameof(PoolEgressProxyOptions.Port)} may be 0 only when ListenAddress is a loopback address such as 127.0.0.1; the port the system chooses is advertised to the pools.");
        }

        if (section.AdvertisedHost is not null && !IsAdvertisableHost(section.AdvertisedHost))
        {
            failures.Add($"{EgressKeyPrefix}{nameof(PoolEgressProxyOptions.AdvertisedHost)} must be a host name or an IP address literal of at most {MaxHostLength} characters.");
        }
    }

    private static bool IsAddressLiteral(string value) =>
        IPAddress.TryParse(value, out var address)
        && !value.Contains('[')
        && (address.AddressFamily == AddressFamily.InterNetworkV6 || address.ToString() == value);

    private static bool IsAdvertisableHost(string value) =>
        value.Length is > 0 and <= MaxHostLength
        && Uri.CheckHostName(value) != UriHostNameType.Unknown;
}
