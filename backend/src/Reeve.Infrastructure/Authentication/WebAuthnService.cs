using System.Security.Cryptography;
using System.Text.Json;
using Fido2NetLib;
using Fido2NetLib.Objects;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Application.Configuration;
using AppAuditEntry = Reeve.Application.Auditing.AuditEntry;
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Auditing;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Authentication;

public sealed class WebAuthnService : IWebAuthnService
{
    private const string SignatureInvalidReason = "signature_invalid";
    private const string AssertionFailedAuditAction = "auth.webauthn.assertion.failed";
    private const string AttestationInvalidReason = "attestation_invalid";
    private const string ExpiredChallengeReason = "expired_challenge";

    private readonly ReeveDbContext dbContext;
    private readonly IWebAuthnChallengeStore challengeStore;
    private readonly ITotpChallengeStore totpChallengeStore;
    private readonly IPasswordHasher passwordHasher;
    private readonly ISystemClock systemClock;
    private readonly IAuditWriter auditWriter;
    private readonly IBackupCodeService backupCodeService;
    private readonly IDeploymentCapabilities capabilities;
    private readonly WebAuthnOptions options;
    private readonly Fido2? fido2;
    private readonly string[] androidAllowedOrigins;

    public WebAuthnService(
        ReeveDbContext dbContext,
        IWebAuthnChallengeStore challengeStore,
        ITotpChallengeStore totpChallengeStore,
        IPasswordHasher passwordHasher,
        ISystemClock systemClock,
        IAuditWriter auditWriter,
        IBackupCodeService backupCodeService,
        IDeploymentCapabilities capabilities,
        IOptions<WebAuthnOptions> optionsAccessor)
    {
        this.dbContext = dbContext;
        this.challengeStore = challengeStore;
        this.totpChallengeStore = totpChallengeStore;
        this.passwordHasher = passwordHasher;
        this.systemClock = systemClock;
        this.auditWriter = auditWriter;
        this.backupCodeService = backupCodeService;
        this.capabilities = capabilities;
        this.options = optionsAccessor.Value;

        var effectiveOrigins = WebAuthnOriginPolicy.BuildEffectiveOrigins(
            this.options.AllowedOrigins,
            this.options.RpId,
            this.options.TrustOfficialAndroidApp);

        this.androidAllowedOrigins = effectiveOrigins.Where(WebAuthnOriginPolicy.IsAndroidOrigin).ToArray();

        if (!string.IsNullOrWhiteSpace(this.options.RpId))
        {
            var cfg = new Fido2Configuration
            {
                RPID = this.options.RpId,
                RPName = this.options.RpName,
                Origins = new HashSet<string>(effectiveOrigins, StringComparer.Ordinal),
            };
            this.fido2 = new Fido2(cfg);
        }
    }

    public async Task<WebAuthnBeginEnrollmentResult> BeginEnrollmentAsync(
        Guid userId,
        string friendlyName,
        CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.AccountSelfService, caller, "Enrolling a passkey is refused.");
        EnsureConfigured();
        ValidateFriendlyName(friendlyName);

        var user = await dbContext.Users.SingleOrDefaultAsync(u => u.Id == userId, cancellationToken)
            ?? throw new InvalidCredentialsException();

        var existing = await dbContext.UserWebAuthnCredentials
            .Where(c => c.UserId == userId && c.RevokedAtUtc == null)
            .Select(c => c.CredentialId)
            .ToListAsync(cancellationToken);

        var excludeList = existing
            .Select(id => new PublicKeyCredentialDescriptor(id))
            .ToList();

        var fidoUser = new Fido2User
        {
            Id = user.Id.ToByteArray(),
            Name = user.UserName,
            DisplayName = user.DisplayName ?? user.UserName,
        };

        var authSel = AuthenticatorSelection.Default;
        authSel.UserVerification = MapUv(options.UserVerificationRequirement);
        authSel.AuthenticatorAttachment = MapAttachment(options.AuthenticatorAttachment);
        authSel.ResidentKey = MapResidentKey(options.ResidentKeyRequirement);

        var requestParams = new RequestNewCredentialParams
        {
            User = fidoUser,
            ExcludeCredentials = excludeList,
            AuthenticatorSelection = authSel,
            AttestationPreference = MapAttestation(options.AttestationPolicy),
        };

        var credOptions = fido2!.RequestNewCredential(requestParams);
        var optionsJson = credOptions.ToJson();
        var token = await challengeStore.CreateEnrollmentChallengeAsync(userId, friendlyName, optionsJson, cancellationToken);

        return new WebAuthnBeginEnrollmentResult(token, optionsJson);
    }

    public async Task<WebAuthnEnrollmentResult> FinishEnrollmentAsync(
        Guid userId,
        string enrollmentChallengeToken,
        string attestationResponseJson,
        Func<CancellationToken, Task<bool>>? commitGate = null,
        CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.AccountSelfService, caller, "Enrolling a passkey is refused.");
        EnsureConfigured();

        if (string.IsNullOrWhiteSpace(enrollmentChallengeToken))
        {
            throw new WebAuthnVerificationException(ExpiredChallengeReason, "Missing challenge token.");
        }

        var pending = await challengeStore.ConsumeEnrollmentChallengeAsync(enrollmentChallengeToken, cancellationToken)
            ?? throw new WebAuthnVerificationException(ExpiredChallengeReason);

        if (pending.UserId != userId)
        {
            throw new WebAuthnVerificationException(ExpiredChallengeReason);
        }

        AuthenticatorAttestationRawResponse attestationResponse;
        try
        {
            attestationResponse = JsonSerializer.Deserialize<AuthenticatorAttestationRawResponse>(attestationResponseJson)
                ?? throw new WebAuthnVerificationException(AttestationInvalidReason, "Empty attestation response.");
        }
        catch (JsonException)
        {
            throw new WebAuthnVerificationException(AttestationInvalidReason, "Malformed attestation response.");
        }

        await EnsureAndroidOriginAllowedAsync(
            attestationResponse.Response?.ClientDataJson, userId, "enrollment", cancellationToken);

        var originalOptions = CredentialCreateOptions.FromJson(pending.OptionsJson);

        RegisteredPublicKeyCredential newCred;
        try
        {
            var p = new MakeNewCredentialParams
            {
                AttestationResponse = attestationResponse,
                OriginalOptions = originalOptions,
                IsCredentialIdUniqueToUserCallback = async (args, ct) =>
                {
                    return !await dbContext.UserWebAuthnCredentials
                        .AnyAsync(c => c.CredentialId == args.CredentialId, ct);
                },
            };
            newCred = await fido2!.MakeNewCredentialAsync(p, cancellationToken);
        }
        catch (Fido2VerificationException ex)
        {
            await auditWriter.WriteAsync(
                new AppAuditEntry(userId, AssertionFailedAuditAction, "User", userId,
                    new { reason = AttestationInvalidReason, phase = "enrollment" }),
                cancellationToken);
            throw new WebAuthnVerificationException(AttestationInvalidReason, ex.Message);
        }

        await using var gate = await StepUpGate.PassAsync(dbContext, commitGate, cancellationToken);

        var now = systemClock.UtcNow;
        var transports = ExtractTransports(attestationResponse);
        var attestationFormat = newCred.AttestationFormat ?? "none";
        var entity = UserWebAuthnCredential.Create(
            id: Guid.NewGuid(),
            userId: userId,
            credentialId: newCred.Id,
            publicKey: newCred.PublicKey,
            signCount: (long)newCred.SignCount,
            aaGuid: newCred.AaGuid == Guid.Empty ? null : newCred.AaGuid,
            transports: transports,
            friendlyName: pending.FriendlyName,
            attestationFormat: attestationFormat,
            userVerified: false,
            createdAtUtc: now);

        dbContext.UserWebAuthnCredentials.Add(entity);
        StageAudit(
            new AppAuditEntry(userId, "auth.webauthn.enrolled", "User", userId,
                new
                {
                    credentialCorrelationId = CredentialIdCorrelationId(entity.CredentialId),
                    friendlyName = entity.FriendlyName,
                    aaGuid = entity.AaGuid,
                    attestationFormat = entity.AttestationFormat,
                }),
            now);

        var backupCodes = await backupCodeService.StageEnsureCodesAsync(userId, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        await gate.CommitAsync(cancellationToken);

        return new WebAuthnEnrollmentResult(ToSummary(entity), backupCodes);
    }

    private async Task RequireBindingAsync(
        TotpChallengeResolution resolution,
        string? bindingVerifier,
        string auditAction,
        CancellationToken cancellationToken)
    {
        if (ChallengeBinding.Matches(bindingVerifier, resolution.BindingChallenge))
        {
            return;
        }

        await auditWriter.WriteAsync(
            new AppAuditEntry(resolution.UserId, auditAction, "User", resolution.UserId,
                new { reason = string.IsNullOrEmpty(bindingVerifier) ? "binding_missing" : "binding_mismatch" }),
            cancellationToken);

        throw new WebAuthnVerificationException(ExpiredChallengeReason);
    }

    public async Task<WebAuthnBeginAssertionResult> BeginAssertionAsync(
        string parentChallengeToken,
        string? bindingVerifier,
        bool requireUserVerification = false,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();

        if (string.IsNullOrWhiteSpace(parentChallengeToken))
        {
            throw new WebAuthnVerificationException(ExpiredChallengeReason, "Missing challenge token.");
        }

        var resolution = await totpChallengeStore.PeekAsync(parentChallengeToken, cancellationToken)
            ?? throw new WebAuthnVerificationException(ExpiredChallengeReason);

        await RequireBindingAsync(resolution, bindingVerifier, AssertionFailedAuditAction, cancellationToken);

        var userId = resolution.UserId;
        var primaryMethod = resolution.PrimaryMethod;

        var activeCreds = await dbContext.UserWebAuthnCredentials
            .Where(c => c.UserId == userId && c.RevokedAtUtc == null)
            .Select(c => c.CredentialId)
            .ToListAsync(cancellationToken);

        if (activeCreds.Count == 0)
        {
            throw new WebAuthnVerificationException("unknown_credential", "No active WebAuthn credentials.");
        }

        var allowList = activeCreds
            .Select(id => new PublicKeyCredentialDescriptor(id))
            .ToList();

        var assertParams = new GetAssertionOptionsParams
        {
            AllowedCredentials = allowList,

            UserVerification = requireUserVerification
                ? UserVerificationRequirement.Required
                : MapUv(options.UserVerificationRequirement),
        };

        var assertionOptions = fido2!.GetAssertionOptions(assertParams);
        var optionsJson = assertionOptions.ToJson();
        await challengeStore.CreateAssertionChallengeAsync(
            parentChallengeToken, userId, primaryMethod, optionsJson, cancellationToken);

        return new WebAuthnBeginAssertionResult(parentChallengeToken, optionsJson);
    }

    public async Task<WebAuthnVerifyAssertionResult> VerifyAssertionAsync(
        string parentChallengeToken,
        string? bindingVerifier,
        string assertionResponseJson,
        bool allowStepUpChallenge = false,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();

        if (string.IsNullOrWhiteSpace(parentChallengeToken))
        {
            throw new WebAuthnVerificationException(ExpiredChallengeReason, "Missing challenge token.");
        }

        var parent = await totpChallengeStore.PeekAsync(parentChallengeToken, cancellationToken)
            ?? throw new WebAuthnVerificationException(ExpiredChallengeReason);
        await RequireBindingAsync(parent, bindingVerifier, AssertionFailedAuditAction, cancellationToken);

        if (!allowStepUpChallenge && StepUpChallengeMarker.IsStepUp(parent.PrimaryMethod))
        {
            await auditWriter.WriteAsync(
                new AppAuditEntry(parent.UserId, AssertionFailedAuditAction, "User", parent.UserId,
                    new { reason = "step_up_challenge_at_login_door" }),
                cancellationToken);
            throw new WebAuthnVerificationException(ExpiredChallengeReason);
        }

        AuthenticatorAssertionRawResponse assertionResponse;
        try
        {
            assertionResponse = JsonSerializer.Deserialize<AuthenticatorAssertionRawResponse>(assertionResponseJson)
                ?? throw new WebAuthnVerificationException(SignatureInvalidReason, "Empty assertion response.");
        }
        catch (JsonException)
        {
            throw new WebAuthnVerificationException(SignatureInvalidReason, "Malformed assertion response.");
        }

        await EnsureAndroidOriginAllowedAsync(
            assertionResponse.Response?.ClientDataJson, parent.UserId, "assertion", cancellationToken);

        var pending = await challengeStore.ConsumeAssertionChallengeAsync(parentChallengeToken, cancellationToken)
            ?? throw new WebAuthnVerificationException(ExpiredChallengeReason);

        var credEntity = await FindCredentialAsync(pending.UserId, assertionResponse.RawId, cancellationToken);
        if (credEntity is null)
        {
            await auditWriter.WriteAsync(
                new AppAuditEntry(pending.UserId, AssertionFailedAuditAction, "User", pending.UserId,
                    new { reason = "unknown_credential" }),
                cancellationToken);
            throw new WebAuthnVerificationException("unknown_credential");
        }

        var originalOptions = AssertionOptions.FromJson(pending.OptionsJson);

        VerifyAssertionResult result;
        try
        {
            var p = new MakeAssertionParams
            {
                AssertionResponse = assertionResponse,
                OriginalOptions = originalOptions,
                StoredPublicKey = credEntity.PublicKey,
                StoredSignatureCounter = (uint)Math.Min(credEntity.SignCount, uint.MaxValue),
                IsUserHandleOwnerOfCredentialIdCallback = (args, ct) =>
                {
                    var match = CryptographicOperations.FixedTimeEquals(args.CredentialId, credEntity.CredentialId);
                    return Task.FromResult(match);
                },
            };
            result = await fido2!.MakeAssertionAsync(p, cancellationToken);
        }
        catch (Fido2VerificationException ex)
        {
            var reason = ClassifyVerificationFailure(ex);
            await auditWriter.WriteAsync(
                new AppAuditEntry(pending.UserId, AssertionFailedAuditAction, "User", pending.UserId,
                    new
                    {
                        reason,
                        credentialCorrelationId = CredentialIdCorrelationId(credEntity.CredentialId),
                    }),
                cancellationToken);
            throw new WebAuthnVerificationException(reason, ex.Message);
        }

        var presentedCounter = (long)result.SignCount;
        if (credEntity.SignCount > 0 && presentedCounter <= credEntity.SignCount)
        {
            var auditPayload = new
            {
                reason = "sign_count_regression",
                credentialCorrelationId = CredentialIdCorrelationId(credEntity.CredentialId),
                storedCount = credEntity.SignCount,
                presentedCount = presentedCounter,
            };

            if (options.SignCountStrictness == WebAuthnSignCountStrictness.Strict)
            {
                await auditWriter.WriteAsync(
                    new AppAuditEntry(pending.UserId, AssertionFailedAuditAction, "User", pending.UserId, auditPayload),
                    cancellationToken);
                throw new WebAuthnVerificationException("sign_count_regression");
            }

            await auditWriter.WriteAsync(
                new AppAuditEntry(pending.UserId, AssertionFailedAuditAction, "User", pending.UserId, auditPayload),
                cancellationToken);
        }

        var now = systemClock.UtcNow;
        var userVerified = ExtractUserVerifiedFlag(assertionResponse);
        credEntity.RecordAssertion(presentedCounter, userVerified, now);
        await dbContext.SaveChangesAsync(cancellationToken);

        if (!await totpChallengeStore.InvalidateAsync(parentChallengeToken, cancellationToken))
        {
            await auditWriter.WriteAsync(
                new AppAuditEntry(pending.UserId, AssertionFailedAuditAction, "User", pending.UserId,
                    new { reason = ExpiredChallengeReason }),
                cancellationToken);
            throw new WebAuthnVerificationException(ExpiredChallengeReason);
        }

        await auditWriter.WriteAsync(
            new AppAuditEntry(pending.UserId, "auth.webauthn.assertion.succeeded", "User", pending.UserId,
                new
                {
                    credentialCorrelationId = CredentialIdCorrelationId(credEntity.CredentialId),
                    userVerified,
                }),
            cancellationToken);

        await auditWriter.WriteAsync(
            new AppAuditEntry(pending.UserId, "auth.mfa.method-selected", "User", pending.UserId,
                new { method = "webauthn", success = true }),
            cancellationToken);

        return new WebAuthnVerifyAssertionResult(pending.UserId, pending.PrimaryMethod) { Federation = parent.Federation };
    }

    public async Task<IReadOnlyList<WebAuthnCredentialSummary>> GetUserCredentialsAsync(
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        var rows = await dbContext.UserWebAuthnCredentials
            .Where(c => c.UserId == userId && c.RevokedAtUtc == null)
            .OrderBy(c => c.CreatedAtUtc)
            .ToListAsync(cancellationToken);

        return rows.Select(ToSummary).ToList();
    }

    public async Task<WebAuthnCredentialSummary> RenameCredentialAsync(
        Guid userId,
        Guid credentialId,
        string newFriendlyName,
        CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.AccountSelfService, caller, "Renaming a passkey is refused.");
        ValidateFriendlyName(newFriendlyName);

        var row = await dbContext.UserWebAuthnCredentials
            .SingleOrDefaultAsync(c => c.Id == credentialId && c.UserId == userId && c.RevokedAtUtc == null, cancellationToken)
            ?? throw new WebAuthnCredentialNotFoundException();

        row.Rename(newFriendlyName);
        await dbContext.SaveChangesAsync(cancellationToken);
        return ToSummary(row);
    }

    public async Task RevokeCredentialAsync(
        Guid userId,
        Guid credentialId,
        string? currentPassword,
        Func<CancellationToken, Task<bool>>? commitGate = null,
        CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.AccountSelfService, caller, "Removing a passkey is refused.");
        var user = await dbContext.Users
            .Include(u => u.LocalCredential)
            .SingleOrDefaultAsync(u => u.Id == userId, cancellationToken)
            ?? throw new InvalidCredentialsException();

        if (user.LocalCredential is { } credential
            && (string.IsNullOrWhiteSpace(currentPassword)
                || !passwordHasher.VerifyPassword(currentPassword, credential.PasswordHash)))
        {
            throw new InvalidCredentialsException();
        }

        var row = await dbContext.UserWebAuthnCredentials
            .SingleOrDefaultAsync(c => c.Id == credentialId && c.UserId == userId && c.RevokedAtUtc == null, cancellationToken)
            ?? throw new WebAuthnCredentialNotFoundException();

        await using var gate = await StepUpGate.PassAsync(dbContext, commitGate, cancellationToken);

        var now = systemClock.UtcNow;
        row.Revoke(now);
        StageAudit(
            new AppAuditEntry(userId, "auth.webauthn.revoked", "User", userId,
                new
                {
                    credentialCorrelationId = CredentialIdCorrelationId(row.CredentialId),
                    reason = "user_initiated",
                }),
            now);

        await backupCodeService.StagePruneIfNoFactorsRemainAsync(userId, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        await gate.CommitAsync(cancellationToken);
    }

    public Task<bool> HasActiveCredentialsAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        if (fido2 is null)
        {
            return Task.FromResult(false);
        }

        return dbContext.UserWebAuthnCredentials
            .AnyAsync(c => c.UserId == userId && c.RevokedAtUtc == null, cancellationToken);
    }

    public async Task<int> AdminClearAllAsync(
        Guid targetUserId,
        Guid adminUserId,
        CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.UserManagement, caller, "Clearing a user's passkeys is refused.");
        var now = systemClock.UtcNow;
        var rows = await dbContext.UserWebAuthnCredentials
            .Where(c => c.UserId == targetUserId && c.RevokedAtUtc == null)
            .ToListAsync(cancellationToken);

        StageAudit(
            new AppAuditEntry(adminUserId, "auth.webauthn.admin-cleared", "User", targetUserId,
                new { targetUserId, revokedCount = rows.Count }),
            now);

        foreach (var row in rows)
        {
            row.Revoke(now);
            StageAudit(
                new AppAuditEntry(adminUserId, "auth.webauthn.revoked", "User", targetUserId,
                    new
                    {
                        credentialCorrelationId = CredentialIdCorrelationId(row.CredentialId),
                        reason = "admin_cleared",
                    }),
                now);
        }

        await backupCodeService.StagePruneIfNoFactorsRemainAsync(targetUserId, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);

        return rows.Count;
    }

    private void StageAudit(AppAuditEntry entry, DateTimeOffset createdAtUtc) =>
        dbContext.AuditEntries.Add(AuditWriter.Entity(entry, createdAtUtc));

    private void EnsureConfigured()
    {
        if (fido2 is null)
        {
            throw new WebAuthnNotConfiguredException();
        }
    }

    private async Task EnsureAndroidOriginAllowedAsync(
        byte[]? clientDataJson,
        Guid userId,
        string phase,
        CancellationToken cancellationToken)
    {
        var origin = WebAuthnOriginPolicy.TryReadOrigin(clientDataJson);
        if (origin is null || !WebAuthnOriginPolicy.IsAndroidOrigin(origin))
        {
            return;
        }

        if (androidAllowedOrigins.Contains(origin, StringComparer.Ordinal))
        {
            return;
        }

        await auditWriter.WriteAsync(
            new AppAuditEntry(userId, AssertionFailedAuditAction, "User", userId,
                new
                {
                    reason = "origin_not_allowed",
                    phase,
                    receivedOrigin = origin,
                    allowedAndroidOrigins = androidAllowedOrigins,
                }),
            cancellationToken);

        throw new WebAuthnVerificationException(
            "origin_not_allowed",
            $"clientDataJSON.origin '{origin}' is not an allowed Android origin. Allowed: "
            + $"[{string.Join(", ", androidAllowedOrigins)}]. Add it to "
            + "Authentication:WebAuthn:AllowedOrigins — a Debug-signed build sends a different "
            + "apk-key-hash than the released one.");
    }

    private async Task<UserWebAuthnCredential?> FindCredentialAsync(Guid userId, byte[] credentialId, CancellationToken cancellationToken)
    {
        var candidates = await dbContext.UserWebAuthnCredentials
            .Where(c => c.UserId == userId && c.RevokedAtUtc == null)
            .ToListAsync(cancellationToken);

        foreach (var candidate in candidates)
        {
            if (candidate.CredentialId.Length == credentialId.Length &&
                CryptographicOperations.FixedTimeEquals(candidate.CredentialId, credentialId))
            {
                return candidate;
            }
        }

        return null;
    }

    private static void ValidateFriendlyName(string friendlyName)
    {
        if (string.IsNullOrWhiteSpace(friendlyName))
        {
            throw new ArgumentException("FriendlyName is required.", nameof(friendlyName));
        }

        if (friendlyName.Length > 100)
        {
            throw new ArgumentException("FriendlyName must be at most 100 characters.", nameof(friendlyName));
        }
    }

    private static WebAuthnCredentialSummary ToSummary(UserWebAuthnCredential entity)
    {
        return new WebAuthnCredentialSummary(
            Id: entity.Id,
            FriendlyName: entity.FriendlyName,
            Transports: entity.GetTransports(),
            CreatedAt: entity.CreatedAtUtc,
            LastUsedAt: entity.LastUsedAtUtc,
            AaGuid: entity.AaGuid);
    }

    private static List<string> ExtractTransports(AuthenticatorAttestationRawResponse response)
    {
        var transports = response.Response?.Transports;
        if (transports is null)
        {
            return [];
        }

        var list = new List<string>(transports.Length);
        foreach (var t in transports)
        {
            list.Add(t.ToString().ToLowerInvariant());
        }
        return list;
    }

    private static bool ExtractUserVerifiedFlag(AuthenticatorAssertionRawResponse response)
    {
        var authData = response.Response?.AuthenticatorData;
        if (authData is null || authData.Length < 33)
        {
            return false;
        }

        var flags = authData[32];
        return (flags & 0x04) != 0;
    }

    internal static string ClassifyVerificationFailure(Fido2VerificationException ex)
    {
        var message = ex.Message?.ToLowerInvariant() ?? string.Empty;

        if (message.Contains("user verif"))
        {
            return WebAuthnVerificationException.UserVerificationRequiredReason;
        }

        if (message.Contains("origin"))
        {
            return "wrong_origin";
        }
        if (message.Contains("rp") && message.Contains("id"))
        {
            return "wrong_rpid";
        }
        if (message.Contains("signature"))
        {
            return SignatureInvalidReason;
        }
        if (message.Contains("counter"))
        {
            return "sign_count_regression";
        }
        return SignatureInvalidReason;
    }

    private static string CredentialIdCorrelationId(byte[] credentialId)
    {
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(credentialId, digest);
        var prefix = digest[..16];
        return Convert.ToBase64String(prefix).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    private static UserVerificationRequirement MapUv(WebAuthnUserVerificationRequirement value) => value switch
    {
        WebAuthnUserVerificationRequirement.Discouraged => UserVerificationRequirement.Discouraged,
        WebAuthnUserVerificationRequirement.Required => UserVerificationRequirement.Required,
        _ => UserVerificationRequirement.Preferred,
    };

    private static AuthenticatorAttachment? MapAttachment(WebAuthnAuthenticatorAttachment value) => value switch
    {
        WebAuthnAuthenticatorAttachment.Platform => AuthenticatorAttachment.Platform,
        WebAuthnAuthenticatorAttachment.CrossPlatform => AuthenticatorAttachment.CrossPlatform,
        _ => null,
    };

    private static AttestationConveyancePreference MapAttestation(WebAuthnAttestationPolicy value) => value switch
    {
        WebAuthnAttestationPolicy.Direct => AttestationConveyancePreference.Direct,
        _ => AttestationConveyancePreference.None,
    };

    private static ResidentKeyRequirement MapResidentKey(WebAuthnResidentKeyRequirement value) => value switch
    {
        WebAuthnResidentKeyRequirement.Discouraged => ResidentKeyRequirement.Discouraged,
        WebAuthnResidentKeyRequirement.Required => ResidentKeyRequirement.Required,
        _ => ResidentKeyRequirement.Preferred,
    };
}
