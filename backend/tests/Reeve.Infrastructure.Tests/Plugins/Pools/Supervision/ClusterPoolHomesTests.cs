using AwesomeAssertions;
using NSubstitute;
using Orleans;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;
using Reeve.PluginHost.Grains;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class ClusterPoolHomesTests
{
    private readonly RecordedLog<ClusterPoolHomes> log = new();
    private readonly IHostRegistryGrain registry = Substitute.For<IHostRegistryGrain>();
    private readonly ConnectedPool pool;

    public ClusterPoolHomesTests()
    {
        var client = Substitute.For<IClusterClient>();
        client.GetGrain<IHostRegistryGrain>("garage", null).Returns(registry);
        pool = new ConnectedPool("garage", client);
    }

    [Fact]
    public async Task The_roster_is_what_the_registry_lists_and_a_registry_that_does_not_know_yet_is_an_unknown_roster()
    {
        registry.Replicas().Returns(Task.FromResult<IReadOnlyList<string>?>(["replica-a"]), Task.FromResult<IReadOnlyList<string>?>(null));
        var homes = new ClusterPoolHomes(log);

        var known = await homes.RosterAsync(pool, CancellationToken.None);
        var unknown = await homes.RosterAsync(pool, CancellationToken.None);

        known.Live.Should().Equal("replica-a");
        unknown.Should().Be(HomeRoster.Unknown);
    }

    [Fact]
    public async Task A_registry_that_cannot_be_read_is_an_unknown_roster_logged_once_when_it_starts_failing_and_once_when_it_recovers()
    {
        registry.Replicas().Returns(
            Task.FromException<IReadOnlyList<string>?>(new InvalidOperationException("gateway gone")),
            Task.FromException<IReadOnlyList<string>?>(new InvalidOperationException("gateway gone")),
            Task.FromResult<IReadOnlyList<string>?>(["replica-a"]),
            Task.FromResult<IReadOnlyList<string>?>(["replica-a"]));
        var homes = new ClusterPoolHomes(log);

        var first = await homes.RosterAsync(pool, CancellationToken.None);
        await homes.RosterAsync(pool, CancellationToken.None);
        await homes.RosterAsync(pool, CancellationToken.None);
        await homes.RosterAsync(pool, CancellationToken.None);

        first.Should().Be(HomeRoster.Unknown);
        log.Entries.Select(entry => entry.Level).Should().Equal(Microsoft.Extensions.Logging.LogLevel.Warning, Microsoft.Extensions.Logging.LogLevel.Information);
    }
}
