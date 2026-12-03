using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Flows;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

internal static class TestPluginFlows
{
    public static IPluginFlows InProcess(IPluginInstanceManager instanceManager) =>
        new InProcessPluginFlows(
            new PluginRegistry(
                new Dictionary<string, IPluginFactory>(),
                new DiscoveryMatcherIndex([]),
                timeProvider: TimeProvider.System,
                bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()),
            instanceManager);
}
