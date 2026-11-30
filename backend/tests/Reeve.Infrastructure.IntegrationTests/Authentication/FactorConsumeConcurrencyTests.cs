using Reeve.Tests.Shared.Fakes;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OtpNet;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Persistence;
using StackExchange.Redis;
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;

namespace Reeve.Infrastructure.IntegrationTests.Authentication;

[Collection("InfrastructureIntegration")]
public sealed class FactorConsumeConcurrencyTests(RedisContainerFixture redis) : IClassFixture<RedisContainerFixture>
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_900_000_005L / 30 * 30 + 15);

    [Fact]
    public async Task One_totp_code_answered_on_two_replicas_at_once_is_accepted_once()
    {
        var (database, userId) = await SeedAsync();
        var secret = await EnrollAsync(database, userId);
        var nextStepCode = CodeAt(secret, Now.AddSeconds(30));

        using var replicaB = TestDbContextFactory.Create(database, ensureFresh: false);
        var accepted = new List<bool>();
        var raceB = new RunOnceBeforeSave(async () =>
            accepted.Add(await TotpOver(replicaB).VerifyCodeAsync(userId, nextStepCode)));
        using var replicaA = TestDbContextFactory.Create(database, ensureFresh: false, interceptors: [raceB]);

        accepted.Add(await TotpOver(replicaA).VerifyCodeAsync(userId, nextStepCode));

        raceB.Fired.Should().BeTrue();
        accepted.Should().Equal([true, false], "replica B recorded the step first, so replica A's answer is a replay");
    }

    [Fact]
    public async Task One_login_challenge_answered_by_two_factors_at_once_signs_in_once()
    {
        var (database, userId) = await SeedAsync();
        var secret = await EnrollAsync(database, userId);
        var codes = await RegenerateCodesAsync(database, userId);
        using var multiplexer = await redis.ConnectAsync();
        var challenges = new RedisTotpChallengeStore(multiplexer, NullLogger<RedisTotpChallengeStore>.Instance);
        const string verifier = "browser-verifier";
        var challenge = challenges.CreateChallenge(userId, "password", ChallengeBinding.Compute(verifier));

        using var replicaB = TestDbContextFactory.Create(database, ensureFresh: false);
        var signedInB = false;
        var raceB = new RunOnceBeforeSave(async () =>
        {
            await TotpOver(replicaB, challenges).VerifyForLoginAsync(challenge, verifier, totp: null, backupCode: codes[0]);
            signedInB = true;
        });
        using var replicaA = TestDbContextFactory.Create(database, ensureFresh: false, interceptors: [raceB]);

        var signInA = () => TotpOver(replicaA, challenges).VerifyForLoginAsync(
            challenge, verifier, CodeAt(secret, Now.AddSeconds(30)), backupCode: null);

        await signInA.Should().ThrowAsync<TotpChallengeExpiredException>("replica B already turned the challenge into a session");
        signedInB.Should().BeTrue();
    }

    [Fact]
    public async Task One_backup_code_spent_on_two_replicas_at_once_is_accepted_once()
    {
        var (database, userId) = await SeedAsync();
        var codes = await CodesAsync(database, userId);

        using var replicaB = TestDbContextFactory.Create(database, ensureFresh: false);
        var accepted = new List<bool>();
        var raceB = new RunOnceBeforeSave(async () =>
            accepted.Add(await BackupOver(replicaB).TryConsumeAsync(userId, codes[0])));
        using var replicaA = TestDbContextFactory.Create(database, ensureFresh: false, interceptors: [raceB]);

        accepted.Add(await BackupOver(replicaA).TryConsumeAsync(userId, codes[0]));

        raceB.Fired.Should().BeTrue();
        accepted.Should().Equal([true, false]);
    }

    [Fact]
    public async Task Two_backup_codes_spent_on_two_replicas_at_once_are_both_spent()
    {
        var (database, userId) = await SeedAsync();
        var codes = await CodesAsync(database, userId);

        using var replicaB = TestDbContextFactory.Create(database, ensureFresh: false);
        var acceptedB = false;
        var raceB = new RunOnceBeforeSave(async () =>
            acceptedB = await BackupOver(replicaB).TryConsumeAsync(userId, codes[1]));
        using var replicaA = TestDbContextFactory.Create(database, ensureFresh: false, interceptors: [raceB]);

        var acceptedA = await BackupOver(replicaA).TryConsumeAsync(userId, codes[0]);

        raceB.Fired.Should().BeTrue();
        (acceptedA, acceptedB).Should().Be((true, true));
        using var after = TestDbContextFactory.Create(database, ensureFresh: false);
        var service = BackupOver(after);
        (await service.GetRemainingCountAsync(userId)).Should().Be(codes.Count - 2,
            "replica A's write must not bring back the code replica B spent");
        (await service.TryConsumeAsync(userId, codes[1])).Should().BeFalse();
    }

    private static async Task<(string Database, Guid UserId)> SeedAsync()
    {
        var database = $"factor-race-{Guid.NewGuid():N}";
        using var seed = TestDbContextFactory.Create(database);
        var userId = Guid.NewGuid();
        await seed.SeedUserAsync(userId);
        return (database, userId);
    }

    private static async Task<string> EnrollAsync(string database, Guid userId)
    {
        using var context = TestDbContextFactory.Create(database, ensureFresh: false);
        var service = TotpOver(context);
        var enrollment = await service.BeginEnrollmentAsync(userId);
        await service.ConfirmEnrollmentAsync(userId, CodeAt(enrollment.Secret, Now));
        return enrollment.Secret;
    }

    private static async Task<IReadOnlyList<string>> CodesAsync(string database, Guid userId)
    {
        using var context = TestDbContextFactory.Create(database, ensureFresh: false);
        return await BackupOver(context).EnsureCodesAsync(userId);
    }

    private static async Task<IReadOnlyList<string>> RegenerateCodesAsync(string database, Guid userId)
    {
        using var context = TestDbContextFactory.Create(database, ensureFresh: false);
        return await BackupOver(context).RegenerateAsync(userId);
    }

    private static string CodeAt(string base32Secret, DateTimeOffset at) =>
        new Totp(Base32Encoding.ToBytes(base32Secret), step: 30, OtpHashMode.Sha1, totpSize: 6).ComputeTotp(at.UtcDateTime);

    private static ISystemClock FixedClock()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        return clock;
    }

    private static BackupCodeService BackupOver(ReeveDbContext context) =>
        new(context, FixedClock(), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All);

    private static TotpService TotpOver(ReeveDbContext context, ITotpChallengeStore? challenges = null) =>
        new(
            context,
            new TotpSecretEncryptor(TestDbContextFactory.DataProtectionProvider),
            challenges ?? Substitute.For<ITotpChallengeStore>(),
            new Pbkdf2PasswordHasher(),
            FixedClock(),
            Substitute.For<IAuditWriter>(),
            BackupOver(context),
            Substitute.For<IWebAuthnService>(),
            Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All,
            LoginAttemptGates.InMemory(FixedClock()),
            NullLogger<TotpService>.Instance);
}

internal sealed class RunOnceBeforeSave(Func<Task> race) : SaveChangesInterceptor
{
    private int fired;

    public bool Fired => Volatile.Read(ref fired) == 1;

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref fired, 1) == 0)
        {
            await race();
        }

        return await base.SavingChangesAsync(eventData, result, cancellationToken);
    }
}
