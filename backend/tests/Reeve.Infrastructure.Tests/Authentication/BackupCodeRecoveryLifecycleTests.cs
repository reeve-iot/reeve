using Reeve.Infrastructure.Configuration.Managed;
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
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;
using Xunit;
using Reeve.Tests.Shared.Fakes;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class BackupCodeRecoveryLifecycleTests
{
    private const string RpId = "recovery.test.local";
    private const string Origin = "https://recovery.test.local";
    private const string TestVerifier = "recovery-binding-verifier";
    private static readonly string TestBindingChallenge = ChallengeBinding.Compute(TestVerifier);

    private sealed class Harness
    {
        public required ReeveDbContext DbContext { get; init; }
        public required TotpService Totp { get; init; }
        public required WebAuthnService WebAuthn { get; init; }
        public required BackupCodeService BackupCodes { get; init; }
        public required Guid UserId { get; init; }
        public required string Password { get; init; }
    }

    private static Harness CreateHarness(string password = "RecoveryPass!42")
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        var dbContext = new ReeveDbContext(options);

        var userId = Guid.NewGuid();
        dbContext.Users.Add(new User(userId, "recovery_user", "Recovery User", "recovery@test.local", UserStatus.Active, false));
        var passwordHasher = CheapHashing.Passwords();
        dbContext.LocalCredentials.Add(
            new LocalCredential(userId, passwordHasher.HashPassword(password), false, false, DateTimeOffset.UtcNow, null));
        dbContext.SaveChanges();

        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(_ => DateTimeOffset.UtcNow);
        var auditWriter = Substitute.For<IAuditWriter>();
        var cache = new MemoryCache(new MemoryCacheOptions());
        var totpChallengeStore = new InMemoryTotpChallengeStore(cache);
        var backupCodes = CheapHashing.BackupCodes(dbContext, clock);

        var webAuthnOptions = Options.Create(new WebAuthnOptions
        {
            RpId = RpId,
            RpName = "Recovery Tests",
            AllowedOrigins = [Origin],
            ChallengeTtlSeconds = 300,
        });

        var webAuthn = new WebAuthnService(
            dbContext,
            new InMemoryWebAuthnChallengeStore(cache, webAuthnOptions),
            totpChallengeStore,
            passwordHasher,
            clock,
            auditWriter,
            backupCodes,
            DeploymentCapabilities.All,
            webAuthnOptions);

        var totp = new TotpService(
            dbContext,
            new TotpSecretEncryptor(new EphemeralDataProtectionProvider()),
            totpChallengeStore,
            passwordHasher,
            clock,
            auditWriter,
            backupCodes,
            webAuthn,
            DeploymentCapabilities.All,
            LoginAttemptGates.InMemory(clock),
            NullLogger<TotpService>.Instance);

        return new Harness
        {
            DbContext = dbContext,
            Totp = totp,
            WebAuthn = webAuthn,
            BackupCodes = backupCodes,
            UserId = userId,
            Password = password,
        };
    }

    private static async Task SeedPasskeyAsync(Harness h, string friendlyName = "Pixel")
    {
        h.DbContext.UserWebAuthnCredentials.Add(UserWebAuthnCredential.Create(
            id: Guid.NewGuid(),
            userId: h.UserId,
            credentialId: Guid.NewGuid().ToByteArray(),
            publicKey: new byte[77],
            signCount: 0,
            aaGuid: null,
            transports: ["internal"],
            friendlyName: friendlyName,
            attestationFormat: "none",
            userVerified: true,
            createdAtUtc: DateTimeOffset.UtcNow));
        await h.DbContext.SaveChangesAsync();
    }

    private static async Task ConfirmTotpAsync(Harness h, TotpEnrollmentResponse enrollment)
    {
        var secretBytes = Base32Encoding.ToBytes(enrollment.Secret);
        var code = new Totp(secretBytes, step: 30, OtpHashMode.Sha1, totpSize: 6).ComputeTotp();
        await h.Totp.ConfirmEnrollmentAsync(h.UserId, code);
    }

    private static async Task<WebAuthnEnrollmentResult> EnrolPasskeyAsync(Harness h, string friendlyName = "Pixel 8")
    {
        var begin = await h.WebAuthn.BeginEnrollmentAsync(h.UserId, friendlyName);

        using var authenticator = new VirtualAuthenticator();
        var attestation = authenticator.CreateAttestationResponse(begin.OptionsJson, RpId, Origin);
        return await h.WebAuthn.FinishEnrollmentAsync(h.UserId, begin.EnrollmentChallengeToken, attestation);
    }

    [Fact]
    public async Task Enrolling_the_first_passkey_mints_ten_backup_codes()
    {
        var h = CreateHarness();

        var result = await EnrolPasskeyAsync(h);

        result.BackupCodes.Should().HaveCount(10,
            "THE DEFECT: GenerateBackupCodes had exactly one call site, inside TOTP enrolment, so an "
            + "account secured with only a passkey had one factor and no self-service recovery");
        foreach (var code in result.BackupCodes)
        {
            code.Should().MatchRegex(@"^[A-Z2-9]{5}-[A-Z2-9]{5}$");
        }

        (await h.BackupCodes.GetRemainingCountAsync(h.UserId)).Should().Be(10);
    }

    [Fact]
    public async Task A_backup_code_minted_by_passkey_enrolment_actually_redeems()
    {
        var h = CreateHarness();

        var result = await EnrolPasskeyAsync(h);

        var redeemed = await h.BackupCodes.TryConsumeAsync(h.UserId, result.BackupCodes[0]);
        redeemed.Should().BeTrue("the codes shown at enrolment must be the codes that were stored");
    }

    [Fact]
    public async Task Enrolling_a_second_passkey_mints_nothing_and_leaves_the_first_codes_valid()
    {
        var h = CreateHarness();
        var first = await EnrolPasskeyAsync(h, "Pixel 8");

        var second = await EnrolPasskeyAsync(h, "YubiKey");

        second.BackupCodes.Should().BeEmpty(
            "the account already holds unused codes — a second passkey must not reissue them");
        (await h.BackupCodes.TryConsumeAsync(h.UserId, first.BackupCodes[0])).Should().BeTrue(
            "and the sheet printed at the FIRST enrolment must still work");
    }

    [Fact]
    public async Task Enrolling_a_passkey_on_a_totp_account_mints_nothing()
    {
        var h = CreateHarness();
        var totpEnrollment = await h.Totp.BeginEnrollmentAsync(h.UserId);
        await ConfirmTotpAsync(h, totpEnrollment);

        var passkey = await EnrolPasskeyAsync(h);

        passkey.BackupCodes.Should().BeEmpty();
        (await h.BackupCodes.TryConsumeAsync(h.UserId, totpEnrollment.BackupCodes[0])).Should().BeTrue(
            "the codes issued with TOTP must survive adding a passkey");
    }

    [Fact]
    public async Task Totp_enrolment_after_a_passkey_minted_codes_returns_none_and_keeps_the_originals()
    {
        var h = CreateHarness();
        await SeedPasskeyAsync(h);

        var passkeyCodes = await h.BackupCodes.EnsureCodesAsync(h.UserId);
        passkeyCodes.Should().HaveCount(10);

        var totpEnrollment = await h.Totp.BeginEnrollmentAsync(h.UserId);

        totpEnrollment.BackupCodes.Should().BeEmpty(
            "the account already holds unused codes, so TOTP enrolment must mint nothing and the UI "
            + "must show no code sheet");

        var stillValid = await h.BackupCodes.TryConsumeAsync(h.UserId, passkeyCodes[0]);
        stillValid.Should().BeTrue(
            "the codes the user wrote down when they enrolled their passkey must survive a later "
            + "TOTP enrolment");
    }

    [Fact]
    public async Task A_fresh_totp_enrolment_on_an_account_with_no_factors_still_mints_a_visible_sheet()
    {
        var h = CreateHarness();

        var enrollment = await h.Totp.BeginEnrollmentAsync(h.UserId);

        enrollment.BackupCodes.Should().HaveCount(10,
            "the long-standing TOTP behaviour is unchanged for an account that has nothing yet — "
            + "the user must still be shown ten codes exactly once");
    }

    [Fact]
    public async Task Restarting_an_abandoned_totp_enrolment_still_shows_a_sheet()
    {
        var h = CreateHarness();

        var first = await h.Totp.BeginEnrollmentAsync(h.UserId);
        first.BackupCodes.Should().HaveCount(10);

        var second = await h.Totp.BeginEnrollmentAsync(h.UserId);

        second.BackupCodes.Should().HaveCount(10,
            "an abandoned unconfirmed enrolment protects nothing, so restarting must show a sheet");
    }

    [Fact]
    public async Task Disabling_totp_while_a_passkey_remains_keeps_the_backup_codes()
    {
        var h = CreateHarness();
        var enrollment = await h.Totp.BeginEnrollmentAsync(h.UserId);
        await ConfirmTotpAsync(h, enrollment);
        await SeedPasskeyAsync(h);

        await h.Totp.DisableAsync(h.UserId, h.Password);

        (await h.BackupCodes.GetRemainingCountAsync(h.UserId)).Should().Be(10,
            "backup codes are independent of the TOTP enrolment, so disabling TOTP keeps them — a "
            + "passkey-only account keeps a recovery path");

        var stillRedeemable = await h.BackupCodes.TryConsumeAsync(h.UserId, enrollment.BackupCodes[0]);
        stillRedeemable.Should().BeTrue("and they must still actually work, not merely still exist");
    }

    [Fact]
    public async Task Disabling_totp_with_no_other_factor_clears_the_codes()
    {
        var h = CreateHarness();
        var enrollment = await h.Totp.BeginEnrollmentAsync(h.UserId);
        await ConfirmTotpAsync(h, enrollment);

        await h.Totp.DisableAsync(h.UserId, h.Password);

        (await h.BackupCodes.GetRemainingCountAsync(h.UserId)).Should().Be(0,
            "with no second factor left the login gate can never offer these codes; keeping them "
            + "would only suppress minting at the user's next enrolment");
    }

    [Fact]
    public async Task Revoking_the_last_passkey_while_totp_remains_keeps_the_backup_codes()
    {
        var h = CreateHarness();
        var enrollment = await h.Totp.BeginEnrollmentAsync(h.UserId);
        await ConfirmTotpAsync(h, enrollment);
        await SeedPasskeyAsync(h);
        var credential = await h.DbContext.UserWebAuthnCredentials.SingleAsync(c => c.UserId == h.UserId);

        await h.WebAuthn.RevokeCredentialAsync(h.UserId, credential.Id, h.Password);

        (await h.BackupCodes.GetRemainingCountAsync(h.UserId)).Should().Be(10,
            "the mirror of the TOTP case — the two factor-removal paths must agree");
    }

    [Fact]
    public async Task Revoking_the_only_passkey_of_a_passkey_only_account_clears_the_codes()
    {
        var h = CreateHarness();
        await SeedPasskeyAsync(h);
        await h.BackupCodes.EnsureCodesAsync(h.UserId);
        var credential = await h.DbContext.UserWebAuthnCredentials.SingleAsync(c => c.UserId == h.UserId);

        await h.WebAuthn.RevokeCredentialAsync(h.UserId, credential.Id, h.Password);

        (await h.BackupCodes.GetRemainingCountAsync(h.UserId)).Should().Be(0);
    }

    [Fact]
    public async Task A_passkey_only_account_can_complete_2fa_with_a_backup_code()
    {
        var h = CreateHarness();
        await SeedPasskeyAsync(h);
        var codes = await h.BackupCodes.EnsureCodesAsync(h.UserId);

        var challengeToken = await h.Totp.CreateChallengeAsync(h.UserId, "password", TestBindingChallenge);
        var result = await h.Totp.VerifyForLoginAsync(challengeToken, TestVerifier, null, codes[0]);

        result.Should().NotBeNull();
        result.UserId.Should().Be(h.UserId.ToString(),
            "VerifyForLoginAsync accepts a backup code for an account with no confirmed "
            + "TOTP enrolment, which is the passkey-only case");
        (await h.BackupCodes.GetRemainingCountAsync(h.UserId)).Should().Be(9);
    }

    [Fact]
    public async Task A_passkey_only_account_still_refuses_an_unknown_backup_code()
    {
        var h = CreateHarness();
        await SeedPasskeyAsync(h);
        await h.BackupCodes.EnsureCodesAsync(h.UserId);

        var challengeToken = await h.Totp.CreateChallengeAsync(h.UserId, "password", TestBindingChallenge);
        var act = async () => await h.Totp.VerifyForLoginAsync(challengeToken, TestVerifier, null, "ZZZZZ-ZZZZZ");

        await act.Should().ThrowAsync<TotpBackupCodeInvalidException>(
            "loosening the enrolment gate must not loosen the code check itself");
    }

    [Fact]
    public async Task A_totp_code_is_still_refused_when_the_account_has_no_enrolment()
    {
        var h = CreateHarness();
        await SeedPasskeyAsync(h);

        var challengeToken = await h.Totp.CreateChallengeAsync(h.UserId, "password", TestBindingChallenge);
        var act = async () => await h.Totp.VerifyForLoginAsync(challengeToken, TestVerifier, "123456", null);

        await act.Should().ThrowAsync<TotpChallengeExpiredException>(
            "the enrolment gate still guards the TOTP branch, which is the only branch that reads "
            + "the secret — narrowing it must not have opened the branch that needs it");
    }

    [Fact]
    public async Task Status_reports_remaining_codes_for_an_account_with_no_totp_enrolment()
    {
        var h = CreateHarness();
        await SeedPasskeyAsync(h);
        await h.BackupCodes.EnsureCodesAsync(h.UserId);

        var status = await h.Totp.GetStatusAsync(h.UserId);

        status.Enrolled.Should().BeFalse();
        status.RemainingBackupCodes.Should().Be(10,
            "reporting 0 here would tell a passkey-only user they have no recovery path when they do");
    }
}
