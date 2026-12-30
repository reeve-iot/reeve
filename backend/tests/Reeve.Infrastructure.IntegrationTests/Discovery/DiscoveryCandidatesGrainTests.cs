using AwesomeAssertions;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Discovery;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Discovery;

[Collection("InfrastructureIntegration")]
public sealed class DiscoveryCandidatesGrainTests : IAsyncLifetime
{
    private static readonly DeviceSighting Lamp = new("ble", "lamp", "acme.plugin", """{"host":"h","rssi":-50}""");

    private BackendTestCluster cluster = null!;

    public async ValueTask InitializeAsync()
    {
        cluster = await BackendTestCluster.StartAsync(0, services => DiscoveryCandidateWorld.Compose(
            services, cluster.ConnectionString, new DiscoveryOptions(), Substitute.For<IAuditWriter>(), new CommandCounter(), _ => false));
        await cluster.AddSiloAsync();
        await cluster.AddSiloAsync();
    }

    public async ValueTask DisposeAsync() => await cluster.DisposeAsync();

    [Fact]
    public async Task Every_replica_sees_one_list_and_it_outlives_the_replica_that_held_it()
    {
        await Candidates(0).SeenAsync([Lamp]);

        var seen = (await Candidates(1).ListAsync()).Should().ContainSingle().Which;
        seen.MetadataJson.Should().Be(Lamp.MetadataJson);
        seen.SuggestedPluginTypeId.Should().Be("acme.plugin");
        (await Candidates(1).DismissAsync(seen.Id))!.Identifier.Should().Be("lamp");
        (await Candidates(0).ListAsync()).Should().ContainSingle().Which.DismissedAtUtc.Should().NotBeNull();
        (await Candidates(0).DismissAsync(Guid.NewGuid())).Should().BeNull();

        await cluster.StopAsync(cluster.Silos[0]);
        await cluster.StopAsync(cluster.Silos[0]);
        await cluster.AddSiloAsync();

        (await Candidates(0).ListAsync()).Should().ContainSingle().Which.DismissedAtUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task A_row_that_another_replica_stored_meanwhile_is_taken_over()
    {
        (await Candidates(0).ListAsync()).Should().BeEmpty();
        await using (var database = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql(cluster.ConnectionString).UseTimescaleDb().Options))
        {
            var now = TimeProvider.System.GetUtcNow();
            database.DiscoveredCandidates.Add(new DiscoveredCandidate(Guid.NewGuid(), Lamp.Type, Lamp.Identifier, null, now, now, now));
            await database.SaveChangesAsync();
        }

        (await Candidates(0).SeenAsync([Lamp])).NotSaved.Should().Be(1);

        (await Candidates(0).SeenAsync([Lamp])).NotSaved.Should().Be(0);
        (await Candidates(0).ListAsync()).Should().ContainSingle().Which.SuggestedPluginTypeId.Should().Be("acme.plugin");
    }

    private IDiscoveryCandidatesGrain Candidates(int silo) => cluster.Silos[silo].Grains.GetGrain<IDiscoveryCandidatesGrain>(0);
}
