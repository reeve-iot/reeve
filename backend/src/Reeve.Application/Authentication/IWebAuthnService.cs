using Reeve.Application.Configuration;

namespace Reeve.Application.Authentication;

public interface IWebAuthnService
{
    Task<WebAuthnBeginEnrollmentResult> BeginEnrollmentAsync(
        Guid userId,
        string friendlyName,
        CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task<WebAuthnEnrollmentResult> FinishEnrollmentAsync(
        Guid userId,
        string enrollmentChallengeToken,
        string attestationResponseJson,
        Func<CancellationToken, Task<bool>>? commitGate = null,
        CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task<WebAuthnBeginAssertionResult> BeginAssertionAsync(
        string parentChallengeToken,
        string? bindingVerifier,
        bool requireUserVerification = false,
        CancellationToken cancellationToken = default);

    Task<WebAuthnVerifyAssertionResult> VerifyAssertionAsync(
        string parentChallengeToken,
        string? bindingVerifier,
        string assertionResponseJson,
        bool allowStepUpChallenge = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WebAuthnCredentialSummary>> GetUserCredentialsAsync(
        Guid userId,
        CancellationToken cancellationToken = default);

    Task<WebAuthnCredentialSummary> RenameCredentialAsync(
        Guid userId,
        Guid credentialId,
        string newFriendlyName,
        CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task RevokeCredentialAsync(
        Guid userId,
        Guid credentialId,
        string? currentPassword,
        Func<CancellationToken, Task<bool>>? commitGate = null,
        CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task<bool> HasActiveCredentialsAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<int> AdminClearAllAsync(
        Guid targetUserId,
        Guid adminUserId,
        CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);
}

public sealed record WebAuthnBeginEnrollmentResult(string EnrollmentChallengeToken, string OptionsJson);

public sealed record WebAuthnBeginAssertionResult(string AssertionChallengeToken, string OptionsJson);

public sealed record WebAuthnVerifyAssertionResult(Guid UserId, string PrimaryMethod)
{
    public FederatedSessionLink? Federation { get; init; }
}

public sealed record WebAuthnCredentialSummary(
    Guid Id,
    string FriendlyName,
    IReadOnlyList<string> Transports,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastUsedAt,
    Guid? AaGuid);

public sealed record WebAuthnEnrollmentResult(
    WebAuthnCredentialSummary Credential,
    IReadOnlyList<string> BackupCodes);
