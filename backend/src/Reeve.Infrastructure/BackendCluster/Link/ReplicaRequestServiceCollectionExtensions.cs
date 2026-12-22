using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Reeve.Infrastructure.BackendCluster.Link;

public static class ReplicaRequestServiceCollectionExtensions
{
    public static IServiceCollection AddReplicaRequestHandler<THandler, TRequest, TAnswer>(this IServiceCollection services)
        where THandler : class, IReplicaRequestHandler<TRequest, TAnswer>
    {
        var route = ReplicaRequestRoute.To<THandler, TRequest, TAnswer>();
        if (services.Any(service => service.ServiceType == typeof(ReplicaRequestRoute)
            && service.ImplementationInstance is ReplicaRequestRoute registered && registered.Request == route.Request))
        {
            throw new InvalidOperationException(
                $"The replica request {route.Request} already has a handler: a request type is answered by exactly one.");
        }

        services.TryAddScoped<THandler>();
        services.AddSingleton(route);
        return services;
    }
}
