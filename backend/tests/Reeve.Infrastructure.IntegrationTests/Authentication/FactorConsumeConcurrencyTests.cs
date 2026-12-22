using System.Net.Sockets;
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
using Reeve.Infrastructure.Authentication.OneTime;
using Reeve.Infrastructure.Persistence;
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;

namespace Reeve.Infrastructure.IntegrationTests.Authentication;

[Collection("InfrastructureIntegration")]
public sealed class FactorConsumeConcurrencyTests
{
    private const string Verifier = "browser-verifier";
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
        var challenge = await ChallengeAsync(database, userId);

        using var replicaB = TestDbContextFactory.Create(database, ensureFresh: false);
        var signedInB = false;
        var raceB = new RunOnceBeforeSave(async () =>
        {
            await TotpOver(replicaB).VerifyForLoginAsync(challenge, Verifier, totp: null, backupCode: codes[0]);
            signedInB = true;
        });
        using var replicaA = TestDbContextFactory.Create(database, ensureFresh: false, interceptors: [raceB]);

        var signInA = () => TotpOver(replicaA).VerifyForLoginAsync(
            challenge, Verifier, CodeAt(secret, Now.AddSeconds(30)), backupCode: null);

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

    [Fact]
    public async Task The_sixth_wrong_code_is_refused_although_every_code_was_checked_on_another_replica()
    {
        var (database, userId) = await SeedAsync();
        await EnrollAsync(database, userId);
        var challenge = await ChallengeAsync(database, userId);

        for (var attempt = 1; attempt <= TotpChallengeStoreConstants.MaxAttempts; attempt++)
        {
            await AnswerOnAnotherReplica().Should().ThrowAsync<TotpWrongCodeException>("attempt {0} is within the limit", attempt);
        }

        await AnswerOnAnotherReplica().Should().ThrowAsync<TotpRateLimitedException>();
        await AnswerOnAnotherReplica().Should().ThrowAsync<TotpChallengeExpiredException>("the refused attempt ended the challenge");

        Func<Task> AnswerOnAnotherReplica() => async () =>
        {
            await using var replica = TestDbContextFactory.Create(database, ensureFresh: false);
            await TotpOver(replica).VerifyForLoginAsync(challenge, Verifier, "not-a-code", backupCode: null);
        };
    }

    [Fact]
    public async Task A_protected_change_that_rolls_back_leaves_the_step_up_proof_usable()
    {
        var (database, userId) = await SeedAsync();
        await EnrollAsync(database, userId);
        var proof = await ProofAsync(database, userId);

        var failing = () => DisableAsync(database, userId, proof, new RunOnceBeforeSave(() => throw new IOException("save failed")));

        await failing.Should().ThrowAsync<IOException>();
        (await HasConfirmedFactorAsync(database, userId)).Should().BeTrue();
        await DisableAsync(database, userId, proof);
        (await HasConfirmedFactorAsync(database, userId)).Should().BeFalse();
    }

    [Fact]
    public async Task A_step_up_proof_pays_for_one_change()
    {
        var (database, userId) = await SeedAsync();
        await EnrollAsync(database, userId);
        var proof = await ProofAsync(database, userId);
        await DisableAsync(database, userId, proof);
        await EnrollAsync(database, userId);

        var again = () => DisableAsync(database, userId, proof);

        await again.Should().ThrowAsync<StepUpRequiredException>();
        (await HasConfirmedFactorAsync(database, userId)).Should().BeTrue();
    }

    [Fact]
    public async Task A_database_that_does_not_answer_is_not_reported_as_an_expired_challenge()
    {
        await using var unreachable = new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql("Host=127.0.0.1;Port=1;Database=none;Username=none").Options);

        var answer = () => TotpOver(unreachable).VerifyForLoginAsync("challenge", Verifier, "123456", backupCode: null);
        var redeem = () => new StepUpTokenStore(OneTimeOver(unreachable))
            .TryRedeemAsync("proof", Guid.NewGuid(), StepUpPurpose.DisableTwoFactor);

        (await answer.Should().ThrowAsync<Exception>()).Which.GetBaseException().Should().BeOfType<SocketException>();
        (await redeem.Should().ThrowAsync<Exception>()).Which.GetBaseException().Should().BeOfType<SocketException>();
    }

    private static async Task<string> ChallengeAsync(string database, Guid userId)
    {
        await using var context = TestDbContextFactory.Create(database, ensureFresh: false);
        return await new TotpChallengeStore(OneTimeOver(context))
            .CreateChallengeAsync(userId, "password", ChallengeBinding.Compute(Verifier));
    }

    private static async Task<string> ProofAsync(string database, Guid userId)
    {
        await using var context = TestDbContextFactory.Create(database, ensureFresh: false);
        return await new StepUpTokenStore(OneTimeOver(context)).MintAsync(userId, StepUpPurpose.DisableTwoFactor);
    }

    private static async Task DisableAsync(string database, Guid userId, string proof, params IInterceptor[] interceptors)
    {
        await using var context = TestDbContextFactory.Create(database, ensureFresh: false, interceptors: interceptors);
        var proofs = new StepUpTokenStore(OneTimeOver(context));
        await TotpOver(context).DisableAsync(
            userId,
            currentPassword: null,
            commitGate: token => proofs.TryRedeemAsync(proof, userId, StepUpPurpose.DisableTwoFactor, token));
    }

    private static async Task<bool> HasConfirmedFactorAsync(string database, Guid userId)
    {
        await using var context = TestDbContextFactory.Create(database, ensureFresh: false);
        return await TotpOver(context).HasConfirmedEnrollmentAsync(userId);
    }

    private static PostgresOneTimeTokens OneTimeOver(ReeveDbContext context) =>
        new(context, TestDbContextFactory.DataProtectionProvider, FixedClock());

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

    private static TotpService TotpOver(ReeveDbContext context) =>
        new(
            context,
            new TotpSecretEncryptor(TestDbContextFactory.DataProtectionProvider),
            new TotpChallengeStore(OneTimeOver(context)),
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
