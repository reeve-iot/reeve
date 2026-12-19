using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orleans;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

public sealed class PoolTypeReleasesTests : IAsyncLifetime
{
    private const string TypeId = "fixture.plugin";
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    private readonly RecordingScopeHost scopeHost = new();
    private readonly FixedPoolAssignments assignments = new();
    private EnvelopeCluster cluster = null!;
    private IClusterClient client = null!;

    public async ValueTask InitializeAsync()
    {
        cluster = await EnvelopeCluster.StartAsync(_ => { }, _ => { }, scopes: scopeHost);
        client = await cluster.ClientAsync();
    }

    public async ValueTask DisposeAsync() => await cluster.DisposeAsync();

    private PoolTypeReleases Releases()
    {
        var roster = Substitute.For<IPoolClientRoster>();
        roster.Connected().Returns([new ConnectedPool(EnvelopeCluster.PoolId, client)]);
        return new PoolTypeReleases(() => roster, assignments, TimeProvider.System, NullLogger<PoolTypeReleases>.Instance);
    }

    [Fact]
    public async Task An_uninstalled_type_is_released_in_every_connected_pool_through_the_cluster()
    {
        await Releases().ReleaseEverywhereAsync(TypeId, CancellationToken.None).WaitAsync(Guard);

        scopeHost.Released.Should().Equal(TypeId);
    }

    [Fact]
    public async Task A_type_that_moved_to_another_pool_is_released_in_the_pool_it_left()
    {
        assignments.Assign(TypeId, "another-pool");

        await Releases().ReleaseOutsideAssignedPoolAsync([TypeId], CancellationToken.None).WaitAsync(Guard);

        scopeHost.Released.Should().Equal(TypeId);
    }

    [Fact]
    public async Task A_type_is_not_released_in_the_pool_it_is_assigned_to()
    {
        assignments.Assign(TypeId, EnvelopeCluster.PoolId);

        await Releases().ReleaseOutsideAssignedPoolAsync([TypeId, TypeId], CancellationToken.None).WaitAsync(Guard);

        scopeHost.Released.Should().BeEmpty();
    }
}
