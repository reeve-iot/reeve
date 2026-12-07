using System.Security.Claims;
using Reeve.Application.Configuration;
using Reeve.Contracts;

namespace Reeve.Application.Authentication;

public enum PatRejectionReason
{
    InvalidFormat = 1,
    NotFound = 2,
    Expired = 3,
    Revoked = 4,
    IpNotAllowed = 5,
}

public sealed record PatIssueRequest(
    Guid UserId,
    string Name,
    DateTimeOffset? ExpiresAtUtc,
    string? ScopesJson = null,
    string? IpAllowlistJson = null,
    string? Notes = null);

public sealed record PatAudit(Guid ActorUserId, string Action);

public sealed record PatIssueResult(string RawToken, PersonalAccessTokenResponse Token);

public sealed record PatResolveResult(
    bool Succeeded,
    Guid TokenId,
    ClaimsPrincipal? Principal,
    PatRejectionReason? Reason)
{
    public static PatResolveResult Success(Guid tokenId, ClaimsPrincipal principal) =>
        new(true, tokenId, principal, null);

    public static PatResolveResult Failure(PatRejectionReason reason) =>
        new(false, Guid.Empty, null, reason);

    public static PatResolveResult Failure(PatRejectionReason reason, Guid knownTokenId) =>
        new(false, knownTokenId, null, reason);
}

public interface IPersonalAccessTokenService
{
    Task<PatIssueResult> IssueAsync(Guid userId, string name, DateTimeOffset? expiresAtUtc, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task<PatIssueResult> IssueAsync(PatIssueRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task<PatResolveResult> ResolveAsync(string rawToken, string schemeName, CancellationToken cancellationToken = default);

    Task<PatResolveResult> ResolveByIdAsync(Guid tokenId, string schemeName, CancellationToken cancellationToken = default);

    Task<bool> RevokeAsync(Guid userId, Guid tokenId, PatAudit audit, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Guid>> RevokeAllForUserAsync(Guid userId, PatAudit audit, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PersonalAccessTokenResponse>> ListForUserAsync(Guid userId, CancellationToken cancellationToken = default);

    Task RecordUsageAsync(Guid tokenId, CancellationToken cancellationToken = default);
}
