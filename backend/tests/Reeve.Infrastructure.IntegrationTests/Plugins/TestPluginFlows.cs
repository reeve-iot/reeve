using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Flows;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

internal static class TestPluginFlows
{
    public static IPluginFlows InProcess(IPluginInstanceManager instanceManager) =>
        new DirectPluginFlows(
            new PluginRegistry(
                new Dictionary<string, IPluginFactory>(),
                new DiscoveryMatcherIndex([])),
            instanceManager);
}
