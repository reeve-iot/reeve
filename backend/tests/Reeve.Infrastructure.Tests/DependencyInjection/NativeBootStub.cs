using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Tests.DependencyInjection;

internal static class NativeBootStub
{
    internal static IServiceCollection WithoutNativeBootLoad(this IServiceCollection services)
    {
        services.RemoveAll<PluginLoadResult>();
        return services.AddSingleton(new PluginLoadResult(
            new PluginBootFactories(new Dictionary<string, Reeve.PluginAbstractions.IPluginFactory>()), new DiscoveryMatcherIndex([]), [], [], [], new HashSet<string>()));
    }
}
