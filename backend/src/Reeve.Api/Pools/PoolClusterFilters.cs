using Reeve.Api.Workloads;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools.ClusterStore;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginHost.Grains.PoolCluster;

namespace Reeve.Api.Pools;

internal sealed partial class PoolClusterAuthentication : IEndpointFilter
{
    private const string OwnerItem = "Reeve.Pools.Cluster.Owner";

    internal static PoolScope ScopeOf(HttpContext context) => new(((PoolOwner)context.Items[OwnerItem]!).PoolId);

    internal static string FingerprintOf(HttpContext context) =>
        PoolTokenFingerprint.OfHash(((PoolOwner)context.Items[OwnerItem]!).TokenHash);

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var limiter = http.RequestServices.GetRequiredService<PoolTokenRateLimiter>();
        var logger = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Reeve.Pools.Cluster");
        var source = http.Connection.RemoteIpAddress?.ToString();
        var verdict = await limiter.AcquireAsync(source, http.RequestAborted).ConfigureAwait(false);
        if (verdict != HandshakeVerdict.Admitted)
        {
            if (verdict == HandshakeVerdict.FirstRefusal)
            {
                LogRateLimited(logger, source ?? "unknown");
            }

            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }

        var refused = false;
        PoolOwner? owner;
        var bearer = WorkloadGatewayEndpoint.ExtractBearerFromHeaderOnly(http);
        try
        {
            owner = await PoolTokenOwners.FindAsync(
                http.RequestServices.GetRequiredService<ReeveDbContext>(),
                bearer,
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
            if (string.IsNullOrEmpty(bearer))
            {
                LogCredentialMissing(logger, source ?? "unknown");
            }
            else
            {
                LogCredentialInvalid(logger, source ?? "unknown");
            }

            return Results.Unauthorized();
        }

        http.Items[OwnerItem] = owner;
        return await next(context).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pool cluster rate limit exceeded for source {Source}.")]
    private static partial void LogRateLimited(ILogger logger, string source);

    [LoggerMessage(Level = LogLevel.Warning, Message = "No pool cluster credential was presented by source {Source}.")]
    private static partial void LogCredentialMissing(ILogger logger, string source);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A pool cluster credential presented by source {Source} is not valid.")]
    private static partial void LogCredentialInvalid(ILogger logger, string source);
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
