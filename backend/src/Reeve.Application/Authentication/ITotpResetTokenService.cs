namespace Reeve.Application.Authentication;

public interface ITotpResetTokenService
{
    Task<string> IssueResetTokenAsync(Guid targetUserId, Guid issuedByAdminId, CancellationToken cancellationToken = default);

    Task<TotpResetTokenResolution> ResolveAndConsumeAsync(string token, CancellationToken cancellationToken = default);
}

public sealed record TotpResetTokenResolution(
    Guid TargetUserId,
    Guid IssuedByAdminId,
    DateTimeOffset ExpiresAt);
