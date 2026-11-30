using System.Data.Common;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Utility;
using StackExchange.Redis;
using static Reeve.Infrastructure.IntegrationTests.Plugins.TelemetryIngestHarness;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("RedisIntegration")]
public sealed class InfrastructureDeviceEventSinkClusterTelemetryTests : IAsyncLifetime, IClassFixture<PostgresContainerFixture>
{
    private static readonly DateTimeOffset At = new(2026, 9, 17, 8, 0, 0, TimeSpan.Zero);

    private readonly RedisContainerFixture redisFixture;
    private IConnectionMultiplexer redis = null!;

    public InfrastructureDeviceEventSinkClusterTelemetryTests(RedisContainerFixture redisFixture, PostgresContainerFixture postgres)
    {
        this.redisFixture = redisFixture;
        _ = postgres;
    }

    public async ValueTask InitializeAsync() => redis = await redisFixture.ConnectAsync();

    public async ValueTask DisposeAsync() => await redis.DisposeAsync();

    [Fact]
    public async Task A_single_sink_stores_each_open_closed_transition_within_the_claim_window()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (instanceId, deviceId) = SeedSensor(db, "flapping", At);
        var clock = new TestClock(At);
        await using var services = CreateReplica(db, clock, redis);

        await using (var sink = CreateSink(services, instanceId, clock))
        {
            foreach (var contact in new[] { "open", "closed", "open", "closed" })
            {
                await IngestAsync(sink, "flapping", $$"""{"contact":"{{contact}}"}""");
                clock.UtcNow = clock.UtcNow.AddMilliseconds(200);
            }
        }

        db.ChangeTracker.Clear();
        (await CountAsync(db, deviceId, "contact")).Should().Be(4);
    }

    [Fact]
    public async Task A_joining_sink_suppresses_a_value_already_stored_by_a_peer()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (instanceId, deviceId) = SeedSensor(db, "joining", At);
        var firstClock = new TestClock(At);
        var joinedClock = new TestClock(At.AddSeconds(1));
        await using var firstServices = CreateReplica(db, firstClock, redis);
        await using var joinedServices = CreateReplica(db, joinedClock, redis);

        await using (var first = CreateSink(firstServices, instanceId, firstClock))
            await IngestAsync(first, "joining", """{"power":5}""");
        await using (var joined = CreateSink(joinedServices, instanceId, joinedClock))
            await IngestAsync(joined, "joining", """{"power":5}""");

        db.ChangeTracker.Clear();
        (await CountAsync(db, deviceId, "power")).Should().Be(1);
    }

    [Fact]
    public async Task A_reading_without_a_source_time_broadcast_to_two_replicas_is_stored_once()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (instanceId, deviceId) = SeedSensor(db, "broadcast-untimed", At);
        db.UtilityMeters.Add(DeltaMeter(deviceId, "delta"));
        await db.SaveChangesAsync();
        var clockA = new TestClock(At);
        var clockB = new TestClock(At.AddMilliseconds(400));
        await using var servicesA = CreateReplica(db, clockA, redis);
        await using var servicesB = CreateReplica(db, clockB, redis);
        await InstallDeltaUsageMetersAsync(servicesA, db);
        await InstallDeltaUsageMetersAsync(servicesB, db);

        await using (var replicaA = CreateSink(servicesA, instanceId, clockA))
        await using (var replicaB = CreateSink(servicesB, instanceId, clockB))
        {
            await IngestAsync(replicaA, "broadcast-untimed", """{"power":120,"delta":5}""");
            await IngestAsync(replicaB, "broadcast-untimed", """{"power":120,"delta":5}""");
        }

        db.ChangeTracker.Clear();
        (await CountAsync(db, deviceId, "power")).Should().Be(1, "each replica recorded its own capture time for one reading");
        (await CountAsync(db, deviceId, "delta")).Should().Be(1, "a raw document is change-only even for a summed series");
    }

    [Fact]
    public async Task Sharded_readings_that_return_to_an_earlier_value_are_all_stored()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (instanceId, deviceId) = SeedSensor(db, "sharded", At);
        var clockA = new TestClock(At.AddSeconds(30));
        var clockB = new TestClock(At.AddSeconds(30));
        await using var servicesA = CreateReplica(db, clockA, redis);
        await using var servicesB = CreateReplica(db, clockB, redis);

        await using (var replicaA = CreateSink(servicesA, instanceId, clockA))
        await using (var replicaB = CreateSink(servicesB, instanceId, clockB))
        {
            await IngestAsync(replicaA, "sharded", """{"power":5}""", At.AddSeconds(1));
            await IngestAsync(replicaB, "sharded", """{"power":6}""", At.AddSeconds(2));
            await IngestAsync(replicaA, "sharded", """{"power":5}""", At.AddSeconds(3));
        }

        db.ChangeTracker.Clear();
        (await db.TelemetrySamples.Where(t => t.LogicalDeviceId == deviceId).OrderBy(t => t.RecordedAtUtc).Select(t => t.NumericValue).ToListAsync())
            .Should().Equal([5d, 6d, 5d], "the third reading changed the value the cluster last stored, though not the one replica A last saw");
    }

    [Fact]
    public async Task A_lagging_broadcast_copy_of_an_earlier_value_is_not_stored_again()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (instanceId, deviceId) = SeedSensor(db, "lagging", At);
        var clockA = new TestClock(At);
        var clockB = new TestClock(At.AddSeconds(2));
        await using var servicesA = CreateReplica(db, clockA, redis);
        await using var servicesB = CreateReplica(db, clockB, redis);

        await using (var replicaA = CreateSink(servicesA, instanceId, clockA))
        await using (var replicaB = CreateSink(servicesB, instanceId, clockB))
        {
            await IngestAsync(replicaA, "lagging", """{"power":4}""");
            await IngestAsync(replicaB, "lagging", """{"power":4}""");
            clockA.UtcNow += TimeSpan.FromSeconds(1);
            await IngestAsync(replicaA, "lagging", """{"power":5}""");
            clockA.UtcNow += TimeSpan.FromSeconds(1);
            await IngestAsync(replicaA, "lagging", """{"power":6}""");

            await IngestAsync(replicaB, "lagging", """{"power":5}""");
            clockB.UtcNow += TimeSpan.FromSeconds(1);
            await IngestAsync(replicaB, "lagging", """{"power":6}""");
        }

        db.ChangeTracker.Clear();
        (await db.TelemetrySamples.Where(t => t.LogicalDeviceId == deviceId).OrderBy(t => t.RecordedAtUtc).Select(t => t.NumericValue).ToListAsync())
            .Should().Equal([4d, 5d, 6d], "B's late 5 differs from the stored 6 but is a copy, not the value returning");
    }

    [Fact]
    public async Task Untimed_broadcast_readings_returning_to_an_earlier_value_are_each_stored_once()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (instanceId, deviceId) = SeedSensor(db, "a-b-a", At);
        db.UtilityMeters.Add(DeltaMeter(deviceId, "delta"));
        await db.SaveChangesAsync();
        var clockA = new TestClock(At);
        var clockB = new TestClock(At.AddMilliseconds(400));
        await using var servicesA = CreateReplica(db, clockA, redis);
        await using var servicesB = CreateReplica(db, clockB, redis);
        await InstallDeltaUsageMetersAsync(servicesA, db);
        await InstallDeltaUsageMetersAsync(servicesB, db);

        await using (var replicaA = CreateSink(servicesA, instanceId, clockA))
        await using (var replicaB = CreateSink(servicesB, instanceId, clockB))
        {
            foreach (var value in new[] { 5, 6, 5 })
            {
                await IngestAsync(replicaA, "a-b-a", $$"""{"power":{{value}},"delta":{{value}}}""");
                await IngestAsync(replicaB, "a-b-a", $$"""{"power":{{value}},"delta":{{value}}}""");
                clockA.UtcNow += TimeSpan.FromSeconds(1);
                clockB.UtcNow += TimeSpan.FromSeconds(1);
            }
        }

        db.ChangeTracker.Clear();
        (await ValuesAsync(db, deviceId, "power")).Should().Equal([5d, 6d, 5d]);
        (await ValuesAsync(db, deviceId, "delta")).Should().Equal([5d, 6d, 5d]);
    }

    [Fact]
    public async Task A_reading_whose_batch_failed_to_commit_is_stored_by_the_replica_that_hears_it_next()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (instanceId, deviceId) = SeedSensor(db, "failed-commit", At);
        var clockA = new TestClock(At);
        var clockB = new TestClock(At.AddMilliseconds(400));
        var connectionString = db.Database.GetConnectionString();
        await using var servicesA = CreateReplica(db, clockA, redis, services => services.AddScoped(_ => new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).AddInterceptors(new RefuseTelemetryInsert()).Options)));
        await using var servicesB = CreateReplica(db, clockB, redis);

        await using (var replicaA = CreateSink(servicesA, instanceId, clockA))
        await using (var replicaB = CreateSink(servicesB, instanceId, clockB))
        {
            await IngestAsync(replicaA, "failed-commit", """{"power":5}""");
            (await CountAsync(db, deviceId, "power")).Should().Be(0);

            await IngestAsync(replicaB, "failed-commit", """{"power":5}""");
        }

        db.ChangeTracker.Clear();
        (await CountAsync(db, deviceId, "power")).Should().Be(1, "the replica that claimed the reading never stored it");
    }

    [Fact]
    public async Task Readings_are_stored_when_the_cluster_store_is_unreachable()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (instanceId, deviceId) = SeedSensor(db, "redis-down", At);
        var clock = new TestClock(At);
        await using var unreachable = await ConnectionMultiplexer.ConnectAsync(
            "127.0.0.1:1,abortConnect=false,connectTimeout=200,asyncTimeout=300,syncTimeout=300");
        await using var services = CreateReplica(db, clock, unreachable);

        await using (var sink = CreateSink(services, instanceId, clock))
        {
            await IngestAsync(sink, "redis-down", """{"power":5}""");
            clock.UtcNow += TimeSpan.FromSeconds(1);
            await IngestAsync(sink, "redis-down", """{"power":6}""");
        }

        db.ChangeTracker.Clear();
        (await CountAsync(db, deviceId, "power")).Should().Be(2, "losing change-only dedup costs duplicates, never readings");
    }

    private static ServiceProvider CreateReplica(
        ReeveDbContext db, TestClock clock, IConnectionMultiplexer multiplexer, Action<IServiceCollection>? configure = null) =>
        CreateProvider(db, clock, multiplexer, configure);

    private static Task<List<double?>> ValuesAsync(ReeveDbContext db, Guid deviceId, string metric) =>
        db.TelemetrySamples.Where(t => t.LogicalDeviceId == deviceId && t.MetricName == metric)
            .OrderBy(t => t.RecordedAtUtc).Select(t => t.NumericValue).ToListAsync();

    private sealed class RefuseTelemetryInsert : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            command.CommandText.Contains("INSERT INTO telemetry.device_telemetry", StringComparison.Ordinal)
                ? throw new InvalidOperationException("The database refused the telemetry insert.")
                : ValueTask.FromResult(result);
    }

    private static Task<int> CountAsync(ReeveDbContext db, Guid deviceId, string metric) =>
        db.TelemetrySamples.CountAsync(t => t.LogicalDeviceId == deviceId && t.MetricName == metric);

    private static UtilityMeter DeltaMeter(Guid deviceId, string metric) =>
        new(Guid.NewGuid(), "Meter", Domain.Entities.UtilityType.Electricity, deviceId, metric, "kWh",
            Domain.Entities.MeasurementKind.DeltaUsage, null, null, true, null, At);
}
