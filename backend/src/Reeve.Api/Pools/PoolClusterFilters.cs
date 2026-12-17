using Reeve.Api.Workloads;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools.ClusterStore;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginHost.Grains.PoolCluster;

namespace Reeve.Api.Pools;

internal sealed class PoolClusterAuthentication : IEndpointFilter
{
    private const string OwnerItem = "Reeve.Pools.Cluster.Owner";

    internal static PoolScope ScopeOf(HttpContext context) => new(((PoolOwner)context.Items[OwnerItem]!).PoolId);

    internal static string FingerprintOf(HttpContext context) =>
        PoolTokenFingerprint.OfHash(((PoolOwner)context.Items[OwnerItem]!).TokenHash);

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var limiter = http.RequestServices.GetRequiredService<PoolHandshakeRateLimiter>();
        var source = http.Connection.RemoteIpAddress?.ToString();
        if (await limiter.AcquireAsync(source, http.RequestAborted).ConfigureAwait(false) != HandshakeVerdict.Admitted)
        {
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }

        var refused = false;
        PoolOwner? owner;
        try
        {
            owner = await PoolTokenOwners.FindAsync(
                http.RequestServices.GetRequiredService<ReeveDbContext>(),
                WorkloadGatewayEndpoint.ExtractBearerFromHeaderOnly(http),
                http.RequestAborted).ConfigureAwait(false);
            refused = owner is null;
        }
        finally
        {
            if (!refused)
            {
                await limiter.ReleaseAsync(source, CancellationToken.None).ConfigureAwait(false);
            }
        }

        if (owner is null)
        {
            return Results.Unauthorized();
        }

        http.Items[OwnerItem] = owner;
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
        catch (PoolClusterWireException exception)
        {
            return Results.Problem(exception.Message, statusCode: StatusCodes.Status400BadRequest);
        }
    }
}
