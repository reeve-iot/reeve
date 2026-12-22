using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OtpNet;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Application.Configuration;
using AppAuditEntry = Reeve.Application.Auditing.AuditEntry;
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Auditing;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Authentication;

public sealed class TotpService(
    ReeveDbContext dbContext,
    TotpSecretEncryptor secretEncryptor,
    ITotpChallengeStore challengeStore,
    IPasswordHasher passwordHasher,
    ISystemClock systemClock,
    IAuditWriter auditWriter,
    IBackupCodeService backupCodeService,
    IWebAuthnService webAuthnService,
    IDeploymentCapabilities capabilities,
    LoginAttemptGate attemptGate,
    ILogger<TotpService> logger) : ITotpService
{
    private const string VerifyFailureAuditAction = "auth.2fa.verify.failure";
    private const int TotpSecretBytes = 20;

    private readonly ReeveDbContext dbContext = dbContext;
    private readonly TotpSecretEncryptor secretEncryptor = secretEncryptor;
    private readonly ITotpChallengeStore challengeStore = challengeStore;
    private readonly IPasswordHasher passwordHasher = passwordHasher;
    private readonly ISystemClock systemClock = systemClock;
    private readonly IAuditWriter auditWriter = auditWriter;
    private readonly IBackupCodeService backupCodeService = backupCodeService;
    private readonly IWebAuthnService webAuthnService = webAuthnService;
    private readonly IDeploymentCapabilities capabilities = capabilities;
    private readonly LoginAttemptGate attemptGate = attemptGate;
    private readonly ILogger<TotpService> logger = logger;

    public async Task<TotpEnrollmentResponse> BeginEnrollmentAsync(Guid userId, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.AccountSelfService, caller, "Enrolling two-factor authentication is refused.");
        var now = systemClock.UtcNow;

        var existing = await dbContext.UserTotpEnrollments
            .SingleOrDefaultAsync(e => e.UserId == userId, cancellationToken);

        if (existing is not null)
        {
            if (existing.IsConfirmed)
            {
                throw new TotpAlreadyEnrolledException();
            }

            dbContext.UserTotpEnrollments.Remove(existing);
        }

        await backupCodeService.StagePruneIfNoFactorsRemainAsync(userId, cancellationToken);

        var secretBytes = new byte[TotpSecretBytes];
        RandomNumberGenerator.Fill(secretBytes);
        var secretBase32 = Base32Encoding.ToString(secretBytes);

        var rawBackupCodes = await backupCodeService.StageEnsureCodesAsync(userId, cancellationToken);

        var ciphertext = secretEncryptor.Encrypt(secretBytes);
        CryptographicOperations.ZeroMemory(secretBytes);

        var user = await dbContext.Users.SingleOrDefaultAsync(u => u.Id == userId, cancellationToken);
        var userEmail = user?.Email ?? user?.UserName ?? userId.ToString();

        var enrollment = UserTotpEnrollment.Create(
            id: Guid.NewGuid(),
            userId: userId,
            secretCiphertext: ciphertext,
            enrolledAtUtc: now);

        dbContext.UserTotpEnrollments.Add(enrollment);
        StageAudit(new AppAuditEntry(userId, "auth.2fa.enrolled", "User", userId));
        await dbContext.SaveChangesAsync(cancellationToken);

        var qrCodeUrl = $"otpauth://totp/Reeve:{Uri.EscapeDataString(userEmail)}?secret={secretBase32}&issuer=Reeve";

        return new TotpEnrollmentResponse(secretBase32, qrCodeUrl, rawBackupCodes);
    }

    public async Task ConfirmEnrollmentAsync(Guid userId, string totp, Func<CancellationToken, Task<bool>>? commitGate = null, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.AccountSelfService, caller, "Confirming two-factor enrolment is refused.");
        var enrollment = await dbContext.UserTotpEnrollments
            .SingleOrDefaultAsync(e => e.UserId == userId, cancellationToken)
            ?? throw new TotpNotEnrolledException();

        if (enrollment.IsConfirmed)
        {
            throw new TotpAlreadyEnrolledException();
        }

        var secretBytes = secretEncryptor.Decrypt(enrollment.SecretCiphertext);
        bool verified;
        long usedStep;
        try
        {
            (verified, usedStep) = VerifyTotp(secretBytes, totp, enrollment.LastUsedStepCounter, systemClock.UtcNow);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secretBytes);
        }

        if (!verified)
        {
            await auditWriter.WriteAsync(
                new AppAuditEntry(userId, VerifyFailureAuditAction, "User", userId,
                    new { reason = "wrong_code", context = "enrollment_confirm" }),
                cancellationToken);
            throw new TotpEnrollmentNotConfirmedException();
        }

        await using var gate = await StepUpGate.PassAsync(dbContext, commitGate, cancellationToken);

        var now = systemClock.UtcNow;
        enrollment.Confirm(now);
        enrollment.RecordUsedStep(usedStep, now);
        var confirmed = StageAudit(new AppAuditEntry(userId, "auth.2fa.confirmed", "User", userId));
        if (!await TrySaveStepAsync(cancellationToken))
        {
            dbContext.Entry(confirmed).State = EntityState.Detached;
            throw new TotpAlreadyEnrolledException();
        }

        await gate.CommitAsync(cancellationToken);
    }

    public async Task<TotpVerifyResponse> VerifyForLoginAsync(string challengeToken, string? bindingVerifier, string? totp, string? backupCode, CancellationToken cancellationToken = default)
    {
        var bound = await challengeStore.PeekAsync(challengeToken, cancellationToken);
        if (bound is null)
        {
            throw new TotpChallengeExpiredException();
        }

        if (!ChallengeBinding.Matches(bindingVerifier, bound.BindingChallenge))
        {
            await auditWriter.WriteAsync(
                new AppAuditEntry(bound.UserId, VerifyFailureAuditAction, "User", bound.UserId,
                    new { reason = string.IsNullOrEmpty(bindingVerifier) ? "binding_missing" : "binding_mismatch" }),
                cancellationToken);
            throw new TotpChallengeExpiredException();
        }

        if (StepUpChallengeMarker.IsStepUp(bound.PrimaryMethod))
        {
            await auditWriter.WriteAsync(
                new AppAuditEntry(bound.UserId, VerifyFailureAuditAction, "User", bound.UserId,
                    new { reason = "step_up_challenge_at_login_door" }),
                cancellationToken);
            throw new TotpChallengeExpiredException();
        }

        var resolution = await challengeStore.ResolveAsync(challengeToken, cancellationToken);
        if (resolution is null)
        {
            await auditWriter.WriteAsync(
                new AppAuditEntry(null, VerifyFailureAuditAction, "User", null,
                    new { reason = "expired_challenge" }),
                cancellationToken);
            throw new TotpChallengeExpiredException();
        }

        if (resolution.RateLimitExceeded)
        {
            await auditWriter.WriteAsync(
                new AppAuditEntry(resolution.UserId, VerifyFailureAuditAction, "User", resolution.UserId,
                    new { reason = "rate_limited" }),
                cancellationToken);
            throw new TotpRateLimitedException();
        }

        var enrollment = await dbContext.UserTotpEnrollments
            .SingleOrDefaultAsync(e => e.UserId == resolution.UserId && e.ConfirmedAtUtc != null, cancellationToken);

        if (enrollment is null && !string.IsNullOrWhiteSpace(totp))
        {
            await challengeStore.InvalidateAsync(challengeToken, cancellationToken);
            await auditWriter.WriteAsync(
                new AppAuditEntry(resolution.UserId, VerifyFailureAuditAction, "User", resolution.UserId,
                    new { reason = "expired_challenge" }),
                cancellationToken);
            throw new TotpChallengeExpiredException();
        }

        if (!string.IsNullOrWhiteSpace(totp))
        {
            return await VerifyTotpForLoginAsync(challengeToken, resolution, enrollment, totp, cancellationToken);
        }
        else if (!string.IsNullOrWhiteSpace(backupCode))
        {
            return await VerifyBackupCodeForLoginAsync(challengeToken, resolution, backupCode, cancellationToken);
        }
        else
        {
            throw new ArgumentException("Either totp or backupCode must be provided.");
        }
    }

    private async Task<TotpVerifyResponse> VerifyTotpForLoginAsync(
        string challengeToken, TotpChallengeResolution resolution, UserTotpEnrollment? enrollment, string totp, CancellationToken cancellationToken)
    {
        var attempt = await attemptGate.BeginTotpAsync(resolution.UserId, cancellationToken);
        if (attempt.Blocked)
        {
            await auditWriter.WriteAsync(
                new AppAuditEntry(resolution.UserId, VerifyFailureAuditAction, "User", resolution.UserId,
                    new { reason = "account_locked", method = "totp" }),
                cancellationToken);
            throw new TotpLockedException(attempt.RetryAfter);
        }

        var secretBytes = secretEncryptor.Decrypt(enrollment!.SecretCiphertext);
        bool verified;
        long usedStep;
        try
        {
            (verified, usedStep) = VerifyTotp(secretBytes, totp, enrollment.LastUsedStepCounter, systemClock.UtcNow);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secretBytes);
        }

        if (!verified)
        {
            await auditWriter.WriteAsync(
                new AppAuditEntry(resolution.UserId, VerifyFailureAuditAction, "User", resolution.UserId,
                    new { reason = "wrong_code", method = "totp" }),
                cancellationToken);
            throw new TotpWrongCodeException();
        }

        var now = systemClock.UtcNow;
        enrollment.RecordUsedStep(usedStep, now);
        if (!await TrySaveStepAsync(cancellationToken))
        {
            await auditWriter.WriteAsync(
                new AppAuditEntry(resolution.UserId, VerifyFailureAuditAction, "User", resolution.UserId,
                    new { reason = "wrong_code", method = "totp" }),
                cancellationToken);
            throw new TotpWrongCodeException();
        }

        await attemptGate.ReturnAsync(attempt, cancellationToken);

        await ConsumeChallengeOrThrowAsync(challengeToken, resolution.UserId, cancellationToken);

        await auditWriter.WriteAsync(
            new AppAuditEntry(resolution.UserId, "auth.2fa.verify.success", "User", resolution.UserId,
                new { method = "totp" }),
            cancellationToken);

        return new TotpVerifyResponse(resolution.UserId.ToString(), resolution.PrimaryMethod) { Federation = resolution.Federation };
    }

    private async Task<TotpVerifyResponse> VerifyBackupCodeForLoginAsync(
        string challengeToken, TotpChallengeResolution resolution, string backupCode, CancellationToken cancellationToken)
    {
        var consumed = await backupCodeService.TryConsumeAsync(resolution.UserId, backupCode, cancellationToken);

        if (!consumed)
        {
            await auditWriter.WriteAsync(
                new AppAuditEntry(resolution.UserId, VerifyFailureAuditAction, "User", resolution.UserId,
                    new { reason = "unknown_or_used_backup_code", method = "backup_code" }),
                cancellationToken);
            throw new TotpBackupCodeInvalidException();
        }

        await ConsumeChallengeOrThrowAsync(challengeToken, resolution.UserId, cancellationToken);

        var remaining = await backupCodeService.GetRemainingCountAsync(resolution.UserId, cancellationToken);
        await auditWriter.WriteAsync(
            new AppAuditEntry(resolution.UserId, "auth.2fa.backup_code_used", "User", resolution.UserId,
                new { remaining_codes = remaining }),
            cancellationToken);
        await auditWriter.WriteAsync(
            new AppAuditEntry(resolution.UserId, "auth.2fa.verify.success", "User", resolution.UserId,
                new { method = "backup_code" }),
            cancellationToken);

        return new TotpVerifyResponse(resolution.UserId.ToString(), resolution.PrimaryMethod) { Federation = resolution.Federation };
    }

    public async Task DisableAsync(Guid userId, string? currentPassword, Func<CancellationToken, Task<bool>>? commitGate = null, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.AccountSelfService, caller, "Removing two-factor authentication is refused.");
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

        await using var gate = await StepUpGate.PassAsync(dbContext, commitGate, cancellationToken);

        var enrollment = await dbContext.UserTotpEnrollments
            .SingleOrDefaultAsync(e => e.UserId == userId, cancellationToken);

        if (enrollment is not null)
        {
            dbContext.UserTotpEnrollments.Remove(enrollment);
            StageAudit(new AppAuditEntry(userId, "auth.2fa.disabled", "User", userId));
        }

        await backupCodeService.StagePruneIfNoFactorsRemainAsync(userId, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        await gate.CommitAsync(cancellationToken);
    }

    public async Task<TotpClearResult> ClearEnrollmentAsync(
        Guid targetUserId,
        Func<TotpClearResult, IReadOnlyList<AppAuditEntry>> audit,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(audit);

        var enrollment = await dbContext.UserTotpEnrollments
            .SingleOrDefaultAsync(e => e.UserId == targetUserId, cancellationToken);

        var result = new TotpClearResult(enrollment is not null, enrollment?.IsConfirmed ?? false);
        if (enrollment is not null)
        {
            dbContext.UserTotpEnrollments.Remove(enrollment);
        }

        foreach (var entry in audit(result))
        {
            StageAudit(entry);
        }

        await backupCodeService.StagePruneIfNoFactorsRemainAsync(targetUserId, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        return result;
    }

    private AuditEntry StageAudit(AppAuditEntry entry) =>
        dbContext.AuditEntries.Add(AuditWriter.Entity(entry, systemClock.UtcNow)).Entity;

    public async Task<bool> HasConfirmedEnrollmentAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        return await dbContext.UserTotpEnrollments
            .AnyAsync(e => e.UserId == userId && e.ConfirmedAtUtc != null, cancellationToken);
    }

    public async Task<bool> VerifyCodeAsync(Guid userId, string totp, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(totp))
        {
            return false;
        }

        var enrollment = await dbContext.UserTotpEnrollments
            .SingleOrDefaultAsync(e => e.UserId == userId && e.ConfirmedAtUtc != null, cancellationToken);

        if (enrollment is null)
        {
            return false;
        }

        var secretBytes = secretEncryptor.Decrypt(enrollment.SecretCiphertext);
        bool verified;
        long usedStep;
        try
        {
            (verified, usedStep) = VerifyTotp(secretBytes, totp, enrollment.LastUsedStepCounter, systemClock.UtcNow);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secretBytes);
        }

        if (!verified)
        {
            return false;
        }

        enrollment.RecordUsedStep(usedStep, systemClock.UtcNow);
        return await TrySaveStepAsync(cancellationToken);
    }

    private async Task<bool> TrySaveStepAsync(CancellationToken cancellationToken)
    {
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException ex) when (DatabaseContention.IsLostOptimisticRace(ex))
        {
            foreach (var entry in ex.Entries)
            {
                await entry.ReloadAsync(cancellationToken);
            }

            return false;
        }
    }

    private async Task ConsumeChallengeOrThrowAsync(string challengeToken, Guid userId, CancellationToken cancellationToken)
    {
        if (await challengeStore.InvalidateAsync(challengeToken, cancellationToken))
        {
            return;
        }

        await auditWriter.WriteAsync(
            new AppAuditEntry(userId, VerifyFailureAuditAction, "User", userId,
                new { reason = "expired_challenge" }),
            cancellationToken);
        throw new TotpChallengeExpiredException();
    }

    public async Task<TotpStatusResponse> GetStatusAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var enrollment = await dbContext.UserTotpEnrollments
            .SingleOrDefaultAsync(e => e.UserId == userId, cancellationToken);

        var remainingBackupCodes = await backupCodeService.GetRemainingCountAsync(userId, cancellationToken);

        var activePasskeys = (await webAuthnService.GetUserCredentialsAsync(userId, cancellationToken)).Count;
        var webAuthnActive = await webAuthnService.HasActiveCredentialsAsync(userId, cancellationToken);

        if (enrollment is null)
        {
            return new TotpStatusResponse(false, false, null, null, remainingBackupCodes)
            {
                TwoFactorEnabled = webAuthnActive,
                ActivePasskeys = activePasskeys,
            };
        }

        return new TotpStatusResponse(
            Enrolled: true,
            Confirmed: enrollment.IsConfirmed,
            ConfirmedAt: enrollment.ConfirmedAtUtc,
            LastUsedAt: enrollment.LastUsedAtUtc,
            RemainingBackupCodes: remainingBackupCodes)
        {
            TwoFactorEnabled = enrollment.IsConfirmed || webAuthnActive,
            ActivePasskeys = activePasskeys,
        };
    }

    public Task<string> CreateChallengeAsync(Guid userId, string primaryMethod, string? bindingChallenge, FederatedSessionLink? federation = null, CancellationToken cancellationToken = default) =>
        challengeStore.CreateChallengeAsync(userId, primaryMethod, bindingChallenge, federation, cancellationToken);

    internal static (bool Valid, long UsedStep) VerifyTotp(byte[] secretBytes, string candidateCode, long? lastUsedStep, DateTimeOffset now)
    {
        var totp = new Totp(secretBytes, step: 30, OtpHashMode.Sha1, totpSize: 6);
        var currentStep = now.ToUnixTimeSeconds() / 30;

        for (var delta = -1; delta <= 1; delta++)
        {
            var stepToCheck = currentStep + delta;
            if (lastUsedStep.HasValue && stepToCheck <= lastUsedStep.Value)
            {
                continue;
            }

            var timestamp = DateTimeOffset.FromUnixTimeSeconds(stepToCheck * 30);
            var expected = totp.ComputeTotp(timestamp.UtcDateTime);

            var expectedBytes = Encoding.ASCII.GetBytes(expected.PadLeft(6, '0'));
            var candidateBytes = Encoding.ASCII.GetBytes(candidateCode.Trim().PadLeft(6, '0'));

            if (expectedBytes.Length == candidateBytes.Length &&
                CryptographicOperations.FixedTimeEquals(expectedBytes, candidateBytes))
            {
                return (true, stepToCheck);
            }
        }

        return (false, 0);
    }

    internal static (bool Valid, long UsedStep) VerifyTotp(byte[] secretBytes, string candidateCode, long? lastUsedStep)
        => VerifyTotp(secretBytes, candidateCode, lastUsedStep, TimeProvider.System.GetUtcNow());
}
