using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;

namespace PluginForPool;

public sealed partial class PoolFixtureFactory : IPluginFactory
{
    public string PluginTypeId => "pool-fixture";
    public string DisplayName => "Pool fixture";
    public string Description => "A plugin whose behaviour the pool tests select through its configuration.";
    public PluginCategory Category => PluginCategory.InputOutput;

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new PluginConfigField("mode", "Mode", PluginConfigFieldType.Select, false, false, "ok", "How the fixture behaves.")
        {
            Options = [new("ok", "Ok"), new("throw", "Throw"), new("hang", "Hang")],
        },
        new PluginConfigField("token", "Token", PluginConfigFieldType.Password, false, true, null, "A secret value."),
    ];

    public IReadOnlyList<PluginDiscoveryMatcher> DiscoveryMatchers =>
        [new PluginDiscoveryMatcher("mdns", new Dictionary<string, string> { ["service"] = "_pool-fixture._tcp" })];

    public IReadOnlyList<string> RequestedPermissions => ["devices.read", "http.outbound"];
    public IReadOnlyList<string> RequestedDeviceTypes => ["Switch"];
    public IReadOnlyList<string> RequestedHosts => ["example.org"];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        new PoolFixturePlugin(config, host);
}
