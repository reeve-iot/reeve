using System.Net;
using AwesomeAssertions;
using Orleans;
using Orleans.Runtime;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.PluginHost.Grains;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PoolDetailsCompositionTests
{
    private static readonly DateTime Now = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
    private static readonly Guid InstanceId = Guid.Parse("11111111-1111-4111-8111-111111111111");

    public static TheoryData<SiloStatus, int, PluginPoolReplicaState> States => new()
    {
        { SiloStatus.Active, 0, PluginPoolReplicaState.Active },
        { SiloStatus.Active, 1, PluginPoolReplicaState.NotResponding },
        { SiloStatus.Created, 0, PluginPoolReplicaState.Joining },
        { SiloStatus.Joining, 0, PluginPoolReplicaState.Joining },
        { SiloStatus.ShuttingDown, 0, PluginPoolReplicaState.Stopping },
        { SiloStatus.Stopping, 0, PluginPoolReplicaState.Stopping },
        { SiloStatus.Dead, 0, PluginPoolReplicaState.Dead },
    };

    [Theory]
    [MemberData(nameof(States))]
    public void A_member_is_listed_in_the_state_its_status_and_its_last_report_give(SiloStatus status, int staleFor, PluginPoolReplicaState expected)
    {
        var age = staleFor == 0 ? TimeSpan.Zero : PoolSiloLiveness.FreshnessBound + TimeSpan.FromSeconds(staleFor);

        var details = Compose(Pool(1), [Member(1, status, age)]);

        details.Replicas.Should().ContainSingle().Which.State.Should().Be(expected);
    }

    [Fact]
    public void A_replica_names_its_host_build_start_and_last_report_and_its_key_hides_the_address()
    {
        var member = Member(1, SiloStatus.Active, TimeSpan.Zero);
        member.StartTime = Now - TimeSpan.FromHours(1);

        var replica = Compose(Pool(1), [member]).Replicas!.Single();

        replica.HostName.Should().Be("host-1");
        replica.Build.Should().Be("1.2.3");
        replica.StartedAt.Should().Be(new DateTimeOffset(Now - TimeSpan.FromHours(1)));
        replica.LastSeenAt.Should().Be(new DateTimeOffset(Now));
        replica.Key.Should().NotContain("10.0.0").And.Be(Compose(Pool(1), [member]).Replicas!.Single().Key);
    }

    [Fact]
    public void Dead_members_fill_only_the_missing_replicas_newest_first()
    {
        var details = Compose(Pool(3),
        [
            Member(1, SiloStatus.Active, TimeSpan.Zero),
            Member(2, SiloStatus.Dead, TimeSpan.FromDays(3)),
            Member(3, SiloStatus.Dead, TimeSpan.FromMinutes(1)),
            Member(4, SiloStatus.Dead, TimeSpan.FromHours(1)),
        ]);

        details.Replicas!.Select(replica => replica.HostName).Should().Equal("host-1", "host-3", "host-4");
    }

    [Fact]
    public void A_pool_that_lists_as_many_replicas_as_it_is_set_to_run_lists_no_dead_member()
    {
        var details = Compose(Pool(2),
        [
            Member(1, SiloStatus.Active, TimeSpan.Zero),
            Member(2, SiloStatus.Joining, TimeSpan.Zero),
            Member(3, SiloStatus.Dead, TimeSpan.FromMinutes(1)),
        ]);

        details.Replicas!.Select(replica => replica.HostName).Should().Equal("host-1", "host-2");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_instance_reported_on_two_replicas_is_placed_on_the_active_one_whatever_the_order(bool reversed)
    {
        var stopping = Member(1, SiloStatus.Stopping, TimeSpan.Zero);
        var active = Member(2, SiloStatus.Active, TimeSpan.Zero);
        SiloAddress[] reported = [stopping.SiloAddress, active.SiloAddress];

        var details = Compose(Pool(2), [stopping, active], On(reversed ? [.. reported.Reverse()] : reported));

        details.Instances.Single().ReplicaKey.Should().Be(PoolDetailsComposition.KeyOf(active.SiloAddress));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_instance_reported_on_two_active_replicas_is_placed_on_the_same_one_whatever_the_order(bool reversed)
    {
        var first = Member(1, SiloStatus.Active, TimeSpan.Zero);
        var second = Member(2, SiloStatus.Active, TimeSpan.Zero);
        SiloAddress[] reported = [first.SiloAddress, second.SiloAddress];
        var expected = new[] { PoolDetailsComposition.KeyOf(first.SiloAddress), PoolDetailsComposition.KeyOf(second.SiloAddress) }
            .Order(StringComparer.Ordinal).First();

        var details = Compose(Pool(2), [first, second], On(reversed ? [.. reported.Reverse()] : reported));

        details.Instances.Single().ReplicaKey.Should().Be(expected);
    }

    [Fact]
    public void An_instance_reported_only_on_a_silo_that_is_not_listed_is_not_placed_and_adds_no_replica()
    {
        var active = Member(1, SiloStatus.Active, TimeSpan.Zero);

        var details = Compose(Pool(1), [active], On(Member(9, SiloStatus.Active, TimeSpan.Zero).SiloAddress));

        details.Replicas.Should().ContainSingle();
        details.Instances.Single().ReplicaKey.Should().BeNull();
        details.PlacementReadable.Should().BeTrue();
    }

    [Fact]
    public void A_running_instance_carries_its_health_and_a_failed_one_its_fault()
    {
        var running = new InstanceState.Running(
            [], new InstanceBuild("acme", "sha", null, 0), ReadOnlyMemory<byte>.Empty,
            new InstanceHealth(InstanceHealthStatus.Degraded, "Slow", DateTimeOffset.UnixEpoch), 1);
        var failed = new InstanceState.Failed(new Fault("start_failed", new string('x', 400), new Dictionary<string, string>()));

        var healthy = Compose(Pool(1), [], states: Observed(running)).Instances.Single();
        var faulted = Compose(Pool(1), [], states: Observed(failed)).Instances.Single();

        healthy.Should().BeEquivalentTo(new { State = PluginPoolInstanceState.Running, HealthStatus = "Degraded", HealthMessage = "Slow", FaultCode = (string?)null });
        faulted.State.Should().Be(PluginPoolInstanceState.Failed);
        faulted.FaultCode.Should().Be("start_failed");
        faulted.FaultMessage.Should().HaveLength(300);
    }

    [Fact]
    public void An_instance_carries_the_failed_starts_the_pool_reports_and_none_when_it_reports_none()
    {
        var at = new DateTimeOffset(Now);
        var observed = Observed(new InstanceState.Starting(), new StartFailures(3, at));

        var failing = Compose(Pool(1), [], states: observed).Instances.Single();
        var fine = Compose(Pool(1), [], states: Observed(new InstanceState.Starting())).Instances.Single();

        failing.FailedStarts.Should().Be(3);
        failing.NextStartAt.Should().Be(at);
        fine.FailedStarts.Should().BeNull();
        fine.NextStartAt.Should().BeNull();
    }

    [Fact]
    public void Unreadable_states_leave_the_placement_and_unreadable_placement_leaves_the_states()
    {
        var active = Member(1, SiloStatus.Active, TimeSpan.Zero);
        var placedOnly = Compose(Pool(1), [active], On(active.SiloAddress));
        var statesOnly = Compose(Pool(1), [active], states: Observed(new InstanceState.Stopped()));

        placedOnly.StatesReadable.Should().BeFalse();
        placedOnly.PlacementReadable.Should().BeTrue();
        placedOnly.Instances.Single().ReplicaKey.Should().NotBeNull();
        statesOnly.StatesReadable.Should().BeTrue();
        statesOnly.PlacementReadable.Should().BeFalse();
        statesOnly.Instances.Single().State.Should().Be(PluginPoolInstanceState.Stopped);
    }

    [Fact]
    public void Without_a_membership_no_replica_is_listed_and_the_placement_counts_as_unread()
    {
        var details = PoolDetailsComposition.Compose(
            Pool(1), null, Now, new PoolRuntime(Observed(new InstanceState.Stopped()), On(Member(1, SiloStatus.Active, TimeSpan.Zero).SiloAddress)));

        details.Replicas.Should().BeNull();
        details.PlacementReadable.Should().BeFalse();
        details.Instances.Single().ReplicaKey.Should().BeNull();
    }

    private static PluginPoolDetailsView Compose(
        PluginPoolView pool, MembershipEntry[] members,
        IReadOnlyDictionary<Guid, IReadOnlyList<SiloAddress>>? activations = null, PoolObserved? states = null) =>
        PoolDetailsComposition.Compose(
            pool,
            new MembershipTableData([.. members.Select(member => Tuple.Create(member, "etag"))], new TableVersion(1, "v")),
            Now,
            new PoolRuntime(states, activations));

    private static PluginPoolView Pool(int replicas) => new(
        "edge", "Edge", true, null, null,
        [new PluginPoolTypeView("acme", "Acme", [new PluginPoolInstanceView(InstanceId, "Hall", true, "edge")])],
        Replicas: replicas);

    private static Dictionary<Guid, IReadOnlyList<SiloAddress>> On(params SiloAddress[] silos) => new() { [InstanceId] = silos };

    private static PoolObserved Observed(InstanceState state, StartFailures? failures = null) =>
        new(1, "1.0.0", [new ObservedInstance(InstanceId, 1, state, failures)], new ObservationStamp(Guid.NewGuid(), 1, 1));

    private static MembershipEntry Member(int number, SiloStatus status, TimeSpan age) => new()
    {
        SiloAddress = SiloAddress.New(new IPEndPoint(IPAddress.Parse($"10.0.0.{number}"), 11111), 1),
        SiloName = "reeve-pool/1.2.3/0000a",
        HostName = $"host-{number}",
        Status = status,
        StartTime = Now - age,
        IAmAliveTime = Now - age,
    };
}
