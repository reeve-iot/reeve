using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.ObservationLoad;

internal static class ReaderRole
{
    public static async Task<IReadOnlyDictionary<string, object?>> RunAsync(BenchArgs args, CancellationToken ct)
    {
        await using var host = await BenchHost.ConnectAsync(args.Redis);
        var ids = args.InstanceIds();
        var options = args.Options;
        var restores = new RestoreLedger();
        var consumer = new CountingConsumer(restores, args.ConsumerDelayMs);
        var router = new BenchRouter(consumer,
            new BenchCheckpoints(args.CheckpointBytes, restores, host.Store.ReadCheckpointAsync));
        var owner = Guid.NewGuid();
        var rows = ids
            .Select(id => WorkloadInstance.Create(id, owner, BenchFrames.ModuleId, args.WorkloadId, DateTimeOffset.UtcNow))
            .ToList();
        var services = new ServiceCollection();
        services.AddScoped<IWorkloadInstanceRepository>(_ => new BenchRepository(rows));
        await using var provider = services.BuildServiceProvider();

        var shares = new ObservationShareProvider(ct => host.Store.CountInstancesAsync(ct), Options.Create(options),
            TimeProvider.System, host.Metrics,
            host.Loggers.CreateLogger<ObservationShareProvider>());
        var gate = new ObservationDispatchGate(Options.Create(options), TimeProvider.System, host.Metrics,
            host.Loggers.CreateLogger<ObservationDispatchGate>());
        var followSet = new ObservationFollowSet(provider.GetRequiredService<IServiceScopeFactory>(), router,
            new BenchOptInResolver(args.WorkloadId, consumer, router.Checkpoints), host.Store,
            new ObservationLocalSessions(TimeProvider.System), gate, new BenchSessionRegistry(), Options.Create(options),
            TimeProvider.System, host.Metrics, host.Loggers);
        var coordination = Options.Create(new CoordinationOptions { Clustered = true });
        var ownership = new OwnershipCoordinationMode(coordination);
        var replicationMode = new ObservationReplicationMode(Options.Create(new WorkloadObservationReplicationOptions { Enabled = options.Enabled }),
            coordination, ownership);
        var service = new ObservationReaderService(replicationMode, followSet, host.Store, shares, host.Bus,
            Options.Create(options), TimeProvider.System, host.Metrics, host.Loggers.CreateLogger<ObservationReaderService>());

        var manual = args.LagMs > 0;
        CpuWindow cpu;
        var rounds = 0L;
        var failures = 0L;
        if (manual)
        {
            cpu = new CpuWindow();
            var deadline = Stopwatch.GetTimestamp() + (long)(args.Seconds * (double)Stopwatch.Frequency);
            while (!ct.IsCancellationRequested && Stopwatch.GetTimestamp() < deadline)
            {
                rounds++;
                try
                {
                    await shares.GetShareAsync(ct);
                    await service.RefreshIfDueAsync(ct);
                    await service.PollRoundAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception)
                {
                    failures++;
                }

                await Task.Delay(options.PollInterval + TimeSpan.FromMilliseconds(args.LagMs), ct).ConfigureAwait(false);
            }
        }
        else
        {
            await service.StartAsync(ct);
            await service.RefreshNowAsync(ct);
            var roundsBefore = service.Rounds;
            var failedBefore = service.FailedRounds;
            cpu = new CpuWindow();
            await Task.Delay(TimeSpan.FromSeconds(args.Seconds), ct);
            rounds = service.Rounds - roundsBefore;
            failures = service.FailedRounds - failedBefore;
        }

        var (cpuSeconds, wall) = cpu.Read();
        var percent = cpu.Percent();
        var settled = await SettleAsync(service, consumer, args, ct);
        var readers = followSet.Readers();
        var lags = consumer.Lags().Order().ToList();
        var result = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["role"] = "reader",
            ["reader_mode"] = options.ReaderMode.ToString(),
            ["instances"] = ids.Count,
            ["poll_ms"] = options.PollIntervalMilliseconds,
            ["lag_ms"] = args.LagMs,
            ["consumer_delay_ms"] = args.ConsumerDelayMs,
            ["seconds"] = Math.Round(wall, 1),
            ["rounds"] = rounds,
            ["round_failures"] = failures,
            ["observations"] = consumer.Observations,
            ["advances"] = consumer.Advances,
            ["skipped_before_first"] = consumer.SkippedBeforeFirst,
            ["highest_sum"] = consumer.HighestSum,
            ["skipped_forward"] = consumer.SkippedForward,
            ["skipped_forward_covered"] = consumer.SkippedCovered,
            ["skipped_forward_uncovered"] = consumer.SkippedUncovered,
            ["uncovered_samples"] = consumer.UncoveredSamples(),
            ["restores"] = router.Checkpoints.Restores,
            ["restores_verified"] = restores.Verified,
            ["restores_unverified"] = restores.Unverified,
            ["settled"] = settled,
            ["gaps"] = consumer.Gaps(),
            ["followed"] = readers.Count,
            ["complete"] = readers.Count(reader => reader.Complete),
            ["availability"] = readers.Select(reader => reader.Availability.ToString()).Distinct().Order().ToList(),
            ["reader_lag_ms_p50"] = Percentile(lags, 0.50),
            ["reader_lag_ms_p99"] = Percentile(lags, 0.99),
            ["host_cpu_seconds"] = Math.Round(cpuSeconds, 2),
            ["host_cpu_pct"] = percent,
        };

        if (!manual) await service.StopAsync(CancellationToken.None);
        await followSet.DisposeAsync();
        return result;
    }

    private static async Task<bool> SettleAsync(ObservationReaderService service, CountingConsumer consumer,
        BenchArgs args, CancellationToken ct)
    {
        var slowed = args.LagMs > 0 || args.ConsumerDelayMs > 0;
        var deadline = Stopwatch.GetTimestamp() + (long)(args.DrainTimeoutSeconds * (double)Stopwatch.Frequency);
        var quietFrom = Stopwatch.GetTimestamp();
        var seen = consumer.Observations;
        while (Stopwatch.GetElapsedTime(quietFrom) < TimeSpan.FromSeconds(5))
        {
            if (ct.IsCancellationRequested || Stopwatch.GetTimestamp() > deadline) return false;
            if (slowed) await Task.Delay(50, ct);
            else if (!await service.PollRoundAsync(ct)) await Task.Delay(50, ct);
            if (consumer.Observations == seen) continue;
            seen = consumer.Observations;
            quietFrom = Stopwatch.GetTimestamp();
        }

        return true;
    }

    private static double? Percentile(IReadOnlyList<double> sorted, double fraction) =>
        sorted.Count == 0 ? null : Math.Round(sorted[Math.Min(sorted.Count - 1, (int)(sorted.Count * fraction))], 1);
}
