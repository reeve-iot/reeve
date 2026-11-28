using Reeve.PluginAbstractions.Discovery;

namespace Reeve.PluginAbstractions;

public interface IPluginFactory
{
    string PluginTypeId { get; }
    string DisplayName { get; }
    string Description { get; }
    PluginCategory Category { get; }
    IReadOnlyCollection<PluginConfigField> ConfigurationSchema { get; }
    IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host);

    /// <summary>Optional discovery matchers declared in the plugin manifest. Returning an empty list (the default)
    /// means this plugin does not participate in discovery matching.</summary>
    IReadOnlyList<PluginDiscoveryMatcher> DiscoveryMatchers => [];

    /// <summary>The permission codes a built-in (code-registered) plugin requests. Default (empty) means only
    /// the always-present baseline; external plugins declare via the manifest instead. Validated against <see cref="PluginPermissions.IsKnown"/> at registration (unknown code fails closed).</summary>
    IReadOnlyList<string> RequestedPermissions => Array.Empty<string>();

    /// <summary>The canonical device-type names a built-in plugin requests for cross-plugin device access (not
    /// its own emitted devices, which are owner-gated baseline). Empty (default) means all types via <see cref="PluginDeviceTypeScope"/>. Validated at registration (unknown/unscopable name fails closed).</summary>
    IReadOnlyList<string> RequestedDeviceTypes => Array.Empty<string>();

    /// <summary>The network host allowlist this plugin requests for outbound HTTP, in the manifest's host-token
    /// grammar; "*" is the allow-any sentinel. Empty (default) means deny-all egress; requires <c>http.outbound</c>, which in turn requires a non-empty list.
    /// An installed plugin is granted the hosts of its manifest's <c>hosts</c> list, so this list mirrors it.
    /// A host the owner types into an instance's config is requested with <see cref="PluginHostTokens.FromConfig"/>.</summary>
    IReadOnlyList<string> RequestedHosts => Array.Empty<string>();

    /// <summary>A bundled/native plugin contributes its workload <c>deployment</c> section from code here,
    /// as the raw JSON the on-disk manifest would carry — round-tripped through the same strict parser an external plugin's on-disk deployment passes at install. Default null: the plugin declares no workload.</summary>
    string? DeploymentManifestJson => null;

    /// <summary>Marks this factory as a system plugin — auto-created and auto-enabled at boot with owner-implicit
    /// consent, yet visible and disable-able in the UI. Must ALSO return a non-null <see cref="DeploymentManifestJson"/> AND list <c>workloads.deploy</c> in <see cref="RequestedPermissions"/>: owner-implicit consent is the profile and the code together, so without the code the boot hook records neither and the workloads are never materialized.</summary>
    bool IsSystem => false;
}
