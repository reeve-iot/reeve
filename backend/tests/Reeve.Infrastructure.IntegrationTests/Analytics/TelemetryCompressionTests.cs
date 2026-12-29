using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.IntegrationTests.Analytics;

[Collection("InfrastructureIntegration")]
public sealed class TelemetryCompressionTests
{
    private const string Chunks = "SELECT count(*) AS \"Value\" FROM timescaledb_information.chunks " +
        "WHERE hypertable_schema = 'telemetry' AND hypertable_name = 'device_telemetry'";

    [Fact]
    public async Task The_compression_policy_compresses_chunks_older_than_its_window_and_leaves_recent_ones()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var deviceId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await WriteAsync(db, Sample(deviceId, now.AddDays(-30)), Sample(deviceId, now.AddHours(-1)));
        (await CountAsync(db, Chunks)).Should().Be(2, "the precondition: one old chunk and one recent chunk");

        var jobId = await db.Database
            .SqlQueryRaw<int>("SELECT job_id AS \"Value\" FROM timescaledb_information.jobs WHERE proc_name = 'policy_compression' AND hypertable_name = 'device_telemetry'")
            .SingleAsync();
        await db.Database.ExecuteSqlAsync($"CALL run_job({jobId});");

        (await CountAsync(db, Chunks + " AND is_compressed")).Should().Be(1);
        (await CountAsync(db, Chunks + " AND is_compressed AND range_end < now() - INTERVAL '14 days'")).Should().Be(1);
    }

    [Fact]
    public async Task Telemetry_written_into_a_compressed_chunk_is_stored_once()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var deviceId = Guid.NewGuid();
        var at = DateTimeOffset.UtcNow.AddDays(-30);
        var stored = Sample(deviceId, at);
        await WriteAsync(db, stored);
        await db.Database.ExecuteSqlRawAsync("SELECT compress_chunk(chunk) FROM show_chunks('telemetry.device_telemetry') AS chunk;");
        (await CountAsync(db, Chunks + " AND is_compressed")).Should().Be(1, "the precondition: the sample is in a compressed chunk");

        await WriteAsync(db, stored);
        (await db.TelemetrySamples.AsNoTracking().CountAsync(s => s.LogicalDeviceId == deviceId)).Should().Be(1);

        var late = Sample(deviceId, at.AddSeconds(1));
        await WriteAsync(db, late);

        (await db.TelemetrySamples.AsNoTracking().Where(s => s.LogicalDeviceId == deviceId).Select(s => s.Id).ToListAsync())
            .Should().BeEquivalentTo([stored.Id, late.Id]);
    }

    private static TelemetrySample Sample(Guid deviceId, DateTimeOffset at) =>
        new(Guid.NewGuid(), deviceId, at, "power", 1, null, null, "watt", "normal");

    private static async Task WriteAsync(ReeveDbContext db, params TelemetrySample[] samples)
    {
        var batch = new TelemetryBatch();
        foreach (var sample in samples)
        {
            batch.Add(sample);
        }

        await batch.WriteAsync(db, CancellationToken.None);
    }

    private static Task<long> CountAsync(ReeveDbContext db, string sql) =>
        db.Database.SqlQueryRaw<long>(sql).SingleAsync();
}
