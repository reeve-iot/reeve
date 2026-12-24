using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
[Trait("History", "Cost")]
public sealed class ClusterCostMeasurements(ClusterAcceptanceFactory factory, ITestOutputHelper output)
{
    private const int Samples = 200;

    private const int HeldMutexes = 100;

    private static readonly TimeSpan ServingBound = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan Overrun = TimeSpan.FromSeconds(30);

    [PerformanceFact]
    public async Task Mutex_renewal_load()
    {
        await StartFleetAsync();
        var replica = await factory.StartReplicaAsync("renewal-load");
        var held = new List<IClusterMutex>(HeldMutexes);
        try
        {
            var provider = replica.Services.GetRequiredService<IClusterMutexProvider>();
            var window = 3 * replica.Services.GetRequiredService<IOptions<ClusterMutexOptions>>().Value.RenewInterval;
            var idle = await CommitsPerSecondAsync(window);
            for (var i = 0; i < HeldMutexes; i++)
            {
                held.Add((await provider.TryAcquireAsync($"acceptance-load-{Guid.NewGuid():N}"))!);
            }

            var probes = new List<TimeSpan>();
            var loaded = await CommitsPerSecondAsync(window, async () =>
            {
                var started = Stopwatch.GetTimestamp();
                var probe = await provider.TryAcquireAsync($"acceptance-probe-{Guid.NewGuid():N}");
                probes.Add(Stopwatch.GetElapsedTime(started));
                await probe!.DisposeAsync();
            });

            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"mutex.renewal_load held={HeldMutexes} commits_per_s_idle={idle:0.0} commits_per_s_held={loaded:0.0} per_mutex_per_s={(loaded - idle) / HeldMutexes:0.000}"));
            Record("mutex.acquire_under_renewal_load", probes);
            foreach (var mutex in held)
            {
                (await mutex.IsValidAsync()).Should().BeTrue("every held mutex renews within its interval under the load");
            }

            Percentile(probes, 0.95).Should().BeLessThanOrEqualTo(RenewTimeout(), "renewals of the held mutexes must not starve an acquire");
        }
        finally
        {
            foreach (var mutex in held)
            {
                await mutex.DisposeAsync();
            }

            await factory.StopReplicaAsync(replica);
            await factory.RestoreFleetAsync();
        }
    }

    [PerformanceFact]
    public async Task Takeover_duration()
    {
        await StartFleetAsync();
        var recorded = new List<double>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meters) =>
        {
            if (instrument.Meter.Name == ClusterDiagnostics.Name && instrument.Name == "reeve_cluster.owned.takeover.duration")
            {
                meters.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "kind" && Equals(tag.Value, UnitJournal.Kind))
                {
                    lock (recorded)
                    {
                        recorded.Add(value);
                    }
                }
            }
        });
        listener.Start();
        Exception? failure = null;
        try
        {
            var holder = await UnitKinds.WaitForHolderAsync(factory.Hosts, UnitJournal.Kind);
            var cluster = holder.GetRequiredService<IOptions<ClusterOptions>>().Value;
            var old = await factory.Journal.RunningOnAsync(cluster.ReplicaId!);
            var bound = cluster.LeaseTtl + (3 * cluster.PlacementInterval) + cluster.FencedTransactionTimeout;
            var killedAt = Stopwatch.GetTimestamp();
            factory.Kill(holder);
            var next = await factory.Journal.NextAfterAsync(old, bound + Overrun);
            var killToStart = Stopwatch.GetElapsedTime(killedAt, next.AcquiredAt);
            await Waits.UntilAsync(() => { lock (recorded) { return recorded.Count > 0; } }, "the library recorded the probe's takeover");
            double library;
            lock (recorded)
            {
                library = recorded[^1];
            }

            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"owned.takeover kind={UnitJournal.Kind} library_s={library:0.000} kill_to_start_s={killToStart.TotalSeconds:0.000} bound_s={bound.TotalSeconds:0}"));
            killToStart.Should().BeLessThanOrEqualTo(bound, "a crashed owner's unit runs elsewhere within the failover bound");
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await factory.RestoreFleetAsync(failure);
        }
    }

    private async Task StartFleetAsync()
    {
        await factory.ResetDatabaseAsync();
        await factory.PeersAsync();
        await factory.AssertAllServingAsync(ServingBound);
    }

    private TimeSpan RenewTimeout() => factory.Services.GetRequiredService<IOptions<ClusterOptions>>().Value.RenewTimeout;

    private async Task<double> CommitsPerSecondAsync(TimeSpan window, Func<Task>? during = null)
    {
        const string Commits = "SELECT xact_commit FROM pg_stat_database WHERE datname = current_database()";
        var before = await AcceptanceSupport.ScalarAsync<long>(factory, Commits);
        var started = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(started) < window)
        {
            if (during is not null)
            {
                await during();
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }

        var after = await AcceptanceSupport.ScalarAsync<long>(factory, Commits);
        return (after - before) / Stopwatch.GetElapsedTime(started).TotalSeconds;
    }

    private void Record(string name, List<TimeSpan> samples) =>
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{name} n={samples.Count} p50_ms={Percentile(samples, 0.5).TotalMilliseconds:0.0} p95_ms={Percentile(samples, 0.95).TotalMilliseconds:0.0} max_ms={(samples.Count == 0 ? 0 : samples.Max().TotalMilliseconds):0.0}"));

    private static TimeSpan Percentile(List<TimeSpan> samples, double rank)
    {
        if (samples.Count == 0)
        {
            return TimeSpan.Zero;
        }

        var sorted = samples.Order().ToArray();
        return sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(rank * sorted.Length) - 1)];
    }
}
