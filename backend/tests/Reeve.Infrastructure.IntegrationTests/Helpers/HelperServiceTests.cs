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
    public async Task Concurrent_increments_across_two_replicas_are_not_lost()
    {
        const int incrementsPerReplica = 150;
        const int replicaCount = 3;
        await using var fixture = await CounterFixture.CreateAsync(
            nameof(Concurrent_increments_across_two_replicas_are_not_lost),
            configJson: "{}");

        var replicas = fixture.CreateReplicas(replicaCount);

        var workers = replicas.Select(replica => Task.Run(async () =>
        {
            for (var i = 0; i < incrementsPerReplica; i++)
                await replica.IncrementAsync(fixture.HelperId, 1, CancellationToken.None);
        })).ToArray();

        await Task.WhenAll(workers);

        var expected = (long)incrementsPerReplica * replicaCount;
        var persisted = await fixture.ReadCounterAsync();

        persisted.Should().Be(expected,
            "every delta must be applied as an atomic DB add (a per-helper advisory " +
            "lock serialises cross-replica increments); no increment may be lost cluster-wide " +
            $"(expected {expected}, the sum of {replicaCount}×{incrementsPerReplica}).");
    }

    [Fact]
    public async Task Two_replicas_incrementing_overlapping_deltas_sum_exactly()
    {
        await using var fixture = await CounterFixture.CreateAsync(
            nameof(Two_replicas_incrementing_overlapping_deltas_sum_exactly),
            configJson: "{}");

        var replicas = fixture.CreateReplicas(2);

        const int rounds = 50;
        long expectedDelta = 0;
        var tasks = new List<Task>();
        for (var i = 0; i < rounds; i++)
        {
            var deltaA = 7L;
            var deltaB = 3L;
            expectedDelta += deltaA + deltaB;
            var a = replicas[0];
            var b = replicas[1];
            tasks.Add(Task.Run(() => a.IncrementAsync(fixture.HelperId, deltaA, CancellationToken.None)));
            tasks.Add(Task.Run(() => b.IncrementAsync(fixture.HelperId, deltaB, CancellationToken.None)));
        }

        await Task.WhenAll(tasks);

        var persisted = await fixture.ReadCounterAsync();
        persisted.Should().Be(expectedDelta,
            "interleaved increments from two replicas must compose to the exact total of " +
            "all deltas — proving the persisted apply is an atomic add, not a " +
            "read-then-write of an absolute value.");
    }

    [Fact]
    public async Task Sequential_single_instance_increments_yield_exact_total()
    {
        await using var fixture = await CounterFixture.CreateAsync(
            nameof(Sequential_single_instance_increments_yield_exact_total),
            configJson: "{}");

        var replica = fixture.CreateReplicas(1).Single();

        const int count = 100;
        for (var i = 0; i < count; i++)
            await replica.IncrementAsync(fixture.HelperId, 1, CancellationToken.None);

        (await fixture.ReadCounterAsync()).Should().Be(count,
            "sequential single-replica increments must total exactly");
    }

    [Fact]
    public async Task Atomic_add_respects_max_clamp_across_replicas()
    {
        await using var fixture = await CounterFixture.CreateAsync(
            nameof(Atomic_add_respects_max_clamp_across_replicas),
            configJson: "{\"min\":0,\"max\":10}");

        var replicas = fixture.CreateReplicas(2);

        var workers = replicas.Select(replica => Task.Run(async () =>
        {
            for (var i = 0; i < 20; i++)
                await replica.IncrementAsync(fixture.HelperId, 1, CancellationToken.None);
        })).ToArray();

        await Task.WhenAll(workers);

        (await fixture.ReadCounterAsync()).Should().Be(10,
            "the atomic SQL add must clamp at the maximum — " +
            "the value settles at the ceiling, never above it.");
    }

    [Fact]
    public async Task Atomic_add_respects_wrap_around()
    {
        await using var fixture = await CounterFixture.CreateAsync(
            nameof(Atomic_add_respects_wrap_around),
            configJson: "{\"min\":0,\"max\":4,\"wrapAround\":true}");

        var replica = fixture.CreateReplicas(1).Single();

        for (var i = 0; i < 7; i++)
            await replica.IncrementAsync(fixture.HelperId, 1, CancellationToken.None);

        (await fixture.ReadCounterAsync()).Should().Be(2,
            "wrap-around over [0,4] after 7 increments must yield (0+7) mod 5 = 2 — " +
            "the modular math must behave identically in SQL.");
    }

    [Fact]
    public async Task An_increment_answers_with_the_value_it_stored()
    {
        await using var fixture = await CounterFixture.CreateAsync(
            nameof(An_increment_answers_with_the_value_it_stored),
            configJson: "{}");
        var replica = fixture.CreateReplicas(1).Single();

        var first = await replica.IncrementAsync(fixture.HelperId, 5, CancellationToken.None);
        var second = await replica.IncrementAsync(fixture.HelperId, 2, CancellationToken.None);

        (first.ValueJson, second.ValueJson).Should().Be(("5", "7"));
    }

    [Fact]
    public async Task Every_increment_emits_its_own_change()
    {
        await using var fixture = await CounterFixture.CreateAsync(
            nameof(Every_increment_emits_its_own_change),
            configJson: "{}");
        var feed = new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance);
        var changes = new List<(string, string)>();
        feed.Subscribe((snapshot, _) =>
        {
            HelperEventState.TryParse(snapshot.StateJson, out var state).Should().BeTrue();
            changes.Add((state!.PreviousValue, state.NewValue));
            return Task.CompletedTask;
        });
        var replica = fixture.CreateReplica(feed);

        for (var i = 0; i < 3; i++)
            await replica.IncrementAsync(fixture.HelperId, 1, CancellationToken.None);

        changes.Should().Equal(("0", "1"), ("1", "2"), ("2", "3"));
    }

    [Fact]
    public async Task A_caller_that_gives_up_after_the_commit_does_not_cancel_the_announcement()
    {
        await using var fixture = await CounterFixture.CreateAsync(
            nameof(A_caller_that_gives_up_after_the_commit_does_not_cancel_the_announcement),
            configJson: "{}");
        using var caller = new CancellationTokenSource();
        var feed = new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance);
        CancellationToken? announcedUnder = null;
        feed.Subscribe((_, token) =>
        {
            caller.Cancel();
            announcedUnder = token;
            return Task.CompletedTask;
        });
        var replica = fixture.CreateReplica(feed);

        var answer = await replica.IncrementAsync(fixture.HelperId, 1, caller.Token);

        answer.ValueJson.Should().Be("1");
        announcedUnder.Should().NotBeNull();
        announcedUnder!.Value.IsCancellationRequested.Should().BeFalse();
    }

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

    private sealed class CounterFixture : IAsyncDisposable
    {
        public required Guid HelperId { get; init; }
        public required string ConnectionString { get; init; }
        public required DbContextOptions<ReeveDbContext> DbOptions { get; init; }

        public static async Task<CounterFixture> CreateAsync(string databaseName, string configJson)
        {
            await using var seedContext = await TestDbContextFactory.CreateAsync(databaseName);

            var connectionString = BuildConnectionString(seedContext);

            var userId = Guid.NewGuid();
            await seedContext.SeedUserAsync(userId);

            var seedFactory = new FreshContextScopeFactory(connectionString);
            var seedService = BuildService(seedFactory);
            var created = await seedService.CreateAsync(
                new HelperCreateInput(
                    Guid.NewGuid(),
                    HelperType.Counter,
                    "w13_counter",
                    "W13 Counter",
                    "0",
                    configJson,
                    null,
                    userId),
                CancellationToken.None);

            var dbOptions = new DbContextOptionsBuilder<ReeveDbContext>()
                .UseNpgsql(connectionString)
                .Options;

            return new CounterFixture
            {
                HelperId = created.Id,
                ConnectionString = connectionString,
                DbOptions = dbOptions,
            };
        }

        public HelperService[] CreateReplicas(int count)
        {
            var replicas = new HelperService[count];
            for (var i = 0; i < count; i++)
                replicas[i] = BuildService(new FreshContextScopeFactory(ConnectionString));
            return replicas;
        }

        public HelperService CreateReplica(InfrastructureDeviceStateFeed stateFeed) =>
            BuildService(new FreshContextScopeFactory(ConnectionString), stateFeed);

        public async Task<long> ReadCounterAsync()
        {
            await using var probe = new ReeveDbContext(DbOptions);
            var row = await probe.Helpers.AsNoTracking().SingleAsync(h => h.Id == HelperId);
            return long.Parse(row.ValueJson, System.Globalization.CultureInfo.InvariantCulture);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FreshContextScopeFactory(string connectionString) : IServiceScopeFactory
    {
        private readonly string _connectionString = connectionString;

        public IServiceScope CreateScope()
        {
            var options = new DbContextOptionsBuilder<ReeveDbContext>()
                .UseNpgsql(_connectionString)
                .Options;
            var context = new ReeveDbContext(options);
            return new SingleContextScope(context, new HelperResolver(this, NullLogger<HelperResolver>.Instance));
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
            var dbOptions = new DbContextOptionsBuilder<ReeveDbContext>()
                .UseNpgsql(connectionString)
                .Options;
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

    private static HelperService BuildService(IServiceScopeFactory scopeFactory, InfrastructureDeviceStateFeed? stateFeed = null)
    {
        var clock = new TestClock(new DateTimeOffset(2026, 6, 23, 10, 0, 0, TimeSpan.Zero));
        stateFeed ??= new InfrastructureDeviceStateFeed(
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
                HelperContexts.Builder(scopeFactory, clock, HomeConfigs.Default));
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
