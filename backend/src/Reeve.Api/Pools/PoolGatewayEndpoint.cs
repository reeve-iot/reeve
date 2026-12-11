using System.Net.WebSockets;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Reeve.Api.Http;
using Reeve.Api.Workloads;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginHost.Protocol;
using PluginPool = Reeve.Domain.Entities.PluginPool;

namespace Reeve.Api.Pools;

public static partial class PoolGatewayEndpoint
{
    public const string Route = PoolGatewayRoute.Prefix + "{poolId}";

    public static void MapPoolGateway(this WebApplication app)
    {
        app.Map(Route, HandleAsync)
            .AllowAnonymous()
            .DisableRateLimiting()
            .WithName("PoolGateway");
    }

    private static async Task HandleAsync(HttpContext context)
    {
        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Reeve.Pools.Gateway");

        if (!context.WebSockets.IsWebSocketRequest)
        {
            await RejectAsync(context, StatusCodes.Status400BadRequest, "This endpoint accepts WebSocket connections only.");
            return;
        }

        var poolId = context.Request.RouteValues["poolId"]?.ToString();
        if (!PluginPool.HasShape(poolId) || !context.RequestServices.GetRequiredService<PoolLaunches>().Connects(poolId))
        {
            await RejectAsync(context, StatusCodes.Status404NotFound, "Unknown pool.");
            return;
        }

        if (context.RequestServices.GetRequiredService<IOwnershipCoordinationMode>().IsClustered)
        {
            await RejectAsync(context, StatusCodes.Status409Conflict, PoolRequestRefusals.PoolsClusteredText);
            return;
        }

        if (context.StoppingToken().IsCancellationRequested)
        {
            await RejectAsync(context, StatusCodes.Status503ServiceUnavailable, "The backend is stopping.");
            return;
        }

        var limiter = context.RequestServices.GetRequiredService<PoolHandshakeRateLimiter>();
        var source = context.Connection.RemoteIpAddress?.ToString();
        var verdict = await limiter.AcquireAsync(source, context.RequestAborted);
        if (verdict != HandshakeVerdict.Admitted)
        {
            if (verdict == HandshakeVerdict.FirstRefusal)
            {
                LogRateLimited(logger, poolId, source ?? "unknown");
            }

            await RejectAsync(context, StatusCodes.Status429TooManyRequests, "Too many handshake attempts.");
            return;
        }

        var rawToken = WorkloadGatewayEndpoint.ExtractBearerFromHeaderOnly(context);
        if (rawToken is null)
        {
            LogCredentialMissing(logger, poolId);
            await RejectAsync(context, StatusCodes.Status401Unauthorized, "Missing pool gateway credential.");
            return;
        }

        var sessions = context.RequestServices.GetRequiredService<IExternalPoolSessions>();
        var closeStamp = sessions.CloseStamp(poolId);
        var match = await FindOwnerAsync(context, poolId, rawToken);
        if (match is not { } found)
        {
            LogCredentialInvalid(logger, poolId);
            await RejectAsync(context, StatusCodes.Status401Unauthorized, "Invalid pool gateway credential.");
            return;
        }

        if (!string.Equals(found.PoolId, poolId, StringComparison.Ordinal))
        {
            LogCredentialOfAnotherPool(logger, poolId, found.PoolId);
            await RejectAsync(context, StatusCodes.Status401Unauthorized, "Invalid pool gateway credential.");
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        await using var stream = WebSocketStream.Create(socket, WebSocketMessageType.Binary, PoolDeadlines.SocketClose);
        try
        {
            await sessions.AcceptAsync(
                poolId,
                found.TokenHash,
                closeStamp,
                stream,
                context.RequestAborted,
                found.TokenHash is null ? null : cancellationToken => CurrentTokenHashAsync(context, poolId, cancellationToken),
                () => limiter.ReleaseAsync(source, CancellationToken.None));
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
        }
    }

    private readonly struct PoolMatch(string poolId, string? tokenHash)
    {
        internal string PoolId { get; } = poolId;

        internal string? TokenHash { get; } = tokenHash;
    }

    private static async Task<PoolMatch?> FindOwnerAsync(HttpContext context, string poolId, string rawToken)
    {
        if (!PoolTokens.TryParse(rawToken))
        {
            return null;
        }

        if (string.Equals(poolId, PluginPool.ReservedId, StringComparison.Ordinal))
        {
            var configured = context.RequestServices.GetRequiredService<IOptions<PluginPoolsOptions>>().Value.Default.Token;
            return configured is not null && PoolTokens.Same(rawToken, configured) ? new PoolMatch(poolId, null) : null;
        }

        var hash = PoolTokens.Hash(rawToken);
        var database = context.RequestServices.GetRequiredService<ReeveDbContext>();
        var owner = await database.PluginPools
            .AsNoTracking()
            .Where(pool => pool.TokenHash == hash)
            .Select(pool => pool.Id)
            .SingleOrDefaultAsync(context.RequestAborted);
        return owner is null ? null : new PoolMatch(owner, hash);
    }

    private static Task<string?> CurrentTokenHashAsync(HttpContext context, string poolId, CancellationToken cancellationToken) =>
        context.RequestServices.GetRequiredService<ReeveDbContext>().PluginPools
            .AsNoTracking()
            .Where(pool => pool.Id == poolId)
            .Select(pool => pool.TokenHash)
            .SingleOrDefaultAsync(cancellationToken);

    private static async Task RejectAsync(HttpContext context, int statusCode, string message)
    {
        context.Response.StatusCode = statusCode;
        await context.Response.WriteAsync(message, context.RequestAborted);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pool gateway handshake rate limit exceeded for source {Source} (pool {PoolId}).")]
    private static partial void LogRateLimited(ILogger logger, string poolId, string source);

    [LoggerMessage(Level = LogLevel.Warning, Message = "No pool gateway credential was presented for '{PoolId}'.")]
    private static partial void LogCredentialMissing(ILogger logger, string poolId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A pool gateway credential for '{PoolId}' is not valid.")]
    private static partial void LogCredentialInvalid(ILogger logger, string poolId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The pool gateway credential presented for '{PoolId}' belongs to another pool, '{OwnerPoolId}'.")]
    private static partial void LogCredentialOfAnotherPool(ILogger logger, string poolId, string ownerPoolId);
}
