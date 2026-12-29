using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.OrleansStore;
using Reeve.Infrastructure.Startup;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Startup;

[Collection("InfrastructureIntegration")]
public sealed class LiveBackendsTests : IAsyncLifetime
{
    private const int Dead = 6;

    private string database = string.Empty;

    private LiveBackends Backends => TestLiveBackends.Over(database);

    public async ValueTask InitializeAsync()
    {
        await using var context = await TestDbContextFactory.CreateAsync(ensureCreated: false);
        database = context.Database.GetConnectionString()!;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private Task InstallStoreAsync() => new OrleansStoreInstaller(
        Options.Create(new OrleansDatabaseOptions { ConnectionString = OrleansDatabaseOptions.InSchema(database) }),
        Backends,
        NullLogger<OrleansStoreInstaller>.Instance).EnsureAsync();

    private Task LeaseAsync(string replicaId, string version, int secondsLeft) => TestLiveBackends.ExecuteAsync(database, $"""
        CREATE SCHEMA IF NOT EXISTS reeve_cluster;
        CREATE TABLE IF NOT EXISTS reeve_cluster.member (replica_id text PRIMARY KEY, version text NOT NULL, lease_expires_at timestamptz NOT NULL);
        INSERT INTO reeve_cluster.member VALUES ('{replicaId}', '{version}', clock_timestamp() + interval '{secondsLeft} seconds')
        """);

    [Fact]
    public async Task A_database_without_either_table_has_no_live_backends()
    {
        (await Backends.ReadOthersAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_silo_with_a_fresh_heartbeat_counts_and_is_named_with_its_build()
    {
        await InstallStoreAsync();
        await TestLiveBackends.InsertSiloAsync(database, "backend/1.6.0+abc/replica-1");

        (await Backends.ReadOthersAsync()).Should().Equal(new LiveBackend("replica-1", "1.6.0+abc"));
    }

    [Theory]
    [InlineData(60)]
    [InlineData(96)]
    public async Task A_silo_that_waits_to_write_again_after_an_outage_of_the_database_counts(int secondsSinceHeartbeat)
    {
        await InstallStoreAsync();
        await TestLiveBackends.InsertSiloAsync(database, "backend/1.6.0/replica-1", secondsSinceHeartbeat);

        (await Backends.ReadOthersAsync()).Should().Equal(new LiveBackend("replica-1", "1.6.0"));
    }

    [Fact]
    public async Task A_stale_a_dead_a_foreign_and_the_own_silo_do_not_count()
    {
        await InstallStoreAsync();
        await TestLiveBackends.InsertSiloAsync(database, "backend/1.6.0/replica-stale", secondsSinceHeartbeat: 120);
        await TestLiveBackends.InsertSiloAsync(database, "backend/1.6.0/replica-dead", status: Dead);
        await TestLiveBackends.InsertSiloAsync(database, "backend/1.6.0/replica-pool", cluster: "pool:garage");
        await TestLiveBackends.InsertSiloAsync(database, $"backend/1.5.9/{TestLiveBackends.OwnReplicaId}");

        (await Backends.ReadOthersAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task An_unexpired_lease_of_another_replica_counts_without_a_cluster_store()
    {
        await LeaseAsync("replica-old", "1.5.1", secondsLeft: 600);
        await LeaseAsync("replica-gone", "1.5.1", secondsLeft: -1);
        await LeaseAsync(TestLiveBackends.OwnReplicaId, "1.5.1", secondsLeft: 600);

        (await Backends.ReadOthersAsync()).Should().Equal(new LiveBackend("replica-old", "1.5.1"));
    }

    [Fact]
    public async Task A_replica_with_a_silo_and_a_lease_is_named_once()
    {
        await InstallStoreAsync();
        await TestLiveBackends.InsertSiloAsync(database, "backend/1.6.0/replica-1");
        await LeaseAsync("replica-1", "1.6.0", secondsLeft: 600);
        await LeaseAsync("replica-0", "1.5.1", secondsLeft: 600);

        (await Backends.ReadOthersAsync()).Should().Equal(new LiveBackend("replica-0", "1.5.1"), new LiveBackend("replica-1", "1.6.0"));
    }
}
