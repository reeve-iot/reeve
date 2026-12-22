using Reeve.Application.Authentication;
using AppAuditEntry = Reeve.Application.Auditing.AuditEntry;
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;

namespace Reeve.Infrastructure.Authentication;

public sealed class StepUpService(
    ITotpChallengeStore challengeStore,
    IStepUpTokenStore tokenStore,
    ITotpService totpService,
    IBackupCodeService backupCodeService,
    IWebAuthnService webAuthnService,
    IAuditWriter auditWriter,
    ISignInMethodReader signInMethodReader,
    IPasswordVerifier passwordVerifier,
    IAuthService authService) : IStepUpService
{
    private const string SuccessAuditAction = "auth.step_up.success";
    private const string FailureAuditAction = "auth.step_up.failure";
    private const string ProviderMethod = "provider";
    private const string WebAuthnMethod = "webauthn";
    private const string PurposePrefix = StepUpChallengeMarker.PrimaryMethodPrefix;

    private readonly ITotpChallengeStore challengeStore = challengeStore;
    private readonly IStepUpTokenStore tokenStore = tokenStore;
    private readonly ITotpService totpService = totpService;
    private readonly IBackupCodeService backupCodeService = backupCodeService;
    private readonly IWebAuthnService webAuthnService = webAuthnService;
    private readonly IAuditWriter auditWriter = auditWriter;
    private readonly ISignInMethodReader signInMethodReader = signInMethodReader;
    private readonly IPasswordVerifier passwordVerifier = passwordVerifier;
    private readonly IAuthService authService = authService;

    public async Task<StepUpChallenge> BeginAsync(Guid userId, StepUpPurpose purpose, string? bindingVerifier, CancellationToken cancellationToken = default)
    {
        var available = await ReadSecondFactorAvailabilityAsync(userId, cancellationToken);

        var token = await challengeStore.CreateChallengeAsync(
            userId,
            FormatPurpose(purpose),
            string.IsNullOrWhiteSpace(bindingVerifier) ? null : ChallengeBinding.Compute(bindingVerifier),
            cancellationToken: cancellationToken);

        var methods = new List<string>(3);
        if (available.TotpConfirmed) { methods.Add("totp"); }
        if (available.WebAuthnActive) { methods.Add(WebAuthnMethod); }
        if (available.BackupAvailable) { methods.Add("backup_code"); }

        var ownsAFactor = await HasAnySecondFactorAsync(userId, cancellationToken);

        var signInMethods = await signInMethodReader.ReadAsync(userId, cancellationToken);
        if (!ownsAFactor && signInMethods.HasPassword) { methods.Add("password"); }

        foreach (var link in signInMethods.Providers)
        {
            if (await ProviderMayProveAsync(link.ProviderId, ownsAFactor, cancellationToken))
            {
                methods.Add(ProviderMethod);
                break;
            }
        }

        return new StepUpChallenge(
            token,
            methods,
            methods.Count > 0
                ? null
                : ownsAFactor
                    ? StepUpNoMethodsReason.FactorNotVerifiableHere
                    : StepUpNoMethodsReason.NoSignInMethod);
    }

    public async Task<string?> VerifyTotpAsync(Guid userId, string challengeToken, string? bindingVerifier, string totp, CancellationToken cancellationToken = default)
    {
        var purpose = await ResolvePurposeAsync(challengeToken, userId, bindingVerifier, cancellationToken);
        if (purpose is null)
        {
            return null;
        }

        if (!await totpService.VerifyCodeAsync(userId, totp, cancellationToken))
        {
            await auditWriter.WriteAsync(
                new AppAuditEntry(userId, FailureAuditAction, "User", userId,
                    new { method = "totp" }), cancellationToken);
            return null;
        }

        if (!await challengeStore.InvalidateAsync(challengeToken, cancellationToken))
        {
            return null;
        }

        await auditWriter.WriteAsync(
            new AppAuditEntry(userId, SuccessAuditAction, "User", userId,
                new { method = "totp", purpose = purpose.ToString() }), cancellationToken);

        return await tokenStore.MintAsync(userId, purpose.Value, cancellationToken);
    }

    public async Task<string?> VerifyBackupCodeAsync(Guid userId, string challengeToken, string? bindingVerifier, string backupCode, CancellationToken cancellationToken = default)
    {
        var purpose = await ResolvePurposeAsync(challengeToken, userId, bindingVerifier, cancellationToken);
        if (purpose is null)
        {
            return null;
        }

        if (!await backupCodeService.TryConsumeAsync(userId, backupCode, cancellationToken))
        {
            await auditWriter.WriteAsync(
                new AppAuditEntry(userId, FailureAuditAction, "User", userId,
                    new { method = "backup_code" }), cancellationToken);
            return null;
        }

        if (!await challengeStore.InvalidateAsync(challengeToken, cancellationToken))
        {
            return null;
        }

        await auditWriter.WriteAsync(
            new AppAuditEntry(userId, SuccessAuditAction, "User", userId,
                new { method = "backup_code", purpose = purpose.ToString() }), cancellationToken);

        return await tokenStore.MintAsync(userId, purpose.Value, cancellationToken);
    }

    /// <summary>
    /// A provider round trip proves what a sign-in through that provider proves. For an account without a second
    /// factor that is the primary credential, the same floor as a password. For an account with one it is enough only
    /// when the provider stands in for the second factor (<c>SkipTwoFactor</c>), because its sign-in then skips the
    /// account's own factor too; otherwise the factor is asked, exactly as at sign-in, and a provider login never
    /// stands in for it.
    /// </summary>
    private async Task<bool> ProviderMayProveAsync(Guid providerId, bool ownsAFactor, CancellationToken cancellationToken) =>
        await authService.CanForceReauthenticationAsync(providerId, cancellationToken)
        && (!ownsAFactor || await authService.ProviderStandsInForSecondFactorAsync(providerId, cancellationToken));

    public async Task<string?> VerifyPasswordAsync(Guid userId, string challengeToken, string? bindingVerifier, string password, CancellationToken cancellationToken = default)
    {
        var purpose = await ResolvePurposeAsync(challengeToken, userId, bindingVerifier, cancellationToken);
        if (purpose is null)
        {
            return null;
        }

        if (await HasAnySecondFactorAsync(userId, cancellationToken))
        {
            await auditWriter.WriteAsync(
                new AppAuditEntry(userId, FailureAuditAction, "User", userId,
                    new { method = "password", reason = "second_factor_available" }), cancellationToken);
            return null;
        }

        if (!await passwordVerifier.VerifyAsync(userId, password, cancellationToken))
        {
            await auditWriter.WriteAsync(
                new AppAuditEntry(userId, FailureAuditAction, "User", userId,
                    new { method = "password" }), cancellationToken);
            return null;
        }

        if (!await challengeStore.InvalidateAsync(challengeToken, cancellationToken))
        {
            return null;
        }

        await auditWriter.WriteAsync(
            new AppAuditEntry(userId, SuccessAuditAction, "User", userId,
                new { method = "password", purpose = purpose.ToString() }), cancellationToken);

        return await tokenStore.MintAsync(userId, purpose.Value, cancellationToken);
    }

    public async Task<StepUpProviderChallenge?> BeginProviderAsync(
        Guid userId, string challengeToken, string? bindingVerifier, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(challengeToken))
        {
            return null;
        }

        var bound = await challengeStore.PeekAsync(challengeToken, cancellationToken);
        if (bound is null || bound.UserId != userId)
        {
            return null;
        }

        if (!ChallengeBinding.Matches(bindingVerifier, bound.BindingChallenge))
        {
            await auditWriter.WriteAsync(
                new AppAuditEntry(bound.UserId, FailureAuditAction, "User", bound.UserId,
                    new
                    {
                        method = ProviderMethod,
                        reason = string.IsNullOrEmpty(bindingVerifier) ? "binding_missing" : "binding_mismatch",
                    }),
                cancellationToken);
            return null;
        }

        var purpose = ParsePurpose(bound.PrimaryMethod);
        if (purpose is null)
        {
            return null;
        }

        var signInMethods = await signInMethodReader.ReadAsync(userId, cancellationToken);
        var ownsAFactor = await HasAnySecondFactorAsync(userId, cancellationToken);

        foreach (var link in signInMethods.Providers)
        {
            if (!await ProviderMayProveAsync(link.ProviderId, ownsAFactor, cancellationToken))
            {
                continue;
            }

            var challenge = await authService.CreateStepUpOidcChallengeAsync(
                link.ProviderId, userId, purpose.Value, challengeToken, cancellationToken);

            return new StepUpProviderChallenge(challenge.AuthorizationUrl, challenge.SignedPkcePayload);
        }

        await auditWriter.WriteAsync(
            new AppAuditEntry(userId, FailureAuditAction, "User", userId,
                new { method = ProviderMethod, reason = "no_forceable_provider" }), cancellationToken);
        return null;
    }

    public async Task<string?> MintAfterProviderProofAsync(
        Guid userId,
        Guid providerId,
        string sealedPurposeName,
        string challengeToken,
        string? bindingVerifier,
        CancellationToken cancellationToken = default)
    {
        var purpose = await ResolvePurposeAsync(challengeToken, userId, bindingVerifier, cancellationToken);
        if (purpose is null)
        {
            return null;
        }

        if (!await authService.ProviderStandsInForSecondFactorAsync(providerId, cancellationToken)
            && await HasAnySecondFactorAsync(userId, cancellationToken))
        {
            await auditWriter.WriteAsync(
                new AppAuditEntry(userId, FailureAuditAction, "User", userId,
                    new { method = ProviderMethod, reason = "second_factor_available" }), cancellationToken);
            return null;
        }

        if (!string.Equals(purpose.Value.ToString(), sealedPurposeName, StringComparison.Ordinal))
        {
            await auditWriter.WriteAsync(
                new AppAuditEntry(userId, FailureAuditAction, "User", userId,
                    new { method = ProviderMethod, reason = "purpose_mismatch" }), cancellationToken);
            return null;
        }

        if (!await challengeStore.InvalidateAsync(challengeToken, cancellationToken))
        {
            return null;
        }

        await auditWriter.WriteAsync(
            new AppAuditEntry(userId, SuccessAuditAction, "User", userId,
                new { method = ProviderMethod, purpose = purpose.ToString() }), cancellationToken);

        return await tokenStore.MintAsync(userId, purpose.Value, cancellationToken);
    }

    public async Task<string?> BeginWebAuthnAsync(Guid userId, string challengeToken, string? bindingVerifier, CancellationToken cancellationToken = default)
    {
        if (await PeekPurposeAsync(challengeToken, userId, cancellationToken) is null)
        {
            return null;
        }

        var result = await webAuthnService.BeginAssertionAsync(
            challengeToken,
            bindingVerifier,
            requireUserVerification: true,
            cancellationToken);
        return result.OptionsJson;
    }

    public async Task<string?> VerifyWebAuthnAsync(Guid userId, string challengeToken, string? bindingVerifier, string assertionResponseJson, CancellationToken cancellationToken = default)
    {
        var purpose = await PeekPurposeAsync(challengeToken, userId, cancellationToken);
        if (purpose is null)
        {
            return null;
        }

        WebAuthnVerifyAssertionResult verified;
        try
        {
            verified = await webAuthnService.VerifyAssertionAsync(
                challengeToken,
                bindingVerifier,
                assertionResponseJson,
                allowStepUpChallenge: true,
                cancellationToken: cancellationToken);
        }
        catch (WebAuthnVerificationException ex)
            when (ex.Reason == WebAuthnVerificationException.UserVerificationRequiredReason)
        {
            await auditWriter.WriteAsync(
                new AppAuditEntry(userId, FailureAuditAction, "User", userId,
                    new { method = WebAuthnMethod, reason = ex.Reason }), cancellationToken);
            throw;
        }
        catch (WebAuthnVerificationException)
        {
            await auditWriter.WriteAsync(
                new AppAuditEntry(userId, FailureAuditAction, "User", userId,
                    new { method = WebAuthnMethod }), cancellationToken);
            return null;
        }

        if (verified.UserId != userId)
        {
            await auditWriter.WriteAsync(
                new AppAuditEntry(userId, FailureAuditAction, "User", userId,
                    new { method = WebAuthnMethod, reason = "identity_mismatch" }), cancellationToken);
            return null;
        }

        await auditWriter.WriteAsync(
            new AppAuditEntry(userId, SuccessAuditAction, "User", userId,
                new { method = WebAuthnMethod, purpose = purpose.ToString() }), cancellationToken);

        return await tokenStore.MintAsync(userId, purpose.Value, cancellationToken);
    }

    public Task<bool> TryPeekAsync(string stepUpToken, Guid userId, StepUpPurpose purpose, CancellationToken cancellationToken = default)
        => tokenStore.TryPeekAsync(stepUpToken, userId, purpose, cancellationToken);

    public Task<bool> TryRedeemAsync(string stepUpToken, Guid userId, StepUpPurpose purpose, CancellationToken cancellationToken = default)
        => tokenStore.TryRedeemAsync(stepUpToken, userId, purpose, cancellationToken);

    private readonly record struct SecondFactorAvailability(bool TotpConfirmed, bool WebAuthnActive, bool BackupAvailable);

    private async Task<SecondFactorAvailability> ReadSecondFactorAvailabilityAsync(Guid userId, CancellationToken cancellationToken)
    {
        var totpConfirmed = await totpService.HasConfirmedEnrollmentAsync(userId, cancellationToken);

        var webAuthnActive = await webAuthnService.HasActiveCredentialsAsync(userId, cancellationToken);
        var backupAvailable = await backupCodeService.HasUnusedCodesAsync(userId, cancellationToken);

        return new SecondFactorAvailability(totpConfirmed, webAuthnActive, backupAvailable);
    }

    private Task<bool> HasAnySecondFactorAsync(Guid userId, CancellationToken cancellationToken) =>
        backupCodeService.HasConfirmedFactorAsync(userId, cancellationToken);

    private static string FormatPurpose(StepUpPurpose purpose) => PurposePrefix + purpose.ToString();

    private async Task<StepUpPurpose?> ResolvePurposeAsync(
        string challengeToken,
        Guid userId,
        string? bindingVerifier,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(challengeToken))
        {
            return null;
        }

        var bound = await challengeStore.PeekAsync(challengeToken, cancellationToken);
        if (bound is null || bound.UserId != userId) { return null; }

        if (!ChallengeBinding.Matches(bindingVerifier, bound.BindingChallenge))
        {
            await auditWriter.WriteAsync(
                new AppAuditEntry(bound.UserId, FailureAuditAction, "User", bound.UserId,
                    new { reason = string.IsNullOrEmpty(bindingVerifier) ? "binding_missing" : "binding_mismatch" }),
                cancellationToken);
            return null;
        }

        var resolution = await challengeStore.ResolveAsync(challengeToken, cancellationToken);
        if (resolution is null || resolution.UserId != userId || resolution.RateLimitExceeded) { return null; }

        return ParsePurpose(resolution.PrimaryMethod);
    }

    private async Task<StepUpPurpose?> PeekPurposeAsync(string challengeToken, Guid userId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(challengeToken))
        {
            return null;
        }

        var resolution = await challengeStore.PeekAsync(challengeToken, cancellationToken);
        if (resolution is null || resolution.UserId != userId) { return null; }

        return ParsePurpose(resolution.PrimaryMethod);
    }

    private static StepUpPurpose? ParsePurpose(string primaryMethod)
    {
        if (!primaryMethod.StartsWith(PurposePrefix, StringComparison.Ordinal)) { return null; }

        if (!Enum.TryParse<StepUpPurpose>(primaryMethod[PurposePrefix.Length..], ignoreCase: false, out var parsed))
        {
            return null;
        }

        return Enum.IsDefined(parsed) ? parsed : null;
    }
}
