using AwesomeAssertions;
using Reeve.Application.Authentication;
using Reeve.Infrastructure.Authentication;
using StackExchange.Redis;

namespace Reeve.Infrastructure.IntegrationTests.Authentication;

[Collection("RedisIntegration")]
public sealed class RedisOidcHandoffStoreTests : IAsyncLifetime
{
    private const string Verifier = "reeve-native-oidc-golden-verifier";
    private const string Challenge = "qSLRL5Zg0WSzIajIOcXkYc1X2XBu2r5ZeyX8GgyMB3o";

    private readonly RedisContainerFixture redisFixture;
    private IConnectionMultiplexer multiplexer = null!;
    private TestClock clock = null!;

    public RedisOidcHandoffStoreTests(RedisContainerFixture redisFixture)
    {
        this.redisFixture = redisFixture;
    }

    public async ValueTask InitializeAsync()
    {
        multiplexer = await redisFixture.ConnectAsync();
        clock = new TestClock(new DateTimeOffset(2026, 4, 28, 10, 0, 0, TimeSpan.Zero));
    }

    public ValueTask DisposeAsync()
    {
        multiplexer.Dispose();
        return ValueTask.CompletedTask;
    }

    private RedisOidcHandoffStore NewReplica() => new(multiplexer, clock);

    private static OidcHandoffTicket Ticket() => new(
        Guid.Parse("11111111-1111-1111-1111-111111111111"),
        Challenge,
        Guid.Parse("22222222-2222-2222-2222-222222222222"),
        IdpRefreshToken: "idp-refresh",
        IdpAccessTokenExpiresAt: null);

    [Fact]
    public async Task A_handoff_issued_on_one_replica_is_redeemable_on_another()
    {
        var replicaA = NewReplica();
        var replicaB = NewReplica();

        var token = await replicaA.IssueAsync(Ticket());
        var resolved = await replicaB.ResolveAndConsumeAsync(token, Verifier);

        resolved.UserId.Should().Be(Guid.Parse("11111111-1111-1111-1111-111111111111"),
            "nothing pins /oidc/start and /native-exchange to the same replica, so the hand-off " +
            "must live in shared state");
        resolved.IdpRefreshToken.Should().Be("idp-refresh");
    }

    [Fact]
    public async Task A_handoff_can_only_be_redeemed_once_across_replicas()
    {
        var replicaA = NewReplica();
        var replicaB = NewReplica();
        var replicaC = NewReplica();

        var token = await replicaA.IssueAsync(Ticket());
        await replicaB.ResolveAndConsumeAsync(token, Verifier);

        var replay = async () => await replicaC.ResolveAndConsumeAsync(token, Verifier);
        await replay.Should().ThrowAsync<OidcHandoffInvalidException>(
            "single-use must be enforced in Redis (atomic GET+DEL), not in per-instance memory");
    }

    [Fact]
    public async Task Concurrent_redemptions_of_one_handoff_yield_exactly_one_winner()
    {
        var token = await NewReplica().IssueAsync(Ticket());

        var replicas = Enumerable.Range(0, 24).Select(_ => NewReplica()).ToArray();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var attempts = replicas.Select(replica => Task.Run(async () =>
        {
            await start.Task;
            try
            {
                await replica.ResolveAndConsumeAsync(token, Verifier);
                return true;
            }
            catch (OidcHandoffInvalidException)
            {
                return false;
            }
        })).ToArray();

        start.SetResult();
        var results = await Task.WhenAll(attempts);

        results.Count(won => won).Should().Be(1,
            "single-use has to survive concurrency, not merely sequence: only an atomic GET+DEL " +
            "stops two replicas both reading the ticket before either deletes it");
    }

    [Fact]
    public async Task A_handoff_redeemed_with_the_wrong_verifier_fails_and_is_consumed()
    {
        var store = NewReplica();

        var token = await store.IssueAsync(Ticket());

        var wrong = async () => await store.ResolveAndConsumeAsync(token, "not-the-verifier");
        await wrong.Should().ThrowAsync<OidcHandoffInvalidException>();

        var retry = async () => await store.ResolveAndConsumeAsync(token, Verifier);
        await retry.Should().ThrowAsync<OidcHandoffInvalidException>(
            "consume-then-verify holds on the Redis backend too");
    }

    [Fact]
    public async Task A_handoff_older_than_sixty_seconds_fails()
    {
        var store = NewReplica();

        var token = await store.IssueAsync(Ticket());
        clock.UtcNow = clock.UtcNow.AddSeconds(61);

        var expired = async () => await store.ResolveAndConsumeAsync(token, Verifier);
        await expired.Should().ThrowAsync<OidcHandoffInvalidException>(
            "the payload carries its own expiry so the window is enforced by the clock the rest of " +
            "the system uses, not only by a Redis TTL nobody can advance in a test");
    }

    [Fact]
    public async Task A_handoff_returns_the_whole_ticket_across_replicas()
    {
        var expiresAt = new DateTimeOffset(2026, 4, 28, 11, 0, 0, TimeSpan.Zero);
        var token = await NewReplica().IssueAsync(Ticket() with { IdpAccessTokenExpiresAt = expiresAt });

        var resolved = await NewReplica().ResolveAndConsumeAsync(token, Verifier);

        resolved.OidcProviderId.Should().Be(Guid.Parse("22222222-2222-2222-2222-222222222222"));
        resolved.IdpAccessTokenExpiresAt.Should().Be(expiresAt);
        resolved.TotpChallengeToken.Should().BeNull("this ticket owes no second factor");
    }

    [Fact]
    public async Task A_handoff_carries_a_pending_second_factor_through_to_the_exchange()
    {
        var token = await NewReplica().IssueAsync(Ticket() with
        {
            TotpChallengeToken = "challenge-abc",
            AvailableMethods = ["totp", "backup_code"],
        });

        var resolved = await NewReplica().ResolveAndConsumeAsync(token, Verifier);

        resolved.TotpChallengeToken.Should().Be("challenge-abc");
        resolved.AvailableMethods.Should().BeEquivalentTo(["totp", "backup_code"]);
    }

    [Fact]
    public async Task A_handoff_token_is_opaque_and_url_safe()
    {
        var token = await NewReplica().IssueAsync(Ticket());

        token.Should().MatchRegex("^[A-Za-z0-9_-]{43}$",
            "the token travels in a redirect query string: 256 bits of URL-safe base64, no padding");
    }

    [Fact]
    public async Task A_ticket_minted_without_a_commitment_can_never_be_redeemed()
    {
        var store = NewReplica();
        var token = await store.IssueAsync(Ticket() with { BindingChallenge = null! });

        var unbindable = async () => await store.ResolveAndConsumeAsync(token, Verifier);
        await unbindable.Should().ThrowAsync<OidcHandoffInvalidException>();
    }

    [Fact]
    public async Task A_handoff_at_fifty_nine_seconds_still_works()
    {
        var store = NewReplica();
        var token = await store.IssueAsync(Ticket());
        clock.UtcNow = clock.UtcNow.AddSeconds(59);

        var resolved = await store.ResolveAndConsumeAsync(token, Verifier);
        resolved.UserId.Should().Be(Guid.Parse("11111111-1111-1111-1111-111111111111"),
            "the boundary must be a real 60-second window, not an accidentally-zero one");
    }

    [Fact]
    public async Task An_unknown_token_fails()
    {
        var unknown = async () => await NewReplica().ResolveAndConsumeAsync(
            "qSLRL5Zg0WSzIajIOcXkYc1X2XBu2r5ZeyX8GgyMB3o", Verifier);
        await unknown.Should().ThrowAsync<OidcHandoffInvalidException>();
    }
}
