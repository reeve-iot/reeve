using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Reeve.Infrastructure.Plugins.Routes;

internal sealed class PluginRequestServices : IServiceProvider
{
    public static PluginRequestServices Instance { get; } = new();

    private PluginRequestServices()
    {
    }

    public object? GetService(Type serviceType) =>
        serviceType == typeof(ILoggerFactory) ? NullLoggerFactory.Instance : null;

    public static HttpContext ContextFor(HttpContext host)
    {
        var features = new FeatureCollection(host.Features);
        features.Set<IServiceProvidersFeature>(ClosedServicesFeature.Instance);
        features.Set<IItemsFeature>(new ItemsFeature());
        return new DefaultHttpContext(features);
    }

    private sealed class ClosedServicesFeature : IServiceProvidersFeature
    {
        public static ClosedServicesFeature Instance { get; } = new();

        public IServiceProvider RequestServices
        {
            get => PluginRequestServices.Instance;
            set => throw new InvalidOperationException("A plugin route handler cannot replace its request services.");
        }
    }
}
