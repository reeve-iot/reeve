using System.Security.Claims;
using Microsoft.AspNetCore.SignalR;
using Reeve.Application.Authentication;
using Reeve.Infrastructure.Authorization;
using Reeve.Contracts;

namespace Reeve.Api.Hubs;

public sealed class CredentialTrackingHubFilter(CredentialConnectionRegistry registry, TimeProvider timeProvider, ILogger<CredentialTrackingHubFilter> logger) : IHubFilter
{
    public const string SessionIdClaim = AuthenticationConstants.SessionIdClaim;

    public async Task OnConnectedAsync(HubLifetimeContext context, Func<HubLifetimeContext, Task> next)
    {
        var principal = context.Context.User;
        var tracked = TryTrack(registry, context.Context.ConnectionId, principal, context.Context.Abort, timeProvider.GetUtcNow());
        if (principal?.Identity?.IsAuthenticated == true && !tracked)
            logger.LogWarning("Authenticated SignalR connection {ConnectionId} has no trackable credential claims.", context.Context.ConnectionId);

        try { await next(context); }
        catch
        {
            registry.Remove(context.Context.ConnectionId);
            throw;
        }
    }

    public static bool TryTrack(CredentialConnectionRegistry registry, string connectionId, ClaimsPrincipal? principal, Action abort, DateTimeOffset now)
    {
        if (principal is null || !Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            return false;
        }

        var pat = principal.FindFirstValue(PatScopeClaims.TokenIdClaim);
        var session = principal.FindFirstValue(SessionIdClaim);
        if (Guid.TryParse(pat, out _))
        {
            registry.Add(connectionId, new HubCredential(userId, HubCredentialKind.PersonalAccessToken, pat), abort, now);
            return true;
        }

        if (!string.IsNullOrWhiteSpace(session))
        {
            registry.Add(connectionId, new HubCredential(userId, HubCredentialKind.Session, SessionCredentialFingerprint.Create(session)), abort, now, session);
            return true;
        }

        return false;
    }

    public async Task OnDisconnectedAsync(HubLifetimeContext context, Exception? exception, Func<HubLifetimeContext, Exception?, Task> next)
    {
        registry.Remove(context.Context.ConnectionId);
        await next(context, exception);
    }
}
