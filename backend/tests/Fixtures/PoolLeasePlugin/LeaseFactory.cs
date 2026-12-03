using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;

namespace PoolLeasePlugin;

public sealed class LeaseFactory : IPluginFactory
{
    public const string TypeId = "pool-lease-fixture";

    public string PluginTypeId => TypeId;
    public string DisplayName => "Pool lease fixture";
    public string Description => "A plugin that holds a connection lease and records what happens to it.";
    public PluginCategory Category => PluginCategory.InputOutput;

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new PluginConfigField("resource", "Resource", PluginConfigFieldType.Text, true, false, null, "The connection the plugin leases."),
        new PluginConfigField("probe", "Probe", PluginConfigFieldType.Text, true, false, null, "The file the plugin appends what happens to."),
        new PluginConfigField("retry-gate", "Retry gate", PluginConfigFieldType.Text, true, false, null, "The file whose counter, raised by the test, allows the next attempt to acquire the lease."),
    ];

    public IReadOnlyList<PluginDiscoveryMatcher> DiscoveryMatchers => [];

    public IReadOnlyList<string> RequestedPermissions => [];
    public IReadOnlyList<string> RequestedDeviceTypes => [];
    public IReadOnlyList<string> RequestedHosts => [];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        new LeasePlugin(config, host);
}
