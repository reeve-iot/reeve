using Reeve.Cluster.AspNetCore;
using Reeve.Infrastructure.Plugins.Routes;

namespace Reeve.Api.Routing;

public sealed class AcknowledgedPluginRouteConvention : IPluginRouteConvention
{
    public void Apply(IEndpointConventionBuilder pluginEndpoint) => pluginEndpoint.AcknowledgeWrites();
}

public static class PluginInstanceRouteMount
{
    public static IEndpointRouteBuilder MapPluginInstanceRoutes(this IEndpointRouteBuilder endpoints)
    {
        endpoints.DataSources.Add(endpoints.ServiceProvider.GetRequiredService<PluginInstanceRoutes>());
        return endpoints;
    }
}
