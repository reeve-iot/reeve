using Reeve.Application.Configuration;

namespace Reeve.Application.Authentication;

public sealed record TotpEnrollmentResponse(string Secret, string QrCodeUrl, IReadOnlyList<string> BackupCodes);

public sealed record FederatedSessionLink(Guid ProviderId, string? RefreshToken, DateTimeOffset? AccessTokenExpiresAt);

public sealed record TotpVerifyResponse(string UserId, string PrimaryMethod)
{
    public FederatedSessionLink? Federation { get; init; }
}

public sealed record TotpStatusResponse(
    bool Enrolled,
    bool Confirmed,
    DateTimeOffset? ConfirmedAt,
    DateTimeOffset? LastUsedAt,
    int RemainingBackupCodes)
{
    public bool TwoFactorEnabled { get; init; }

    public int ActivePasskeys { get; init; }
}

public sealed record TotpClearResult(bool HadEnrollment, bool WasConfirmed);

public interface ITotpService
{
    Task<TotpEnrollmentResponse> BeginEnrollmentAsync(Guid userId, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task ConfirmEnrollmentAsync(Guid userId, string totp, Func<CancellationToken, Task<bool>>? commitGate = null, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task<TotpVerifyResponse> VerifyForLoginAsync(string challengeToken, string? bindingVerifier, string? totp, string? backupCode, CancellationToken cancellationToken = default);

    Task DisableAsync(Guid userId, string? currentPassword, Func<CancellationToken, Task<bool>>? commitGate = null, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task<TotpClearResult> ClearEnrollmentAsync(
        Guid targetUserId,
        Func<TotpClearResult, IReadOnlyList<Reeve.Application.Auditing.AuditEntry>> audit,
        CancellationToken cancellationToken = default);

    Task<bool> HasConfirmedEnrollmentAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<bool> VerifyCodeAsync(Guid userId, string totp, CancellationToken cancellationToken = default);

    Task<TotpStatusResponse> GetStatusAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<string> CreateChallengeAsync(Guid userId, string primaryMethod, string? bindingChallenge, FederatedSessionLink? federation = null, CancellationToken cancellationToken = default);
}
