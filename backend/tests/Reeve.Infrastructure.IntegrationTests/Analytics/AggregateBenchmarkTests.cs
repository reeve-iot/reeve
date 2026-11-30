using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Analytics;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Analytics;

[Collection("InfrastructureIntegration")]
[Trait("Category", "perf")]
public sealed class AggregateBenchmarkTests
{
    private const int DeviceCount = 5;
    private const int DayCount = 7;
    private const int SeedIntervalSeconds = 60;

    private const int MaxQueryMilliseconds = 200;

    private static readonly DateTimeOffset SeedEnd =
        new(2026, 2, 28, 0, 0, 0, TimeSpan.Zero);

    [PerformanceFact]
    public async Task AggregateQuery_ThirtyDayWindow_CompletesUnder200ms()
    {
        await using var dbContext = await TestDbContextFactory.CreateAsync(
            nameof(AggregateQuery_ThirtyDayWindow_CompletesUnder200ms));

        var deviceIds = Enumerable.Range(0, DeviceCount)
            .Select(_ => Guid.NewGuid())
            .ToArray();

        foreach (var deviceId in deviceIds)
        {
            SeedLogicalDevice(dbContext, deviceId);
        }

        var seedStart = SeedEnd.AddDays(-DayCount);
        const string metric = "power";

        const int batchSize = 1000;
        var batch = new List<TelemetrySample>(batchSize);

        for (var device = 0; device < DeviceCount; device++)
        {
            var at = seedStart;
            while (at < SeedEnd)
            {
                batch.Add(new TelemetrySample(
                    Guid.NewGuid(), deviceIds[device], at, metric,
                    10.0 + device, null, null, "W", null));

                if (batch.Count >= batchSize)
                {
                    dbContext.TelemetrySamples.AddRange(batch);
                    await dbContext.SaveChangesAsync();
                    batch.Clear();
                }

                at = at.AddSeconds(SeedIntervalSeconds);
            }
        }

        if (batch.Count > 0)
        {
            dbContext.TelemetrySamples.AddRange(batch);
            await dbContext.SaveChangesAsync();
        }

        var conn = dbContext.Database.GetDbConnection() as NpgsqlConnection;
        if (conn is null) throw new InvalidOperationException("Expected NpgsqlConnection.");
        if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync();
        await using var refreshCmd = conn.CreateCommand();
        refreshCmd.CommandText = "CALL refresh_continuous_aggregate('telemetry.device_telemetry_hourly', NULL, NULL);";
        await refreshCmd.ExecuteNonQueryAsync();

        var queries = new DeviceTelemetryHourlyQueries(dbContext);
        var queryStart = SeedEnd.AddDays(-30);
        var queryEnd = SeedEnd;

        var sw = Stopwatch.StartNew();
        var rows = await queries.GetHourlyAggregatesAsync(
            deviceIds.Select(id => (id, metric)).ToList(),
            queryStart,
            queryEnd);
        sw.Stop();

        var elapsedMs = sw.Elapsed.TotalMilliseconds;

        Console.WriteLine(
            $"[AggregateBenchmark] seed: {DayCount}d x {DeviceCount} devices " +
            $"x 1/{SeedIntervalSeconds}s = " +
            $"{DayCount * DeviceCount * (86400 / SeedIntervalSeconds):N0} raw rows. " +
            $"CA rows returned: {rows.Count}. Query elapsed: {elapsedMs:F1} ms.");

        rows.Should().NotBeEmpty("the aggregate must contain the seeded rows");

        elapsedMs.Should().BeLessThan(MaxQueryMilliseconds,
            $"the 30-day aggregate query must complete in under " +
            $"{MaxQueryMilliseconds} ms; actual: {elapsedMs:F1} ms");
    }

    private static void SeedLogicalDevice(ReeveDbContext dbContext, Guid deviceId)
    {
        dbContext.SeedPluginInstance(deviceId);
        var source = new DeviceSource(deviceId, $"ext_{deviceId:N}", "Sensor", null,
            DateTimeOffset.UtcNow);
        var device = new LogicalDevice(deviceId, "Sensor", $"BenchDevice_{deviceId:N}", null,
            source, DateTimeOffset.UtcNow);
        dbContext.LogicalDevices.Add(device);
        dbContext.SaveChanges();
    }
}
