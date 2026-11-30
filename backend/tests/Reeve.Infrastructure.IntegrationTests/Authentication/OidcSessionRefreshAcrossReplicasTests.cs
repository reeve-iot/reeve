using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Configuration;
using StackExchange.Redis;

namespace Reeve.Infrastructure.IntegrationTests.Authentication;

[Collection("RedisIntegration")]
public sealed class OidcSessionRefreshAcrossReplicasTests(RedisContainerFixture redisFixture) : IAsyncLifetime
{
    private const string FirstToken = "token-0";

    private const string SyncedRole = "idp-synced";

    private static readonly TimeSpan SlowFailure = TimeSpan.FromMilliseconds(600);

    private static readonly TimeSpan ShortBudget = TimeSpan.FromMilliseconds(200);

    private static readonly OidcSessionRefreshTimings Patient = new(
        LeaseTtl: TimeSpan.FromSeconds(30),
        IdpTimeout: TimeSpan.FromSeconds(10),
        WaitBudget: TimeSpan.FromSeconds(10),
        PollInterval: TimeSpan.FromMilliseconds(20));

    private readonly FakeIdp idp = new();
    private IConnectionMultiplexer firstConnection = null!;
    private IConnectionMultiplexer secondConnection = null!;
    private RedisSessionStore firstStore = null!;
    private RedisSessionStore secondStore = null!;
    private readonly SharedOidcRefreshLeases leases = new();
    private SharedOidcRefreshLeases.ReplicaLease firstLease = null!;
    private SharedOidcRefreshLeases.ReplicaLease secondLease = null!;

    public async ValueTask InitializeAsync()
    {
        firstLease = leases.Replica();
        secondLease = leases.Replica();
        firstConnection = await redisFixture.ConnectAsync();
        secondConnection = await redisFixture.ConnectAsync();
        var options = Options.Create(new RedisOptions());
        firstStore = new RedisSessionStore(firstConnection, options, NSubstitute.Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>());
        secondStore = new RedisSessionStore(secondConnection, options, NSubstitute.Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>());
    }

    public ValueTask DisposeAsync()
    {
        firstConnection.Dispose();
        secondConnection.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task A_waiter_after_a_completed_refresh_gets_the_synced_session()
    {
        var (sessionId, read) = await CreateSessionAsync();
        var hold = idp.HoldNextCall();

        var first = Replica(firstStore).RunAsync(sessionId, read, Request(), ApplyRoles, CancellationToken.None);
        await hold.Entered;
        var second = Replica(secondStore).RunAsync(sessionId, read, Request(), ApplyRoles, CancellationToken.None);
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        hold.Release();
        var outcomes = await Task.WhenAll(first, second);

        idp.Calls.Should().Be(1);
        outcomes.Should().NotBeEmpty().And.AllSatisfy(outcome => AssertSynced(outcome, read));
        outcomes.Select(outcome => outcome.Session!.IdpRefreshToken).Should().AllBe("token-1");
        (await firstStore.GetSessionAsync(sessionId))!.IdpRefreshToken.Should().Be("token-1");
    }

    [Fact]
    public async Task A_waiter_is_not_served_while_the_holders_id_token_fails_validation()
    {
        var (sessionId, read) = await CreateSessionAsync();
        var hold = idp.HoldNextCall();
        var holder = Replica(firstStore).RunAsync(sessionId, read, Request(), ApplyRoles, CancellationToken.None);
        await hold.Entered;
        var waiter = Replica(secondStore, Patient with { WaitBudget = ShortBudget })
            .RunAsync(sessionId, read, Request(), ApplyRoles, CancellationToken.None);

        idp.ValidationFailure = new InvalidOidcCallbackException("The ID token is not signed by the provider.");
        idp.ValidationDelay = SlowFailure;
        hold.Release();

        var outcomes = await Task.WhenAll(holder, waiter);

        outcomes.Select(outcome => outcome.Verdict).Should().NotBeEmpty().And.OnlyContain(verdict => verdict == OidcSessionRefreshVerdict.Unavailable);
        idp.Calls.Should().Be(1);

        var stored = (await firstStore.GetSessionAsync(sessionId))!;
        stored.IdpRefreshToken.Should().Be("token-1");
        stored.LastOidcRoleSyncAt.Should().Be(read.LastOidcRoleSyncAt);
        stored.User.Roles.Should().NotContain(SyncedRole);
    }

    [Fact]
    public async Task A_waiter_is_not_served_while_the_holders_role_sync_fails()
    {
        var (sessionId, read) = await CreateSessionAsync();
        var hold = idp.HoldNextCall();
        var holder = Replica(firstStore).RunAsync(sessionId, read, Request(), ThrowingRoles, CancellationToken.None);
        await hold.Entered;
        var waiter = Replica(secondStore, Patient with { WaitBudget = ShortBudget })
            .RunAsync(sessionId, read, Request(), ApplyRoles, CancellationToken.None);

        hold.Release();

        var outcomes = await Task.WhenAll(holder, waiter);

        outcomes.Select(outcome => outcome.Verdict).Should().NotBeEmpty().And.OnlyContain(verdict => verdict == OidcSessionRefreshVerdict.Unavailable);
        idp.Calls.Should().Be(1);

        var stored = (await firstStore.GetSessionAsync(sessionId))!;
        stored.IdpRefreshToken.Should().Be("token-1");
        stored.LastOidcRoleSyncAt.Should().Be(read.LastOidcRoleSyncAt);
        stored.User.Roles.Should().NotContain(SyncedRole);
    }

    [Fact]
    public async Task A_request_arriving_between_the_token_store_and_the_role_sync_does_not_call_the_idp_again()
    {
        var (sessionId, read) = await CreateSessionAsync();
        var rolesEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRoles = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = Replica(firstStore).RunAsync(sessionId, read, Request(), GatedRoles, CancellationToken.None);

        (await AwaitStoredTokenAsync(sessionId, "token-1")).Should().BeTrue();
        await rolesEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var rotated = (await firstStore.GetSessionAsync(sessionId))!;
        rotated.IdpRefreshToken.Should().Be("token-1");
        rotated.LastOidcRoleSyncAt.Should().Be(read.LastOidcRoleSyncAt);
        var arrival = Replica(secondStore).RunAsync(sessionId, rotated, Request(), ApplyRoles, CancellationToken.None);
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        releaseRoles.TrySetResult();

        var outcomes = await Task.WhenAll(holder, arrival);

        idp.Calls.Should().Be(1);
        AssertSynced(outcomes[0], read);
        AssertSynced(outcomes[1], rotated);

        async Task<CurrentUserResponse> GatedRoles(OidcExchangeResult refreshed, StoredSession session, CancellationToken cancellationToken)
        {
            rolesEntered.TrySetResult();
            await releaseRoles.Task.WaitAsync(cancellationToken);
            return await ApplyRoles(refreshed, session, cancellationToken);
        }
    }

    [Fact]
    public async Task After_an_aborted_holder_a_waiter_follows_the_stored_token()
    {
        var (sessionId, read) = await CreateSessionAsync();
        var hold = idp.HoldNextCall();
        using var aborted = new CancellationTokenSource();

        var holder = Replica(firstStore).RunAsync(sessionId, read, Request(), ApplyRoles, aborted.Token);
        await hold.Entered;
        var waiter = Replica(secondStore).RunAsync(sessionId, read, Request(), ApplyRoles, CancellationToken.None);

        aborted.Cancel();
        var abandoned = await Record.ExceptionAsync(() => holder);
        hold.Release();
        var outcome = await waiter;

        abandoned.Should().BeAssignableTo<OperationCanceledException>();
        idp.Calls.Should().Be(2);

        AssertSynced(outcome, read);
        outcome.Session!.IdpRefreshToken.Should().Be("token-2");
    }

    [Fact]
    public async Task A_lost_lease_reply_that_landed_still_refreshes_once()
    {
        var (sessionId, read) = await CreateSessionAsync();
        firstLease.LoseTheReplyOfTheNextTake();

        (await RunWithoutThrowingAsync(firstStore, sessionId, read)).Verdict
            .Should().Be(OidcSessionRefreshVerdict.Unavailable);

        AssertSynced(await RunWithoutThrowingAsync(secondStore, sessionId, read), read);
        idp.Calls.Should().Be(1);
        leases.IsHeld(sessionId).Should().BeFalse();
    }

    [Fact]
    public async Task A_holders_reread_error_answers_unavailable_and_frees_the_lease()
    {
        var (sessionId, read) = await CreateSessionAsync();
        var faulty = new FaultySessionStore(firstStore).FaultOn(nameof(ISessionStore.GetSessionAsync));

        (await RunWithoutThrowingAsync(faulty, sessionId, read)).Verdict
            .Should().Be(OidcSessionRefreshVerdict.Unavailable);

        leases.IsHeld(sessionId).Should().BeFalse();
    }

    [Fact]
    public async Task A_final_write_error_is_resolved_by_a_reread()
    {
        var (sessionId, read) = await CreateSessionAsync();
        var faulty = new FaultySessionStore(firstStore)
            .FaultOn(nameof(ISessionStore.WriteIdpRefreshAsync), afterTheCall: true);

        AssertSynced(await RunWithoutThrowingAsync(faulty, sessionId, read), read);
    }

    [Fact]
    public async Task A_final_write_error_that_did_not_land_answers_unavailable()
    {
        var (sessionId, read) = await CreateSessionAsync();
        var faulty = new FaultySessionStore(firstStore).FaultOn(nameof(ISessionStore.WriteIdpRefreshAsync));

        (await RunWithoutThrowingAsync(faulty, sessionId, read)).Verdict
            .Should().Be(OidcSessionRefreshVerdict.Unavailable);

        var stored = (await firstStore.GetSessionAsync(sessionId))!;
        stored.IdpRefreshToken.Should().Be("token-1");
        stored.LastOidcRoleSyncAt.Should().Be(read.LastOidcRoleSyncAt);
        stored.IdpAccessTokenExpiresAt.Should().Be(read.IdpAccessTokenExpiresAt);
    }

    [Fact]
    public async Task A_request_holding_a_read_from_before_a_peers_refresh_does_not_spend_the_token_again()
    {
        var (sessionId, read) = await CreateSessionAsync();
        (await Replica(firstStore).RunAsync(sessionId, read, Request(), ApplyRoles, CancellationToken.None))
            .Verdict.Should().Be(OidcSessionRefreshVerdict.Current);

        var late = await Replica(secondStore).RunAsync(sessionId, read, Request(), ApplyRoles, CancellationToken.None);

        idp.Calls.Should().Be(1);
        AssertSynced(late, read);
        late.Session!.IdpRefreshToken.Should().Be("token-1");
    }

    [Fact]
    public async Task A_request_whose_own_token_a_peer_already_rotated_spends_the_stored_one()
    {
        var (sessionId, read) = await CreateSessionAsync();
        idp.ValidationFailure = new InvalidOidcCallbackException("The ID token is not signed by the provider.");
        (await Replica(firstStore).RunAsync(sessionId, read, Request(), ApplyRoles, CancellationToken.None))
            .Verdict.Should().Be(OidcSessionRefreshVerdict.Unavailable);

        var rotated = (await firstStore.GetSessionAsync(sessionId))!;
        rotated.IdpRefreshToken.Should().Be("token-1");
        rotated.LastOidcRoleSyncAt.Should().Be(read.LastOidcRoleSyncAt);

        idp.ValidationFailure = null;
        var outcome = await Replica(secondStore).RunAsync(sessionId, read, Request(), ApplyRoles, CancellationToken.None);

        AssertSynced(outcome, read);
        outcome.Session!.IdpRefreshToken.Should().Be("token-2");
        idp.Calls.Should().Be(2);
    }

    [Fact]
    public async Task A_refresh_token_the_idp_refuses_ends_the_session()
    {
        var (sessionId, read) = await CreateSessionAsync(refreshToken: "revoked-at-the-idp");

        var outcome = await Replica(firstStore).RunAsync(sessionId, read, Request(), ApplyRoles, CancellationToken.None);

        outcome.Verdict.Should().Be(OidcSessionRefreshVerdict.Ended);
        (await firstStore.GetSessionAsync(sessionId)).Should().BeNull();
    }

    [Fact]
    public async Task An_unreachable_idp_keeps_the_session_and_its_token_for_the_next_request()
    {
        var (sessionId, read) = await CreateSessionAsync();
        idp.Failure = new HttpRequestException("The identity provider is unreachable.");

        var outage = await Replica(firstStore).RunAsync(sessionId, read, Request(), ApplyRoles, CancellationToken.None);

        outage.Verdict.Should().Be(OidcSessionRefreshVerdict.Unavailable);
        (await firstStore.GetSessionAsync(sessionId))!.IdpRefreshToken.Should().Be(FirstToken);

        idp.Failure = null;
        var recovered = await Replica(secondStore).RunAsync(sessionId, read, Request(), ApplyRoles, CancellationToken.None);

        AssertSynced(recovered, read);
        recovered.Session!.IdpRefreshToken.Should().Be("token-1");
    }

    [Fact]
    public async Task An_idp_that_does_not_answer_in_time_keeps_the_session()
    {
        var (sessionId, read) = await CreateSessionAsync();
        idp.HoldNextCall();

        var outcome = await Replica(firstStore, Patient with { IdpTimeout = TimeSpan.FromMilliseconds(200) })
            .RunAsync(sessionId, read, Request(), ApplyRoles, CancellationToken.None);

        outcome.Verdict.Should().Be(OidcSessionRefreshVerdict.Unavailable);
        (await firstStore.GetSessionAsync(sessionId))!.IdpRefreshToken.Should().Be(FirstToken);
    }

    [Fact]
    public async Task A_waiter_gives_up_after_its_budget_without_calling_the_idp_or_touching_the_session()
    {
        var (sessionId, read) = await CreateSessionAsync();
        var hold = idp.HoldNextCall();
        var first = Replica(firstStore).RunAsync(sessionId, read, Request(), ApplyRoles, CancellationToken.None);
        await hold.Entered;

        var waiter = await Replica(secondStore, Patient with { WaitBudget = TimeSpan.FromMilliseconds(300) })
            .RunAsync(sessionId, read, Request(), ApplyRoles, CancellationToken.None);

        waiter.Verdict.Should().Be(OidcSessionRefreshVerdict.Unavailable);
        idp.Calls.Should().Be(1);
        (await firstStore.GetSessionAsync(sessionId))!.IdpRefreshToken.Should().Be(FirstToken);

        hold.Release();
        (await first).Session!.IdpRefreshToken.Should().Be("token-1");
    }

    [Fact]
    public async Task A_lease_left_by_a_crashed_holder_expires_and_the_next_request_refreshes()
    {
        var (sessionId, read) = await CreateSessionAsync();
        (await firstLease.TryTakeAsync(sessionId, "crashed-replica", TimeSpan.FromMilliseconds(400))).Should().Be(OidcRefreshLeaseOutcome.Taken);

        var outcome = await Replica(secondStore).RunAsync(sessionId, read, Request(), ApplyRoles, CancellationToken.None);

        AssertSynced(outcome, read);
        outcome.Session!.IdpRefreshToken.Should().Be("token-1");
        idp.Calls.Should().Be(1);
    }

    [Fact]
    public async Task A_lease_that_lapses_mid_refresh_cannot_overwrite_the_newer_token()
    {
        idp.DetectsReuse = false;
        var (sessionId, read) = await CreateSessionAsync();
        var slow = idp.HoldNextCall();
        var shortLease = Patient with { LeaseTtl = TimeSpan.FromMilliseconds(300) };
        var first = Replica(firstStore, shortLease).RunAsync(sessionId, read, Request(), ApplyRoles, CancellationToken.None);
        await slow.Entered;
        await Task.Delay(TimeSpan.FromMilliseconds(500));

        var second = await Replica(secondStore).RunAsync(sessionId, read, Request(), ApplyRoles, CancellationToken.None);
        slow.Release();
        var stale = await first;

        AssertSynced(second, read);
        second.Session!.IdpRefreshToken.Should().Be("token-1");
        AssertSynced(stale, read);
        stale.Session!.IdpRefreshToken.Should().Be("token-1");
        (await firstStore.GetSessionAsync(sessionId))!.IdpRefreshToken.Should().Be("token-1");
    }

    [Fact]
    public async Task A_refusal_of_a_token_a_peer_already_rotated_does_not_end_the_session_this_request()
    {
        idp.AccessTokenLifetime = TimeSpan.Zero;
        var (sessionId, read) = await CreateSessionAsync();
        var firstCall = idp.HoldNextCall();
        var secondCall = idp.HoldNextCall();
        var shortLease = Patient with { LeaseTtl = TimeSpan.FromMilliseconds(300) };
        var first = Replica(firstStore, shortLease).RunAsync(sessionId, read, Request(), ApplyRoles, CancellationToken.None);
        await firstCall.Entered;
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        var second = Replica(secondStore).RunAsync(sessionId, read, Request(), ApplyRoles, CancellationToken.None);
        await secondCall.Entered;

        firstCall.Release();
        (await first).Session!.IdpRefreshToken.Should().Be("token-1");
        secondCall.Release();
        var refused = await second;

        refused.Verdict.Should().Be(OidcSessionRefreshVerdict.Current);
        refused.Session!.IdpRefreshToken.Should().Be("token-1");
        (await firstStore.GetSessionAsync(sessionId)).Should().NotBeNull();

        var current = (await firstStore.GetSessionAsync(sessionId))!;
        var next = await Replica(firstStore).RunAsync(sessionId, current, Request(), ApplyRoles, CancellationToken.None);

        next.Verdict.Should().Be(OidcSessionRefreshVerdict.Ended);
        (await firstStore.GetSessionAsync(sessionId)).Should().BeNull();
    }

    [Fact]
    public async Task A_refresh_in_flight_does_not_resurrect_a_session_signed_out_meanwhile()
    {
        var (sessionId, read) = await CreateSessionAsync();
        var hold = idp.HoldNextCall();
        var refresh = Replica(firstStore).RunAsync(sessionId, read, Request(), ApplyRoles, CancellationToken.None);
        await hold.Entered;

        await secondStore.DeleteSessionAsync(sessionId, read.UserId);
        hold.Release();

        (await refresh).Verdict.Should().Be(OidcSessionRefreshVerdict.Ended);
        (await firstStore.GetSessionAsync(sessionId)).Should().BeNull();
    }

    [Fact]
    public async Task An_aborted_request_still_stores_the_rotated_token_the_provider_already_issued()
    {
        var (sessionId, read) = await CreateSessionAsync();
        var hold = idp.HoldNextCall();
        using var aborted = new CancellationTokenSource();

        var refresh = Replica(firstStore).RunAsync(sessionId, read, Request(), ApplyRoles, aborted.Token);
        await hold.Entered;
        aborted.Cancel();

        var abandoned = await Record.ExceptionAsync(() => refresh);
        hold.Release();

        abandoned.Should().BeAssignableTo<OperationCanceledException>();
        idp.Calls.Should().Be(1);
        (await AwaitStoredTokenAsync(sessionId, "token-1")).Should().BeTrue();

        var current = (await firstStore.GetSessionAsync(sessionId))!;
        var recovered = await Replica(secondStore).RunAsync(sessionId, current, Request(), ApplyRoles, CancellationToken.None);

        AssertSynced(recovered, current);
        recovered.Session!.IdpRefreshToken.Should().Be("token-2");
    }

    [Fact]
    public async Task A_lease_that_lapses_while_its_holder_hangs_lets_a_peer_finish_the_refresh()
    {
        var (sessionId, read) = await CreateSessionAsync();
        var hung = idp.HoldNextCall();
        var shortLease = Patient with { LeaseTtl = TimeSpan.FromMilliseconds(300) };
        var stuck = Replica(firstStore, shortLease).RunAsync(sessionId, read, Request(), ApplyRoles, CancellationToken.None);
        await hung.Entered;
        await Task.Delay(TimeSpan.FromMilliseconds(500));

        var takenOver = await Replica(secondStore).RunAsync(sessionId, read, Request(), ApplyRoles, CancellationToken.None);

        AssertSynced(takenOver, read);
        takenOver.Session!.IdpRefreshToken.Should().Be("token-1");

        hung.Release();
        var late = await stuck;

        AssertSynced(late, read);
        late.Session!.IdpRefreshToken.Should().Be("token-1");
        (await firstStore.GetSessionAsync(sessionId))!.IdpRefreshToken.Should().Be("token-1");
        idp.Calls.Should().Be(2);
    }

    [Fact]
    public async Task A_holder_that_fails_transiently_hands_the_refresh_to_the_next_request()
    {
        var (sessionId, read) = await CreateSessionAsync();
        idp.FailNextCall(new HttpRequestException("The identity provider is unreachable."));

        var failed = await Replica(firstStore).RunAsync(sessionId, read, Request(), ApplyRoles, CancellationToken.None);

        failed.Verdict.Should().Be(OidcSessionRefreshVerdict.Unavailable);

        var next = await Replica(secondStore).RunAsync(sessionId, read, Request(), ApplyRoles, CancellationToken.None);

        AssertSynced(next, read);
        next.Session!.IdpRefreshToken.Should().Be("token-1");
        idp.Calls.Should().Be(2);
    }

    [Fact]
    public async Task A_role_sync_that_fails_keeps_the_token_the_provider_just_issued()
    {
        var (sessionId, read) = await CreateSessionAsync();

        var failed = await Replica(firstStore).RunAsync(sessionId, read, Request(), ThrowingRoles, CancellationToken.None);

        failed.Verdict.Should().Be(OidcSessionRefreshVerdict.Unavailable);
        (await firstStore.GetSessionAsync(sessionId))!.IdpRefreshToken.Should().Be("token-1");

        var current = (await firstStore.GetSessionAsync(sessionId))!;
        var recovered = await Replica(secondStore).RunAsync(sessionId, current, Request(), ApplyRoles, CancellationToken.None);

        AssertSynced(recovered, current);
        recovered.Session!.IdpRefreshToken.Should().Be("token-2");
        idp.Calls.Should().Be(2);
    }

    [Fact]
    public async Task An_id_token_that_fails_validation_keeps_the_token_the_provider_just_issued()
    {
        var (sessionId, read) = await CreateSessionAsync();
        idp.ValidationFailure = new InvalidOidcCallbackException("The ID token is not signed by the provider.");

        var failed = await Replica(firstStore).RunAsync(sessionId, read, Request(), ApplyRoles, CancellationToken.None);

        failed.Verdict.Should().Be(OidcSessionRefreshVerdict.Unavailable);
        (await firstStore.GetSessionAsync(sessionId))!.IdpRefreshToken.Should().Be("token-1");

        idp.ValidationFailure = null;
        var current = (await firstStore.GetSessionAsync(sessionId))!;
        var recovered = await Replica(secondStore).RunAsync(sessionId, current, Request(), ApplyRoles, CancellationToken.None);

        AssertSynced(recovered, current);
        recovered.Session!.IdpRefreshToken.Should().Be("token-2");
        idp.Calls.Should().Be(2);
    }

    private static void AssertSynced(OidcSessionRefreshOutcome outcome, StoredSession observed)
    {
        outcome.Verdict.Should().Be(OidcSessionRefreshVerdict.Current);
        outcome.Session!.User.Roles.Should().Contain(SyncedRole);
        outcome.Session.LastOidcRoleSyncAt.Should().NotBe(observed.LastOidcRoleSyncAt);
        outcome.Session.IdpAccessTokenExpiresAt.Should().BeAfter(DateTimeOffset.UtcNow);
    }

    private async Task<bool> AwaitStoredTokenAsync(string sessionId, string expected)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (string.Equals((await firstStore.GetSessionAsync(sessionId))?.IdpRefreshToken, expected, StringComparison.Ordinal))
            {
                return true;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50));
        }

        return false;
    }

    private async Task<OidcSessionRefreshOutcome> RunWithoutThrowingAsync(
        ISessionStore store, string sessionId, StoredSession read, OidcSessionRefreshTimings? timings = null)
    {
        OidcSessionRefreshOutcome outcome = default;
        await FluentActions.Awaiting(async () =>
        {
            outcome = await Replica(store, timings).RunAsync(sessionId, read, Request(), ApplyRoles, CancellationToken.None);
        }).Should().NotThrowAsync();

        return outcome;
    }

    private OidcSessionRefresh Replica(ISessionStore store, OidcSessionRefreshTimings? timings = null) =>
        new(store, ReferenceEquals(store, secondStore) ? secondLease : firstLease, idp, NullLogger.Instance, timings ?? Patient);

    private async Task<(string SessionId, StoredSession Read)> CreateSessionAsync(string refreshToken = FirstToken)
    {
        idp.Issue(FirstToken);
        var userId = Guid.NewGuid();
        var sessionId = await firstStore.CreateSessionAsync(
            userId,
            new CurrentUserResponse(userId, "oidc-user", "OIDC User", "oidc-user@example.com", false, ["Household Member"], []),
            Guid.NewGuid(),
            refreshToken,
            DateTimeOffset.UtcNow.AddMinutes(-1));
        return (sessionId, (await firstStore.GetSessionAsync(sessionId))!);
    }

    private static OidcRefreshRequest Request() => new(
        "Authentik", "https://idp.example.com/", "https://idp.example.com/.well-known/openid-configuration",
        "https://idp.example.com/token", "reeve", "secret", "replaced-by-the-stored-token", "roles");

    private static Task<CurrentUserResponse> ApplyRoles(OidcExchangeResult refreshed, StoredSession session, CancellationToken cancellationToken) =>
        Task.FromResult(session.User with { Roles = [.. refreshed.User.IdpRoles, SyncedRole] });

    private static async Task<CurrentUserResponse> ThrowingRoles(OidcExchangeResult refreshed, StoredSession session, CancellationToken cancellationToken)
    {
        await Task.Delay(SlowFailure, cancellationToken);
        throw new InvalidOperationException("The role sync failed.");
    }

    private sealed class FaultySessionStore(ISessionStore inner) : ISessionStore
    {
        private string? faultedCall;
        private bool afterTheCall;

        public FaultySessionStore FaultOn(string call, bool afterTheCall = false)
        {
            faultedCall = call;
            this.afterTheCall = afterTheCall;
            return this;
        }

        public Task<string> CreateSessionAsync(Guid userId, CurrentUserResponse user, Guid? oidcProviderId = null, string? idpRefreshToken = null, DateTimeOffset? idpAccessTokenExpiresAt = null, CancellationToken cancellationToken = default) =>
            ThroughAsync(nameof(CreateSessionAsync), () => inner.CreateSessionAsync(userId, user, oidcProviderId, idpRefreshToken, idpAccessTokenExpiresAt, cancellationToken));

        public Task<bool> ReplaceIdpRefreshTokenAsync(string sessionId, string spentToken, string rotatedToken, CancellationToken cancellationToken = default) =>
            ThroughAsync(nameof(ReplaceIdpRefreshTokenAsync), () => inner.ReplaceIdpRefreshTokenAsync(sessionId, spentToken, rotatedToken, cancellationToken));

        public Task<bool> WriteIdpRefreshAsync(string sessionId, string expectedRefreshToken, CurrentUserResponse user, string? idpRefreshToken, DateTimeOffset? idpAccessTokenExpiresAt, DateTimeOffset lastOidcRoleSyncAt, CancellationToken cancellationToken = default) =>
            ThroughAsync(nameof(WriteIdpRefreshAsync), () => inner.WriteIdpRefreshAsync(sessionId, expectedRefreshToken, user, idpRefreshToken, idpAccessTokenExpiresAt, lastOidcRoleSyncAt, cancellationToken));

        public Task<bool> ReplaceSessionUserAsync(string sessionId, CurrentUserResponse user, CancellationToken cancellationToken = default) =>
            ThroughAsync(nameof(ReplaceSessionUserAsync), () => inner.ReplaceSessionUserAsync(sessionId, user, cancellationToken));

        public Task<bool> DeleteSessionIfRefreshTokenAsync(string sessionId, string refreshToken, CancellationToken cancellationToken = default) =>
            ThroughAsync(nameof(DeleteSessionIfRefreshTokenAsync), () => inner.DeleteSessionIfRefreshTokenAsync(sessionId, refreshToken, cancellationToken));

        public Task<StoredSession?> GetSessionAsync(string sessionId, CancellationToken cancellationToken = default) =>
            ThroughAsync(nameof(GetSessionAsync), () => inner.GetSessionAsync(sessionId, cancellationToken));

        public Task<SessionReadResult> GetSessionReadResultAsync(IReadOnlyCollection<string> sessionIds, CancellationToken cancellationToken = default) =>
            ThroughAsync(nameof(GetSessionReadResultAsync), () => inner.GetSessionReadResultAsync(sessionIds, cancellationToken));

        public Task DeleteSessionAsync(string sessionId, Guid userId, CancellationToken cancellationToken = default) =>
            ThroughVoidAsync(nameof(DeleteSessionAsync), () => inner.DeleteSessionAsync(sessionId, userId, cancellationToken));

        public Task DeleteAllUserSessionsAsync(Guid userId, CancellationToken cancellationToken = default) =>
            ThroughVoidAsync(nameof(DeleteAllUserSessionsAsync), () => inner.DeleteAllUserSessionsAsync(userId, cancellationToken));

        public Task RefreshSessionTtlAsync(string sessionId, Guid userId, CancellationToken cancellationToken = default) =>
            ThroughVoidAsync(nameof(RefreshSessionTtlAsync), () => inner.RefreshSessionTtlAsync(sessionId, userId, cancellationToken));

        private async Task<T> ThroughAsync<T>(string call, Func<Task<T>> real)
        {
            if (!afterTheCall) await FaultIfDueAsync(call);
            var result = await real();
            if (afterTheCall) await FaultIfDueAsync(call);
            return result;
        }

        private async Task ThroughVoidAsync(string call, Func<Task> real)
        {
            if (!afterTheCall) await FaultIfDueAsync(call);
            await real();
            if (afterTheCall) await FaultIfDueAsync(call);
        }

        private Task FaultIfDueAsync(string call)
        {
            if (!string.Equals(faultedCall, call, StringComparison.Ordinal))
            {
                return Task.CompletedTask;
            }

            faultedCall = null;
            return Task.FromException(
                new RedisTimeoutException(CommandFlags.None, "The reply was lost.", CommandStatus.Unknown));
        }
    }

    private sealed class FakeIdp : IOidcBackchannelClient
    {
        private readonly Lock tokens = new();
        private readonly HashSet<string> live = new(StringComparer.Ordinal);
        private readonly HashSet<string> spent = new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<HeldCall> holds = new();
        private readonly ConcurrentQueue<Exception> oneShotFailures = new();
        private bool familyRevoked;
        private int issued;
        private int calls;

        public int Calls => Volatile.Read(ref calls);

        public bool DetectsReuse { get; set; } = true;

        public TimeSpan AccessTokenLifetime { get; set; } = TimeSpan.FromHours(1);

        public TimeSpan ValidationDelay { get; set; }

        public Exception? Failure { get; set; }

        public Exception? ValidationFailure { get; set; }

        public void Issue(string token)
        {
            lock (tokens)
            {
                live.Add(token);
            }
        }

        public void FailNextCall(Exception failure) => oneShotFailures.Enqueue(failure);

        public HeldCall HoldNextCall()
        {
            var hold = new HeldCall();
            holds.Enqueue(hold);
            return hold;
        }

        public Task<OidcExchangeResult> ExchangeCodeForUserAsync(OidcBackchannelRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async Task<OidcRefreshAnswer> RefreshTokensAsync(OidcRefreshRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref calls);
            if (holds.TryDequeue(out var hold))
            {
                hold.Enter();
                await hold.WaitAsync(cancellationToken);
            }

            if (oneShotFailures.TryDequeue(out var once))
            {
                throw once;
            }

            if (Failure is { } failure)
            {
                throw failure;
            }

            lock (tokens)
            {
                var canSpend = !spent.Contains(request.RefreshToken) && live.Contains(request.RefreshToken)
                    || spent.Contains(request.RefreshToken) && !DetectsReuse;
                if (familyRevoked || !canSpend)
                {
                    familyRevoked = true;
                    throw new OidcRefreshTokenRejectedException("invalid_grant");
                }

                spent.Add(request.RefreshToken);
                var next = $"token-{++issued}";
                live.Add(next);
                return new OidcRefreshAnswer($"id-token-{next}", next, 3600);
            }
        }

        public async Task<OidcExchangeResult> ValidateRefreshAsync(OidcRefreshRequest request, OidcRefreshAnswer answer, CancellationToken cancellationToken = default)
        {
            if (ValidationDelay > TimeSpan.Zero)
            {
                await Task.Delay(ValidationDelay, cancellationToken);
            }

            if (ValidationFailure is { } failure)
            {
                throw failure;
            }

            return new OidcExchangeResult(
                new OidcAuthenticatedUser("subject", null, false, null, null, "Authentik", ["Administrator"]),
                answer.RefreshToken,
                DateTimeOffset.UtcNow + AccessTokenLifetime);
        }
    }

    private sealed class HeldCall
    {
        private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        public void Enter() => entered.TrySetResult();

        public void Release() => released.TrySetResult();

        public Task WaitAsync(CancellationToken cancellationToken) => released.Task.WaitAsync(cancellationToken);
    }
}
