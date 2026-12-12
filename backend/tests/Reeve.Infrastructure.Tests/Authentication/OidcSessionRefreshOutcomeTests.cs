using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication;
using Xunit;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class OidcSessionRefreshOutcomeTests
{
    private const string SessionId = "session-outcome-1";

    [Fact]
    public async Task A_refresh_this_replica_performs_stores_the_result_and_reports_the_session_current()
    {
        var rig = new Rig();
        rig.Lease(OidcRefreshLeaseOutcome.Taken);
        rig.SessionReads(rig.Observed, rig.Synced);
        rig.IdpAnswers();
        rig.Store.ReplaceIdpRefreshTokenAsync(SessionId, "token", "rotated", Arg.Any<CancellationToken>()).Returns(true);
        rig.Store.WriteIdpRefreshAsync(SessionId, "rotated", Arg.Any<CurrentUserResponse>(), "rotated", Arg.Any<DateTimeOffset?>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var outcome = await rig.RunAsync();

        outcome.Verdict.Should().Be(OidcSessionRefreshVerdict.Current);
        outcome.Session.Should().BeSameAs(rig.Synced);
        await rig.Store.Received(1).WriteIdpRefreshAsync(
            SessionId, "rotated", Arg.Any<CurrentUserResponse>(), "rotated", Arg.Any<DateTimeOffset?>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
        await rig.LeaseStore.Received(1).ReleaseAsync(SessionId, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_superseded_write_still_settles_on_the_session_the_store_holds()
    {
        var rig = new Rig();
        rig.Lease(OidcRefreshLeaseOutcome.Taken);
        rig.SessionReads(rig.Observed, rig.Synced);
        rig.IdpAnswers();
        rig.Store.ReplaceIdpRefreshTokenAsync(SessionId, "token", "rotated", Arg.Any<CancellationToken>()).Returns(true);
        rig.Store.WriteIdpRefreshAsync(default!, default!, default!, default, default, default, default).ReturnsForAnyArgs(false);

        var outcome = await rig.RunAsync();

        outcome.Verdict.Should().Be(OidcSessionRefreshVerdict.Current);
        outcome.Session.Should().BeSameAs(rig.Synced);
    }

    [Fact]
    public async Task A_peer_that_finished_the_refresh_while_this_replica_waited_is_adopted()
    {
        var rig = new Rig();
        rig.Lease(OidcRefreshLeaseOutcome.Held);
        rig.SessionReads(rig.Synced);

        var outcome = await rig.RunAsync();

        outcome.Verdict.Should().Be(OidcSessionRefreshVerdict.Current);
        await rig.Backchannel.DidNotReceiveWithAnyArgs().RefreshTokensAsync(default!, default);
    }

    [Fact]
    public async Task A_session_that_vanished_while_this_replica_waited_has_ended()
    {
        var rig = new Rig();
        rig.Lease(OidcRefreshLeaseOutcome.Held);
        rig.SessionReads((StoredSession?)null);

        var outcome = await rig.RunAsync();

        outcome.Verdict.Should().Be(OidcSessionRefreshVerdict.Ended);
    }

    [Fact]
    public async Task A_session_read_that_fails_while_waiting_leaves_the_session_unavailable_not_ended()
    {
        var rig = new Rig();
        rig.Lease(OidcRefreshLeaseOutcome.Held);
        rig.Store.GetSessionAsync(SessionId, Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("redis down"));

        var outcome = await rig.RunAsync();

        outcome.Verdict.Should().Be(OidcSessionRefreshVerdict.Unavailable);
    }

    [Fact]
    public async Task A_peer_that_never_finishes_runs_the_wait_out_and_leaves_the_session_unavailable()
    {
        var rig = new Rig(waitBudget: TimeSpan.Zero);
        rig.Lease(OidcRefreshLeaseOutcome.Held);
        rig.SessionReads(rig.Observed);

        var outcome = await rig.RunAsync();

        outcome.Verdict.Should().Be(OidcSessionRefreshVerdict.Unavailable);
        await rig.Backchannel.DidNotReceiveWithAnyArgs().RefreshTokensAsync(default!, default);
    }

    [Fact]
    public async Task A_lease_store_that_fails_leaves_the_session_unavailable_and_still_tries_to_release()
    {
        var rig = new Rig();
        rig.LeaseStore.TryTakeAsync(default!, default!, default, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("redis down"));

        var outcome = await rig.RunAsync();

        outcome.Verdict.Should().Be(OidcSessionRefreshVerdict.Unavailable);
        await rig.LeaseStore.Received(1).ReleaseAsync(SessionId, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_cancelled_lease_request_is_propagated_after_the_lease_is_released()
    {
        var rig = new Rig();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        rig.LeaseStore.TryTakeAsync(default!, default!, default, default).ThrowsAsyncForAnyArgs(new OperationCanceledException(cancelled.Token));

        var act = () => rig.RunAsync(cancellationToken: cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        await rig.LeaseStore.Received(1).ReleaseAsync(SessionId, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_refresh_token_the_provider_rejects_ends_the_session_when_it_is_still_the_stored_token()
    {
        var rig = new Rig();
        rig.Lease(OidcRefreshLeaseOutcome.Taken);
        rig.SessionReads(rig.Observed);
        rig.Backchannel.RefreshTokensAsync(default!, default).ThrowsAsyncForAnyArgs(new OidcRefreshTokenRejectedException("invalid_grant"));
        rig.Store.DeleteSessionIfRefreshTokenAsync(SessionId, "token", Arg.Any<CancellationToken>()).Returns(true);

        var outcome = await rig.RunAsync();

        outcome.Verdict.Should().Be(OidcSessionRefreshVerdict.Ended);
    }

    [Fact]
    public async Task A_rejected_token_that_a_peer_already_replaced_leaves_the_peers_session_standing()
    {
        var rig = new Rig();
        rig.Lease(OidcRefreshLeaseOutcome.Taken);
        rig.SessionReads(rig.Observed, rig.Synced);
        rig.Backchannel.RefreshTokensAsync(default!, default).ThrowsAsyncForAnyArgs(new OidcRefreshTokenRejectedException("invalid_grant"));
        rig.Store.DeleteSessionIfRefreshTokenAsync(SessionId, "token", Arg.Any<CancellationToken>()).Returns(false);

        var outcome = await rig.RunAsync();

        outcome.Verdict.Should().Be(OidcSessionRefreshVerdict.Current);
    }

    [Fact]
    public async Task A_store_that_fails_while_ending_a_rejected_session_keeps_it_unavailable()
    {
        var rig = new Rig();
        rig.Lease(OidcRefreshLeaseOutcome.Taken);
        rig.SessionReads(rig.Observed);
        rig.Backchannel.RefreshTokensAsync(default!, default).ThrowsAsyncForAnyArgs(new OidcRefreshTokenRejectedException("invalid_grant"));
        rig.Store.DeleteSessionIfRefreshTokenAsync(default!, default!, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("redis down"));

        var outcome = await rig.RunAsync();

        outcome.Verdict.Should().Be(OidcSessionRefreshVerdict.Unavailable);
    }

    [Fact]
    public async Task A_provider_outage_keeps_the_session_unavailable_and_never_ends_it()
    {
        var rig = new Rig();
        rig.Lease(OidcRefreshLeaseOutcome.Taken);
        rig.SessionReads(rig.Observed);
        rig.Backchannel.RefreshTokensAsync(default!, default).ThrowsAsyncForAnyArgs(new HttpRequestException("idp down"));

        var outcome = await rig.RunAsync();

        outcome.Verdict.Should().Be(OidcSessionRefreshVerdict.Unavailable);
        await rig.Store.DidNotReceiveWithAnyArgs().DeleteSessionIfRefreshTokenAsync(default!, default!, default);
    }

    [Fact]
    public async Task A_rotated_token_that_cannot_be_stored_is_not_validated_and_the_session_settles_on_a_reread()
    {
        var rig = new Rig();
        rig.Lease(OidcRefreshLeaseOutcome.Taken);
        rig.SessionReads(rig.Observed, rig.Synced);
        rig.IdpAnswers();
        rig.Store.ReplaceIdpRefreshTokenAsync(default!, default!, default!, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("redis down"));

        var outcome = await rig.RunAsync();

        outcome.Verdict.Should().Be(OidcSessionRefreshVerdict.Current);
        outcome.Session.Should().BeSameAs(rig.Synced);
        await rig.Backchannel.DidNotReceiveWithAnyArgs().ValidateRefreshAsync(default!, default!, default);
    }

    [Fact]
    public async Task A_role_sync_that_fails_keeps_the_rotated_token_and_leaves_the_session_unavailable()
    {
        var rig = new Rig();
        rig.Lease(OidcRefreshLeaseOutcome.Taken);
        rig.SessionReads(rig.Observed);
        rig.IdpAnswers();
        rig.Store.ReplaceIdpRefreshTokenAsync(SessionId, "token", "rotated", Arg.Any<CancellationToken>()).Returns(true);
        rig.RolesFail = true;

        var outcome = await rig.RunAsync();

        outcome.Verdict.Should().Be(OidcSessionRefreshVerdict.Unavailable);
        await rig.Store.DidNotReceiveWithAnyArgs().WriteIdpRefreshAsync(default!, default!, default!, default, default, default, default);
    }

    [Fact]
    public async Task A_session_store_write_that_fails_after_the_sync_settles_on_a_reread()
    {
        var rig = new Rig();
        rig.Lease(OidcRefreshLeaseOutcome.Taken);
        rig.SessionReads(rig.Observed, rig.Synced);
        rig.IdpAnswers();
        rig.Store.ReplaceIdpRefreshTokenAsync(SessionId, "token", "rotated", Arg.Any<CancellationToken>()).Returns(true);
        rig.Store.WriteIdpRefreshAsync(default!, default!, default!, default, default, default, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("redis down"));

        var outcome = await rig.RunAsync();

        outcome.Verdict.Should().Be(OidcSessionRefreshVerdict.Current);
        outcome.Session.Should().BeSameAs(rig.Synced);
    }

    [Fact]
    public async Task A_session_read_that_fails_under_the_lease_leaves_the_session_unavailable()
    {
        var rig = new Rig();
        rig.Lease(OidcRefreshLeaseOutcome.Taken);
        rig.Store.GetSessionAsync(SessionId, Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("redis down"));

        var outcome = await rig.RunAsync();

        outcome.Verdict.Should().Be(OidcSessionRefreshVerdict.Unavailable);
        await rig.Backchannel.DidNotReceiveWithAnyArgs().RefreshTokensAsync(default!, default);
    }

    [Fact]
    public async Task A_session_that_lost_its_refresh_token_under_the_lease_is_not_refreshed()
    {
        var rig = new Rig();
        rig.Lease(OidcRefreshLeaseOutcome.Taken);
        rig.SessionReads(rig.Observed with { IdpRefreshToken = null });

        var outcome = await rig.RunAsync();

        outcome.Verdict.Should().Be(OidcSessionRefreshVerdict.Unavailable);
        await rig.Backchannel.DidNotReceiveWithAnyArgs().RefreshTokensAsync(default!, default);
    }

    [Fact]
    public async Task A_session_without_a_refresh_token_is_refused_up_front()
    {
        var rig = new Rig();

        var act = () => rig.RunAsync(session: rig.Observed with { IdpRefreshToken = null });

        await act.Should().ThrowAsync<ArgumentException>();
    }

    private sealed class Rig
    {
        private readonly OidcSessionRefresh refresh;
        private readonly CurrentUserResponse user = new(Guid.NewGuid(), "u", "U", null, false, [], []);
        private readonly OidcRefreshRequest request = new("p", "https://idp/", "https://idp/m", "https://idp/t", "c", "s", "token");

        public Rig(TimeSpan? waitBudget = null)
        {
            Store = Substitute.For<ISessionStore>();
            LeaseStore = Substitute.For<IOidcRefreshLease>();
            Backchannel = Substitute.For<IOidcBackchannelClient>();
            var created = new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);
            Observed = new StoredSession(user.Id, user, created, Guid.NewGuid(), "token", created.AddMinutes(-1), created);
            Synced = Observed with { LastOidcRoleSyncAt = created.AddMinutes(5) };
            refresh = new OidcSessionRefresh(
                Store, LeaseStore, Backchannel, NullLogger.Instance,
                new OidcSessionRefreshTimings(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(10), waitBudget ?? TimeSpan.FromSeconds(15), TimeSpan.FromMilliseconds(1)));
        }

        public ISessionStore Store { get; }

        public IOidcRefreshLease LeaseStore { get; }

        public IOidcBackchannelClient Backchannel { get; }

        public StoredSession Observed { get; }

        public StoredSession Synced { get; }

        public bool RolesFail { get; set; }

        public void Lease(OidcRefreshLeaseOutcome outcome) =>
            LeaseStore.TryTakeAsync(SessionId, Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(outcome);

        public void SessionReads(params StoredSession?[] sequence) =>
            Store.GetSessionAsync(SessionId, Arg.Any<CancellationToken>())
                .Returns(sequence[0], sequence.Skip(1).ToArray());

        public void IdpAnswers()
        {
            Backchannel.RefreshTokensAsync(Arg.Any<OidcRefreshRequest>(), Arg.Any<CancellationToken>())
                .Returns(new OidcRefreshAnswer("id", "rotated", 3600));
            Backchannel.ValidateRefreshAsync(Arg.Any<OidcRefreshRequest>(), Arg.Any<OidcRefreshAnswer>(), Arg.Any<CancellationToken>())
                .Returns(new OidcExchangeResult(
                    new OidcAuthenticatedUser("sub", "u@example.com", true, "U", "u", "p"), "rotated", Observed.CreatedAt.AddHours(1)));
        }

        public Task<OidcSessionRefreshOutcome> RunAsync(StoredSession? session = null, CancellationToken cancellationToken = default) =>
            refresh.RunAsync(
                SessionId, session ?? Observed, request,
                (_, _, _) => RolesFail ? throw new InvalidOperationException("role sync failed") : Task.FromResult(user),
                cancellationToken);
    }
}
