using AwesomeAssertions;
using System.Threading.Channels;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.HealthChecks;
using Reeve.Infrastructure.Plugins.Mqtt;

namespace Reeve.Infrastructure.Tests.HealthChecks;

public sealed class CoordinationHealthCheckTests
{
    [Fact]
    public async Task A_foreign_row_whose_lease_does_not_advance_is_not_a_live_peer()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-10-01T10:00:00Z"));
        var heartbeat = clock.GetUtcNow();
        var membership = Membership(() => [Member("replica-self", heartbeat), Member("dead-peer", heartbeat)]);
        var logger = Substitute.For<ILogger<CoordinationPeerMonitor>>();
        var monitor = Create(false, membership, logger, clock);

        await monitor.RefreshOnceAsync();
        clock.Advance(TimeSpan.FromMinutes(1));
        await monitor.RefreshOnceAsync();
        clock.Advance(TimeSpan.FromMinutes(1));
        await monitor.RefreshOnceAsync();
        clock.Advance(TimeSpan.FromMinutes(2));
        await monitor.RefreshOnceAsync();

        monitor.Current.Status.Should().Be(HealthStatus.Healthy);
        logger.DidNotReceive().Log(LogLevel.Warning, Arg.Any<EventId>(), Arg.Any<object>(), Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());
    }

    [Fact]
    public async Task A_peer_is_degraded_only_after_its_lease_advances_for_the_grace_period()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-10-01T10:00:00Z"));
        var heartbeat = clock.GetUtcNow();
        var membership = Membership(() => [Member("replica-peer", heartbeat)]);
        var logger = Substitute.For<ILogger<CoordinationPeerMonitor>>();
        var monitor = Create(false, membership, logger, clock);

        await monitor.RefreshOnceAsync();
        clock.Advance(TimeSpan.FromSeconds(10));
        heartbeat = clock.GetUtcNow();
        await monitor.RefreshOnceAsync();
        monitor.Current.Status.Should().Be(HealthStatus.Healthy);

        clock.Advance(TimeSpan.FromMinutes(2));
        heartbeat = clock.GetUtcNow();
        await monitor.RefreshOnceAsync();
        monitor.Current.Status.Should().Be(HealthStatus.Healthy);

        clock.Advance(TimeSpan.FromMinutes(1));
        heartbeat = clock.GetUtcNow();
        await monitor.RefreshOnceAsync();
        monitor.Current.Status.Should().Be(HealthStatus.Degraded);
        logger.Received(1).Log(LogLevel.Warning, Arg.Any<EventId>(), Arg.Any<object>(), Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());

        clock.Advance(TimeSpan.FromMinutes(1));
        heartbeat = clock.GetUtcNow();
        await monitor.RefreshOnceAsync();
        logger.Received(1).Log(LogLevel.Warning, Arg.Any<EventId>(), Arg.Any<object>(), Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());
    }

    [Fact]
    public async Task A_stalled_peer_resets_grace_and_a_missing_peer_clears_the_report()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-10-01T10:00:00Z"));
        var heartbeat = clock.GetUtcNow();
        var present = true;
        var membership = Membership(() => present ? [Member("replica-peer", heartbeat)] : []);
        var monitor = Create(false, membership, Substitute.For<ILogger<CoordinationPeerMonitor>>(), clock);

        await monitor.RefreshOnceAsync();
        clock.Advance(TimeSpan.FromSeconds(10));
        heartbeat = clock.GetUtcNow();
        await monitor.RefreshOnceAsync();
        clock.Advance(TimeSpan.FromMinutes(2));
        await monitor.RefreshOnceAsync();
        monitor.Current.Status.Should().Be(HealthStatus.Healthy);

        clock.Advance(TimeSpan.FromSeconds(10));
        heartbeat = clock.GetUtcNow();
        await monitor.RefreshOnceAsync();
        clock.Advance(TimeSpan.FromMinutes(2));
        heartbeat = clock.GetUtcNow();
        await monitor.RefreshOnceAsync();
        monitor.Current.Status.Should().Be(HealthStatus.Healthy);
        clock.Advance(TimeSpan.FromMinutes(1));
        heartbeat = clock.GetUtcNow();
        await monitor.RefreshOnceAsync();
        monitor.Current.Status.Should().Be(HealthStatus.Degraded);

        present = false;
        await monitor.RefreshOnceAsync();
        monitor.Current.Status.Should().Be(HealthStatus.Healthy);
    }

    [Theory]
    [InlineData("fenced", true)]
    [InlineData("draining", true)]
    [InlineData("active", false)]
    public async Task A_fenced_draining_or_expired_member_is_never_a_peer(string state, bool leaseValid)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-10-01T10:00:00Z"));
        var membership = Membership(() => [Member("replica-peer", clock.GetUtcNow(), state, leaseValid)]);
        var monitor = Create(false, membership, Substitute.For<ILogger<CoordinationPeerMonitor>>(), clock);

        for (var i = 0; i < 5; i++)
        {
            await monitor.RefreshOnceAsync();
            clock.Advance(TimeSpan.FromMinutes(1));
        }

        monitor.Current.Status.Should().Be(HealthStatus.Healthy);
    }

    [Fact]
    public async Task Failed_membership_read_preserves_degraded_state_then_recovery_clears_it()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-10-01T10:00:00Z"));
        var heartbeat = clock.GetUtcNow();
        var unavailable = false;
        var recovered = false;
        var membership = Substitute.For<IClusterStatus>();
        membership.ReadAsync(Arg.Any<CancellationToken>())
            .Returns(_ => unavailable
                ? throw new InvalidOperationException("store unavailable")
                : Read(recovered ? [] : [Member("replica-peer", heartbeat)]));
        var logger = Substitute.For<ILogger<CoordinationPeerMonitor>>();
        var monitor = Create(false, membership, logger, clock);

        await monitor.RefreshOnceAsync();
        clock.Advance(TimeSpan.FromSeconds(10));
        heartbeat = clock.GetUtcNow();
        await monitor.RefreshOnceAsync();
        clock.Advance(TimeSpan.FromMinutes(3));
        heartbeat = clock.GetUtcNow();
        await monitor.RefreshOnceAsync();
        monitor.Current.Status.Should().Be(HealthStatus.Degraded);

        unavailable = true;
        await monitor.RefreshOnceAsync();
        monitor.Current.Status.Should().Be(HealthStatus.Degraded);
        logger.Received(1).Log(LogLevel.Warning, Arg.Any<EventId>(), Arg.Any<object>(),
            Arg.Is<Exception?>(exception => exception is InvalidOperationException),
            Arg.Any<Func<object, Exception?, string>>());

        unavailable = false;
        recovered = true;
        await monitor.RefreshOnceAsync();
        monitor.Current.Status.Should().Be(HealthStatus.Healthy);
    }

    [Fact]
    public async Task Clustered_node_does_not_run_the_monitor_loop()
    {
        var membership = Membership(() => [Member("replica-peer", DateTimeOffset.UtcNow)]);
        var monitor = Create(true, membership, Substitute.For<ILogger<CoordinationPeerMonitor>>(), new FakeTimeProvider());

        await monitor.StartAsync(CancellationToken.None);
        await monitor.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(1));

        monitor.Current.Status.Should().Be(HealthStatus.Healthy);
        monitor.Current.Description.Should().Contain("coordination is enabled");
        await membership.DidNotReceive().ReadAsync(Arg.Any<CancellationToken>());
        await monitor.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Hosted_loop_refreshes_repeatedly_and_stops_cleanly()
    {
        var clock = new SignalingFakeTimeProvider();
        var observedCalls = Channel.CreateUnbounded<int>();
        var callCount = 0;
        var membership = Substitute.For<IClusterStatus>();
        membership.ReadAsync(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var call = Interlocked.Increment(ref callCount);
                observedCalls.Writer.TryWrite(call);
                return Task.FromResult(Read([Member("replica-self", clock.GetUtcNow())]));
            });
        var monitor = Create(false, membership, Substitute.For<ILogger<CoordinationPeerMonitor>>(), clock);
        await monitor.StartAsync(CancellationToken.None);
        (await observedCalls.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(1);
        await clock.DelayRegistered.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        clock.Advance(TimeSpan.FromMinutes(1));
        (await observedCalls.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(2);
        await clock.DelayRegistered.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromMinutes(1));
        (await observedCalls.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(3);
        await clock.DelayRegistered.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await monitor.StopAsync(CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(1));
        await Task.Yield();

        callCount.Should().Be(3);
    }

    private static CoordinationPeerMonitor Create(bool clustered, IClusterStatus membership,
        ILogger<CoordinationPeerMonitor> logger, TimeProvider clock)
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-self");
        var options = new CoordinationOptions { Clustered = clustered };
        return new CoordinationPeerMonitor(
            new OwnershipCoordinationMode(Options.Create(options)),
            membership, identity, Options.Create(options), clock, logger);
    }

    private static IClusterStatus Membership(Func<IReadOnlyList<ClusterMemberStatus>> members)
    {
        var membership = Substitute.For<IClusterStatus>();
        membership.ReadAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Read(members()));
        return membership;
    }

    private static ClusterStatusRead Read(IReadOnlyList<ClusterMemberStatus> members) =>
        new() { ReadAt = DateTimeOffset.UtcNow, Members = members };

    private static ClusterMemberStatus Member(string id, DateTimeOffset heartbeat, string state = "active", bool leaseValid = true) => new()
    {
        ReplicaId = id,
        Epoch = 1,
        State = state,
        LeaseExpiresAt = heartbeat.AddSeconds(30),
        LeaseValid = leaseValid,
        AppliedSeq = 0,
        ServingSince = null,
        Version = "test",
        Protocol = 1,
        Sections = [],
        Fences = [],
    };

    private sealed class SignalingFakeTimeProvider : FakeTimeProvider
    {
        public Channel<bool> DelayRegistered { get; } = Channel.CreateUnbounded<bool>();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime == TimeSpan.FromMinutes(1))
                DelayRegistered.Writer.TryWrite(true);
            return timer;
        }
    }

}
