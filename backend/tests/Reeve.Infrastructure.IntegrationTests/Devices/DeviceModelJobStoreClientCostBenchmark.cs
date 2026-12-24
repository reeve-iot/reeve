using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
[Trait("Category", "perf")]
public sealed class DeviceModelJobStoreClientCostBenchmark
{
    private const int Warmup = 200;
    private const int Measured = 600;

    [PerformanceFact]
    public async Task Per_job_statements_cost_no_more_through_ExecuteUpdate_than_through_raw_SQL()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = new EfDeviceModelJobStore(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System);
        var id = Guid.NewGuid();

        async Task ResetAsync() => await db.Database.ExecuteSqlAsync($"""
            INSERT INTO core.device_model_jobs (id, kind, source_id, device_id, options, state, attempts, created_at, updated_at)
            VALUES ({id}, 'collapse', {Guid.NewGuid()}, {Guid.NewGuid()}, jsonb_build_object(), 'running', 1, now(), now())
            ON CONFLICT (id) DO UPDATE SET state = 'running', result_reason = NULL
            """);

        var cases = new (string Name, Func<Task<bool>> Raw, Func<Task<bool>> Ef)[]
        {
            ("TryComplete",
                async () => await db.Database.ExecuteSqlAsync($"""
                    UPDATE core.device_model_jobs SET state = {"done"}, result_reason = {(string?)null}, updated_at = now()
                    WHERE id = {id} AND state = 'running' AND attempts = {1}
                    """) == 1,
                () => store.TryCompleteAsync(id, 1, "done", null, null, CancellationToken.None)),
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
