using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

internal sealed record NativePluginBoot(
    IReadOnlyDictionary<string, IPluginFactory> Factories,
    DiscoveryMatcherIndex MatcherIndex,
    IReadOnlySet<string> InstancelessPluginTypeIds,
    IReadOnlyList<PooledPartsOwner> PartsOwners,
    IReadOnlyList<NativePluginRefusal> Refusals);

internal sealed record PluginAlertSubscriberType(
    Type Type,
    string OwnerPluginTypeId,
    PluginManifestPermissions RequestedFallback)
{
    private readonly string? name;

    public string Name
    {
        get => name ?? Type.FullName ?? Type.Name;
        init => name = value;
    }

    internal PooledPartsOwner? Pooled { get; init; }
}
