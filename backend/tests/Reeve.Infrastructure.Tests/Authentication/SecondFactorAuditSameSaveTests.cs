using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OtpNet;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using AppAuditEntry = Reeve.Application.Auditing.AuditEntry;
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;
using Xunit;
using Reeve.Tests.Shared.Fakes;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class SecondFactorAuditSameSaveTests
{
    private const string Password = "Secret!123";
    private const string RpId = "factors.example.com";
    private const string Origin = "https://factors.example.com";
    private static readonly string[] EnrollmentEvents = ["auth.2fa.backup_codes_generated", "auth.2fa.enrolled", "auth.2fa.confirmed"];

    private readonly FailAuditSaveInterceptor failAudit = new() { Enabled = false };
    private readonly string databaseName = Guid.NewGuid().ToString();
    private readonly ReeveDbContext dbContext;
    private readonly ISystemClock clock = Substitute.For<ISystemClock>();
    private readonly IAuditWriter auditWriter = Substitute.For<IAuditWriter>();
    private readonly Guid userId = Guid.NewGuid();
    private readonly Guid adminId = Guid.NewGuid();
    private int saves;

    public SecondFactorAuditSameSaveTests()
    {
        clock.UtcNow.Returns(_ => DateTimeOffset.UtcNow);
        dbContext = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(databaseName)
            .AddInterceptors(failAudit, new SaveChangesCountingInterceptor(() => saves++))
            .Options);
        dbContext.Users.Add(new User(userId, "factor_user", "Factor User", "factor@example.com", UserStatus.Active, false));
        dbContext.LocalCredentials.Add(new LocalCredential(userId, CheapHashing.Passwords().HashPassword(Password), false, false, DateTimeOffset.UtcNow, null));
        dbContext.SaveChanges();
    }

    [Fact]
    public async Task Clearing_TOTP_writes_its_audit_rows_and_the_backup_code_prune_in_one_save()
    {
        var totp = CreateTotpService();
        await EnrollConfirmedTotpAsync(totp);
        saves = 0;

        var result = await totp.ClearEnrollmentAsync(userId, cleared => [AdminCleared(cleared), new AppAuditEntry(userId, "auth.2fa.disabled_via_reset_link", "User", userId)]);

        result.Should().Be(new TotpClearResult(HadEnrollment: true, WasConfirmed: true));
        saves.Should().Be(1);
        await using var fresh = OpenDatabase();
        (await fresh.UserTotpEnrollments.AnyAsync()).Should().BeFalse();
        (await fresh.UserBackupCodeSets.AnyAsync()).Should().BeFalse("no second factor is left");
        (await fresh.AuditEntries.Where(e => !EnrollmentEvents.Contains(e.EventType)).Select(e => e.EventType).ToListAsync()).Should().BeEquivalentTo(
            new[] { "auth.2fa.admin_cleared", "auth.2fa.disabled_via_reset_link", "auth.2fa.backup_codes_cleared" });
    }

    [Fact]
    public async Task Clearing_TOTP_keeps_the_backup_codes_while_a_passkey_remains()
    {
        var totp = CreateTotpService();
        await EnrollConfirmedTotpAsync(totp);
        await SeedPasskeyAsync();

        await totp.ClearEnrollmentAsync(userId, cleared => [AdminCleared(cleared)]);

        await using var fresh = OpenDatabase();
        (await fresh.UserTotpEnrollments.AnyAsync()).Should().BeFalse();
        (await fresh.UserBackupCodeSets.AnyAsync()).Should().BeTrue("the passkey is still a second factor");
    }

    [Fact]
    public async Task Clearing_TOTP_leaves_the_enrollment_and_backup_codes_when_the_audit_write_fails()
    {
        var totp = CreateTotpService();
        await EnrollConfirmedTotpAsync(totp);
        failAudit.Enabled = true;

        var act = () => totp.ClearEnrollmentAsync(userId, cleared => [AdminCleared(cleared)]);

        await act.Should().ThrowAsync<InvalidOperationException>();
        await AssertTotpStillEnrolledAsync();
    }

    [Fact]
    public async Task Disabling_TOTP_leaves_the_enrollment_when_the_audit_write_fails()
    {
        var totp = CreateTotpService();
        await EnrollConfirmedTotpAsync(totp);
        failAudit.Enabled = true;

        var act = () => totp.DisableAsync(userId, Password);

        await act.Should().ThrowAsync<InvalidOperationException>();
        await AssertTotpStillEnrolledAsync();
    }

    [Fact]
    public async Task Admin_clearing_passkeys_leaves_them_active_when_the_audit_write_fails()
    {
        await SeedPasskeyAsync();
        await SeedPasskeyAsync();
        failAudit.Enabled = true;

        var act = () => CreateWebAuthnService().AdminClearAllAsync(userId, adminId);

        await act.Should().ThrowAsync<InvalidOperationException>();
        await using var fresh = OpenDatabase();
        (await fresh.UserWebAuthnCredentials.CountAsync(c => c.RevokedAtUtc == null)).Should().Be(2);
    }

    [Fact]
    public async Task Admin_clearing_passkeys_writes_every_audit_row_in_one_save()
    {
        await SeedPasskeyAsync();
        await SeedPasskeyAsync();
        saves = 0;

        (await CreateWebAuthnService().AdminClearAllAsync(userId, adminId)).Should().Be(2);

        saves.Should().Be(1);
        await using var fresh = OpenDatabase();
        (await fresh.UserWebAuthnCredentials.CountAsync(c => c.RevokedAtUtc == null)).Should().Be(0);
        (await fresh.AuditEntries.CountAsync(e => e.EventType == "auth.webauthn.revoked" && e.UserId == adminId)).Should().Be(2);
    }

    [Fact]
    public async Task Revoking_a_passkey_leaves_it_active_when_the_audit_write_fails()
    {
        var credentialId = await SeedPasskeyAsync();
        failAudit.Enabled = true;

        var act = () => CreateWebAuthnService().RevokeCredentialAsync(userId, credentialId, Password);

        await act.Should().ThrowAsync<InvalidOperationException>();
        await using var fresh = OpenDatabase();
        (await fresh.UserWebAuthnCredentials.SingleAsync()).RevokedAtUtc.Should().BeNull();
    }

    [Fact]
    public async Task Enrolling_TOTP_writes_the_enrollment_codes_and_audit_rows_in_one_save()
    {
        saves = 0;

        var response = await CreateTotpService().BeginEnrollmentAsync(userId);

        saves.Should().Be(1);
        response.BackupCodes.Should().NotBeEmpty();
        await using var fresh = OpenDatabase();
        (await fresh.AuditEntries.Select(e => e.EventType).ToListAsync()).Should().BeEquivalentTo(
            new[] { "auth.2fa.backup_codes_generated", "auth.2fa.enrolled" });
    }

    [Fact]
    public async Task Enrolling_TOTP_stores_nothing_when_the_audit_write_fails()
    {
        failAudit.Enabled = true;

        var act = () => CreateTotpService().BeginEnrollmentAsync(userId);

        await act.Should().ThrowAsync<InvalidOperationException>();
        await using var fresh = OpenDatabase();
        (await fresh.UserTotpEnrollments.AnyAsync()).Should().BeFalse();
        (await fresh.UserBackupCodeSets.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Confirming_TOTP_leaves_it_unconfirmed_when_the_audit_write_fails()
    {
        var totp = CreateTotpService();
        var enrollment = await totp.BeginEnrollmentAsync(userId);
        failAudit.Enabled = true;

        var act = () => totp.ConfirmEnrollmentAsync(userId, CodeFor(enrollment));

        await act.Should().ThrowAsync<InvalidOperationException>();
        await using var fresh = OpenDatabase();
        (await fresh.UserTotpEnrollments.SingleAsync()).ConfirmedAtUtc.Should().BeNull();
    }

    [Fact]
    public async Task Regenerating_recovery_codes_keeps_the_old_set_when_the_audit_write_fails()
    {
        var totp = CreateTotpService();
        await EnrollConfirmedTotpAsync(totp);
        Guid oldSetId;
        await using (var before = OpenDatabase())
        {
            oldSetId = (await before.UserBackupCodeSets.SingleAsync()).Id;
        }

        failAudit.Enabled = true;

        var act = () => CreateBackupCodeService().RegenerateAsync(userId);

        await act.Should().ThrowAsync<InvalidOperationException>();
        await using var fresh = OpenDatabase();
        (await fresh.UserBackupCodeSets.SingleAsync()).Id.Should().Be(oldSetId);
    }

    [Fact]
    public async Task Registering_a_passkey_writes_the_credential_codes_and_audit_rows_in_one_save()
    {
        var webAuthn = CreateWebAuthnService();
        var attestation = await BeginPasskeyAttestationAsync(webAuthn);
        saves = 0;

        await webAuthn.FinishEnrollmentAsync(userId, attestation.Token, attestation.Response);

        saves.Should().Be(1);
        await using var fresh = OpenDatabase();
        (await fresh.UserWebAuthnCredentials.CountAsync(c => c.RevokedAtUtc == null)).Should().Be(1);
        (await fresh.AuditEntries.Select(e => e.EventType).ToListAsync()).Should().BeEquivalentTo(
            new[] { "auth.webauthn.enrolled", "auth.2fa.backup_codes_generated" });
    }

    [Fact]
    public async Task Registering_a_passkey_stores_nothing_when_the_audit_write_fails()
    {
        var webAuthn = CreateWebAuthnService();
        var attestation = await BeginPasskeyAttestationAsync(webAuthn);
        failAudit.Enabled = true;

        var act = () => webAuthn.FinishEnrollmentAsync(userId, attestation.Token, attestation.Response);

        await act.Should().ThrowAsync<InvalidOperationException>();
        await using var fresh = OpenDatabase();
        (await fresh.UserWebAuthnCredentials.AnyAsync()).Should().BeFalse();
        (await fresh.UserBackupCodeSets.AnyAsync()).Should().BeFalse();
    }

    private async Task<(string Token, string Response)> BeginPasskeyAttestationAsync(WebAuthnService webAuthn)
    {
        var enrollment = await webAuthn.BeginEnrollmentAsync(userId, "Virtual Key");
        using var authenticator = new VirtualAuthenticator();
        var response = authenticator.CreateAttestationResponse(enrollment.OptionsJson, RpId, Origin);
        return (enrollment.EnrollmentChallengeToken, response);
    }

    private static string CodeFor(TotpEnrollmentResponse enrollment) =>
        new Totp(Base32Encoding.ToBytes(enrollment.Secret), step: 30, OtpHashMode.Sha1, totpSize: 6).ComputeTotp();

    private AppAuditEntry AdminCleared(TotpClearResult cleared) =>
        new(adminId, "auth.2fa.admin_cleared", "User", userId, new { cleared.HadEnrollment, cleared.WasConfirmed });

    private async Task AssertTotpStillEnrolledAsync()
    {
        await using var fresh = OpenDatabase();
        (await fresh.UserTotpEnrollments.SingleAsync()).ConfirmedAtUtc.Should().NotBeNull();
        (await fresh.UserBackupCodeSets.AnyAsync()).Should().BeTrue();
        (await fresh.AuditEntries.AnyAsync(e => !EnrollmentEvents.Contains(e.EventType))).Should().BeFalse();
    }

    private async Task EnrollConfirmedTotpAsync(TotpService totp)
    {
        var enrollment = await totp.BeginEnrollmentAsync(userId);
        await totp.ConfirmEnrollmentAsync(userId, CodeFor(enrollment));
    }

    private async Task<Guid> SeedPasskeyAsync()
    {
        var credential = UserWebAuthnCredential.Create(
            Guid.NewGuid(), userId, Guid.NewGuid().ToByteArray(), new byte[77], 0, null, [], "Key", "none", false, DateTimeOffset.UtcNow);
        dbContext.UserWebAuthnCredentials.Add(credential);
        await dbContext.SaveChangesAsync();
        return credential.Id;
    }

    private ReeveDbContext OpenDatabase() =>
        new(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(databaseName).Options);

    private BackupCodeService CreateBackupCodeService() => CheapHashing.BackupCodes(dbContext, clock);

    private TotpService CreateTotpService() =>
        new(
            dbContext,
            new TotpSecretEncryptor(new EphemeralDataProtectionProvider()),
            new InMemoryTotpChallengeStore(new MemoryCache(new MemoryCacheOptions())),
            CheapHashing.Passwords(),
            clock,
            auditWriter,
            CreateBackupCodeService(),
            Substitute.For<IWebAuthnService>(),
            Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All,
            LoginAttemptGates.InMemory(clock),
            NullLogger<TotpService>.Instance);

    private WebAuthnService CreateWebAuthnService()
    {
        var options = Options.Create(new WebAuthnOptions
        {
            RpId = RpId,
            RpName = "Reeve Test",
            AllowedOrigins = [Origin],
            ChallengeTtlSeconds = 300,
        });
        var cache = new MemoryCache(new MemoryCacheOptions());
        return new WebAuthnService(
            dbContext,
            new InMemoryWebAuthnChallengeStore(cache, options),
            new InMemoryTotpChallengeStore(cache),
            CheapHashing.Passwords(),
            clock,
            auditWriter,
            CreateBackupCodeService(),
            Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All,
            options);
    }
}
