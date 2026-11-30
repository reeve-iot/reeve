using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Tests.Plugins.Workloads;

public sealed class WorkloadPresenceSweeperTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid InstanceA = new("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid InstanceB = new("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    private readonly WorkloadPresenceStoreFake presence = new();
    private readonly FakeNotifier notifier = new();
    private readonly WorkloadPresenceSweeper sweeper;

    public WorkloadPresenceSweeperTests()
    {
        var clock = Substitute.For<IWorkloadClock>();
        clock.UtcNow.Returns(Now);
        sweeper = new WorkloadPresenceSweeper(presence, notifier, clock, Substitute.For<ILogger<WorkloadPresenceSweeper>>());
    }

    private static WorkloadPresenceEntry Entry(Guid instanceId, DateTimeOffset lastHeartbeat, Guid? sessionId = null)
        => new(instanceId, "replica-x", sessionId ?? Guid.NewGuid(), "spec", "1.0.0", null, "1", "1", lastHeartbeat, lastHeartbeat,
            HeartbeatPolicy.DefaultHeartbeatSeconds);

    [Fact]
    public async Task Stale_entry_is_evicted_and_raises_a_heartbeat_timeout_event()
    {
        var stale = Entry(InstanceA, Now.AddSeconds(-120));
        await presence.UpsertAsync(stale);

        var evicted = await sweeper.SweepAsync();

        evicted.Should().Be(1);
        (await presence.TryGetAsync(InstanceA)).Should().BeNull();
        notifier.Events.Should().ContainSingle(e =>
            e.Kind == WorkloadPresenceEventKind.HeartbeatTimeout
            && e.InstanceId == InstanceA
            && e.SessionId == stale.SessionId);
    }

    [Fact]
    public async Task After_presence_could_not_be_read_a_lapsed_entry_survives_one_liveness_window_of_answers()
    {
        var now = Now;
        var clock = Substitute.For<IWorkloadClock>();
        clock.UtcNow.Returns(_ => now);
        var guarded = new WorkloadPresenceSweeper(presence, notifier, clock, Substitute.For<ILogger<WorkloadPresenceSweeper>>());
        await presence.UpsertAsync(Entry(InstanceA, Now.AddSeconds(-120)));

        presence.FaultReads = true;
        (await guarded.SweepAsync()).Should().Be(0);
        presence.FaultReads = false;
        now = Now.AddSeconds(30);
        (await guarded.SweepAsync()).Should().Be(0, "the heartbeats that failed while the store was away get a window to land");
        now = Now.AddSeconds(30) + HeartbeatPolicy.LivenessTimeout(HeartbeatPolicy.DefaultHeartbeatSeconds);
        (await guarded.SweepAsync()).Should().Be(0);

        now += TimeSpan.FromSeconds(1);
        (await guarded.SweepAsync()).Should().Be(1);
        (await presence.TryGetAsync(InstanceA)).Should().BeNull();
    }

    [Fact]
    public async Task Fresh_entry_survives_the_sweep()
    {
        await presence.UpsertAsync(Entry(InstanceB, Now.AddSeconds(-10)));

        var evicted = await sweeper.SweepAsync();

        evicted.Should().Be(0);
        (await presence.TryGetAsync(InstanceB)).Should().NotBeNull();
        notifier.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task Sweep_evicts_only_the_stale_entries_in_a_mixed_set()
    {
        await presence.UpsertAsync(Entry(InstanceA, Now.AddSeconds(-200)));
        await presence.UpsertAsync(Entry(InstanceB, Now.AddSeconds(-5)));

        var evicted = await sweeper.SweepAsync();

        evicted.Should().Be(1);
        (await presence.TryGetAsync(InstanceA)).Should().BeNull();
        (await presence.TryGetAsync(InstanceB)).Should().NotBeNull();
    }

    [Fact]
    public async Task A_session_whose_heartbeat_advanced_within_the_window_is_not_swept()
    {
        var entry = Entry(InstanceA, Now.AddSeconds(-200)) with { LastHeartbeatUtc = Now.AddSeconds(-10) };
        await presence.UpsertAsync(entry);

        var evicted = await sweeper.SweepAsync();

        evicted.Should().Be(0);
        (await presence.TryGetAsync(InstanceA)).Should().NotBeNull("a session touched within the window must survive");
    }

    [Fact]
    public async Task A_session_with_a_fresh_heartbeat_but_an_expired_token_is_swept()
    {
        var entry = Entry(InstanceA, Now.AddSeconds(-5)) with { TokenExpiresAtUtc = Now.AddSeconds(-1) };
        await presence.UpsertAsync(entry);

        var evicted = await sweeper.SweepAsync();

        evicted.Should().Be(1);
        (await presence.TryGetAsync(InstanceA)).Should().BeNull("an expired-token session is evicted");
        notifier.Events.Should().ContainSingle(e => e.Kind == WorkloadPresenceEventKind.HeartbeatTimeout && e.InstanceId == InstanceA);
    }

    [Fact]
    public async Task A_session_with_a_future_token_expiry_and_fresh_heartbeat_survives()
    {
        var entry = Entry(InstanceA, Now.AddSeconds(-5)) with { TokenExpiresAtUtc = Now.AddHours(1) };
        await presence.UpsertAsync(entry);

        var evicted = await sweeper.SweepAsync();

        evicted.Should().Be(0);
        (await presence.TryGetAsync(InstanceA)).Should().NotBeNull();
    }

    private sealed class FakeNotifier : IWorkloadPresenceNotifier
    {
        public readonly List<WorkloadPresenceEvent> Events = new();

        public ValueTask EmitAsync(WorkloadPresenceEvent presenceEvent, CancellationToken cancellationToken = default)
        {
            Events.Add(presenceEvent);
            return ValueTask.CompletedTask;
        }

        public IDisposable Subscribe(Func<WorkloadPresenceEvent, CancellationToken, Task> observer)
            => throw new NotSupportedException();
    }
}
