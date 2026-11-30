using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
[Trait("Category", "perf")]
public sealed class DeviceModelJobStoreClientCostBenchmark
{
    private const int Warmup = 200;
    private const int Measured = 600;
    private const string Worker = "w";
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    [PerformanceFact]
    public async Task Per_claim_statements_cost_no_more_through_ExecuteUpdate_than_through_raw_SQL()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System);
        var id = Guid.NewGuid();
        var seconds = Lease.TotalSeconds;

        async Task ResetAsync() => await db.Database.ExecuteSqlAsync($"""
            INSERT INTO core.device_model_jobs (id, kind, source_id, device_id, options, state, attempts, claimed_by, lease_until, created_at, updated_at)
            VALUES ({id}, 'collapse', {Guid.NewGuid()}, {Guid.NewGuid()}, jsonb_build_object(), 'running', 1, {Worker}, now() + interval '10 minutes', now(), now())
            ON CONFLICT (id) DO UPDATE SET state = 'running', claimed_by = {Worker}, lease_until = now() + interval '10 minutes', result_reason = NULL
            """);

        var cases = new (string Name, Func<Task<bool>> Raw, Func<Task<bool>> Ef)[]
        {
            ("RenewLease",
                async () => await db.Database.ExecuteSqlAsync($"""
                    UPDATE core.device_model_jobs SET lease_until = now() + ({seconds} * interval '1 second'), updated_at = now()
                    WHERE id = {id} AND state = 'running' AND claimed_by = {Worker} AND lease_until > now()
                    """) == 1,
                () => store.RenewLeaseAsync(id, Worker, Lease, CancellationToken.None)),
            ("TryComplete",
                async () => await db.Database.ExecuteSqlAsync($"""
                    UPDATE core.device_model_jobs SET state = {"done"}, result_reason = {(string?)null}, claimed_by = NULL, lease_until = NULL, updated_at = now()
                    WHERE id = {id} AND state = 'running' AND claimed_by = {Worker} AND lease_until > now()
                    """) == 1,
                () => store.TryCompleteAsync(id, Worker, "done", null, null, CancellationToken.None)),
            ("ReleaseClaim",
                async () => await db.Database.ExecuteSqlAsync($"""
                    UPDATE core.device_model_jobs SET lease_until = now(), claimed_by = NULL, updated_at = now()
                    WHERE id = {id} AND state = 'running' AND claimed_by = {Worker}
                    """) == 1,
                () => store.ReleaseClaimAsync(id, Worker, CancellationToken.None)),
        };

        foreach (var (name, raw, ef) in cases)
        {
            var rawTicks = new List<double>();
            var efTicks = new List<double>();
            long rawBytes = 0, efBytes = 0;
            for (var i = 0; i < Warmup + Measured; i++)
            {
                var measure = i >= Warmup;
                foreach (var useEf in new[] { false, true })
                {
                    await ResetAsync();
                    var bytes = GC.GetTotalAllocatedBytes(precise: true);
                    var started = Stopwatch.GetTimestamp();
                    (await (useEf ? ef() : raw())).Should().BeTrue();
                    var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    bytes = GC.GetTotalAllocatedBytes(precise: true) - bytes;
                    if (!measure) continue;
                    if (useEf) { efTicks.Add(elapsed); efBytes += bytes; } else { rawTicks.Add(elapsed); rawBytes += bytes; }
                }
            }

            double Median(List<double> v) { v.Sort(); return v[v.Count / 2]; }
            double rawMedian = Median(rawTicks), efMedian = Median(efTicks);
            Console.WriteLine($"{name}: raw {rawMedian:F3} ms {rawBytes / Measured} B/call, EF {efMedian:F3} ms {efBytes / Measured} B/call");
            efMedian.Should().BeLessThan(rawMedian * 1.5 + 0.2, name);
            (efBytes / Measured).Should().BeLessThan(rawBytes / Measured * 3 + 4096, name);
        }
    }
}
