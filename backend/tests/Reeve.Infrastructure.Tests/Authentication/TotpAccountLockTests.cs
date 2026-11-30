using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OtpNet;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared.Fakes;
using Xunit;
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class TotpAccountLockTests
{
    private const int MaxAttempts = 3;
    private const string Verifier = "test-binding-verifier";
    private static readonly string BindingChallenge = ChallengeBinding.Compute(Verifier);

    private readonly ReeveDbContext dbContext = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly ISystemClock clock = Substitute.For<ISystemClock>();

    public TotpAccountLockTests()
    {
        clock.UtcNow.Returns(_ => DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task Wrong_codes_on_fresh_challenges_lock_the_account_out_of_code_sign_in_for_the_window()
    {
        var service = CreateService(new LoginLockoutOptions { MaxAttempts = MaxAttempts });
        var (userId, secret, _) = await EnrolAsync(service, "victim");

        for (var i = 0; i < MaxAttempts; i++)
        {
            var wrong = async () => await service.VerifyForLoginAsync(
                await service.CreateChallengeAsync(userId, "password", BindingChallenge), Verifier, WrongCode(secret), null);
            await wrong.Should().ThrowAsync<TotpWrongCodeException>();
        }

        var challenge = await service.CreateChallengeAsync(userId, "password", BindingChallenge);
        var correct = () => service.VerifyForLoginAsync(challenge, Verifier, CorrectCode(secret), null);

        (await correct.Should().ThrowAsync<TotpLockedException>())
            .Which.RetryAfter.Should().BePositive();
    }

    [Fact]
    public async Task A_backup_code_still_signs_in_a_locked_account()
    {
        var service = CreateService(new LoginLockoutOptions { MaxAttempts = MaxAttempts });
        var (userId, secret, backupCodes) = await EnrolAsync(service, "victim");
        for (var i = 0; i <= MaxAttempts; i++)
        {
            var wrong = async () => await service.VerifyForLoginAsync(
                await service.CreateChallengeAsync(userId, "password", BindingChallenge), Verifier, WrongCode(secret), null);
            await wrong.Should().ThrowAsync<Exception>();
        }

        var result = await service.VerifyForLoginAsync(
            await service.CreateChallengeAsync(userId, "password", BindingChallenge), Verifier, null, backupCodes[0]);

        result.UserId.Should().Be(userId.ToString());
    }

    [Fact]
    public async Task A_locked_account_does_not_lock_another_account()
    {
        var service = CreateService(new LoginLockoutOptions { MaxAttempts = MaxAttempts });
        var (victimId, victimSecret, _) = await EnrolAsync(service, "victim");
        var (otherId, otherSecret, _) = await EnrolAsync(service, "other");
        for (var i = 0; i <= MaxAttempts; i++)
        {
            var wrong = async () => await service.VerifyForLoginAsync(
                await service.CreateChallengeAsync(victimId, "password", BindingChallenge), Verifier, WrongCode(victimSecret), null);
            await wrong.Should().ThrowAsync<Exception>();
        }

        var result = await service.VerifyForLoginAsync(
            await service.CreateChallengeAsync(otherId, "password", BindingChallenge), Verifier, CorrectCode(otherSecret), null);

        result.UserId.Should().Be(otherId.ToString());
    }

    [Fact]
    public async Task A_correct_code_returns_its_permit_and_leaves_earlier_wrong_codes_counted()
    {
        var service = CreateService(new LoginLockoutOptions { MaxAttempts = MaxAttempts });
        var (userId, secret, _) = await EnrolAsync(service, "user");
        for (var i = 0; i < MaxAttempts - 1; i++)
        {
            var wrong = async () => await service.VerifyForLoginAsync(
                await service.CreateChallengeAsync(userId, "password", BindingChallenge), Verifier, WrongCode(secret), null);
            await wrong.Should().ThrowAsync<TotpWrongCodeException>();
        }

        for (var i = 0; i < MaxAttempts + 2; i++)
        {
            await ForgetUsedStepAsync(userId);
            await service.VerifyForLoginAsync(
                await service.CreateChallengeAsync(userId, "password", BindingChallenge), Verifier, CorrectCode(secret), null);
        }

        var lastAllowed = async () => await service.VerifyForLoginAsync(
            await service.CreateChallengeAsync(userId, "password", BindingChallenge), Verifier, WrongCode(secret), null);
        await lastAllowed.Should().ThrowAsync<TotpWrongCodeException>();
        var beyond = async () => await service.VerifyForLoginAsync(
            await service.CreateChallengeAsync(userId, "password", BindingChallenge), Verifier, WrongCode(secret), null);
        await beyond.Should().ThrowAsync<TotpLockedException>();
    }

    [Fact]
    public async Task With_the_lock_disabled_wrong_codes_are_not_counted_against_the_account()
    {
        var service = CreateService(new LoginLockoutOptions { MaxAttempts = MaxAttempts, Enabled = false });
        var (userId, secret, _) = await EnrolAsync(service, "user");
        for (var i = 0; i <= MaxAttempts; i++)
        {
            var wrong = async () => await service.VerifyForLoginAsync(
                await service.CreateChallengeAsync(userId, "password", BindingChallenge), Verifier, WrongCode(secret), null);
            await wrong.Should().ThrowAsync<TotpWrongCodeException>();
        }
    }

    private TotpService CreateService(LoginLockoutOptions lockout) => new(
        dbContext,
        new TotpSecretEncryptor(new EphemeralDataProtectionProvider()),
        new InMemoryTotpChallengeStore(new MemoryCache(new MemoryCacheOptions())),
        CheapHashing.Passwords(),
        clock,
        Substitute.For<IAuditWriter>(),
        CheapHashing.BackupCodes(dbContext, clock),
        Substitute.For<IWebAuthnService>(),
        DeploymentCapabilities.All,
        LoginAttemptGates.InMemory(clock, lockout),
        NullLogger<TotpService>.Instance);

    private async Task<(Guid UserId, string Secret, IReadOnlyList<string> BackupCodes)> EnrolAsync(TotpService service, string userName)
    {
        var userId = Guid.NewGuid();
        dbContext.Users.Add(new User(userId, userName, userName, $"{userName}@example.com", UserStatus.Active, false));
        await dbContext.SaveChangesAsync();
        var enrollment = await service.BeginEnrollmentAsync(userId);
        await service.ConfirmEnrollmentAsync(userId, CorrectCode(enrollment.Secret));
        await ForgetUsedStepAsync(userId);
        return (userId, enrollment.Secret, enrollment.BackupCodes);
    }

    private async Task ForgetUsedStepAsync(Guid userId)
    {
        var enrollment = await dbContext.UserTotpEnrollments.SingleAsync(e => e.UserId == userId);
        enrollment.RecordUsedStep(1L, DateTimeOffset.UtcNow.AddYears(-1));
        await dbContext.SaveChangesAsync();
    }

    private static string CorrectCode(string base32Secret) =>
        new Totp(Base32Encoding.ToBytes(base32Secret), step: 30, OtpHashMode.Sha1, totpSize: 6).ComputeTotp();

    private static string WrongCode(string base32Secret)
    {
        var totp = new Totp(Base32Encoding.ToBytes(base32Secret), step: 30, OtpHashMode.Sha1, totpSize: 6);
        var now = DateTime.UtcNow;
        var accepted = new[] { now.AddSeconds(-30), now, now.AddSeconds(30) }.Select(at => totp.ComputeTotp(at)).ToHashSet();
        return Enumerable.Range(0, 10).Select(digit => new string((char)('0' + digit), 6)).First(code => !accepted.Contains(code));
    }
}
