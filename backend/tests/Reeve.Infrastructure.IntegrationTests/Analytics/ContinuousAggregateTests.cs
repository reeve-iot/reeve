using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Reeve.Application.Analytics;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Analytics;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Analytics;

[Collection("InfrastructureIntegration")]
public sealed class ContinuousAggregateTests
{
    private static readonly DateTimeOffset BaseTime =
        new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task CA_ExistsAfterMigration()
    {
        await using var dbContext = await TestDbContextFactory.CreateAsync(
            nameof(CA_ExistsAfterMigration));

        var count = await RawScalarAsync<long>(
            dbContext,
            """
            SELECT count(*)
            FROM timescaledb_information.continuous_aggregates
            WHERE view_name   = 'device_telemetry_hourly'
              AND view_schema = 'telemetry'
            """);

        count.Should().Be(1,
            "after migration, exactly one CA called device_telemetry_hourly must exist in schema telemetry");
    }

    [Fact]
    public async Task CA_SumMatchesNumericRowsOnly_TextRowsExcluded()
    {
        await using var dbContext = await TestDbContextFactory.CreateAsync(
            nameof(CA_SumMatchesNumericRowsOnly_TextRowsExcluded));

        var deviceId = Guid.NewGuid();
        SeedLogicalDevice(dbContext, deviceId);

        var bucket = BaseTime;
        const string metric = "temperature";
        const double numericTotal = 10.0 + 20.0 + 30.0;

        dbContext.TelemetrySamples.AddRange(
            MakeNumericSample(deviceId, metric, bucket.AddMinutes(10), 10.0),
            MakeNumericSample(deviceId, metric, bucket.AddMinutes(20), 20.0),
            MakeNumericSample(deviceId, metric, bucket.AddMinutes(30), 30.0),
            MakeTextSample(deviceId, metric, bucket.AddMinutes(40), "high")
        );
        await dbContext.SaveChangesAsync();

        await RefreshCaAsync(dbContext);

        var caSum = await RawScalarAsync<double>(
            dbContext,
            $"""
            SELECT COALESCE("Sum", 0.0)
            FROM telemetry.device_telemetry_hourly
            WHERE logical_device_id = '{deviceId}'
              AND "MetricName"       = '{metric}'
              AND time_bucket        = '{bucket:yyyy-MM-dd HH:mm:ss}'::timestamptz
            """);

        caSum.Should().BeApproximately(numericTotal, 1e-9,
            "sum in the CA must match the sum of numeric rows only");
    }

    [Fact]
    public async Task CA_TextOnlyRows_ProduceNoAggregateRow()
    {
        await using var dbContext = await TestDbContextFactory.CreateAsync(
            nameof(CA_TextOnlyRows_ProduceNoAggregateRow));

        var deviceId = Guid.NewGuid();
        SeedLogicalDevice(dbContext, deviceId);

        var bucket = BaseTime;
        const string metric = "mode";

        dbContext.TelemetrySamples.AddRange(
            MakeTextSample(deviceId, metric, bucket.AddMinutes(5), "auto"),
            MakeTextSample(deviceId, metric, bucket.AddMinutes(10), "manual")
        );
        await dbContext.SaveChangesAsync();

        await RefreshCaAsync(dbContext);

        var count = await RawScalarAsync<long>(
            dbContext,
            $"""
            SELECT count(*)
            FROM telemetry.device_telemetry_hourly
            WHERE logical_device_id = '{deviceId}'
              AND "MetricName"       = '{metric}'
            """);

        count.Should().Be(0,
            "text-only metrics must produce no rows in the continuous aggregate");
    }

    [Fact]
    public async Task RefreshPolicy_IsScheduled_WithCorrectIntervals()
    {
        await using var dbContext = await TestDbContextFactory.CreateAsync(
            nameof(RefreshPolicy_IsScheduled_WithCorrectIntervals));

        var rowCount = await RawScalarAsync<long>(
            dbContext,
            """
            SELECT count(*)
            FROM timescaledb_information.jobs
            WHERE proc_name       = 'policy_refresh_continuous_aggregate'
              AND hypertable_schema = 'telemetry'
            """);

        rowCount.Should().BeGreaterThanOrEqualTo(1,
            "a refresh-CA job must be registered in timescaledb_information.jobs");

        var scheduleInterval = await RawScalarAsync<TimeSpan>(
            dbContext,
            """
            SELECT schedule_interval
            FROM timescaledb_information.jobs
            WHERE proc_name         = 'policy_refresh_continuous_aggregate'
              AND hypertable_schema = 'telemetry'
            LIMIT 1
            """);

        scheduleInterval.Should().Be(TimeSpan.FromMinutes(30),
            "refresh policy must run every 30 minutes per the migration spec");

        var startOffset = await RawScalarAsync<TimeSpan>(
            dbContext,
            """
            SELECT (config->>'start_offset')::interval
            FROM timescaledb_information.jobs
            WHERE proc_name         = 'policy_refresh_continuous_aggregate'
              AND hypertable_schema = 'telemetry'
            LIMIT 1
            """);

        startOffset.Should().Be(TimeSpan.FromDays(7),
            "start_offset must be 7 days");

        var endOffset = await RawScalarAsync<TimeSpan>(
            dbContext,
            """
            SELECT (config->>'end_offset')::interval
            FROM timescaledb_information.jobs
            WHERE proc_name         = 'policy_refresh_continuous_aggregate'
              AND hypertable_schema = 'telemetry'
            LIMIT 1
            """);

        endOffset.Should().Be(TimeSpan.FromHours(1),
            "end_offset must be 1 hour to avoid refreshing in-flight rows");
    }

    [Fact]
    public async Task RetentionPolicy_RawTelemetry_IsScheduled_With90Days()
    {
        await using var dbContext = await TestDbContextFactory.CreateAsync(
            nameof(RetentionPolicy_RawTelemetry_IsScheduled_With90Days));

        var dropAfter = await RawScalarAsync<TimeSpan>(
            dbContext,
            """
            SELECT (config->>'drop_after')::interval
            FROM timescaledb_information.jobs
            WHERE proc_name        = 'policy_retention'
              AND hypertable_name  = 'device_telemetry'
              AND hypertable_schema = 'telemetry'
            LIMIT 1
            """);

        dropAfter.Should().Be(TimeSpan.FromDays(90),
            "raw telemetry retention must be 90 days");
    }

    [Fact]
    public async Task RetentionPolicy_HourlyAggregate_IsScheduled_With1825Days()
    {
        await using var dbContext = await TestDbContextFactory.CreateAsync(
            nameof(RetentionPolicy_HourlyAggregate_IsScheduled_With1825Days));

        var rowCount = await RawScalarAsync<long>(
            dbContext,
            """
            SELECT count(*)
            FROM timescaledb_information.jobs j
            WHERE proc_name = 'policy_retention'
              AND (config->>'drop_after')::interval = INTERVAL '1825 days'
            """);

        rowCount.Should().BeGreaterThanOrEqualTo(1,
            "a 1825-day retention job must be registered for the hourly aggregate");
    }

    [Fact]
    public async Task AnalyticsSourceSelector_ThirtyDayRange_ReturnsHourlyAggregate()
    {
        var selector = new AnalyticsSourceSelector(TimeSpan.FromDays(7));
        var start = BaseTime;
        var end = start.AddDays(30);

        var source = selector.ChooseSource(start, end);

        source.Should().Be(AnalyticsSource.HourlyAggregate,
            "a 30-day window exceeds the 7-day threshold and must route to HourlyAggregate");
    }

    [Fact]
    public async Task AnalyticsSourceSelector_TwentyFourHourRange_ReturnsRaw()
    {
        var selector = new AnalyticsSourceSelector(TimeSpan.FromDays(7));
        var start = BaseTime;
        var end = start.AddHours(24);

        var source = selector.ChooseSource(start, end);

        source.Should().Be(AnalyticsSource.Raw,
            "a 24-hour window is within the 7-day threshold and must route to Raw");
    }

    [Fact]
    public async Task DeviceTelemetryHourlyQueries_ThirtyDayRange_ReturnsFromCA()
    {
        await using var dbContext = await TestDbContextFactory.CreateAsync(
            nameof(DeviceTelemetryHourlyQueries_ThirtyDayRange_ReturnsFromCA));

        var deviceId = Guid.NewGuid();
        SeedLogicalDevice(dbContext, deviceId);

        const string metric = "energy";
        var start = BaseTime;

        dbContext.TelemetrySamples.AddRange(
            MakeNumericSample(deviceId, metric, start.AddMinutes(10), 5.0),
            MakeNumericSample(deviceId, metric, start.AddMinutes(20), 10.0),
            MakeNumericSample(deviceId, metric, start.AddHours(1).AddMinutes(10), 15.0)
        );
        await dbContext.SaveChangesAsync();

        await RefreshCaAsync(dbContext);

        var queries = new DeviceTelemetryHourlyQueries(dbContext);
        var rows = await queries.GetHourlyAggregatesAsync(
            deviceId, metric, start, start.AddDays(30));

        rows.Should().NotBeEmpty(
            "a 30-day window containing inserted rows must return CA rows");
        rows.Should().NotBeEmpty().And.AllSatisfy(r =>
            r.LogicalDeviceId.Should().Be(deviceId));
    }

    [Fact]
    public async Task CA_CarriesCanonicalUnit_FromTelemetryRows()
    {
        await using var dbContext = await TestDbContextFactory.CreateAsync(
            nameof(CA_CarriesCanonicalUnit_FromTelemetryRows));

        var deviceId = Guid.NewGuid();
        SeedLogicalDevice(dbContext, deviceId);

        const string metric = "outlet.power.energy";
        var start = BaseTime;

        dbContext.TelemetrySamples.AddRange(
            MakeNumericSample(deviceId, metric, start.AddMinutes(10), 5000.0, "watt_hour"),
            MakeNumericSample(deviceId, metric, start.AddMinutes(20), 5100.0, "watt_hour"));
        await dbContext.SaveChangesAsync();

        await RefreshCaAsync(dbContext);

        var queries = new DeviceTelemetryHourlyQueries(dbContext);
        var rows = await queries.GetHourlyAggregatesAsync(deviceId, metric, start, start.AddDays(30));

        rows.Should().NotBeEmpty("the CA must return the bucket for the inserted watt_hour rows");
        rows.Should().NotBeEmpty().And.AllSatisfy(r => r.Unit.Should().Be("watt_hour",
            "the continuous aggregate surfaces the canonical unit stored on the telemetry rows"));
    }

    [Fact]
    public async Task DownMigration_DropsCaAndPolicies()
    {
        await using var dbContext = await TestDbContextFactory.CreateAsync(
            nameof(DownMigration_DropsCaAndPolicies));

        var countBefore = await RawScalarAsync<long>(
            dbContext,
            """
            SELECT count(*)
            FROM timescaledb_information.continuous_aggregates
            WHERE view_name   = 'device_telemetry_hourly'
              AND view_schema = 'telemetry'
            """);

        countBefore.Should().Be(1, "CA must exist before rolling back the migration");

        await dbContext.Database.MigrateAsync(Migration.InitialDatabase);

        var countAfter = await RawScalarAsync<long>(
            dbContext,
            """
            SELECT count(*)
            FROM timescaledb_information.continuous_aggregates
            WHERE view_name   = 'device_telemetry_hourly'
              AND view_schema = 'telemetry'
            """);

        countAfter.Should().Be(0,
            "after rolling back the migration, no CA row must remain");

        var orphanJobs = await RawScalarAsync<long>(
            dbContext,
            """
            SELECT count(*)
            FROM timescaledb_information.jobs
            WHERE proc_name         = 'policy_refresh_continuous_aggregate'
              AND hypertable_schema = 'telemetry'
            """);

        orphanJobs.Should().Be(0,
            "down migration must remove the refresh-CA job");
    }

    [Fact]
    public async Task DirectRawQuery_ReturnsRawRows_NotShadowedByCA()
    {
        await using var dbContext = await TestDbContextFactory.CreateAsync(
            nameof(DirectRawQuery_ReturnsRawRows_NotShadowedByCA));

        var deviceId = Guid.NewGuid();
        SeedLogicalDevice(dbContext, deviceId);

        const string metric = "voltage";
        var t = BaseTime.AddMinutes(5);

        dbContext.TelemetrySamples.Add(
            MakeNumericSample(deviceId, metric, t, 230.0));
        await dbContext.SaveChangesAsync();

        var rawRows = await dbContext.Database
            .SqlQuery<RawCountRow>(
                $"""
                SELECT count(*) AS "Count"
                FROM telemetry.device_telemetry
                WHERE logical_device_id = {deviceId}
                  AND "MetricName"       = {metric}
                """)
            .ToListAsync();

        rawRows.Should().ContainSingle()
            .Which.Count.Should().Be(1,
                "raw hypertable must still return the inserted row, not be shadowed by the CA");
    }

    private static void SeedLogicalDevice(ReeveDbContext dbContext, Guid deviceId)
    {
        dbContext.SeedPluginInstance(deviceId);
        var source = new DeviceSource(deviceId, $"ext_{deviceId:N}", "Sensor", null,
            DateTimeOffset.UtcNow);
        var device = new LogicalDevice(deviceId, "Sensor", $"Device_{deviceId:N}", null,
            source, DateTimeOffset.UtcNow);
        dbContext.LogicalDevices.Add(device);
        dbContext.SaveChanges();
    }

    private static TelemetrySample MakeNumericSample(
        Guid deviceId, string metric, DateTimeOffset at, double value, string? unit = null) =>
        new(Guid.NewGuid(), deviceId, at, metric, value, null, null, unit, null);

    private static TelemetrySample MakeTextSample(
        Guid deviceId, string metric, DateTimeOffset at, string text) =>
        new(Guid.NewGuid(), deviceId, at, metric, null, text, null, null, null);

    private static async Task RefreshCaAsync(ReeveDbContext dbContext)
    {
        var conn = dbContext.Database.GetDbConnection() as NpgsqlConnection;
        if (conn is null) throw new InvalidOperationException("Expected NpgsqlConnection.");
        if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "CALL refresh_continuous_aggregate('telemetry.device_telemetry_hourly', NULL, NULL);";
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<T> RawScalarAsync<T>(
        ReeveDbContext dbContext, string sql) where T : struct
    {
        var rows = await dbContext.Database
            .SqlQueryRaw<ScalarRow<T>>("SELECT (" + sql + ") AS \"Value\"")
            .ToListAsync();

        return rows.Should().ContainSingle().Subject.Value;
    }

    private sealed class ScalarRow<T>
    {
        public T Value { get; set; } = default!;
    }

    private sealed class RawCountRow
    {
        public long Count { get; set; }
    }
}
