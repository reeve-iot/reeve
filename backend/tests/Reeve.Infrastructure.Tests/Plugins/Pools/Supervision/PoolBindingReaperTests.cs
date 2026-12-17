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
    private readonly PoolBindingReaper reaper;
    private static readonly IReadOnlySet<string> Known = new HashSet<string> { "pool-a" };

    public PoolBindingReaperTests() => reaper = new PoolBindingReaper(() => specs, () => observers, clock);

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
