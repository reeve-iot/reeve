using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;

namespace PluginWithDiscoveryMatcher;

/// <summary>A factory that declares one discovery matcher and no other part only boot loads.</summary>
public sealed class DiscoveryMatcherRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new DiscoveryMatcherFactory()];
}

public sealed class DiscoveryMatcherFactory : IPluginFactory
{
    public string PluginTypeId => "discovery-matcher-fixture";
    public string DisplayName => "Discovery Matcher Fixture";
    public string Description => "Fixture";
    public PluginCategory Category => PluginCategory.Input;
    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public IReadOnlyList<PluginDiscoveryMatcher> DiscoveryMatchers =>
        [new PluginDiscoveryMatcher("mdns", new Dictionary<string, string> { ["service"] = "_fixture._tcp" })];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices)
        => throw new NotSupportedException("Fixture only.");
}
