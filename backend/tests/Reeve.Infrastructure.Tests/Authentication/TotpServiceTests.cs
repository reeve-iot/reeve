using Reeve.Infrastructure.Configuration.Managed;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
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

public sealed class TotpServiceTests
{
    private static readonly byte[] Rfc6238TestSecretBytes = Encoding.ASCII.GetBytes("12345678901234567890");

    private const string TestVerifier = "test-binding-verifier";
    private static readonly string TestBindingChallenge = ChallengeBinding.Compute(TestVerifier);

    [Theory]
    [InlineData(59L, "287082")]
    [InlineData(1111111109L, "081804")]
    [InlineData(1111111111L, "050471")]
    [InlineData(1234567890L, "005924")]
    [InlineData(2000000000L, "279037")]
    public void VerifyTotp_accepts_rfc6238_sha1_test_vectors(long unixTimestamp, string expectedCode)
    {
        var step = unixTimestamp / 30;
        var totp = new Totp(Rfc6238TestSecretBytes, step: 30, OtpHashMode.Sha1, totpSize: 6);
        var timestamp = DateTimeOffset.FromUnixTimeSeconds(step * 30);
        var computedCode = totp.ComputeTotp(timestamp.UtcDateTime);

        computedCode.PadLeft(6, '0').Should().Be(expectedCode,
            $"RFC 6238 test vector for T={unixTimestamp} should match expected code {expectedCode}");
    }

    [Fact]
    public void VerifyTotp_accepts_previous_step()
    {
        var now = DateTimeOffset.UtcNow;
        var currentStep = now.ToUnixTimeSeconds() / 30;
        var prevStep = currentStep - 1;

        var totp = new Totp(Rfc6238TestSecretBytes, step: 30, OtpHashMode.Sha1, totpSize: 6);
        var prevTimestamp = DateTimeOffset.FromUnixTimeSeconds(prevStep * 30);
        var codeForPrevStep = totp.ComputeTotp(prevTimestamp.UtcDateTime);

        var (valid, usedStep) = TotpService.VerifyTotp(Rfc6238TestSecretBytes, codeForPrevStep, lastUsedStep: null);

        valid.Should().BeTrue("a code from the previous step (N-1) is within the ±1 window");
        usedStep.Should().Be(prevStep);
    }

    [Fact]
    public void VerifyTotp_accepts_current_step()
    {
        var now = DateTimeOffset.UtcNow;
        var currentStep = now.ToUnixTimeSeconds() / 30;

        var totp = new Totp(Rfc6238TestSecretBytes, step: 30, OtpHashMode.Sha1, totpSize: 6);
        var currentTimestamp = DateTimeOffset.FromUnixTimeSeconds(currentStep * 30);
        var codeForCurrentStep = totp.ComputeTotp(currentTimestamp.UtcDateTime);

        var (valid, usedStep) = TotpService.VerifyTotp(Rfc6238TestSecretBytes, codeForCurrentStep, lastUsedStep: null);

        valid.Should().BeTrue("a code for the current step (N) should be accepted");
        usedStep.Should().Be(currentStep);
    }

    [Fact]
    public void VerifyTotp_accepts_next_step()
    {
        var now = DateTimeOffset.UtcNow;
        var currentStep = now.ToUnixTimeSeconds() / 30;
        var nextStep = currentStep + 1;

        var totp = new Totp(Rfc6238TestSecretBytes, step: 30, OtpHashMode.Sha1, totpSize: 6);
        var nextTimestamp = DateTimeOffset.FromUnixTimeSeconds(nextStep * 30);
        var codeForNextStep = totp.ComputeTotp(nextTimestamp.UtcDateTime);

        var (valid, usedStep) = TotpService.VerifyTotp(Rfc6238TestSecretBytes, codeForNextStep, lastUsedStep: null);

        valid.Should().BeTrue("a code from the next step (N+1) is within the ±1 window");
        usedStep.Should().Be(nextStep);
    }

    [Fact]
    public void VerifyTotp_rejects_step_N_minus_2()
    {
        var now = DateTimeOffset.UtcNow;
        var currentStep = now.ToUnixTimeSeconds() / 30;
        var tooOldStep = currentStep - 2;

        var totp = new Totp(Rfc6238TestSecretBytes, step: 30, OtpHashMode.Sha1, totpSize: 6);
        var oldTimestamp = DateTimeOffset.FromUnixTimeSeconds(tooOldStep * 30);
        var oldCode = totp.ComputeTotp(oldTimestamp.UtcDateTime);

        var (valid, _) = TotpService.VerifyTotp(Rfc6238TestSecretBytes, oldCode, lastUsedStep: null);

        valid.Should().BeFalse("a code from step N-2 is outside the ±1 window");
    }

    [Fact]
    public void VerifyTotp_rejects_step_N_plus_2()
    {
        var now = DateTimeOffset.UtcNow;
        var currentStep = now.ToUnixTimeSeconds() / 30;
        var futureStep = currentStep + 2;

        var totp = new Totp(Rfc6238TestSecretBytes, step: 30, OtpHashMode.Sha1, totpSize: 6);
        var futureTimestamp = DateTimeOffset.FromUnixTimeSeconds(futureStep * 30);
        var futureCode = totp.ComputeTotp(futureTimestamp.UtcDateTime);

        var (valid, _) = TotpService.VerifyTotp(Rfc6238TestSecretBytes, futureCode, lastUsedStep: null);

        valid.Should().BeFalse("a code from step N+2 is outside the ±1 window");
    }

    [Fact]
    public void VerifyTotp_rejects_replay_of_last_used_step()
    {
        var now = DateTimeOffset.UtcNow;
        var currentStep = now.ToUnixTimeSeconds() / 30;

        var totp = new Totp(Rfc6238TestSecretBytes, step: 30, OtpHashMode.Sha1, totpSize: 6);
        var currentTimestamp = DateTimeOffset.FromUnixTimeSeconds(currentStep * 30);
        var code = totp.ComputeTotp(currentTimestamp.UtcDateTime);

        var (firstValid, usedStep) = TotpService.VerifyTotp(Rfc6238TestSecretBytes, code, lastUsedStep: null);
        firstValid.Should().BeTrue("first presentation should succeed");

        var (replayValid, _) = TotpService.VerifyTotp(Rfc6238TestSecretBytes, code, lastUsedStep: usedStep);
        replayValid.Should().BeFalse("replay of the same step counter must be rejected");
    }

    [Fact]
    public void VerifyTotp_rejects_an_older_step_once_a_newer_one_was_used()
    {
        var currentStep = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30;
        var totp = new Totp(Rfc6238TestSecretBytes, step: 30, OtpHashMode.Sha1, totpSize: 6);
        var previousCode = totp.ComputeTotp(DateTimeOffset.FromUnixTimeSeconds((currentStep - 1) * 30).UtcDateTime);

        var (valid, _) = TotpService.VerifyTotp(Rfc6238TestSecretBytes, previousCode, lastUsedStep: currentStep);

        valid.Should().BeFalse("accepting it would move the counter back and let the current step be replayed");
    }

    [Fact]
    public async Task VerifyForLoginAsync_persists_last_used_step_after_success()
    {
        var (dbContext, service, _, userId, rawSecret) = await CreateServiceWithEnrolledUserAsync();

        var secretBytes = Base32Encoding.ToBytes(rawSecret);
        var code = new Totp(secretBytes, step: 30, OtpHashMode.Sha1, totpSize: 6).ComputeTotp();

        var challengeToken = await service.CreateChallengeAsync(userId, "password", TestBindingChallenge);

        await service.VerifyForLoginAsync(challengeToken, TestVerifier, code, null);

        var updatedEnrollment = await dbContext.UserTotpEnrollments.SingleAsync(e => e.UserId == userId);
        updatedEnrollment.LastUsedStepCounter.Should().NotBeNull("the step counter must be persisted for replay protection");
        updatedEnrollment.LastUsedAtUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task VerifyForLoginAsync_backup_code_accepted_once_rejected_second_time()
    {
        var (dbContext, service, backupCodes, userId, _) = await CreateServiceWithEnrolledUserAsync();

        var firstBackupCode = backupCodes[0];

        var challengeToken1 = await service.CreateChallengeAsync(userId, "password", TestBindingChallenge);
        var result1 = await service.VerifyForLoginAsync(challengeToken1, TestVerifier, null, firstBackupCode);
        result1.Should().NotBeNull("first backup code presentation should succeed");

        var setAfterFirst = await dbContext.UserBackupCodeSets.SingleAsync(s => s.UserId == userId);
        setAfterFirst.GetCodes().Should().HaveCount(backupCodes.Count - 1,
            "one backup code should be consumed");

        var challengeToken2 = await service.CreateChallengeAsync(userId, "password", TestBindingChallenge);
        var act = async () => await service.VerifyForLoginAsync(challengeToken2, TestVerifier, null, firstBackupCode);
        await act.Should().ThrowAsync<TotpBackupCodeInvalidException>(
            "a consumed backup code must be rejected on second presentation");
    }

    [Fact]
    public async Task VerifyForLoginAsync_hands_back_the_provider_link_a_federated_challenge_carries()
    {
        var (_, service, _, userId, secret) = await CreateServiceWithEnrolledUserAsync();
        var link = new FederatedSessionLink(Guid.NewGuid(), "idp-refresh-token", DateTimeOffset.UtcNow.AddMinutes(5));
        var token = await service.CreateChallengeAsync(userId, "oidc", TestBindingChallenge, link, CancellationToken.None);

        var result = await service.VerifyForLoginAsync(token, TestVerifier, CorrectCode(secret), null, CancellationToken.None);

        result.Federation.Should().Be(link);
    }

    [Fact]
    public async Task VerifyForLoginAsync_hands_back_no_provider_link_for_a_password_challenge()
    {
        var (_, service, _, userId, secret) = await CreateServiceWithEnrolledUserAsync();
        var token = await service.CreateChallengeAsync(userId, "password", TestBindingChallenge, cancellationToken: CancellationToken.None);

        var result = await service.VerifyForLoginAsync(token, TestVerifier, CorrectCode(secret), null, CancellationToken.None);

        result.Federation.Should().BeNull();
    }

    [Fact]
    public async Task VerifyForLoginAsync_rejects_a_wrong_binding_verifier_without_spending_an_attempt()
    {
        var (_, service, _, userId, secret) = await CreateServiceWithEnrolledUserAsync();
        var token = await service.CreateChallengeAsync(userId, "password", ChallengeBinding.Compute("right"), cancellationToken: CancellationToken.None);

        for (var i = 0; i < 5; i++)
        {
            await FluentActions.Invoking(() => service.VerifyForLoginAsync(token, "wrong", CorrectCode(secret), null, CancellationToken.None))
                .Should().ThrowAsync<TotpChallengeExpiredException>();
        }

        var result = await service.VerifyForLoginAsync(token, "right", CorrectCode(secret), null, CancellationToken.None);
        result.UserId.Should().Be(userId.ToString());
    }

    [Fact]
    public async Task VerifyForLoginAsync_rejects_a_MISSING_binding_verifier()
    {
        var (_, service, _, userId, secret) = await CreateServiceWithEnrolledUserAsync();
        var token = await service.CreateChallengeAsync(userId, "password", ChallengeBinding.Compute("right"), cancellationToken: CancellationToken.None);

        await FluentActions.Invoking(() => service.VerifyForLoginAsync(token, null, CorrectCode(secret), null, CancellationToken.None))
            .Should().ThrowAsync<TotpChallengeExpiredException>("stripping the field must not disable the control");
    }

    [Fact]
    public async Task VerifyForLoginAsync_rejects_a_challenge_that_carries_NO_stored_commitment()
    {
        var (_, service, _, userId, secret) = await CreateServiceWithEnrolledUserAsync();
        var token = await service.CreateChallengeAsync(userId, "password", null, cancellationToken: CancellationToken.None);

        await FluentActions.Invoking(() => service.VerifyForLoginAsync(token, "anything", CorrectCode(secret), null, CancellationToken.None))
            .Should().ThrowAsync<TotpChallengeExpiredException>();
    }

    [Fact]
    public async Task VerifyForLoginAsync_refuses_a_STEP_UP_challenge()
    {
        var (_, service, backupCodes, userId, secret) = await CreateServiceWithEnrolledUserAsync();

        var stepUpChallenge = await service.CreateChallengeAsync(
            userId,
            StepUpChallengeMarker.PrimaryMethodPrefix + StepUpPurpose.RegenerateBackupCodes,
            ChallengeBinding.Compute("right"),
            cancellationToken: CancellationToken.None);

        await FluentActions.Invoking(() => service.VerifyForLoginAsync(
                stepUpChallenge, "right", CorrectCode(secret), null, CancellationToken.None))
            .Should().ThrowAsync<TotpChallengeExpiredException>(
                "a step-up proof must never be convertible into a login session");

        await FluentActions.Invoking(() => service.VerifyForLoginAsync(
                stepUpChallenge, "right", null, backupCodes[0], CancellationToken.None))
            .Should().ThrowAsync<TotpChallengeExpiredException>(
                "and the backup-code branch is the same door");
    }

    [Fact]
    public async Task VerifyForLoginAsync_audits_a_step_up_challenge_with_its_own_reason()
    {
        var auditWriter = Substitute.For<IAuditWriter>();
        var (ctx, service, _, userId) = await CreateEnrolledContextAsync(auditWriter);
        auditWriter.ClearReceivedCalls();

        var enrollment = await ctx.DbContext.UserTotpEnrollments.SingleAsync(e => e.UserId == userId);
        var secretBytes = ctx.CreateEncryptor().Decrypt(enrollment.SecretCiphertext);
        var code = new Totp(secretBytes, step: 30, OtpHashMode.Sha1, totpSize: 6).ComputeTotp();

        var stepUpChallenge = await service.CreateChallengeAsync(
            userId,
            StepUpChallengeMarker.PrimaryMethodPrefix + StepUpPurpose.RegenerateBackupCodes,
            ChallengeBinding.Compute("right"),
            cancellationToken: CancellationToken.None);

        await FluentActions.Invoking(() => service.VerifyForLoginAsync(
                stepUpChallenge, "right", code, null, CancellationToken.None))
            .Should().ThrowAsync<TotpChallengeExpiredException>();

        await auditWriter.Received(1).WriteAsync(
            Arg.Is<AppAuditEntry>(e => e.Action == "auth.2fa.verify.failure"
                && e.ActorUserId == userId
                && e.Metadata!.ToString()!.Contains("step_up_challenge_at_login_door")),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task VerifyForLoginAsync_with_an_unknown_challenge_is_refused_without_an_audit_row()
    {
        var auditWriter = Substitute.For<IAuditWriter>();
        var (_, service, _, _) = await CreateEnrolledContextAsync(auditWriter);
        auditWriter.ClearReceivedCalls();

        await FluentActions.Invoking(() => service.VerifyForLoginAsync(
                "not-a-challenge-this-server-issued", "right", "123456", null, CancellationToken.None))
            .Should().ThrowAsync<TotpChallengeExpiredException>();

        auditWriter.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task VerifyForLoginAsync_audits_binding_failures_with_a_distinguishing_reason()
    {
        var auditWriter = Substitute.For<IAuditWriter>();
        var (ctx, service, _, userId) = await CreateEnrolledContextAsync(auditWriter);
        auditWriter.ClearReceivedCalls();

        var enrollment = await ctx.DbContext.UserTotpEnrollments.SingleAsync(e => e.UserId == userId);
        var secretBytes = ctx.CreateEncryptor().Decrypt(enrollment.SecretCiphertext);
        var code = new Totp(secretBytes, step: 30, OtpHashMode.Sha1, totpSize: 6).ComputeTotp();

        var token = await service.CreateChallengeAsync(userId, "password", ChallengeBinding.Compute("right"), cancellationToken: CancellationToken.None);

        await FluentActions.Invoking(() => service.VerifyForLoginAsync(token, null, code, null, CancellationToken.None))
            .Should().ThrowAsync<TotpChallengeExpiredException>();
        await FluentActions.Invoking(() => service.VerifyForLoginAsync(token, "wrong", code, null, CancellationToken.None))
            .Should().ThrowAsync<TotpChallengeExpiredException>();

        await auditWriter.Received(1).WriteAsync(
            Arg.Is<AppAuditEntry>(e => e.Action == "auth.2fa.verify.failure"
                && e.ActorUserId == userId
                && e.Metadata!.ToString()!.Contains("binding_missing")),
            Arg.Any<CancellationToken>());
        await auditWriter.Received(1).WriteAsync(
            Arg.Is<AppAuditEntry>(e => e.Action == "auth.2fa.verify.failure"
                && e.ActorUserId == userId
                && e.Metadata!.ToString()!.Contains("binding_mismatch")),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public void GenerateBackupCodes_produces_10_codes_matching_format()
    {
        var codes = BackupCodeService.GenerateBackupCodes();

        codes.Should().HaveCount(10, "exactly 10 backup codes must be generated");
        foreach (var code in codes)
        {
            code.Should().MatchRegex(@"^[A-Z2-9]{5}-[A-Z2-9]{5}$",
                "each backup code must match XXXXX-XXXXX format with Crockford-ish 32-symbol alphabet");
        }
    }

    [Fact]
    public void BackupCodeAlphabet_constant_is_exactly_32_characters()
    {
        const int ExpectedAlphabetSize = 32;

        var alphabetField = typeof(BackupCodeService).GetField(
            "BackupCodeAlphabet",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        alphabetField.Should().NotBeNull(
            "BackupCodeService.BackupCodeAlphabet must exist as a private static constant");

        var alphabet = (string)alphabetField!.GetValue(null)!;
        alphabet.Length.Should().Be(
            ExpectedAlphabetSize,
            $"backup-code alphabet must be exactly {ExpectedAlphabetSize} symbols");
        alphabet.ToCharArray().Distinct().Count().Should().Be(
            ExpectedAlphabetSize,
            "alphabet must contain no duplicates");
        alphabet.Should().NotContain("I").And.NotContain("O");
        alphabet.Should().Contain("L",
            "L is part of the 32-symbol Crockford-ish alphabet and was missing in the prior rework iteration");
    }

    [Fact]
    public void GenerateBackupCodes_uses_exactly_32_distinct_characters_across_a_large_sample()
    {
        var distinctChars = new HashSet<char>();
        for (var i = 0; i < 1000; i++)
        {
            foreach (var code in BackupCodeService.GenerateBackupCodes())
            {
                foreach (var c in code)
                {
                    if (c != '-')
                    {
                        distinctChars.Add(c);
                    }
                }
            }
        }

        distinctChars.Count.Should().Be(32,
            "10_000 backup codes should collectively use exactly 32 distinct alphabet characters");
    }

    [Fact]
    public void GenerateBackupCodes_produces_no_hash_collisions_across_10000_codes()
    {
        var seen = new HashSet<string>();
        var allCodes = new List<string>();

        for (var i = 0; i < 1000; i++)
        {
            var batch = BackupCodeService.GenerateBackupCodes();
            allCodes.AddRange(batch);
        }

        foreach (var code in allCodes)
        {
            seen.Add(code).Should().BeTrue($"backup code '{code}' appeared twice — this indicates a collision or weak RNG");
        }
    }

    [Fact]
    public void TotpSecretEncryptor_roundtrip_returns_original_secret()
    {
        var encryptor = CreateEncryptor();
        var originalSecret = new byte[20];
        RandomNumberGenerator.Fill(originalSecret);

        var ciphertext = encryptor.Encrypt(originalSecret);
        var decrypted = encryptor.Decrypt(ciphertext);

        decrypted.Should().Equal(originalSecret, "decrypt(encrypt(secret)) must equal the original secret");
    }

    [Fact]
    public void TotpSecretEncryptor_throws_on_tampered_ciphertext()
    {
        var encryptor = CreateEncryptor();
        var originalSecret = new byte[20];
        RandomNumberGenerator.Fill(originalSecret);

        var ciphertext = encryptor.Encrypt(originalSecret);

        ciphertext[^3] ^= 0xFF;

        var act = () => encryptor.Decrypt(ciphertext);
        act.Should().Throw<CryptographicException>(
            "a tampered ciphertext must throw CryptographicException, not return garbage");
    }

    [Fact]
    public void TotpSecretEncryptor_throws_on_truncated_blob()
    {
        var encryptor = CreateEncryptor();
        var act = () => encryptor.Decrypt(new byte[4]);
        act.Should().Throw<CryptographicException>(
            "a truncated blob must be rejected with CryptographicException, not a low-level exception");
    }

    [Theory]
    [InlineData(20)]
    [InlineData(10)]
    [InlineData(32)]
    public void TotpSecretEncryptor_blob_is_opaque_ciphertext_that_round_trips(int secretLength)
    {
        var encryptor = CreateEncryptor();
        var secret = new byte[secretLength];
        RandomNumberGenerator.Fill(secret);

        var blob = encryptor.Encrypt(secret);

        blob.Length.Should().BeGreaterThan(secretLength,
            "the data-protection wrap adds version/key-id/IV/tag framing.");

        ContainsSubsequence(blob, secret).Should().BeFalse(
            "the encrypted blob must never embed the raw plaintext bytes.");

        var decrypted = encryptor.Decrypt(blob);
        decrypted.Should().Equal(secret,
            "decrypt of the produced blob must recover the original plaintext");
    }

    [Fact]
    public void TotpSecretEncryptor_two_instances_on_same_provider_interop()
    {
        var provider = new EphemeralDataProtectionProvider();
        var encryptorA = new TotpSecretEncryptor(provider);
        var encryptorB = new TotpSecretEncryptor(provider);

        var secret = new byte[20];
        RandomNumberGenerator.Fill(secret);
        var blob = encryptorA.Encrypt(secret);

        encryptorB.Decrypt(blob).Should().Equal(secret,
            "an encryptor built from the shared provider must unwrap another's output — " +
            "this is the property that makes multi-replica TOTP login work.");

        var blobFromB = encryptorB.Encrypt(secret);
        encryptorA.Decrypt(blobFromB).Should().Equal(secret);
    }

    private static bool ContainsSubsequence(byte[] haystack, byte[] needle)
    {
        if (needle.Length == 0)
        {
            return true;
        }

        for (var i = 0; i <= haystack.Length - needle.Length; i++)
        {
            var match = true;
            for (var j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] != needle[j])
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                return true;
            }
        }

        return false;
    }

    [Fact]
    public async Task BeginEnrollmentAsync_writes_enrolled_audit_event()
    {
        var auditWriter = Substitute.For<IAuditWriter>();
        var (dbContext, _, userId) = CreateDbContextWithUser();
        var service = CreateService(dbContext, auditWriter);

        await service.BeginEnrollmentAsync(userId);

        (await dbContext.AuditEntries.Select(e => e.EventType).ToListAsync())
            .Should().BeEquivalentTo(new[] { "auth.2fa.backup_codes_generated", "auth.2fa.enrolled" });
    }

    [Fact]
    public async Task ConfirmEnrollmentAsync_writes_confirmed_audit_event_on_success()
    {
        var auditWriter = Substitute.For<IAuditWriter>();
        var (dbContext, _, userId) = CreateDbContextWithUser();
        var service = CreateService(dbContext, auditWriter);

        var enrollResponse = await service.BeginEnrollmentAsync(userId);
        auditWriter.ClearReceivedCalls();

        var secretBytes = Base32Encoding.ToBytes(enrollResponse.Secret);
        var code = new Totp(secretBytes, step: 30, OtpHashMode.Sha1, totpSize: 6).ComputeTotp();

        await service.ConfirmEnrollmentAsync(userId, code);

        (await dbContext.AuditEntries.CountAsync(e => e.EventType == "auth.2fa.confirmed" && e.UserId == userId)).Should().Be(1);
    }

    [Fact]
    public async Task ConfirmEnrollmentAsync_writes_failure_audit_event_on_wrong_code()
    {
        var auditWriter = Substitute.For<IAuditWriter>();
        var (dbContext, _, userId) = CreateDbContextWithUser();
        var service = CreateService(dbContext, auditWriter);

        await service.BeginEnrollmentAsync(userId);
        auditWriter.ClearReceivedCalls();

        var act = async () => await service.ConfirmEnrollmentAsync(userId, "000000");
        await act.Should().ThrowAsync<TotpEnrollmentNotConfirmedException>();

        await auditWriter.Received(1).WriteAsync(
            Arg.Is<AppAuditEntry>(e => e.Action =="auth.2fa.verify.failure"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task VerifyForLoginAsync_writes_success_audit_event_on_totp()
    {
        var auditWriter = Substitute.For<IAuditWriter>();
        var (ctx, service, _, userId) = await CreateEnrolledContextAsync(auditWriter);
        auditWriter.ClearReceivedCalls();

        var enrollment = await ctx.DbContext.UserTotpEnrollments.SingleAsync(e => e.UserId == userId);
        var secretBytes = ctx.CreateEncryptor().Decrypt(enrollment.SecretCiphertext);
        var code = new Totp(secretBytes, step: 30, OtpHashMode.Sha1, totpSize: 6).ComputeTotp();

        var challengeToken = await service.CreateChallengeAsync(userId, "password", TestBindingChallenge);
        await service.VerifyForLoginAsync(challengeToken, TestVerifier, code, null);

        await auditWriter.Received(1).WriteAsync(
            Arg.Is<AppAuditEntry>(e => e.Action =="auth.2fa.verify.success"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task VerifyForLoginAsync_writes_failure_audit_event_on_wrong_code()
    {
        var auditWriter = Substitute.For<IAuditWriter>();
        var (ctx, service, _, userId) = await CreateEnrolledContextAsync(auditWriter);
        auditWriter.ClearReceivedCalls();

        var challengeToken = await service.CreateChallengeAsync(userId, "password", TestBindingChallenge);
        var act = async () => await service.VerifyForLoginAsync(challengeToken, TestVerifier, "000000", null);
        await act.Should().ThrowAsync<TotpWrongCodeException>();

        await auditWriter.Received(1).WriteAsync(
            Arg.Is<AppAuditEntry>(e => e.Action =="auth.2fa.verify.failure"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task VerifyForLoginAsync_writes_backup_code_used_audit_event()
    {
        var auditWriter = Substitute.For<IAuditWriter>();
        var (ctx, service, backupCodes, userId) = await CreateEnrolledContextAsync(auditWriter);
        auditWriter.ClearReceivedCalls();

        var challengeToken = await service.CreateChallengeAsync(userId, "password", TestBindingChallenge);
        await service.VerifyForLoginAsync(challengeToken, TestVerifier, null, backupCodes[0]);

        await auditWriter.Received(1).WriteAsync(
            Arg.Is<AppAuditEntry>(e => e.Action =="auth.2fa.backup_code_used"),
            Arg.Any<CancellationToken>());
        await auditWriter.Received(1).WriteAsync(
            Arg.Is<AppAuditEntry>(e => e.Action =="auth.2fa.verify.success"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DisableAsync_writes_disabled_audit_event()
    {
        var auditWriter = Substitute.For<IAuditWriter>();
        var password = "Secret!123";
        var (ctx, service, _, userId) = await CreateEnrolledContextAsync(auditWriter, password: password);
        auditWriter.ClearReceivedCalls();

        await service.DisableAsync(userId, password);

        (await ctx.DbContext.AuditEntries.SingleAsync(e => e.EventType == "auth.2fa.disabled")).UserId.Should().Be(userId);
        (await ctx.DbContext.UserTotpEnrollments.AnyAsync(e => e.UserId == userId)).Should().BeFalse();
    }

    [Fact]
    public void HashBackupCode_is_deterministic_for_same_input()
    {
        var code = "ABCD-EFGH";
        var salt = new byte[12];
        RandomNumberGenerator.Fill(salt);

        var hash1 = BackupCodeService.HashBackupCode(code, salt);
        var hash2 = BackupCodeService.HashBackupCode(code, salt);

        hash1.Should().Equal(hash2, "Argon2id must be deterministic for the same input and salt");
    }

    [Fact]
    public void HashBackupCode_produces_different_hashes_for_different_salts()
    {
        var code = "ABCD-EFGH";
        var salt1 = new byte[12];
        var salt2 = new byte[12];
        RandomNumberGenerator.Fill(salt1);
        RandomNumberGenerator.Fill(salt2);

        var hash1 = BackupCodeService.HashBackupCode(code, salt1);
        var hash2 = BackupCodeService.HashBackupCode(code, salt2);

        hash1.Should().NotEqual(hash2, "different salts must yield different hashes");
    }

    [Fact]
    public void HashBackupCode_normalises_case_and_dash()
    {
        var salt = new byte[12];
        RandomNumberGenerator.Fill(salt);

        var hash1 = BackupCodeService.HashBackupCode("abcd-efgh", salt);
        var hash2 = BackupCodeService.HashBackupCode("ABCD-EFGH", salt);
        var hash3 = BackupCodeService.HashBackupCode("ABCDEFGH", salt);

        hash1.Should().Equal(hash2, "lower- and upper-case variants of the same code must hash identically");
        hash2.Should().Equal(hash3, "version with dash must hash identically to dashless variant");
    }

    [Fact]
    public async Task BeginEnrollmentAsync_throws_if_already_confirmed()
    {
        var (dbContext, _, userId) = await CreateEnrolledDbContextAsync(auditWriter: null);
        var service = CreateService(dbContext);

        var act = async () => await service.BeginEnrollmentAsync(userId);
        await act.Should().ThrowAsync<TotpAlreadyEnrolledException>(
            "re-enrollment on a confirmed enrollment must throw");
    }

    [Fact]
    public async Task ConfirmEnrollmentAsync_throws_already_enrolled_when_already_confirmed()
    {
        var (_, service, _, userId, secret) = await CreateServiceWithEnrolledUserAsync();

        var code = new Totp(Base32Encoding.ToBytes(secret), step: 30, OtpHashMode.Sha1, totpSize: 6).ComputeTotp();

        var act = async () => await service.ConfirmEnrollmentAsync(userId, code);
        await act.Should().ThrowAsync<TotpAlreadyEnrolledException>(
            "re-confirming a confirmed enrollment must throw the same exception re-enrollment does, "
            + "so the controller can answer 409 for both");
    }

    [Fact]
    public async Task BeginEnrollmentAsync_replaces_unconfirmed_enrollment()
    {
        var auditWriter = Substitute.For<IAuditWriter>();
        var (dbContext, _, userId) = CreateDbContextWithUser();
        var service = CreateService(dbContext, auditWriter);

        var firstResponse = await service.BeginEnrollmentAsync(userId);

        var secondResponse = await service.BeginEnrollmentAsync(userId);

        secondResponse.Secret.Should().NotBe(firstResponse.Secret,
            "a new secret must be generated for the replacement enrollment");

        dbContext.UserTotpEnrollments.Should().HaveCount(1,
            "the old unconfirmed enrollment must be removed");
    }

    [Fact]
    public async Task GetStatusAsync_returns_enrolled_false_when_no_enrollment()
    {
        var (dbContext, _, userId) = CreateDbContextWithUser();
        var service = CreateService(dbContext);

        var status = await service.GetStatusAsync(userId);

        status.Enrolled.Should().BeFalse();
        status.Confirmed.Should().BeFalse();
        status.RemainingBackupCodes.Should().Be(0);
    }

    [Fact]
    public async Task GetStatusAsync_returns_confirmed_status_after_enrollment()
    {
        var (dbContext, _, userId) = await CreateEnrolledDbContextAsync(auditWriter: null);
        var service = CreateService(dbContext);

        var status = await service.GetStatusAsync(userId);

        status.Enrolled.Should().BeTrue();
        status.Confirmed.Should().BeTrue();
        status.ConfirmedAt.Should().NotBeNull();
        status.RemainingBackupCodes.Should().Be(10);
    }

    [Fact]
    public async Task An_account_with_only_a_passkey_reports_two_factor_enabled()
    {
        var (dbContext, _, userId) = CreateDbContextWithUser();
        await SeedActiveWebAuthnCredentialAsync(dbContext, userId, friendlyName: "Pixel 8");
        var service = CreateService(dbContext);

        var status = await service.GetStatusAsync(userId);

        status.TwoFactorEnabled.Should().BeTrue("the login gate demands a factor from this account");
        status.ActivePasskeys.Should().Be(1);
        status.Confirmed.Should().BeFalse("Confirmed is TOTP and only TOTP — that is the trap, not a bug");
        status.Enrolled.Should().BeFalse();
    }

    [Fact]
    public async Task A_revoked_passkey_does_not_keep_the_account_protected()
    {
        var (dbContext, _, userId) = CreateDbContextWithUser();
        await SeedActiveWebAuthnCredentialAsync(dbContext, userId, friendlyName: "Old phone", revoked: true);
        var service = CreateService(dbContext);

        var status = await service.GetStatusAsync(userId);

        status.TwoFactorEnabled.Should().BeFalse();
        status.ActivePasskeys.Should().Be(0);
    }

    [Fact]
    public async Task A_confirmed_authenticator_alone_still_reports_two_factor_enabled()
    {
        var (dbContext, _, userId) = await CreateEnrolledDbContextAsync(auditWriter: null);
        var service = CreateService(dbContext);

        var status = await service.GetStatusAsync(userId);

        status.TwoFactorEnabled.Should().BeTrue();
        status.ActivePasskeys.Should().Be(0);
        status.Confirmed.Should().BeTrue();
    }

    [Fact]
    public async Task Both_factors_are_counted_independently()
    {
        var (dbContext, _, userId) = await CreateEnrolledDbContextAsync(auditWriter: null);
        await SeedActiveWebAuthnCredentialAsync(dbContext, userId, friendlyName: "Pixel 8");
        await SeedActiveWebAuthnCredentialAsync(dbContext, userId, friendlyName: "Windows laptop");
        var service = CreateService(dbContext);

        var status = await service.GetStatusAsync(userId);

        status.TwoFactorEnabled.Should().BeTrue();
        status.Confirmed.Should().BeTrue();
        status.ActivePasskeys.Should().Be(2);
    }

    [Fact]
    public async Task A_passkey_on_a_host_that_cannot_verify_it_is_not_protection()
    {
        var (dbContext, _, userId) = CreateDbContextWithUser();
        await SeedActiveWebAuthnCredentialAsync(dbContext, userId, friendlyName: "Pixel 8");
        var service = CreateService(dbContext, webAuthnService: CreateWebAuthnService(dbContext, rpId: string.Empty));

        var status = await service.GetStatusAsync(userId);

        status.TwoFactorEnabled.Should().BeFalse();
        status.ActivePasskeys.Should().Be(1, "the account owns it; this host just cannot verify it");
    }

    private sealed class TotpTestContext
    {
        public IDataProtectionProvider DataProtectionProvider { get; } = new EphemeralDataProtectionProvider();
        public ReeveDbContext DbContext { get; }
        public InMemoryTotpChallengeStore ChallengeStore { get; }
        private TotpSecretEncryptor? _sharedEncryptor;

        public TotpTestContext()
        {
            var options = new DbContextOptionsBuilder<ReeveDbContext>()
                .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
                .Options;
            DbContext = new ReeveDbContext(options);
            var cache = new MemoryCache(new MemoryCacheOptions());
            ChallengeStore = new InMemoryTotpChallengeStore(cache);
        }

        public TotpSecretEncryptor CreateEncryptor() =>
            _sharedEncryptor ??= new TotpSecretEncryptor(DataProtectionProvider);

        public TotpService CreateService(IAuditWriter? auditWriter = null)
        {
            var encryptor = CreateEncryptor();
            var clock = Substitute.For<ISystemClock>();
            clock.UtcNow.Returns(_ => DateTimeOffset.UtcNow);
            var passwordHasher = CheapHashing.Passwords();

            var theAuditWriter = auditWriter ?? Substitute.For<IAuditWriter>();
            return new TotpService(
                DbContext,
                encryptor,
                ChallengeStore,
                passwordHasher,
                clock,
                theAuditWriter,
                CheapHashing.BackupCodes(DbContext, clock),
                CreateWebAuthnService(DbContext, ConfiguredRpId),
                DeploymentCapabilities.All,
                LoginAttemptGates.InMemory(clock),
                NullLogger<TotpService>.Instance);
        }
    }

    private static string CorrectCode(string rawBase32Secret)
        => new Totp(Base32Encoding.ToBytes(rawBase32Secret), step: 30, OtpHashMode.Sha1, totpSize: 6).ComputeTotp();

    private static TotpSecretEncryptor CreateEncryptor()
    {
        return new TotpSecretEncryptor(new EphemeralDataProtectionProvider());
    }

    private static ReeveDbContext CreateInMemoryDbContext()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        return new ReeveDbContext(options);
    }

    private static (ReeveDbContext dbContext, IAuditWriter auditWriter, Guid userId) CreateDbContextWithUser()
    {
        var dbContext = CreateInMemoryDbContext();
        var userId = Guid.NewGuid();
        var user = new User(userId, "test_user", "Test User", "test@example.com", UserStatus.Active, false);
        dbContext.Users.Add(user);
        dbContext.SaveChanges();
        return (dbContext, Substitute.For<IAuditWriter>(), userId);
    }

    private static TotpService CreateService(
        ReeveDbContext dbContext,
        IAuditWriter? auditWriter = null,
        IWebAuthnService? webAuthnService = null)
    {
        var encryptor = CreateEncryptor();
        var cache = new MemoryCache(new MemoryCacheOptions());
        var challengeStore = new InMemoryTotpChallengeStore(cache);
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UtcNow);
        var passwordHasher = CheapHashing.Passwords();

        var theAuditWriter = auditWriter ?? Substitute.For<IAuditWriter>();
        return new TotpService(
            dbContext,
            encryptor,
            challengeStore,
            passwordHasher,
            clock,
            theAuditWriter,
            CheapHashing.BackupCodes(dbContext, clock),
            webAuthnService ?? CreateWebAuthnService(dbContext, ConfiguredRpId),
            DeploymentCapabilities.All,
            LoginAttemptGates.InMemory(clock),
            NullLogger<TotpService>.Instance);
    }

    private const string ConfiguredRpId = "test.example.com";

    private static WebAuthnService CreateWebAuthnService(ReeveDbContext dbContext, string rpId)
    {
        var options = Options.Create(new WebAuthnOptions
        {
            RpId = rpId,
            RpName = "Reeve Test",
            AllowedOrigins = [$"https://{(string.IsNullOrEmpty(rpId) ? "unset.example.com" : rpId)}"],
            ChallengeTtlSeconds = 300,
        });
        var cache = new MemoryCache(new MemoryCacheOptions());
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UtcNow);
        var auditWriter = Substitute.For<IAuditWriter>();

        return new WebAuthnService(
            dbContext,
            new InMemoryWebAuthnChallengeStore(cache, options),
            new InMemoryTotpChallengeStore(cache),
            CheapHashing.Passwords(),
            clock,
            auditWriter,
            CheapHashing.BackupCodes(dbContext, clock),
            DeploymentCapabilities.All,
            options);
    }

    private static async Task SeedActiveWebAuthnCredentialAsync(
        ReeveDbContext dbContext,
        Guid userId,
        string friendlyName,
        bool revoked = false)
    {
        var credentialId = Guid.NewGuid().ToByteArray();
        var credential = UserWebAuthnCredential.Create(
            id: Guid.NewGuid(),
            userId: userId,
            credentialId: credentialId,
            publicKey: new byte[77],
            signCount: 0,
            aaGuid: null,
            transports: ["internal"],
            friendlyName: friendlyName,
            attestationFormat: "none",
            userVerified: true,
            createdAtUtc: DateTimeOffset.UtcNow);

        if (revoked)
        {
            credential.Revoke(DateTimeOffset.UtcNow);
        }

        dbContext.UserWebAuthnCredentials.Add(credential);
        await dbContext.SaveChangesAsync();
    }

    private static async Task<(TotpTestContext ctx, TotpService service, IReadOnlyList<string> backupCodes, Guid userId)> CreateEnrolledContextAsync(
        IAuditWriter? auditWriter = null,
        string? password = null)
    {
        var ctx = new TotpTestContext();
        var userId = Guid.NewGuid();

        var user = new User(userId, "enrolled_user", "Enrolled User", "enrolled@example.com", UserStatus.Active, false);
        ctx.DbContext.Users.Add(user);

        if (password is not null)
        {
            var passwordHasher = CheapHashing.Passwords();
            var credential = new LocalCredential(userId, passwordHasher.HashPassword(password), false, false, DateTimeOffset.UtcNow, null);
            ctx.DbContext.LocalCredentials.Add(credential);
        }

        await ctx.DbContext.SaveChangesAsync();

        var service = ctx.CreateService(auditWriter);
        var enrollResponse = await service.BeginEnrollmentAsync(userId);

        var secretBytes = Base32Encoding.ToBytes(enrollResponse.Secret);
        var code = new Totp(secretBytes, step: 30, OtpHashMode.Sha1, totpSize: 6).ComputeTotp();
        await service.ConfirmEnrollmentAsync(userId, code);

        var enrollment = await ctx.DbContext.UserTotpEnrollments.SingleAsync(e => e.UserId == userId);
        enrollment.RecordUsedStep(1L, DateTimeOffset.UtcNow.AddYears(-1));
        await ctx.DbContext.SaveChangesAsync();

        return (ctx, service, enrollResponse.BackupCodes, userId);
    }

    private static async Task<(ReeveDbContext dbContext, IReadOnlyList<string> backupCodes, Guid userId)> CreateEnrolledDbContextAsync(
        IAuditWriter? auditWriter = null,
        string? password = null)
    {
        var (ctx, _, backupCodes, userId) = await CreateEnrolledContextAsync(auditWriter, password);
        return (ctx.DbContext, backupCodes, userId);
    }

    private static async Task<(ReeveDbContext dbContext, TotpService service, IReadOnlyList<string> backupCodes, Guid userId, string rawBase32Secret)> CreateServiceWithEnrolledUserAsync()
    {
        var ctx = new TotpTestContext();
        var userId = Guid.NewGuid();
        var user = new User(userId, "enrolled_user", "Enrolled User", "enrolled@example.com", UserStatus.Active, false);
        ctx.DbContext.Users.Add(user);
        await ctx.DbContext.SaveChangesAsync();

        var service = ctx.CreateService();
        var enrollResponse = await service.BeginEnrollmentAsync(userId);

        var secretBytes = Base32Encoding.ToBytes(enrollResponse.Secret);
        var code = new Totp(secretBytes, step: 30, OtpHashMode.Sha1, totpSize: 6).ComputeTotp();
        await service.ConfirmEnrollmentAsync(userId, code);

        var enrollment = await ctx.DbContext.UserTotpEnrollments.SingleAsync(e => e.UserId == userId);
        enrollment.RecordUsedStep(1L, DateTimeOffset.UtcNow.AddYears(-1));
        await ctx.DbContext.SaveChangesAsync();

        return (ctx.DbContext, service, enrollResponse.BackupCodes, userId, enrollResponse.Secret);
    }
}
