using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging.Hosts;

namespace Reeve.Infrastructure.Plugins;

public enum PluginEgressEntryOrigin
{
    Fixed,
    OwnerTyped,
}

public sealed record PluginEgressEntry(SsrfHostPattern Pattern, PluginEgressEntryOrigin Origin);

public sealed class PluginEgressScope
{
    public static readonly PluginEgressScope DenyAll = new(allowAnyHost: false, []);

    private PluginEgressScope(bool allowAnyHost, IReadOnlyList<PluginEgressEntry> entries)
    {
        AllowAnyHost = allowAnyHost;
        Entries = entries;
    }

    public bool AllowAnyHost { get; }

    public IReadOnlyList<PluginEgressEntry> Entries { get; }

    public static PluginEgressScope FromGrant(PluginHostScope granted, ILogger? logger = null) =>
        FromGrant(granted, [], logger);

    public static PluginEgressScope FromGrant(PluginHostScope granted, IEnumerable<PluginConfigHost> ownerTyped, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(granted);
        ArgumentNullException.ThrowIfNull(ownerTyped);
        if (granted.AllowAnyHost)
            return new PluginEgressScope(allowAnyHost: true, []);
        return Of(PluginHostPatterns.Of(granted, logger)
            .Select(pattern => new PluginEgressEntry(pattern, PluginEgressEntryOrigin.Fixed))
            .Concat(ownerTyped.Select(host => host.ToEgressEntry())));
    }

    public static PluginEgressScope Of(IEnumerable<PluginEgressEntry> entries)
    {
        var list = entries.ToArray();
        return list.Length == 0 ? DenyAll : new PluginEgressScope(allowAnyHost: false, list);
    }

    public bool Admits(string host, int port)
    {
        if (AllowAnyHost) return true;
        var canonical = PluginConfigHosts.CanonicalHost(host) ?? host;
        return Entries.Any(entry => entry.Pattern.Matches(canonical, port));
    }

    public bool AdmitsLanThroughOwner(string host, int port)
    {
        if (AllowAnyHost) return true;
        var canonical = PluginConfigHosts.CanonicalHost(host) ?? host;
        return Entries.Any(entry =>
            entry.Origin == PluginEgressEntryOrigin.OwnerTyped && entry.Pattern.Matches(canonical, port));
    }
}

public sealed record PluginConnectPolicy(PluginEgressScope Scope, bool LanOnlyThroughOwnerAddresses);

public sealed class PluginEgressOptions
{
    public const string SectionName = "Plugins:Egress";

    public bool LanOnlyThroughOwnerAddresses { get; set; }

    public long MaxResponseContentBufferBytes { get; set; } = 4 * 1024 * 1024;
}
