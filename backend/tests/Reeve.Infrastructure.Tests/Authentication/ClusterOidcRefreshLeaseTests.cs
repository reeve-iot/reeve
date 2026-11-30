using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Authentication;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Tests.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class ClusterOidcRefreshLeaseTests
{
    private const string SessionId = "session-secret-1";

    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);

    private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 10, 31, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task One_session_has_one_holder_and_another_session_is_independent()
    {
        var slots = new FakeSlots(time);
        var lease = new ClusterOidcRefreshLease(slots, NullLogger<ClusterOidcRefreshLease>.Instance);

        (await lease.TryTakeAsync(SessionId, "first", Ttl)).Should().Be(OidcRefreshLeaseOutcome.Taken);
        (await lease.TryTakeAsync(SessionId, "second", Ttl)).Should().Be(OidcRefreshLeaseOutcome.Held);
        (await lease.TryTakeAsync("another-session", "third", Ttl)).Should().Be(OidcRefreshLeaseOutcome.Taken);
    }

    [Fact]
    public async Task The_slot_key_does_not_carry_the_session_id()
    {
        var slots = new FakeSlots(time);
        var lease = new ClusterOidcRefreshLease(slots, NullLogger<ClusterOidcRefreshLease>.Instance);

        await lease.TryTakeAsync(SessionId, "first", Ttl);

        slots.Acquires.Single().Key.Should().NotContain(SessionId);
    }

    [Fact]
    public async Task A_take_asks_for_one_slot_for_the_ttl_and_the_lease_is_never_renewed()
    {
        var slots = new FakeSlots(time);
        var lease = new ClusterOidcRefreshLease(slots, NullLogger<ClusterOidcRefreshLease>.Instance);

        await lease.TryTakeAsync(SessionId, "first", Ttl);
        time.Advance(Ttl / 2);
        await lease.ReleaseAsync(SessionId, "first");

        var call = slots.Acquires.Single();
        call.Limit.Should().Be(1);
        call.Ttl.Should().Be(Ttl);
        call.Id.Should().Be("first");
        slots.Renews.Should().BeEmpty();
    }

    [Fact]
    public async Task A_release_is_by_id_and_runs_after_the_replica_stopped_serving()
    {
        var slots = Substitute.For<IClusterSlots>();
        slots.AcquireAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(new SlotAcquireResult.Acquired(Guid.NewGuid()), new SlotAcquireResult.NotServing());
        var lease = new ClusterOidcRefreshLease(slots, NullLogger<ClusterOidcRefreshLease>.Instance);

        (await lease.TryTakeAsync(SessionId, "first", Ttl)).Should().Be(OidcRefreshLeaseOutcome.Taken);
        (await lease.TryTakeAsync(SessionId, "second", Ttl)).Should().Be(OidcRefreshLeaseOutcome.Refused);
        await lease.ReleaseAsync(SessionId, "first");

        await slots.Received(1).ReleaseAsync(ClusterOidcRefreshLease.KeyOf(SessionId), "first", null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_lease_ends_at_its_time_to_live_and_the_next_taker_holds_it()
    {
        var slots = new FakeSlots(time);
        var lease = new ClusterOidcRefreshLease(slots, NullLogger<ClusterOidcRefreshLease>.Instance);
        await lease.TryTakeAsync(SessionId, "crashed", Ttl);

        time.Advance(Ttl + TimeSpan.FromSeconds(1));

        (await lease.TryTakeAsync(SessionId, "next", Ttl)).Should().Be(OidcRefreshLeaseOutcome.Taken);
    }

    [Fact]
    public async Task A_replica_that_is_not_serving_is_refused_and_holds_nothing()
    {
        var slots = new FakeSlots(time) { NextAcquire = new SlotAcquireResult.NotServing() };
        var lease = new ClusterOidcRefreshLease(slots, NullLogger<ClusterOidcRefreshLease>.Instance);

        (await lease.TryTakeAsync(SessionId, "first", Ttl)).Should().Be(OidcRefreshLeaseOutcome.Refused);

        slots.Releases.Should().BeEmpty();
    }

    [Fact]
    public async Task An_unknown_grant_retried_with_the_same_id_holds_the_slot_once()
    {
        var slots = new FakeSlots(time);
        var lease = new ClusterOidcRefreshLease(slots, NullLogger<ClusterOidcRefreshLease>.Instance);
        var key = ClusterOidcRefreshLease.KeyOf(SessionId);

        await slots.AcquireAsync(key, "first", 1, Ttl);
        slots.NextAcquire = new SlotAcquireResult.Unknown();

        (await lease.TryTakeAsync(SessionId, "first", Ttl)).Should().Be(OidcRefreshLeaseOutcome.Taken);

        slots.ValidRows(key).Should().Be(1);
        slots.Releases.Should().BeEmpty();
        (await lease.TryTakeAsync(SessionId, "peer", Ttl)).Should().Be(OidcRefreshLeaseOutcome.Held);
    }

    [Fact]
    public async Task An_unknown_grant_that_stays_unknown_is_refused_and_released_by_id()
    {
        var slots = Substitute.For<IClusterSlots>();
        slots.AcquireAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(new SlotAcquireResult.Unknown());
        var lease = new ClusterOidcRefreshLease(slots, NullLogger<ClusterOidcRefreshLease>.Instance);

        (await lease.TryTakeAsync(SessionId, "first", Ttl)).Should().Be(OidcRefreshLeaseOutcome.Refused);

        await slots.Received(2).AcquireAsync(Arg.Any<string>(), "first", 1, Ttl, Arg.Any<CancellationToken>());
        await slots.Received(1).ReleaseAsync(ClusterOidcRefreshLease.KeyOf(SessionId), "first", null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_unknown_grant_whose_retry_finds_the_replica_not_serving_is_released_by_id()
    {
        var slots = Substitute.For<IClusterSlots>();
        slots.AcquireAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(new SlotAcquireResult.Unknown(), new SlotAcquireResult.NotServing());
        var lease = new ClusterOidcRefreshLease(slots, NullLogger<ClusterOidcRefreshLease>.Instance);

        (await lease.TryTakeAsync(SessionId, "first", Ttl)).Should().Be(OidcRefreshLeaseOutcome.Refused);

        await slots.Received(1).ReleaseAsync(ClusterOidcRefreshLease.KeyOf(SessionId), "first", null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_database_error_surfaces_to_the_caller()
    {
        var slots = new FakeSlots(time) { AcquireFailure = new InvalidOperationException("the database is down") };
        var lease = new ClusterOidcRefreshLease(slots, NullLogger<ClusterOidcRefreshLease>.Instance);

        var act = () => lease.TryTakeAsync(SessionId, "first", Ttl);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task A_refresh_whose_lease_is_refused_answers_unavailable_without_calling_the_provider()
    {
        var store = Substitute.For<ISessionStore>();
        var lease = Substitute.For<IOidcRefreshLease>();
        lease.TryTakeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(OidcRefreshLeaseOutcome.Refused);
        var backchannel = Substitute.For<IOidcBackchannelClient>();
        var refresh = new OidcSessionRefresh(store, lease, backchannel, NullLogger.Instance, OidcSessionRefreshTimings.Default);
        var user = new CurrentUserResponse(Guid.NewGuid(), "u", "U", null, false, [], []);
        var session = new StoredSession(user.Id, user, DateTimeOffset.UtcNow, Guid.NewGuid(), "token", DateTimeOffset.UtcNow.AddMinutes(-1));
        var request = new OidcRefreshRequest("p", "https://idp/", "https://idp/m", "https://idp/t", "c", "s", "token");

        var outcome = await refresh.RunAsync(
            SessionId, session, request, (_, _, _) => Task.FromResult(user), CancellationToken.None);

        outcome.Verdict.Should().Be(OidcSessionRefreshVerdict.Unavailable);
        await backchannel.DidNotReceiveWithAnyArgs().RefreshTokensAsync(default!, default);
    }
}
