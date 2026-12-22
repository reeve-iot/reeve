using System.Data.Common;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using static Reeve.Infrastructure.IntegrationTests.Plugins.TelemetryIngestHarness;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class InfrastructureDeviceEventSinkClusterTelemetryTests
{
    private const string Sensor = "living-room";
    private static readonly DateTimeOffset At = new(2026, 9, 17, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_single_sink_stores_each_open_closed_transition()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (instanceId, deviceId) = SeedSensor(db, Sensor, At);
        await using var replica = new Replica(db, instanceId);

        foreach (var contact in new[] { "open", "closed", "open", "closed" })
        {
            await replica.IngestAsync($$"""{"contact":"{{contact}}"}""");
        }

        (await db.TelemetrySamples.CountAsync(t => t.LogicalDeviceId == deviceId && t.MetricName == "contact")).Should().Be(4);
    }

    [Fact]
    public async Task A_value_that_returns_after_another_replica_stored_a_different_one_is_stored_again()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (instanceId, deviceId) = SeedSensor(db, Sensor, At);
        await using var a = new Replica(db, instanceId);
        await using var b = new Replica(db, instanceId);

        await a.ReportAsync(21.0, At.AddSeconds(1));
        await b.ReportAsync(21.5, At.AddSeconds(2));
        await a.ReportAsync(21.0, At.AddSeconds(3));

        (await TemperaturesAsync(db, deviceId)).Should().Equal([21.0, 21.5, 21.0]);
    }

    [Fact]
    public async Task An_unchanged_value_at_the_same_replica_is_stored_once()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (instanceId, deviceId) = SeedSensor(db, Sensor, At);
        await using var replica = new Replica(db, instanceId);

        await replica.ReportAsync(21.0, At.AddSeconds(1));
        await replica.ReportAsync(21.0, At.AddSeconds(2));
        await replica.ReportAsync(21.0, At.AddSeconds(3));

        (await TemperaturesAsync(db, deviceId)).Should().Equal([21.0]);
    }

    [Fact]
    public async Task Several_reports_of_one_source_in_one_batch_store_only_the_changes()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (instanceId, deviceId) = SeedSensor(db, Sensor, At);
        await using var replica = new Replica(db, instanceId);
        await replica.ReportAsync(21.0, At.AddSeconds(1));

        await replica.ReportTogetherAsync((21.0, At.AddSeconds(2)), (21.5, At.AddSeconds(3)), (21.5, At.AddSeconds(4)));
        await replica.ReportAsync(21.5, At.AddSeconds(5));

        (await TemperaturesAsync(db, deviceId)).Should().Equal([21.0, 21.5]);
    }

    [Fact]
    public async Task A_failed_batch_does_not_advance_the_last_stored_value()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (instanceId, deviceId) = SeedSensor(db, Sensor, At);
        await using var replica = new Replica(db, instanceId);
        await replica.ReportAsync(21.0, At.AddSeconds(1));

        replica.RefuseTelemetry = true;
        await replica.ReportAsync(21.5, At.AddSeconds(2));
        (await TemperaturesAsync(db, deviceId)).Should().Equal([21.0]);

        replica.RefuseTelemetry = false;
        await replica.ReportAsync(21.0, At.AddSeconds(3));
        await replica.ReportAsync(21.5, At.AddSeconds(4));

        (await TemperaturesAsync(db, deviceId)).Should().Equal([21.0, 21.5]);
    }

    [Fact]
    public async Task A_failed_batch_does_not_hide_what_another_replica_stored_after_it()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (instanceId, deviceId) = SeedSensor(db, Sensor, At);
        await using var a = new Replica(db, instanceId);
        await using var b = new Replica(db, instanceId);
        await a.ReportAsync(21.0, At.AddSeconds(1));

        a.RefuseTelemetry = true;
        await a.ReportAsync(21.5, At.AddSeconds(2));
        a.RefuseTelemetry = false;
        await b.ReportAsync(21.5, At.AddSeconds(3));
        await a.ReportAsync(21.0, At.AddSeconds(4));

        (await TemperaturesAsync(db, deviceId)).Should().Equal([21.0, 21.5, 21.0]);
    }

    private static Task<List<double?>> TemperaturesAsync(ReeveDbContext db, Guid deviceId) =>
        db.TelemetrySamples.Where(t => t.LogicalDeviceId == deviceId && t.MetricName == "temperature")
            .OrderBy(t => t.RecordedAtUtc).Select(t => t.NumericValue).ToListAsync();

    private sealed class Replica : IAsyncDisposable
    {
        private readonly TestClock clock = new(At);
        private readonly TelemetryRefusal refusal = new();
        private readonly ServiceProvider services;
        private readonly InfrastructureDeviceEventSink sink;

        public Replica(ReeveDbContext db, Guid instanceId)
        {
            var connectionString = db.Database.GetConnectionString();
            services = CreateProvider(db, clock, collection => collection.AddScoped(_ => new ReeveDbContext(
                new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).AddInterceptors(refusal).Options)));
            sink = CreateSink(services, instanceId, clock);
        }

        public bool RefuseTelemetry { set => refusal.Active = value; }

        public Task ReportAsync(double temperature, DateTimeOffset at) => ReportTogetherAsync((temperature, at));

        public async Task ReportTogetherAsync(params (double Temperature, DateTimeOffset At)[] reports)
        {
            foreach (var (temperature, at) in reports)
            {
                clock.UtcNow = at;
                await sink.DeviceStateChangedAsync(Sensor, FormattableString.Invariant($$"""{"temperature":{{temperature}}}"""), CancellationToken.None);
            }

            await sink.WaitForSinkFlushAsync();
        }

        public async Task IngestAsync(string json)
        {
            clock.UtcNow = clock.UtcNow.AddMilliseconds(200);
            await TelemetryIngestHarness.IngestAsync(sink, Sensor, json);
        }

        public async ValueTask DisposeAsync()
        {
            await sink.DisposeAsync();
            await services.DisposeAsync();
        }
    }

    private sealed class TelemetryRefusal : DbCommandInterceptor
    {
        public bool Active { get; set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            Active && command.CommandText.Contains("INSERT INTO telemetry.device_telemetry", StringComparison.Ordinal)
                ? throw new InvalidOperationException("The database refused the telemetry insert.")
                : ValueTask.FromResult(result);
    }
}
