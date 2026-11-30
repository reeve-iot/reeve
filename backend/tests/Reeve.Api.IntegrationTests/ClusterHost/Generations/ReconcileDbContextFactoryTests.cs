using System.Data;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Api.IntegrationTests.ClusterHost.Generations;

[Collection("IntegrationTests")]
public sealed class ReconcileDbContextFactoryTests(ReeveApiFactory factory)
{
    [Fact]
    public async Task Reads_the_snapshot_and_not_a_row_committed_after_it()
    {
        await factory.ResetDatabaseAsync();
        await using var pass = await SnapshotPass.BeginAsync(factory);
        var contextFactory = factory.Services.GetRequiredService<ReconcileDbContextFactory>();

        int before;
        await using (var first = contextFactory.Create(pass.Context))
        {
            before = await first.Rooms.CountAsync();
        }

        await factory.CreateRoomAsync($"after-snapshot-{Guid.NewGuid():N}");

        await using var second = contextFactory.Create(pass.Context);
        (await second.Rooms.CountAsync()).Should().Be(before, "the pass's snapshot predates the committed room, and its connection survived the first dispose");
        (await CountOnNewConnectionAsync()).Should().Be(before + 1);
    }

    [Fact]
    public async Task Refuses_a_save()
    {
        await factory.ResetDatabaseAsync();
        await using var pass = await SnapshotPass.BeginAsync(factory);
        await using var db = factory.Services.GetRequiredService<ReconcileDbContextFactory>().Create(pass.Context);

        var save = () => db.SaveChangesAsync();

        await save.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task Bounds_commands_by_the_reconcile_timeout()
    {
        await factory.ResetDatabaseAsync();
        await using var pass = await SnapshotPass.BeginAsync(factory);
        await using var db = factory.Services.GetRequiredService<ReconcileDbContextFactory>().Create(pass.Context);
        var reconcileTimeout = factory.Services.GetRequiredService<IOptions<ClusterOptions>>().Value.ReconcileTimeout!.Value;

        db.Database.GetCommandTimeout().Should().Be((int)Math.Ceiling(reconcileTimeout.TotalSeconds));
    }

    [Fact]
    public async Task Tracks_nothing_it_reads()
    {
        await factory.ResetDatabaseAsync();
        await using var pass = await SnapshotPass.BeginAsync(factory);
        await using var db = factory.Services.GetRequiredService<ReconcileDbContextFactory>().Create(pass.Context);

        var homes = await db.Homes.ToListAsync();

        homes.Should().NotBeEmpty("the seeded home is read");
        db.ChangeTracker.Entries().Should().BeEmpty();
    }

    [Fact]
    public async Task Joins_the_pass_transaction()
    {
        await factory.ResetDatabaseAsync();
        await using var pass = await SnapshotPass.BeginAsync(factory);
        await using var db = factory.Services.GetRequiredService<ReconcileDbContextFactory>().Create(pass.Context);

        db.Database.CurrentTransaction.Should().NotBeNull();
        db.Database.CurrentTransaction!.GetDbTransaction().Should().BeSameAs(pass.Context.Transaction);
    }

    [Fact]
    public async Task Reuses_the_primary_contexts_model()
    {
        await factory.ResetDatabaseAsync();
        await using var pass = await SnapshotPass.BeginAsync(factory);
        await using var db = factory.Services.GetRequiredService<ReconcileDbContextFactory>().Create(pass.Context);
        using var scope = factory.Services.CreateScope();
        var primary = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        ReferenceEquals(db.Model, primary.Model).Should().BeTrue("a second model would be built inside the first pass's timeout");
    }

    [Fact]
    public async Task Reuses_the_registered_workflow_contexts_model()
    {
        await factory.ResetDatabaseAsync();
        await using var pass = await SnapshotPass.BeginAsync(factory);
        await using var db = factory.Services.GetRequiredService<ReconcileDbContextFactory>().CreateWorkflow(pass.Context);
        using var scope = factory.Services.CreateScope();
        var registered = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();

        ReferenceEquals(db.Model, registered.Model).Should().BeTrue("a second model would be built inside the first pass's timeout");
        db.Database.CurrentTransaction!.GetDbTransaction().Should().BeSameAs(pass.Context.Transaction);
    }

    private async Task<int> CountOnNewConnectionAsync()
    {
        var connectionString = factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("PrimaryDatabase");
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM core.rooms", connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private sealed class SnapshotPass : IAsyncDisposable
    {
        private readonly NpgsqlConnection connection;
        private readonly NpgsqlTransaction transaction;

        private SnapshotPass(NpgsqlConnection connection, NpgsqlTransaction transaction)
        {
            this.connection = connection;
            this.transaction = transaction;
            Context = new ReconcileContext(
                GenerationProbeReconciler.Type, 0, 1, 1, true, null, null, transaction,
                _ => throw new NotSupportedException());
        }

        public ReconcileContext Context { get; }

        public static async Task<SnapshotPass> BeginAsync(ReeveApiFactory factory)
        {
            var connectionString = factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("PrimaryDatabase");
            var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead);
            await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, transaction))
            {
                await readOnly.ExecuteNonQueryAsync();
            }

            return new SnapshotPass(connection, transaction);
        }

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
