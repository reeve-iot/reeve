using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Reeve.Application.Authentication;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Authentication.OneTime;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Authentication;

[Collection("InfrastructureIntegration")]
public sealed class SignInOneTimeStoresTests : IAsyncLifetime
{
    private const string Verifier = "reeve-native-oidc-golden-verifier";
    private const int ParallelRequests = 16;

    private readonly TestClock clock = new(new DateTimeOffset(2026, 4, 28, 10, 0, 0, TimeSpan.Zero));
    private readonly string database = $"sign-in-stores-{Guid.NewGuid():N}";
    private readonly Guid userId = Guid.NewGuid();
    private readonly List<ReeveDbContext> replicas = [];

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => replicas.Add(await TestDbContextFactory.CreateAsync(database));

    public async ValueTask DisposeAsync()
    {
        foreach (var replica in replicas)
        {
            await replica.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_federated_challenge_keeps_its_provider_link_on_every_replica()
    {
        var link = new FederatedSessionLink(Guid.NewGuid(), "idp-refresh-token", clock.UtcNow.AddHours(1));
        var token = await Challenges().CreateChallengeAsync(userId, "oidc", "binding", link, Cancellation);

        var expected = new TotpChallengeResolution(userId, "oidc", RateLimitExceeded: false, "binding", link);
        (await Challenges().PeekAsync(token, Cancellation)).Should().Be(expected);
        (await Challenges().ResolveAsync(token, Cancellation)).Should().Be(expected);
    }

    [Fact]
    public async Task Peeking_at_a_challenge_spends_no_attempt()
    {
        var token = await Challenges().CreateChallengeAsync(userId, "password", cancellationToken: Cancellation);
        for (var i = 0; i < 2 * TotpChallengeStoreConstants.MaxAttempts; i++)
        {
            (await Challenges().PeekAsync(token, Cancellation)).Should().NotBeNull();
        }

        (await Challenges().ResolveAsync(token, Cancellation))!.RateLimitExceeded.Should().BeFalse();
    }

    [Fact]
    public async Task A_burst_of_guesses_admits_exactly_the_limit()
    {
        var token = await Challenges().CreateChallengeAsync(userId, "password", cancellationToken: Cancellation);

        var burst = await AtOnceAsync(() => Challenges().ResolveAsync(token, Cancellation));

        burst.Count(resolution => resolution is { RateLimitExceeded: false }).Should().Be(TotpChallengeStoreConstants.MaxAttempts);
        (await Challenges().PeekAsync(token, Cancellation)).Should().BeNull("the attempt past the limit removes the challenge");
    }

    [Fact]
    public async Task An_attempt_does_not_prolong_a_challenge()
    {
        var token = await Challenges().CreateChallengeAsync(userId, "password", cancellationToken: Cancellation);
        clock.UtcNow += TotpChallengeStoreConstants.Expiry - TimeSpan.FromSeconds(1);
        (await Challenges().ResolveAsync(token, Cancellation)).Should().NotBeNull();

        clock.UtcNow += TimeSpan.FromSeconds(1);

        (await Challenges().ResolveAsync(token, Cancellation)).Should().BeNull();
        (await Challenges().InvalidateAsync(token, Cancellation)).Should().BeFalse();
    }

    [Fact]
    public async Task One_of_many_requests_turns_a_challenge_into_a_session()
    {
        var token = await Challenges().CreateChallengeAsync(userId, "password", cancellationToken: Cancellation);

        var won = await AtOnceAsync(() => Challenges().InvalidateAsync(token, Cancellation));

        won.Should().ContainSingle(removed => removed);
    }

    [Fact]
    public async Task One_of_many_requests_redeems_a_step_up_proof()
    {
        var token = await Proofs().MintAsync(userId, StepUpPurpose.RevealSecret, Cancellation);

        var won = await AtOnceAsync(() => Proofs().TryRedeemAsync(token, userId, StepUpPurpose.RevealSecret, Cancellation));

        won.Should().ContainSingle(redeemed => redeemed);
        (await Proofs().TryPeekAsync(token, userId, StepUpPurpose.RevealSecret, Cancellation)).Should().BeFalse();
    }

    [Fact]
    public async Task Peeking_at_a_step_up_proof_does_not_spend_it()
    {
        var token = await Proofs().MintAsync(userId, StepUpPurpose.RevealSecret, Cancellation);

        (await Proofs().TryPeekAsync(token, userId, StepUpPurpose.RevealSecret, Cancellation)).Should().BeTrue();
        (await Proofs().TryPeekAsync(token, userId, StepUpPurpose.RevealSecret, Cancellation)).Should().BeTrue();
        (await Proofs().TryRedeemAsync(token, userId, StepUpPurpose.RevealSecret, Cancellation)).Should().BeTrue();
    }

    [Fact]
    public async Task A_step_up_proof_serves_only_its_user_and_purpose()
    {
        var token = await Proofs().MintAsync(userId, StepUpPurpose.RegenerateBackupCodes, Cancellation);

        (await Proofs().TryPeekAsync(token, userId, StepUpPurpose.DisableTwoFactor, Cancellation)).Should().BeFalse();
        (await Proofs().TryPeekAsync(token, Guid.NewGuid(), StepUpPurpose.RegenerateBackupCodes, Cancellation)).Should().BeFalse();
        (await Proofs().TryRedeemAsync(token, userId, StepUpPurpose.DisableTwoFactor, Cancellation)).Should().BeFalse();

        var second = await Proofs().MintAsync(userId, StepUpPurpose.RegenerateBackupCodes, Cancellation);
        (await Proofs().TryRedeemAsync(second, Guid.NewGuid(), StepUpPurpose.RegenerateBackupCodes, Cancellation)).Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-token")]
    public async Task An_unknown_step_up_proof_is_refused(string token)
    {
        (await Proofs().TryPeekAsync(token, userId, StepUpPurpose.RevealSecret, Cancellation)).Should().BeFalse();
        (await Proofs().TryRedeemAsync(token, userId, StepUpPurpose.RevealSecret, Cancellation)).Should().BeFalse();
    }

    [Fact]
    public async Task A_step_up_proof_expires()
    {
        var token = await Proofs().MintAsync(userId, StepUpPurpose.RevealSecret, Cancellation);

        clock.UtcNow += StepUpTokenLifetime.Value;

        (await Proofs().TryRedeemAsync(token, userId, StepUpPurpose.RevealSecret, Cancellation)).Should().BeFalse();
    }

    [Fact]
    public async Task A_passkey_enrolment_challenge_is_consumed_once_on_any_replica()
    {
        var token = await Passkeys().CreateEnrollmentChallengeAsync(userId, "My key", """{"opt":1}""", Cancellation);

        var consumed = await AtOnceAsync(() => Passkeys().ConsumeEnrollmentChallengeAsync(token, Cancellation));

        consumed.Where(entry => entry is not null).Should().ContainSingle()
            .Which.Should().Be(new WebAuthnEnrollmentChallengeEntry(userId, "My key", """{"opt":1}"""));
    }

    [Fact]
    public async Task Beginning_a_passkey_assertion_again_replaces_its_challenge()
    {
        const string parent = "parent-challenge";
        await Passkeys().CreateAssertionChallengeAsync(parent, userId, "password", """{"assert":1}""", Cancellation);
        await Passkeys().CreateAssertionChallengeAsync(parent, userId, "password", """{"assert":2}""", Cancellation);

        var consumed = await AtOnceAsync(() => Passkeys().ConsumeAssertionChallengeAsync(parent, Cancellation));

        consumed.Where(entry => entry is not null).Should().ContainSingle()
            .Which.Should().Be(new WebAuthnAssertionChallengeEntry(userId, "password", """{"assert":2}"""));
    }

    [Fact]
    public async Task A_hand_off_returns_the_whole_ticket_once()
    {
        var ticket = Ticket() with { TotpChallengeToken = "challenge-abc", AvailableMethods = ["totp", "backup_code"] };
        var token = await Handoffs().IssueAsync(ticket, Cancellation);

        token.Should().MatchRegex("^[A-Za-z0-9_-]{43}$", "it travels in a redirect query string");
        (await Handoffs().ResolveAndConsumeAsync(token, Verifier, Cancellation)).Should().BeEquivalentTo(ticket);
        await Redeeming(token, Verifier).Should().ThrowAsync<OidcHandoffInvalidException>();
    }

    [Fact]
    public async Task A_wrong_verifier_burns_the_hand_off()
    {
        var token = await Handoffs().IssueAsync(Ticket(), Cancellation);

        await Redeeming(token, "not-the-verifier").Should().ThrowAsync<OidcHandoffInvalidException>();

        await Redeeming(token, Verifier).Should().ThrowAsync<OidcHandoffInvalidException>();
    }

    [Fact]
    public async Task A_hand_off_without_a_commitment_can_never_be_redeemed()
    {
        var token = await Handoffs().IssueAsync(Ticket() with { BindingChallenge = null! }, Cancellation);

        await Redeeming(token, Verifier).Should().ThrowAsync<OidcHandoffInvalidException>();
    }

    [Fact]
    public async Task A_hand_off_lives_sixty_seconds()
    {
        var inTime = await Handoffs().IssueAsync(Ticket(), Cancellation);
        var late = await Handoffs().IssueAsync(Ticket(), Cancellation);

        clock.UtcNow += TimeSpan.FromSeconds(59);
        await Redeeming(inTime, Verifier).Should().NotThrowAsync();
        clock.UtcNow += TimeSpan.FromSeconds(1);
        await Redeeming(late, Verifier).Should().ThrowAsync<OidcHandoffInvalidException>();
    }

    [Fact]
    public async Task A_reset_link_is_used_once()
    {
        var adminId = Guid.NewGuid();
        var token = await ResetLinks().IssueResetTokenAsync(userId, adminId, Cancellation);

        (await ResetLinks().ResolveAndConsumeAsync(token, Cancellation)).Should().Be(new TotpResetTokenResolution(userId, adminId));

        var again = () => ResetLinks().ResolveAndConsumeAsync(token, Cancellation);
        await again.Should().ThrowAsync<TotpResetTokenInvalidException>();
    }

    [Fact]
    public async Task A_reset_link_expires()
    {
        var token = await ResetLinks().IssueResetTokenAsync(userId, Guid.NewGuid(), Cancellation);

        clock.UtcNow += TotpResetTokenService.TokenTtl;

        var late = () => ResetLinks().ResolveAndConsumeAsync(token, Cancellation);
        await late.Should().ThrowAsync<TotpResetTokenInvalidException>();
    }

    private static OidcHandoffTicket Ticket() => new(
        Guid.NewGuid(),
        ChallengeBinding.Compute(Verifier),
        Guid.NewGuid(),
        IdpRefreshToken: "idp-refresh",
        IdpAccessTokenExpiresAt: new DateTimeOffset(2026, 4, 28, 11, 0, 0, TimeSpan.Zero));

    private static async Task<T[]> AtOnceAsync<T>(Func<Task<T>> request)
    {
        var requests = Enumerable.Range(0, ParallelRequests).Select(_ => request()).ToArray();
        return await Task.WhenAll(requests);
    }

    private Func<Task> Redeeming(string token, string verifier) =>
        () => Handoffs().ResolveAndConsumeAsync(token, verifier, Cancellation);

    private TotpChallengeStore Challenges() => new(Replica());

    private StepUpTokenStore Proofs() => new(Replica());

    private WebAuthnChallengeStore Passkeys() =>
        new(Replica(), Options.Create(new WebAuthnOptions { RpId = "localhost", ChallengeTtlSeconds = 300 }));

    private OidcHandoffStore Handoffs() => new(Replica());

    private TotpResetTokenService ResetLinks() => new(Replica());

    private PostgresOneTimeTokens Replica()
    {
        var replica = TestDbContextFactory.Create(database, ensureFresh: false);
        replicas.Add(replica);
        return new PostgresOneTimeTokens(replica, TestDbContextFactory.DataProtectionProvider, clock);
    }
}
