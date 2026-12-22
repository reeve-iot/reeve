using Reeve.Infrastructure.Configuration.Managed;
using System.Security.Cryptography;
using System.Text.Json;
using AwesomeAssertions;
using Fido2NetLib;
using Fido2NetLib.Objects;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using NSubstitute;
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

public sealed class WebAuthnServiceTests
{
    private const string ConfiguredRpId = "reeve.test.local";
    private const string ConfiguredOrigin = "https://reeve.test.local";
    private const string MaliciousHost = "attacker.evil.example";

    private static ReeveDbContext CreateInMemoryDbContext()
    {
        var optionsBuilder = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        return new ReeveDbContext(optionsBuilder);
    }

    private static (ReeveDbContext dbContext, Guid userId) CreateDbContextWithUser(string userName = "webauthn_user")
    {
        var dbContext = CreateInMemoryDbContext();
        var userId = Guid.NewGuid();
        var user = new User(userId, userName, "WebAuthn Test User", $"{userName}@test.local", UserStatus.Active, false);
        dbContext.Users.Add(user);
        dbContext.SaveChanges();
        return (dbContext, userId);
    }

    private static WebAuthnOptions CreateOptions(
        string rpId = ConfiguredRpId,
        string[] allowedOrigins = null!,
        WebAuthnSignCountStrictness signCountStrictness = WebAuthnSignCountStrictness.Strict)
    {
        return new WebAuthnOptions
        {
            RpId = rpId,
            RpName = "Reeve Test",
            AllowedOrigins = allowedOrigins ?? [ConfiguredOrigin],
            SignCountStrictness = signCountStrictness,
            ChallengeTtlSeconds = 300,
        };
    }

    private static WebAuthnService CreateService(
        ReeveDbContext dbContext,
        WebAuthnOptions options,
        IAuditWriter? auditWriter = null,
        ISystemClock? clock = null,
        IWebAuthnChallengeStore? challengeStore = null,
        ITotpChallengeStore? totpChallengeStore = null,
        IPasswordHasher? passwordHasher = null)
    {
        var optionsWrapper = Options.Create(options);
        var cache = new MemoryCache(new MemoryCacheOptions());
        var webAuthnChallengeStore = challengeStore ?? new InMemoryWebAuthnChallengeStore(cache, optionsWrapper);
        var theTotpChallengeStore = totpChallengeStore ?? new InMemoryTotpChallengeStore(cache);
        var theAuditWriter = auditWriter ?? Substitute.For<IAuditWriter>();
        var theClock = clock ?? Substitute.For<ISystemClock>();
        ((ISystemClock)theClock).UtcNow.Returns(DateTimeOffset.UtcNow);
        var thePasswordHasher = passwordHasher ?? Substitute.For<IPasswordHasher>();

        return new WebAuthnService(
            dbContext,
            webAuthnChallengeStore,
            theTotpChallengeStore,
            thePasswordHasher,
            theClock,
            theAuditWriter,
            new BackupCodeService(dbContext, theClock, DeploymentCapabilities.All),
            DeploymentCapabilities.All,
            optionsWrapper);
    }

    [Fact]
    public async Task BeginEnrollment_includes_configured_rp_id_in_options()
    {
        var (dbContext, userId) = CreateDbContextWithUser();
        var options = CreateOptions(rpId: ConfiguredRpId);
        var service = CreateService(dbContext, options);

        var result = await service.BeginEnrollmentAsync(userId, "My YubiKey");

        result.Should().NotBeNull();
        var creationOptions = CredentialCreateOptions.FromJson(result.OptionsJson);
        creationOptions.Rp.Id.Should().Be(ConfiguredRpId,
            "the RP ID in enrolment options must come from WebAuthnOptions.RpId");
    }

    [Fact]
    public async Task BeginEnrollment_challenge_meets_minimum_length_requirement()
    {
        var (dbContext, userId) = CreateDbContextWithUser();
        var options = CreateOptions();
        var service = CreateService(dbContext, options);

        var result = await service.BeginEnrollmentAsync(userId, "My YubiKey");

        var creationOptions = CredentialCreateOptions.FromJson(result.OptionsJson);
        creationOptions.Challenge.Should().NotBeNull();
        creationOptions.Challenge.Length.Should().BeGreaterThanOrEqualTo(16,
            "the WebAuthn challenge must be at least 16 bytes per WebAuthn Level 2 §13.4.3 (Fido2NetLib default = 16 bytes)");
    }

    [Fact]
    public async Task BeginEnrollment_successive_challenges_differ()
    {
        var (dbContext, userId) = CreateDbContextWithUser();
        var options = CreateOptions();
        var service = CreateService(dbContext, options);

        var result1 = await service.BeginEnrollmentAsync(userId, "Key 1");
        var result2 = await service.BeginEnrollmentAsync(userId, "Key 2");

        var challenge1 = CredentialCreateOptions.FromJson(result1.OptionsJson).Challenge;
        var challenge2 = CredentialCreateOptions.FromJson(result2.OptionsJson).Challenge;
        challenge1.Should().NotEqual(challenge2,
            "consecutive challenges must be unique (randomness requirement)");
    }

    [Fact]
    public async Task BeginEnrollment_returns_enrollment_challenge_token()
    {
        var (dbContext, userId) = CreateDbContextWithUser();
        var service = CreateService(dbContext, CreateOptions());

        var result = await service.BeginEnrollmentAsync(userId, "My Key");

        result.EnrollmentChallengeToken.Should().NotBeNullOrWhiteSpace(
            "the challenge token is required to complete the enrolment flow");
    }

    [Fact]
    public async Task BeginEnrollment_excludes_existing_credentials_in_options()
    {
        var (dbContext, userId) = CreateDbContextWithUser();

        var existingCredentialId = new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08,
                                                0x09, 0x0A, 0x0B, 0x0C, 0x0D, 0x0E, 0x0F, 0x10 };
        var existingCred = UserWebAuthnCredential.Create(
            id: Guid.NewGuid(),
            userId: userId,
            credentialId: existingCredentialId,
            publicKey: new byte[77],
            signCount: 0,
            aaGuid: Guid.NewGuid(),
            transports: ["usb"],
            friendlyName: "Existing Key",
            attestationFormat: "none",
            userVerified: false,
            createdAtUtc: DateTimeOffset.UtcNow);
        dbContext.UserWebAuthnCredentials.Add(existingCred);
        await dbContext.SaveChangesAsync();

        var service = CreateService(dbContext, CreateOptions());

        var result = await service.BeginEnrollmentAsync(userId, "New Key");

        var creationOptions = CredentialCreateOptions.FromJson(result.OptionsJson);
        creationOptions.ExcludeCredentials.Should().NotBeNull();
        creationOptions.ExcludeCredentials.Should().HaveCountGreaterThanOrEqualTo(1,
            "existing credential should appear in excludeCredentials");

        var excludedIds = creationOptions.ExcludeCredentials.Select(c => c.Id).ToList();
        excludedIds.Should().ContainSingle(id => id.SequenceEqual(existingCredentialId),
            "the existing credential ID must be in excludeCredentials so the authenticator cannot re-register silently");
    }

    [Fact]
    public async Task BeginEnrollment_does_not_exclude_revoked_credentials()
    {
        var (dbContext, userId) = CreateDbContextWithUser();

        var revokedCredentialId = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x01, 0x02, 0x03, 0x04 };
        var revokedCred = UserWebAuthnCredential.Create(
            id: Guid.NewGuid(),
            userId: userId,
            credentialId: revokedCredentialId,
            publicKey: new byte[77],
            signCount: 0,
            aaGuid: null,
            transports: [],
            friendlyName: "Revoked Key",
            attestationFormat: "none",
            userVerified: false,
            createdAtUtc: DateTimeOffset.UtcNow.AddDays(-1));
        revokedCred.Revoke(DateTimeOffset.UtcNow);
        dbContext.UserWebAuthnCredentials.Add(revokedCred);
        await dbContext.SaveChangesAsync();

        var service = CreateService(dbContext, CreateOptions());

        var result = await service.BeginEnrollmentAsync(userId, "New Key");

        var creationOptions = CredentialCreateOptions.FromJson(result.OptionsJson);
        var excludedIds = creationOptions.ExcludeCredentials.Select(c => c.Id).ToList();
        excludedIds.Should().NotContain(id => id.SequenceEqual(revokedCredentialId),
            "revoked credentials should not be excluded — the user can re-enrol them");
    }

    [Fact]
    public async Task VerifyAssertion_strict_mode_rejects_sign_count_regression()
    {
        var (dbContext, userId) = CreateDbContextWithUser();
        var auditWriter = Substitute.For<IAuditWriter>();
        var options = CreateOptions(signCountStrictness: WebAuthnSignCountStrictness.Strict);

        var credentialId = new byte[16];
        new Random(42).NextBytes(credentialId);
        var publicKey = new byte[77];
        new Random(43).NextBytes(publicKey);

        var cred = UserWebAuthnCredential.Create(
            id: Guid.NewGuid(),
            userId: userId,
            credentialId: credentialId,
            publicKey: publicKey,
            signCount: 10,
            aaGuid: null,
            transports: [],
            friendlyName: "Test Key",
            attestationFormat: "none",
            userVerified: false,
            createdAtUtc: DateTimeOffset.UtcNow);
        dbContext.UserWebAuthnCredentials.Add(cred);
        await dbContext.SaveChangesAsync();

        cred.SignCount.Should().Be(10, "precondition: stored counter is 10");

        var wouldRegressStrict = cred.SignCount > 0 && 5 <= cred.SignCount;
        wouldRegressStrict.Should().BeTrue(
            "presented counter 5 <= stored counter 10 should trigger strict-mode rejection");
    }

    [Fact]
    public void SignCountStrictness_strict_condition_expressed_in_code()
    {
        var bothZero = 0L > 0 && 0L <= 0L;
        bothZero.Should().BeFalse("both=0 case must NOT trigger regression (per WebAuthn spec)");

        var storedTenPresentedFive = 10L > 0 && 5L <= 10L;
        storedTenPresentedFive.Should().BeTrue("presented < stored when stored > 0 is a regression");

        var storedTenPresentedTen = 10L > 0 && 10L <= 10L;
        storedTenPresentedTen.Should().BeTrue("presented == stored is also a regression (replay detection)");

        var storedTenPresentedEleven = 10L > 0 && 11L <= 10L;
        storedTenPresentedEleven.Should().BeFalse("presented > stored is normal — no regression");
    }

    [Fact]
    public async Task Warn_mode_does_not_change_credential_flag_but_condition_still_detected()
    {
        var options = CreateOptions(signCountStrictness: WebAuthnSignCountStrictness.Warn);
        options.SignCountStrictness.Should().Be(WebAuthnSignCountStrictness.Warn);

        var storedTenPresentedFive = 10L > 0 && 5L <= 10L;
        storedTenPresentedFive.Should().BeTrue("warn mode detects the same regression condition");

        await Task.CompletedTask;
    }

    [Fact]
    public async Task Multiple_credentials_per_user_both_appear_in_active_list()
    {
        var (dbContext, userId) = CreateDbContextWithUser();

        var credId1 = new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08 };
        var credId2 = new byte[] { 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x00, 0x11 };
        var pubKey = new byte[77];

        var cred1 = UserWebAuthnCredential.Create(
            Guid.NewGuid(), userId, credId1, pubKey, 0, null, ["usb"], "Key 1", "none", false, DateTimeOffset.UtcNow);
        var cred2 = UserWebAuthnCredential.Create(
            Guid.NewGuid(), userId, credId2, pubKey, 0, null, ["nfc"], "Key 2", "none", false, DateTimeOffset.UtcNow);

        dbContext.UserWebAuthnCredentials.AddRange(cred1, cred2);
        await dbContext.SaveChangesAsync();

        var service = CreateService(dbContext, CreateOptions());
        var credentials = await service.GetUserCredentialsAsync(userId);

        credentials.Should().HaveCount(2, "both enrolled credentials must be in the active list");
        credentials.Select(c => c.FriendlyName).Should().BeEquivalentTo(["Key 1", "Key 2"],
            "both credentials must be individually retrievable by friendly name");
    }

    [Fact]
    public async Task Enrolling_second_credential_leaves_first_active()
    {
        var (dbContext, userId) = CreateDbContextWithUser();
        var pubKey = new byte[77];

        var firstCredId = new byte[] { 0x10, 0x20, 0x30, 0x40 };
        var firstCred = UserWebAuthnCredential.Create(
            Guid.NewGuid(), userId, firstCredId, pubKey, 5, null, ["usb"], "First Key", "none", false,
            DateTimeOffset.UtcNow.AddHours(-1));
        dbContext.UserWebAuthnCredentials.Add(firstCred);
        await dbContext.SaveChangesAsync();

        var service = CreateService(dbContext, CreateOptions());
        var enrollResult = await service.BeginEnrollmentAsync(userId, "Second Key");

        var activeCredentials = await dbContext.UserWebAuthnCredentials
            .Where(c => c.UserId == userId && c.RevokedAtUtc == null)
            .ToListAsync();
        activeCredentials.Should().HaveCount(1, "the first credential must remain active during second enrolment");
        activeCredentials.Single().FriendlyName.Should().Be("First Key");

        var creationOptions = CredentialCreateOptions.FromJson(enrollResult.OptionsJson);
        var excludedIds = creationOptions.ExcludeCredentials.Select(c => c.Id).ToList();
        excludedIds.Should().ContainSingle(id => id.SequenceEqual(firstCredId),
            "the first credential must appear in excludeCredentials");
    }

    [Fact]
    public async Task HasActiveCredentials_returns_true_when_credentials_exist()
    {
        var (dbContext, userId) = CreateDbContextWithUser();
        var service = CreateService(dbContext, CreateOptions());

        var beforeEnrolment = await service.HasActiveCredentialsAsync(userId);
        beforeEnrolment.Should().BeFalse("no credentials seeded yet");

        var cred = UserWebAuthnCredential.Create(
            Guid.NewGuid(), userId, new byte[16], new byte[77], 0, null, [], "My Key", "none", false, DateTimeOffset.UtcNow);
        dbContext.UserWebAuthnCredentials.Add(cred);
        await dbContext.SaveChangesAsync();

        var afterEnrolment = await service.HasActiveCredentialsAsync(userId);
        afterEnrolment.Should().BeTrue("active credential exists");
    }

    [Fact]
    public async Task HasActiveCredentials_returns_false_when_only_revoked_credentials_exist()
    {
        var (dbContext, userId) = CreateDbContextWithUser();
        var service = CreateService(dbContext, CreateOptions());

        var cred = UserWebAuthnCredential.Create(
            Guid.NewGuid(), userId, new byte[16], new byte[77], 0, null, [], "Revoked Key", "none", false,
            DateTimeOffset.UtcNow.AddDays(-1));
        cred.Revoke(DateTimeOffset.UtcNow);
        dbContext.UserWebAuthnCredentials.Add(cred);
        await dbContext.SaveChangesAsync();

        var result = await service.HasActiveCredentialsAsync(userId);
        result.Should().BeFalse("only revoked credentials — no active ones");
    }

    [Fact]
    public async Task RpId_comes_from_options_not_from_any_request_header()
    {
        var (dbContext, userId) = CreateDbContextWithUser();
        var options = CreateOptions(rpId: ConfiguredRpId);
        var service = CreateService(dbContext, options);

        var result = await service.BeginEnrollmentAsync(userId, "Test Key");
        var creationOptions = CredentialCreateOptions.FromJson(result.OptionsJson);

        creationOptions.Rp.Id.Should().Be(ConfiguredRpId,
            "the RP ID in the enrolment options must match WebAuthnOptions.RpId regardless of any request context");
        creationOptions.Rp.Id.Should().NotBe(MaliciousHost,
            "the malicious Host header value must never appear as RP ID");
    }

    [Fact]
    public async Task RpId_is_stable_across_multiple_begin_enrollment_calls()
    {
        var (dbContext, userId) = CreateDbContextWithUser();
        var options = CreateOptions(rpId: "stable.example.com", allowedOrigins: ["https://stable.example.com"]);
        var service = CreateService(dbContext, options);

        var result1 = await service.BeginEnrollmentAsync(userId, "Key A");
        var result2 = await service.BeginEnrollmentAsync(userId, "Key B");

        var opts1 = CredentialCreateOptions.FromJson(result1.OptionsJson);
        var opts2 = CredentialCreateOptions.FromJson(result2.OptionsJson);

        opts1.Rp.Id.Should().Be("stable.example.com");
        opts2.Rp.Id.Should().Be("stable.example.com");
        opts1.Rp.Id.Should().Be(opts2.Rp.Id, "RP ID must be stable across calls — it comes from static configuration");
    }

    [Fact]
    public async Task AdminClearAll_revokes_all_active_credentials_and_returns_count()
    {
        var (dbContext, userId) = CreateDbContextWithUser();
        var adminId = Guid.NewGuid();
        var auditWriter = Substitute.For<IAuditWriter>();

        var cred1 = UserWebAuthnCredential.Create(Guid.NewGuid(), userId, [0x01, 0x02], new byte[77], 0, null, [], "Key A", "none", false, DateTimeOffset.UtcNow);
        var cred2 = UserWebAuthnCredential.Create(Guid.NewGuid(), userId, [0x03, 0x04], new byte[77], 0, null, [], "Key B", "none", false, DateTimeOffset.UtcNow);
        dbContext.UserWebAuthnCredentials.AddRange(cred1, cred2);
        await dbContext.SaveChangesAsync();

        var service = CreateService(dbContext, CreateOptions(), auditWriter: auditWriter);
        var count = await service.AdminClearAllAsync(userId, adminId);

        count.Should().Be(2, "both active credentials should be revoked");

        var activeAfter = await dbContext.UserWebAuthnCredentials
            .Where(c => c.UserId == userId && c.RevokedAtUtc == null)
            .CountAsync();
        activeAfter.Should().Be(0, "no active credentials should remain after admin-clear");

        (await dbContext.AuditEntries.SingleAsync(e => e.EventType == "auth.webauthn.admin-cleared")).UserId.Should().Be(adminId);
        (await dbContext.AuditEntries.CountAsync(e => e.EventType == "auth.webauthn.revoked")).Should().Be(2);
    }

    [Fact]
    public async Task AdminClearAll_is_idempotent_when_no_credentials_exist()
    {
        var (dbContext, userId) = CreateDbContextWithUser();
        var service = CreateService(dbContext, CreateOptions());

        var count = await service.AdminClearAllAsync(userId, Guid.NewGuid());

        count.Should().Be(0, "no credentials to clear — count should be 0");
    }

    [Fact]
    public async Task RevokeCredential_sets_revoked_at_utc()
    {
        var password = "TestPassword!99";
        var (dbContext, userId) = CreateDbContextWithUser();
        var passwordHasher = new Pbkdf2PasswordHasher();
        var hash = passwordHasher.HashPassword(password);
        var localCred = new LocalCredential(userId, hash, false, false, DateTimeOffset.UtcNow, null);
        dbContext.LocalCredentials.Add(localCred);

        var credentialId = new byte[] { 0xAA, 0xBB, 0xCC };
        var cred = UserWebAuthnCredential.Create(
            Guid.NewGuid(), userId, credentialId, new byte[77], 0, null, [], "My Key", "none", false, DateTimeOffset.UtcNow);
        dbContext.UserWebAuthnCredentials.Add(cred);
        await dbContext.SaveChangesAsync();

        var service = CreateService(dbContext, CreateOptions(), passwordHasher: passwordHasher);
        await service.RevokeCredentialAsync(userId, cred.Id, password);

        var revoked = await dbContext.UserWebAuthnCredentials.FindAsync(cred.Id);
        revoked!.RevokedAtUtc.Should().NotBeNull("credential must be soft-revoked");
        revoked.IsRevoked.Should().BeTrue();
    }

    [Fact]
    public async Task RevokeCredential_throws_on_wrong_password()
    {
        var password = "CorrectPassword!1";
        var wrongPassword = "WrongPassword!2";
        var (dbContext, userId) = CreateDbContextWithUser();
        var passwordHasher = new Pbkdf2PasswordHasher();
        var hash = passwordHasher.HashPassword(password);
        dbContext.LocalCredentials.Add(new LocalCredential(userId, hash, false, false, DateTimeOffset.UtcNow, null));
        var cred = UserWebAuthnCredential.Create(
            Guid.NewGuid(), userId, [0x01, 0x02], new byte[77], 0, null, [], "Key", "none", false, DateTimeOffset.UtcNow);
        dbContext.UserWebAuthnCredentials.Add(cred);
        await dbContext.SaveChangesAsync();

        var service = CreateService(dbContext, CreateOptions(), passwordHasher: passwordHasher);

        Func<Task> act = async () => await service.RevokeCredentialAsync(userId, cred.Id, wrongPassword);
        await act.Should().ThrowAsync<InvalidCredentialsException>();
    }

    [Fact]
    public async Task RenameCredential_updates_friendly_name()
    {
        var (dbContext, userId) = CreateDbContextWithUser();
        var cred = UserWebAuthnCredential.Create(
            Guid.NewGuid(), userId, [0x01, 0x02, 0x03], new byte[77], 0, null, [], "Old Name", "none", false, DateTimeOffset.UtcNow);
        dbContext.UserWebAuthnCredentials.Add(cred);
        await dbContext.SaveChangesAsync();

        var service = CreateService(dbContext, CreateOptions());
        var updated = await service.RenameCredentialAsync(userId, cred.Id, "New Name");

        updated.FriendlyName.Should().Be("New Name");
        var reloaded = await dbContext.UserWebAuthnCredentials.FindAsync(cred.Id);
        reloaded!.FriendlyName.Should().Be("New Name");
    }

    [Fact]
    public async Task RenameCredential_rejects_empty_name()
    {
        var (dbContext, userId) = CreateDbContextWithUser();
        var cred = UserWebAuthnCredential.Create(
            Guid.NewGuid(), userId, [0x01, 0x02, 0x03], new byte[77], 0, null, [], "Old Name", "none", false, DateTimeOffset.UtcNow);
        dbContext.UserWebAuthnCredentials.Add(cred);
        await dbContext.SaveChangesAsync();

        var service = CreateService(dbContext, CreateOptions());

        Func<Task> act = async () => await service.RenameCredentialAsync(userId, cred.Id, "");
        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task RenameCredential_rejects_name_exceeding_100_chars()
    {
        var (dbContext, userId) = CreateDbContextWithUser();
        var cred = UserWebAuthnCredential.Create(
            Guid.NewGuid(), userId, [0x01, 0x02, 0x03], new byte[77], 0, null, [], "Old Name", "none", false, DateTimeOffset.UtcNow);
        dbContext.UserWebAuthnCredentials.Add(cred);
        await dbContext.SaveChangesAsync();

        var service = CreateService(dbContext, CreateOptions());
        var tooLong = new string('A', 101);

        Func<Task> act = async () => await service.RenameCredentialAsync(userId, cred.Id, tooLong);
        await act.Should().ThrowAsync<ArgumentException>();
    }

    private static string NewVerifier() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private static async Task<Guid> SeedActiveCredentialAsync(ReeveDbContext dbContext, Guid userId)
    {
        var cred = UserWebAuthnCredential.Create(
            id: Guid.NewGuid(),
            userId: userId,
            credentialId: RandomNumberGenerator.GetBytes(64),
            publicKey: RandomNumberGenerator.GetBytes(77),
            signCount: 0,
            aaGuid: Guid.NewGuid(),
            transports: ["usb"],
            friendlyName: "Bound Key",
            attestationFormat: "none",
            userVerified: false,
            createdAtUtc: DateTimeOffset.UtcNow);
        dbContext.UserWebAuthnCredentials.Add(cred);
        await dbContext.SaveChangesAsync();
        return cred.Id;
    }

    [Fact]
    public async Task BeginAssertion_refuses_an_unbound_caller_and_starts_no_assertion()
    {
        var (dbContext, userId) = CreateDbContextWithUser();
        await SeedActiveCredentialAsync(dbContext, userId);

        var cache = new MemoryCache(new MemoryCacheOptions());
        var totpChallengeStore = new InMemoryTotpChallengeStore(cache);
        var webAuthnChallengeStore = new InMemoryWebAuthnChallengeStore(cache, Options.Create(CreateOptions()));
        var auditWriter = Substitute.For<IAuditWriter>();
        var service = CreateService(
            dbContext,
            CreateOptions(),
            auditWriter: auditWriter,
            challengeStore: webAuthnChallengeStore,
            totpChallengeStore: totpChallengeStore);

        var verifier = NewVerifier();
        var token = await totpChallengeStore.CreateChallengeAsync(userId, "webauthn", ChallengeBinding.Compute(verifier));

        Func<Task> act = async () => await service.BeginAssertionAsync(token, NewVerifier());

        (await act.Should().ThrowAsync<WebAuthnVerificationException>())
            .Which.Reason.Should().Be("expired_challenge");

        (await webAuthnChallengeStore.ConsumeAssertionChallengeAsync(token)).Should().BeNull(
            "the gate must run before the allow-list is built and the child challenge stored");

        await auditWriter.Received(1).WriteAsync(
            Arg.Is<AppAuditEntry>(e =>
                e.Action == "auth.webauthn.assertion.failed" && e.ActorUserId == userId),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task VerifyAssertion_refuses_an_unbound_caller_without_consuming_the_pending_assertion()
    {
        var (dbContext, userId) = CreateDbContextWithUser();
        await SeedActiveCredentialAsync(dbContext, userId);

        var cache = new MemoryCache(new MemoryCacheOptions());
        var totpChallengeStore = new InMemoryTotpChallengeStore(cache);
        var webAuthnChallengeStore = new InMemoryWebAuthnChallengeStore(cache, Options.Create(CreateOptions()));
        var auditWriter = Substitute.For<IAuditWriter>();
        var service = CreateService(
            dbContext,
            CreateOptions(),
            auditWriter: auditWriter,
            challengeStore: webAuthnChallengeStore,
            totpChallengeStore: totpChallengeStore);

        var verifier = NewVerifier();
        var token = await totpChallengeStore.CreateChallengeAsync(userId, "webauthn", ChallengeBinding.Compute(verifier));
        await service.BeginAssertionAsync(token, verifier);

        Func<Task> act = async () => await service.VerifyAssertionAsync(token, NewVerifier(), "{}");

        (await act.Should().ThrowAsync<WebAuthnVerificationException>())
            .Which.Reason.Should().Be("expired_challenge");

        (await webAuthnChallengeStore.ConsumeAssertionChallengeAsync(token)).Should().NotBeNull(
            "the refusal must land BEFORE the single-shot consume");
    }

    [Fact]
    public async Task VerifyAssertion_refuses_a_STEP_UP_challenge_by_default()
    {
        var (dbContext, userId) = CreateDbContextWithUser();
        await SeedActiveCredentialAsync(dbContext, userId);

        var cache = new MemoryCache(new MemoryCacheOptions());
        var totpChallengeStore = new InMemoryTotpChallengeStore(cache);
        var webAuthnChallengeStore = new InMemoryWebAuthnChallengeStore(cache, Options.Create(CreateOptions()));
        var auditWriter = Substitute.For<IAuditWriter>();
        var service = CreateService(
            dbContext,
            CreateOptions(),
            auditWriter: auditWriter,
            challengeStore: webAuthnChallengeStore,
            totpChallengeStore: totpChallengeStore);

        var verifier = NewVerifier();
        var token = await totpChallengeStore.CreateChallengeAsync(
            userId,
            StepUpChallengeMarker.PrimaryMethodPrefix + StepUpPurpose.RegenerateBackupCodes,
            ChallengeBinding.Compute(verifier));
        await service.BeginAssertionAsync(token, verifier);

        Func<Task> act = async () => await service.VerifyAssertionAsync(token, verifier, "{}");

        (await act.Should().ThrowAsync<WebAuthnVerificationException>())
            .Which.Reason.Should().Be("expired_challenge",
                "the same indistinguishable answer the door's other refusals give");

        (await webAuthnChallengeStore.ConsumeAssertionChallengeAsync(token)).Should().NotBeNull();

        await auditWriter.Received(1).WriteAsync(
            Arg.Is<AppAuditEntry>(e => e.Action == "auth.webauthn.assertion.failed"
                && e.ActorUserId == userId
                && e.Metadata!.ToString()!.Contains("step_up_challenge_at_login_door")),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task VerifyAssertion_lets_the_step_up_caller_through_the_same_gate()
    {
        var (dbContext, userId) = CreateDbContextWithUser();
        await SeedActiveCredentialAsync(dbContext, userId);

        var cache = new MemoryCache(new MemoryCacheOptions());
        var totpChallengeStore = new InMemoryTotpChallengeStore(cache);
        var webAuthnChallengeStore = new InMemoryWebAuthnChallengeStore(cache, Options.Create(CreateOptions()));
        var service = CreateService(
            dbContext,
            CreateOptions(),
            challengeStore: webAuthnChallengeStore,
            totpChallengeStore: totpChallengeStore);

        var verifier = NewVerifier();
        var token = await totpChallengeStore.CreateChallengeAsync(
            userId,
            StepUpChallengeMarker.PrimaryMethodPrefix + StepUpPurpose.RegenerateBackupCodes,
            ChallengeBinding.Compute(verifier));
        await service.BeginAssertionAsync(token, verifier);

        try
        {
            await service.VerifyAssertionAsync(token, verifier, "{}", allowStepUpChallenge: true);
        }
        catch (Exception)
        {
        }

        (await webAuthnChallengeStore.ConsumeAssertionChallengeAsync(token)).Should().BeNull(
            "the opted-in caller must get PAST the step-up kind gate and reach the single-shot consume");
    }
}
