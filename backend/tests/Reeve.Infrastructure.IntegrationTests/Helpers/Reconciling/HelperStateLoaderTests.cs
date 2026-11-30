using System.Data;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Helpers.Reconciling;

[Collection("InfrastructureIntegration")]
public sealed class HelperStateLoaderTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 24, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Loads_every_helper_with_its_dependency_rows()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Loads_every_helper_with_its_dependency_rows)}-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var helperId = Guid.NewGuid();
        db.Helpers.Add(new Helper(helperId, HelperType.ExpressionDerived, "reading", "Reading", "null", "{}", null, userId, Now));
        db.HelperExpressionDependencies.Add(new HelperExpressionDependency(Guid.NewGuid(), helperId, "device:Lamp:Light:state", Now));
        await db.SaveChangesAsync();

        await using var pass = await SnapshotPass.BeginAsync(db);
        await using var read = pass.CreateReadContext();
        var (helpers, dependencies) = await HelperStateLoader.LoadAsync(read, CancellationToken.None);
        var state = HelperState.Load(helpers, dependencies);

        state.Helpers[helperId].DependencyKeys.Should().Contain("device:Lamp:Light:state");
        state.DependencyRowCount.Should().Be(1);
    }

    [Fact]
    public async Task Does_not_see_a_helper_committed_after_the_snapshot()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Does_not_see_a_helper_committed_after_the_snapshot)}-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var before = Guid.NewGuid();
        db.Helpers.Add(new Helper(before, HelperType.Boolean, "before", "Before", "false", "{}", null, userId, Now));
        await db.SaveChangesAsync();
        await using var pass = await SnapshotPass.BeginAsync(db);
        await using var read = pass.CreateReadContext();
        var first = await HelperStateLoader.LoadAsync(read, CancellationToken.None);
        first.Helpers.Select(helper => helper.Id).Should().Contain(before);

        var after = Guid.NewGuid();
        db.Helpers.Add(new Helper(after, HelperType.Boolean, "after", "After", "false", "{}", null, userId, Now));
        await db.SaveChangesAsync();
        var second = await HelperStateLoader.LoadAsync(read, CancellationToken.None);

        second.Helpers.Select(helper => helper.Id).Should().Contain(before).And.NotContain(after);
    }

    private sealed class SnapshotPass(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
    {
        private readonly ServiceProvider services = ReconcileTestServices.Create();
        private readonly ReconcileContext context = new("helper", 0, 1, 1, true, null, null, transaction, _ => throw new NotSupportedException());

        internal static async Task<SnapshotPass> BeginAsync(ReeveDbContext source)
        {
            var connection = new NpgsqlConnection(source.Database.GetConnectionString());
            await connection.OpenAsync();
            var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead);
            await using var command = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, transaction);
            await command.ExecuteNonQueryAsync();
            return new SnapshotPass(connection, transaction);
        }

        internal ReeveDbContext CreateReadContext() => new ReconcileDbContextFactory(
            Options.Create(new ClusterOptions { ReconcileTimeout = TimeSpan.FromSeconds(30) }), services).Create(context);

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
            await services.DisposeAsync();
        }
    }
}
