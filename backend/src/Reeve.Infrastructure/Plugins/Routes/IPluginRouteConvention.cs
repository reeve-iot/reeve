using Microsoft.AspNetCore.Builder;

namespace Reeve.Infrastructure.Plugins.Routes;

public interface IPluginRouteConvention
{
    void Apply(IEndpointConventionBuilder pluginEndpoint);
}
