namespace Reeve.Application.Authentication;

public enum StepUpPurpose
{
    DisableTwoFactor,
    RevokeCredential,
    RegenerateBackupCodes,

    AddFactor,

    CreatePassword,

    RevealSecret,
}

public static class StepUpNoMethodsReason
{
    public const string FactorNotVerifiableHere = "factor_not_verifiable_here";

    public const string NoSignInMethod = "no_sign_in_method";
}

public sealed record StepUpChallenge(
    string ChallengeToken,
    IReadOnlyList<string> AvailableMethods,
    string? NoMethodsReason = null);

public sealed record StepUpProviderChallenge(string AuthorizationUrl, string SignedPkcePayload);

public static class StepUpChallengeMarker
{
    public const string PrimaryMethodPrefix = "step_up:";

    public static bool IsStepUp(string? primaryMethod) =>
        primaryMethod is not null && primaryMethod.StartsWith(PrimaryMethodPrefix, StringComparison.Ordinal);
}

public static class StepUpTokenLifetime
{
    public static readonly TimeSpan Value = TimeSpan.FromMinutes(5);
}

public interface IStepUpService
{
    Task<StepUpChallenge> BeginAsync(Guid userId, StepUpPurpose purpose, string? bindingVerifier, CancellationToken cancellationToken = default);

    Task<string?> VerifyTotpAsync(Guid userId, string challengeToken, string? bindingVerifier, string totp, CancellationToken cancellationToken = default);

    Task<string?> VerifyBackupCodeAsync(Guid userId, string challengeToken, string? bindingVerifier, string backupCode, CancellationToken cancellationToken = default);

    Task<string?> VerifyPasswordAsync(Guid userId, string challengeToken, string? bindingVerifier, string password, CancellationToken cancellationToken = default);

    Task<StepUpProviderChallenge?> BeginProviderAsync(Guid userId, string challengeToken, string? bindingVerifier, CancellationToken cancellationToken = default);

    Task<string?> MintAfterProviderProofAsync(
        Guid userId,
        Guid providerId,
        string sealedPurposeName,
        string challengeToken,
        string? bindingVerifier,
        CancellationToken cancellationToken = default);

    Task<string?> BeginWebAuthnAsync(Guid userId, string challengeToken, string? bindingVerifier, CancellationToken cancellationToken = default);

    Task<string?> VerifyWebAuthnAsync(Guid userId, string challengeToken, string? bindingVerifier, string assertionResponseJson, CancellationToken cancellationToken = default);

    Task<bool> TryPeekAsync(string stepUpToken, Guid userId, StepUpPurpose purpose, CancellationToken cancellationToken = default);

    Task<bool> TryRedeemAsync(string stepUpToken, Guid userId, StepUpPurpose purpose, CancellationToken cancellationToken = default);
}
