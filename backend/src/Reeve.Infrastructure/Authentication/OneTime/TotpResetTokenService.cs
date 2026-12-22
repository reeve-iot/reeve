using Reeve.Application.Authentication;

namespace Reeve.Infrastructure.Authentication.OneTime;

public sealed class TotpResetTokenService(IOneTimeTokens tokens) : ITotpResetTokenService
{
    public static readonly TimeSpan TokenTtl = TimeSpan.FromMinutes(30);

    private const string Purpose = "totp-reset";

    public Task<string> IssueResetTokenAsync(
        Guid targetUserId, Guid issuedByAdminId, CancellationToken cancellationToken = default) =>
        tokens.IssueAsync(Purpose, new TotpResetTokenResolution(targetUserId, issuedByAdminId), TokenTtl, cancellationToken);

    public async Task<TotpResetTokenResolution> ResolveAndConsumeAsync(
        string token, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);

        return await tokens.TakeAsync<TotpResetTokenResolution>(Purpose, token, cancellationToken)
            ?? throw new TotpResetTokenInvalidException();
    }
}
