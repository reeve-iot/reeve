using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.OrleansStore;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Startup;
using Reeve.Infrastructure.Tests.Plugins.Pools;
using Reeve.Workloads.EntityFrameworkCore.Persistence;
using Reeve.Workloads.Testing;
using ReeveWorkflow.EntityFrameworkCore;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Startup;

[Collection("InfrastructureIntegration")]
public sealed class SchemaCheckTests : IAsyncDisposable
{
    private const string FutureMigration = "99990101000000_FromTheFuture";

    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    private readonly ObservedTimeProvider time = new();

    private ReeveDbContext? database;

    public enum Chain
    {
        Host,
        Workflow,
        Workloads,
    }

    public async ValueTask DisposeAsync()
    {
        if (database is not null)
        {
            await database.DisposeAsync();
        }
    }

    private async Task<(SchemaCheck Check, string ConnectionString)> ArrangeAsync(bool fresh = false, bool workloadsMigrated = true)
    {
        database = await TestDbContextFactory.CreateAsync(ensureCreated: !fresh);
        var connectionString = database.Database.GetConnectionString()!;
        var backends = TestLiveBackends.Over(connectionString);
        await new OrleansStoreInstaller(
            Options.Create(new OrleansDatabaseOptions { ConnectionString = OrleansDatabaseOptions.InSchema(connectionString) }),
            backends,
            NullLogger<OrleansStoreInstaller>.Instance).EnsureAsync();
        if (workloadsMigrated && !fresh)
        {
            await Workloads.Database.MigrateAsync();
        }

        var scopes = ScopeFactoryForTests.Handing(
            database, (typeof(WorkflowDbContext), database.WorkflowStore()), (typeof(WorkloadsDbContext), Workloads));
        return (new SchemaCheck(scopes, backends, time, NullLogger<SchemaCheck>.Instance), connectionString);
    }

    private WorkloadsDbContext Workloads => field ??= WorkloadsTestContext.Unmigrated(database!);

    private DbContext ContextOf(Chain chain) => chain switch
    {
        Chain.Host => database!,
        Chain.Workflow => database!.WorkflowStore(),
        _ => Workloads,
    };

    [Fact]
    public async Task A_fresh_database_without_history_tables_may_be_migrated()
    {
        var (check, _) = await ArrangeAsync(fresh: true);

        await check.EnsureMayMigrateAsync().WaitAsync(Bound);

        time.CreatedCount(Interval).Should().Be(0);
    }

    [Fact]
    public async Task A_migrated_database_starts_beside_other_replicas_without_waiting()
    {
        var (check, connectionString) = await ArrangeAsync();
        await TestLiveBackends.InsertSiloAsync(connectionString, "backend/1.6.0/replica-1");

        await check.EnsureMayMigrateAsync().WaitAsync(Bound);

        time.CreatedCount(Interval).Should().Be(0);
    }

    [Theory]
    [InlineData(Chain.Host)]
    [InlineData(Chain.Workflow)]
    [InlineData(Chain.Workloads)]
    public async Task A_migration_this_build_does_not_know_refuses_at_once_and_is_named(Chain chain)
    {
        var (check, _) = await ArrangeAsync();
        var context = ContextOf(chain);
        await context.Database.ExecuteSqlRawAsync(
            context.GetService<IHistoryRepository>().GetInsertScript(new HistoryRow(FutureMigration, "99.0.0")));

        var start = () => check.EnsureMayMigrateAsync().WaitAsync(Bound);

        await start.Should().ThrowAsync<StartRefusedException>().WithMessage($"*newer than this build*{FutureMigration}*");
        time.CreatedCount(Interval).Should().Be(0);
    }

    [Fact]
    public async Task A_pending_migration_waits_for_the_other_replica_and_goes_on_once_its_heartbeat_is_stale()
    {
        var (check, connectionString) = await ArrangeAsync(workloadsMigrated: false);
        await TestLiveBackends.InsertSiloAsync(connectionString, "backend/1.5.9/replica-1");

        var start = check.EnsureMayMigrateAsync();
        await time.WaitForTimerAsync(Interval);
        time.Advance(Interval);
        await time.WaitForTimerAsync(Interval, count: 2);
        start.IsCompleted.Should().BeFalse("the other replica still runs");

        await TestLiveBackends.MakeSilosStaleAsync(connectionString);
        time.Advance(Interval);

        await start.WaitAsync(Bound);
    }

    [Fact]
    public async Task A_pending_migration_beside_a_replica_that_stays_is_refused_after_the_wait_and_names_it()
    {
        var (check, connectionString) = await ArrangeAsync(workloadsMigrated: false);
        await TestLiveBackends.InsertSiloAsync(connectionString, "backend/1.5.9/replica-1", secondsSinceHeartbeat: -3600);

        var start = check.EnsureMayMigrateAsync();
        for (var round = 1; round <= Patience / Interval; round++)
        {
            await time.WaitForTimerAsync(Interval, round);
            start.IsCompleted.Should().BeFalse();
            time.Advance(Interval);
        }

        var refused = () => start.WaitAsync(Bound);
        await refused.Should().ThrowAsync<StartRefusedException>()
            .WithMessage("*'replica-1' (1.5.9)*stop every replica, then start this build*");
    }
}
