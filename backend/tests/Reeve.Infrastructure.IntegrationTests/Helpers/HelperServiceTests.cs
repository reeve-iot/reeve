#pragma warning disable CA1861 // Avoid constant arrays as arguments
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReeveWorkflow.Core.Expressions;
using Reeve.Application.Helpers;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Helpers;

[Collection("InfrastructureIntegration")]
public sealed class HelperServiceTests
{
    [Fact]
    public async Task Cycle_closed_by_a_second_replica_is_rejected()
    {
        await using var fixture = await CycleFixture.CreateAsync(
            nameof(Cycle_closed_by_a_second_replica_is_rejected));

        var replicas = fixture.CreateReplicas(2);

        var b = await replicas[0].CreateAsync(Derived(fixture, "cycle_b", "1 > 0"), CancellationToken.None);
        await replicas[0].CreateAsync(Derived(fixture, "cycle_a", "${helper.cycle_b} == true"), CancellationToken.None);

        var act = () => replicas[1].UpdateAsync(
            b.Id, new HelperUpdateInput("Cycle B", "{}", ExpressionBody: "${helper.cycle_a} == true"), CancellationToken.None);

        await act.Should().ThrowAsync<HelperCycleDetectedException>(
            "B -> A closes the A -> B edge that only the database knows about");
    }

    [Fact]
    public async Task Cycle_closed_by_a_row_the_local_registry_never_saw_is_rejected()
    {
        await using var fixture = await CycleFixture.CreateAsync(
            nameof(Cycle_closed_by_a_row_the_local_registry_never_saw_is_rejected));

        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var helperAId = Guid.NewGuid();
        var helperBId = Guid.NewGuid();
        await using (var seed = new ReeveDbContext(fixture.DbOptions))
        {
            var a = new Helper(
                helperAId, HelperType.ExpressionDerived, "cycle_a", "Cycle A",
                "null", "{}", null, fixture.UserId, now, resultType: "Boolean");
            a.SetExpression("${helper.cycle_b} == true", 100, now);
            seed.Helpers.Add(a);
            seed.HelperExpressionDependencies.Add(
                new HelperExpressionDependency(Guid.NewGuid(), helperAId, "helper:cycle_b", now));
            var b = new Helper(
                helperBId, HelperType.ExpressionDerived, "cycle_b", "Cycle B",
                "null", "{}", null, fixture.UserId, now, resultType: "Boolean");
            b.SetExpression("1 > 0", 100, now);
            seed.Helpers.Add(b);
            await seed.SaveChangesAsync();
        }

        var replica = fixture.CreateReplicas(1).Single();

        var act = () => replica.UpdateAsync(
            helperBId, new HelperUpdateInput("Cycle B", "{}", ExpressionBody: "${helper.cycle_a} == true"), CancellationToken.None);

        await act.Should().ThrowAsync<HelperCycleDetectedException>(
            "B -> A closes the A -> B edge that only the database knows about");
    }

    [Fact]
    public async Task A_new_expression_keeps_the_rows_of_the_dependencies_it_still_has()
    {
        await using var fixture = await CycleFixture.CreateAsync(
            nameof(A_new_expression_keeps_the_rows_of_the_dependencies_it_still_has));
        var replica = fixture.CreateReplicas(1).Single();
        await replica.CreateAsync(Derived(fixture, "kept", "1 > 0"), CancellationToken.None);
        await replica.CreateAsync(Derived(fixture, "dropped", "1 > 0"), CancellationToken.None);
        await replica.CreateAsync(Derived(fixture, "added", "1 > 0"), CancellationToken.None);
        var reader = await replica.CreateAsync(
            Derived(fixture, "reader", "${helper.kept} == ${helper.dropped}"), CancellationToken.None);
        var before = await RowsAsync();

        await replica.UpdateAsync(reader.Id,
            new HelperUpdateInput("reader", "{}", ExpressionBody: "${helper.kept} == ${helper.added}"), CancellationToken.None);

        var after = await RowsAsync();
        after.Should().HaveCount(2);
        after.Should().ContainSingle(row => before.Contains(row));

        async Task<List<(Guid Id, string Key)>> RowsAsync()
        {
            await using var db = new ReeveDbContext(fixture.DbOptions);
            return (await db.HelperExpressionDependencies.AsNoTracking().Where(row => row.HelperId == reader.Id).ToListAsync())
                .Select(row => (row.Id, row.DependencyKey)).ToList();
        }
    }

    private sealed class FreshContextScopeFactory(string connectionString) : IServiceScopeFactory
    {
        private readonly string _connectionString = connectionString;

        public IServiceScope CreateScope()
        {
            var options = TestContextOptions.Plain(_connectionString).Options;
            var context = new ReeveDbContext(options);
            return new SingleContextScope(context, HelperContexts.Resolver(this));
        }
    }

    private sealed class SingleContextScope(ReeveDbContext context, IHelperResolver helperResolver) : IServiceScope, IServiceProvider
    {
        private readonly ReeveDbContext _context = context;

        public IServiceProvider ServiceProvider => this;

        public object? GetService(Type serviceType) =>
            serviceType == typeof(ReeveDbContext) ? _context
            : serviceType == typeof(IHelperResolver) ? helperResolver
            : null;

        public void Dispose() => _context.Dispose();
    }

    private sealed class CycleFixture : IAsyncDisposable
    {
        public required string ConnectionString { get; init; }
        public required DbContextOptions<ReeveDbContext> DbOptions { get; init; }
        public required Guid UserId { get; init; }

        public static async Task<CycleFixture> CreateAsync(string databaseName)
        {
            await using var seedContext = await TestDbContextFactory.CreateAsync(databaseName);
            var connectionString = BuildConnectionString(seedContext);
            var userId = Guid.NewGuid();
            await seedContext.SeedUserAsync(userId);
            var dbOptions = TestContextOptions.Plain(connectionString).Options;
            return new CycleFixture
            {
                ConnectionString = connectionString,
                DbOptions = dbOptions,
                UserId = userId,
            };
        }

        public HelperService[] CreateReplicas(int count)
        {
            var replicas = new HelperService[count];
            for (var i = 0; i < count; i++)
                replicas[i] = BuildService(new FreshContextScopeFactory(ConnectionString));
            return replicas;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static HelperService BuildService(IServiceScopeFactory scopeFactory, Reeve.Infrastructure.BusinessEvents.IBusinessEvents? events = null)
    {
        var clock = new TestClock(new DateTimeOffset(2026, 6, 23, 10, 0, 0, TimeSpan.Zero));
        var stateFeed = new InfrastructureDeviceStateFeed(
            NullLogger<InfrastructureDeviceStateFeed>.Instance);
        var options = Options.Create(new HelpersOptions { MaxHelpers = 500 });

        return new HelperService(
            scopeFactory,
            stateFeed,
            clock,
            options,
            ExpressionDependencyWalker.Instance,
            new NoOpHelperEvaluationRequests(),
            new HelperTypedTreeCache(),
                HelperContexts.Builder(scopeFactory, clock, HomeConfigs.Default),
            new FakeLiveHelperValues(scopeFactory), HelperContexts.Devices(scopeFactory), HelperContexts.Helpers(scopeFactory), events ?? NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>());
    }

    private static string BuildConnectionString(ReeveDbContext seedContext)
    {
        var dbName = seedContext.Database.GetDbConnection().Database!;
        return $"Host={TestDbContextFactory.PostgresHost};" +
               $"Port={TestDbContextFactory.PostgresPort};" +
               $"Database={dbName};Username=reeve;Password=reeve;" +
               "Include Error Detail=true;Pooling=false;Command Timeout=120";
    }
    [Fact]
    public async Task A_helper_save_tells_of_missing_references_and_a_delete_tells_of_the_removal_and_of_its_readers()
    {
        await using var fixture = await CycleFixture.CreateAsync(nameof(A_helper_save_tells_of_missing_references_and_a_delete_tells_of_the_removal_and_of_its_readers));
        var events = new Reeve.Infrastructure.IntegrationTests.Devices.ModelFindings.RecordedEvents();
        var service = BuildService(new FreshContextScopeFactory(fixture.ConnectionString), events);

        var read = await service.CreateAsync(Derived(fixture, "read_one", "1 > 0"), CancellationToken.None);
        var reader = await service.CreateAsync(Derived(fixture, "reader", "${helper.read_one} == true"), CancellationToken.None);

        events.Of<Reeve.Infrastructure.Alerts.Following.MissingReferencesChanged>().Should().BeEmpty();

        await service.DeleteAsync(read.Id, CancellationToken.None);

        events.Of<Reeve.Infrastructure.Alerts.Following.ObjectRemoved>().Should().ContainSingle().Which.Ids.Should().Equal(read.Id);
        events.Of<Reeve.Infrastructure.Alerts.Following.MissingReferencesChanged>().Should().ContainSingle()
            .Which.Ids.Should().Equal(reader.Id);
    }

    [Fact]
    public async Task concurrent_creates_closing_a_cycle_cannot_both_commit()
    {
        await using var fixture = await CycleFixture.CreateAsync(
            nameof(concurrent_creates_closing_a_cycle_cannot_both_commit));
        var replicas = fixture.CreateReplicas(2);

        var a = await replicas[0].CreateAsync(Derived(fixture, "race_a", "1 > 0"), CancellationToken.None);
        var b = await replicas[1].CreateAsync(Derived(fixture, "race_b", "1 > 0"), CancellationToken.None);

        await using var holder = new Npgsql.NpgsqlConnection(fixture.ConnectionString);
        await holder.OpenAsync();
        await using var holderTx = await holder.BeginTransactionAsync();
        await using (var take = new Npgsql.NpgsqlCommand(
            $"SELECT pg_advisory_xact_lock({Reeve.Infrastructure.Locks.HelperGraphAdvisoryLock.Key})",
            holder, holderTx))
        {
            await take.ExecuteNonQueryAsync();
        }

        var updateA = CaptureAsync(replicas[0].UpdateAsync(
            a.Id, new HelperUpdateInput("Race A", "{}", ExpressionBody: "${helper.race_b} == true"), CancellationToken.None));
        var updateB = CaptureAsync(replicas[1].UpdateAsync(
            b.Id, new HelperUpdateInput("Race B", "{}", ExpressionBody: "${helper.race_a} == true"), CancellationToken.None));

        await WaitForAdvisoryWaitersAsync(fixture.ConnectionString, expected: 2);
        await holderTx.CommitAsync();

        var outcomes = await Task.WhenAll(updateA, updateB);
        outcomes.Count(e => e is HelperCycleDetectedException).Should().Be(1,
            "the second save to take the lock must see the first one's committed edge and refuse the cycle");
        outcomes.Count(e => e is null).Should().Be(1);
    }

    [Fact]
    public async Task expression_save_waits_on_the_helper_graph_lock()
    {
        await using var fixture = await CycleFixture.CreateAsync(
            nameof(expression_save_waits_on_the_helper_graph_lock));
        var replica = fixture.CreateReplicas(1).Single();

        await using var holder = new Npgsql.NpgsqlConnection(fixture.ConnectionString);
        await holder.OpenAsync();
        await using var holderTx = await holder.BeginTransactionAsync();
        await using (var take = new Npgsql.NpgsqlCommand(
            $"SELECT pg_advisory_xact_lock({Reeve.Infrastructure.Locks.HelperGraphAdvisoryLock.Key})",
            holder, holderTx))
        {
            await take.ExecuteNonQueryAsync();
        }

        var create = replica.CreateAsync(
            new HelperCreateInput(
                Guid.NewGuid(), HelperType.ExpressionDerived, "waiter", "Waiter",
                "null", "{}", null, fixture.UserId, "1 > 0", ResultType: "Boolean"),
            CancellationToken.None);

        await WaitForAdvisoryWaitersAsync(fixture.ConnectionString, expected: 1);
        create.IsCompleted.Should().BeFalse("the save must not commit while another holds the graph lock");

        await holderTx.CommitAsync();
        await create;
    }

    private static HelperCreateInput Derived(CycleFixture fixture, string name, string body) =>
        new(Guid.NewGuid(), HelperType.ExpressionDerived, name, name, "null", "{}", null, fixture.UserId, body, ResultType: "Boolean");

    private static async Task<Exception?> CaptureAsync(Task task)
    {
        try
        {
            await task;
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static async Task WaitForAdvisoryWaitersAsync(string connectionString, int expected)
    {
        await using var conn = new Npgsql.NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            await using var count = new Npgsql.NpgsqlCommand(
                "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted " +
                "AND database = (SELECT oid FROM pg_database WHERE datname = current_database())",
                conn);
            var waiting = (long)(await count.ExecuteScalarAsync())!;
            if (waiting >= expected)
                return;
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"only {waiting} save(s) queued on the helper graph lock");
            await Task.Delay(50);
        }
    }


}
