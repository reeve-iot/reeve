using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class PoolBindingReaperTests
{
    private readonly FakeTimeProvider clock = new();
    private readonly IInstanceSpecSource specs = Substitute.For<IInstanceSpecSource>();
    private readonly PoolHostObservers observers = new(() => [], "replica-a", TimeProvider.System, NullLoggerFactory.Instance);
    private readonly Dictionary<Guid, long?> incarnations = [];
    private readonly PoolBindingReaper reaper;
    private static readonly IReadOnlySet<string> Known = new HashSet<string> { "pool-a" };

    public PoolBindingReaperTests() => reaper = new PoolBindingReaper(() => specs, () => observers, instanceId => incarnations.GetValueOrDefault(instanceId), clock);

    [Fact]
    public async Task A_pool_that_returns_after_its_bindings_were_released_hands_back_those_instances_once()
    {
        var instance = Guid.NewGuid();
        incarnations[instance] = 7;
        specs.ReleaseAllAsync(Arg.Any<PoolReplicaId>()).Returns(Task.FromResult<IReadOnlyList<Guid>>([instance]));
        await reaper.PassAsync(Known, new HashSet<string>(), CancellationToken.None);
        clock.Advance(PoolBindingReaper.Grace);
        (await reaper.PassAsync(Known, new HashSet<string>(), CancellationToken.None)).Should().BeEmpty();

        var returned = await reaper.PassAsync(Known, Known, CancellationToken.None);
        var again = await reaper.PassAsync(Known, Known, CancellationToken.None);

        returned.Should().Equal(new ReapedInstance("pool-a", instance, 7));
        again.Should().BeEmpty();
    }

    [Fact]
    public async Task An_instance_put_back_is_handed_out_again_at_the_next_pass_of_a_connected_pool()
    {
        var instance = Guid.NewGuid();
        specs.ReleaseAllAsync(Arg.Any<PoolReplicaId>()).Returns(Task.FromResult<IReadOnlyList<Guid>>([instance]));
        await reaper.PassAsync(Known, new HashSet<string>(), CancellationToken.None);
        clock.Advance(PoolBindingReaper.Grace);
        await reaper.PassAsync(Known, new HashSet<string>(), CancellationToken.None);
        var first = await reaper.PassAsync(Known, Known, CancellationToken.None);

        reaper.PutBack(first.Single());
        var second = await reaper.PassAsync(Known, Known, CancellationToken.None);
        var third = await reaper.PassAsync(Known, Known, CancellationToken.None);

        second.Should().Equal(first);
        third.Should().BeEmpty();
    }

    [Fact]
    public async Task A_pool_that_returns_within_the_grace_hands_back_nothing()
    {
        await reaper.PassAsync(Known, new HashSet<string>(), CancellationToken.None);
        clock.Advance(PoolBindingReaper.Grace - TimeSpan.FromSeconds(1));

        (await reaper.PassAsync(Known, Known, CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task The_bindings_of_a_pool_whose_client_is_lost_are_released_once_after_the_grace_and_not_before()
    {
        await reaper.PassAsync(Known, new HashSet<string>(), CancellationToken.None);
        clock.Advance(PoolBindingReaper.Grace - TimeSpan.FromSeconds(1));
        await reaper.PassAsync(Known, new HashSet<string>(), CancellationToken.None);
        await specs.DidNotReceiveWithAnyArgs().ReleaseAllAsync(default);

        clock.Advance(TimeSpan.FromSeconds(1));
        await reaper.PassAsync(Known, new HashSet<string>(), CancellationToken.None);
        await reaper.PassAsync(Known, new HashSet<string>(), CancellationToken.None);

        await specs.Received(1).ReleaseAllAsync(observers.For("pool-a").ReplicaId);
    }

    [Fact]
    public async Task A_pool_that_connects_again_within_the_grace_keeps_its_bindings_and_starts_a_new_grace_when_it_is_lost_again()
    {
        await reaper.PassAsync(Known, new HashSet<string>(), CancellationToken.None);
        clock.Advance(PoolBindingReaper.Grace - TimeSpan.FromSeconds(1));
        await reaper.PassAsync(Known, Known, CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(30));

        await reaper.PassAsync(Known, new HashSet<string>(), CancellationToken.None);
        clock.Advance(PoolBindingReaper.Grace - TimeSpan.FromSeconds(1));
        await reaper.PassAsync(Known, new HashSet<string>(), CancellationToken.None);

        await specs.DidNotReceiveWithAnyArgs().ReleaseAllAsync(default);
    }
}
