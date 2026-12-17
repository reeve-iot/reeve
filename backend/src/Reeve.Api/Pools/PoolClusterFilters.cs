using Reeve.Api.Workloads;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools.ClusterStore;
using Reeve.Infrastructure.Plugins.Pools.External;

namespace Reeve.Api.Pools;

internal sealed class PoolClusterAuthentication : IEndpointFilter
{
    private const string ScopeItem = "Reeve.Pools.Cluster.Scope";

    internal static PoolScope ScopeOf(HttpContext context) => (PoolScope)context.Items[ScopeItem]!;

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var owner = await PoolTokenOwners.FindAsync(
            http.RequestServices.GetRequiredService<ReeveDbContext>(),
            WorkloadGatewayEndpoint.ExtractBearerFromHeaderOnly(http),
            http.RequestAborted).ConfigureAwait(false);
        if (owner is null)
        {
            return Results.Unauthorized();
        }

        http.Items[ScopeItem] = new PoolScope(owner.PoolId);
        return await next(context).ConfigureAwait(false);
    }
}

internal sealed class PoolClusterBadRequests : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try
        {
            return await next(context).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidGrainIdException or PoolClusterBadRequestException)
        {
            return Results.Problem(exception.Message, statusCode: StatusCodes.Status400BadRequest);
        }
    }
}

internal sealed class PoolClusterBadRequestException(string message, Exception? inner = null) : Exception(message, inner);
