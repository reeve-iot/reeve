using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Tests.Shared;

internal static class TestPluginRegistry
{
    internal static PluginRegistry Of(params IPluginFactory[] factories) =>
        new(factories.ToDictionary(factory => factory.PluginTypeId, StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]));
}
