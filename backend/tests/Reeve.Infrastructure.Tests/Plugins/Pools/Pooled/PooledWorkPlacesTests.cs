using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledWorkPlacesTests
{
    private const string Work = PoolWork.Blocks;
    private static readonly PoolReplicaId Replica = PoolReplicaId.New();

    [Fact]
    public void A_nested_place_is_refused_when_the_work_places_all_types_share_are_taken()
    {
        var places = new PooledWorkPlaces();
        var held = Take(places, "a", PoolCallLimits.MaxOutstandingPerOwner)
            .Concat(Take(places, "b", PoolCallLimits.MaxOutstandingPerWork - PoolCallLimits.MaxOutstandingPerOwner))
            .ToList();

        places.TryTake(Replica, Owner("c"), Work, refuseWhenFull: true).Should().BeNull();
        places.TryTake(Replica, Owner("c"), "other", refuseWhenFull: true).Should().NotBeNull();
    }

    [Fact]
    public void A_released_place_of_another_type_frees_the_shared_work_for_a_nested_place()
    {
        var places = new PooledWorkPlaces();
        var held = Take(places, "a", PoolCallLimits.MaxOutstandingPerOwner)
            .Concat(Take(places, "b", PoolCallLimits.MaxOutstandingPerWork - PoolCallLimits.MaxOutstandingPerOwner))
            .ToList();

        held[^1].Dispose();

        places.TryTake(Replica, Owner("c"), Work, refuseWhenFull: true).Should().NotBeNull();
    }

    [Fact]
    public void A_place_that_does_not_refuse_is_taken_past_the_shared_work_limit()
    {
        var places = new PooledWorkPlaces();
        var held = Take(places, "a", PoolCallLimits.MaxOutstandingPerOwner)
            .Concat(Take(places, "b", PoolCallLimits.MaxOutstandingPerWork - PoolCallLimits.MaxOutstandingPerOwner))
            .ToList();

        places.TryTake(Replica, Owner("c"), Work, refuseWhenFull: false).Should().NotBeNull();
    }

    private static IEnumerable<PooledWorkPlaces.Place> Take(PooledWorkPlaces places, string pluginTypeId, int count) =>
        Enumerable.Range(0, count).Select(_ => places.TryTake(Replica, Owner(pluginTypeId), Work, refuseWhenFull: false)!).ToList();

    private static string Owner(string pluginTypeId) => PoolOwners.TypeWork(pluginTypeId, Work);
}
