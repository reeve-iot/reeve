using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class TelemetryBatchConcurrencyTests
{
    private static readonly DateTimeOffset At = new(2026, 9, 17, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Two_replicas_writing_one_set_of_readings_in_opposite_orders_never_deadlock()
    {
        const int Readings = 20_000;
        const int Rounds = 8;
        await using var db = await TestDbContextFactory.CreateAsync();
        var connectionString = db.Database.GetConnectionString()!;
        var deviceId = Guid.NewGuid();
        var source = Guid.NewGuid();
        var samples = Enumerable.Range(0, Readings)
            .Select(i => new TelemetrySample(
                TelemetrySampleIdentity.ForNumber(source, "power", At, i), deviceId, At, "power", i, null, null, "watt", "normal"))
            .ToArray();

        var deadlocks = 0;
        for (var round = 0; round < Rounds; round++)
        {
            await db.Database.ExecuteSqlAsync($"DELETE FROM telemetry.device_telemetry WHERE logical_device_id = {deviceId}");
            try
            {
                await Task.WhenAll(
                    WriteAsync(connectionString, samples),
                    WriteAsync(connectionString, samples.Reverse()));
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DeadlockDetected)
            {
                deadlocks++;
            }
        }

        deadlocks.Should().Be(0, "a replica aborted as a deadlock loses its whole batch of state-change telemetry");
        (await db.TelemetrySamples.CountAsync(t => t.LogicalDeviceId == deviceId)).Should().Be(Readings);
    }

    private static async Task WriteAsync(string connectionString, IEnumerable<TelemetrySample> samples)
    {
        await using var replica = new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).Options);
        var batch = new TelemetryBatch();
        foreach (var sample in samples)
        {
            batch.Add(sample);
        }

        await using var transaction = await replica.Database.BeginTransactionAsync();
        await batch.WriteAsync(replica, CancellationToken.None);
        await transaction.CommitAsync();
    }
}
