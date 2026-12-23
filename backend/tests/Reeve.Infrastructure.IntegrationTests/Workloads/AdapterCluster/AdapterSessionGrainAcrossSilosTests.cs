using AwesomeAssertions;
using Npgsql;
using Orleans;
using Orleans.Runtime;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Workloads.Gateway.Sessions;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.AdapterCluster;

[Collection("InfrastructureIntegration")]
public sealed class AdapterSessionGrainAcrossSilosTests : IAsyncLifetime
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);

    private readonly Guid workloadId = Guid.NewGuid();

    private BackendTestCluster cluster = null!;
    private ClusterSilo holder = null!;
    private ClusterSilo home = null!;

    public async ValueTask InitializeAsync()
    {
        cluster = await BackendTestCluster.StartAsync(3, services => services.AddAdapterSessions());
        holder = cluster.Silos[0];
        home = cluster.Silos[1];
        await GrainFrom(home).WhereAsync();
        (await HomeOfGrainAsync()).Should().Be(home.Address);
    }

    public async ValueTask DisposeAsync() => await cluster.DisposeAsync();

    [Fact]
    public async Task A_session_whose_silo_is_killed_is_nowhere_for_the_others()
    {
        await using (new TestAdapter(workloadId, holder.Gateway()))
        {
            await cluster.EverySiloFindsAsync(workloadId, holder);
            await cluster.KillAsync(holder);
        }

        await cluster.NoSiloFindsAsync(workloadId);
    }

    [Fact]
    public async Task A_session_is_still_found_after_the_silo_of_its_grain_is_killed()
    {
        await using (new TestAdapter(workloadId, holder.Gateway()))
        {
            await cluster.EverySiloFindsAsync(workloadId, holder);
            var session = holder.Sessions().ReadHere(workloadId).Single().SessionId;

            await cluster.KillAsync(home);

            await cluster.EverySiloFindsAsync(workloadId, holder);
            holder.Sessions().ReadHere(workloadId).Should().ContainSingle().Which.SessionId.Should().Be(session);
        }

        await cluster.NoSiloFindsAsync(workloadId);
    }

    [Fact]
    public async Task A_session_that_ended_while_the_store_was_away_is_nowhere_once_the_store_is_back()
    {
        await using (new TestAdapter(workloadId, holder.Gateway()))
        {
            await cluster.EverySiloFindsAsync(workloadId, holder);
            await ExecuteAsync("ALTER TABLE orleansstorage RENAME TO orleansstorage_away");
        }

        await Spin.UntilAsync(() => holder.Sessions().ReadHere(workloadId).Length == 0, Generous, "the session did not end");
        await Spin.UntilAsync(
            async () => await home.Sessions().LocateAsync(workloadId) is AdapterSessionLocation.NotKnownYet,
            Generous,
            "the grain did not read its state again after the failed write");
        await ExecuteAsync("ALTER TABLE orleansstorage_away RENAME TO orleansstorage");

        await cluster.NoSiloFindsAsync(workloadId);
    }

    private IAdapterSessionGrain GrainFrom(ClusterSilo silo) => silo.Grains.GetGrain<IAdapterSessionGrain>(workloadId);

    private async Task<SiloAddress?> HomeOfGrainAsync() =>
        await home.Grains.GetGrain<IManagementGrain>(0).GetActivationAddress(GrainFrom(home));

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(cluster.StoreConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
