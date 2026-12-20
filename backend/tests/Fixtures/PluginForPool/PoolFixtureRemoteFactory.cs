using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;

namespace PluginForPool;

public sealed class PoolFixtureRemoteFactory : IPluginFactory
{
    public string PluginTypeId => "pool-fixture-remote";
    public string DisplayName => "Pool fixture with endpoints";
    public string Description => "The pool fixture plugin, requesting the HTTP endpoints permission and the Camera device type.";
    public PluginCategory Category => PluginCategory.InputOutput;

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => new PoolFixtureFactory().ConfigurationSchema;

    public IReadOnlyList<PluginDiscoveryMatcher> DiscoveryMatchers => [];

    public IReadOnlyList<string> RequestedPermissions => ["devices.read", PluginPermissions.HttpEndpoints, PluginPermissions.WorkloadsCommand, PluginPermissions.Storage];
    public IReadOnlyList<string> RequestedDeviceTypes => ["Camera"];
    public IReadOnlyList<string> RequestedHosts => [];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        new PoolFixturePlugin(config, host);
}
