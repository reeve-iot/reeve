using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;

namespace Reeve.ObservationLoad;

internal static class WriterRole
{
    public static async Task<IReadOnlyDictionary<string, object?>> RunAsync(BenchArgs args, CancellationToken ct)
    {
        await using var host = await BenchHost.ConnectAsync(args.Redis);
        var ids = args.InstanceIds();
        var options = args.Options;
        var shares = new ObservationShareProvider(ct => host.Store.CountInstancesAsync(ct), Options.Create(options),
            TimeProvider.System, host.Metrics,
            host.Loggers.CreateLogger<ObservationShareProvider>());
        var processBudget = new ObservationProcessBudget(options.WriterQueueProcessBytes);
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var gate = new ObservationDispatchGate(Options.Create(options), TimeProvider.System, host.Metrics,
            host.Loggers.CreateLogger<ObservationDispatchGate>());
        var plugin = new BenchCheckpoints(args.CheckpointBytes);
        var optIns = new BenchOptInResolver(args.WorkloadId, new CountingConsumer(new RestoreLedger()), plugin);

        var writers = new List<ObservationSessionWriter>(ids.Count);
        var sessions = new List<Guid>(ids.Count);
        foreach (var instanceId in ids)
        {
            var sessionId = Guid.NewGuid();
            var writer = new ObservationSessionWriter(instanceId, args.WorkloadId, sessionId, BenchFrames.OptIn,
                host.Store, shares, new ObservationWriteQueue(options.WriterQueueBytes, processBudget), options,
                _ => Task.FromResult(true), _ => Task.CompletedTask, TimeProvider.System,
                TimeProvider.System.GetTimestamp(), null,
                new ObservationAppendHints(host.Bus, Options.Create(options), host.Metrics,
                    host.Loggers.CreateLogger<ObservationAppendHints>()),
                host.Metrics, host.Loggers.CreateLogger<ObservationSessionWriter>());
            _ = writer.RunAsync(stopping.Token);
            writers.Add(writer);
            sessions.Add(sessionId);
        }

        await OpenAllAsync(writers, args, ct);

        var checkpointers = ids
            .Select((instanceId, i) => new ObservationCheckpointer(new WorkloadInstanceRef(instanceId, args.WorkloadId),
                sessions[i], new ObservationCheckpointTarget(new WorkloadInstanceRef(instanceId, args.WorkloadId), instanceId, 1, plugin), optIns, writers[i].CheckpointPosition, host.Store, shares, gate, options,
                TimeProvider.System, host.Metrics, host.Loggers.CreateLogger<ObservationCheckpointer>()))
            .ToList();
        var cadence = checkpointers.Select(c => c.RunAsync(stopping.Token)).ToList();

        var cpu = new CpuWindow();
        var feeding = writers.Select(writer => Task.Run(() => FeedAsync(writer, args, stopping.Token), CancellationToken.None));
        await Task.WhenAll(feeding);
        var (cpuSeconds, wall) = cpu.Read();
        var percent = cpu.Percent();

        var drained = await DrainAsync(writers, args, ct);
        foreach (var checkpointer in checkpointers) await checkpointer.CheckpointNowAsync(CancellationToken.None);
        foreach (var writer in writers) await writer.CloseAsync(CancellationToken.None);
        await stopping.CancelAsync();
        await Task.WhenAll(cadence);
        await shares.RefreshAsync(CancellationToken.None);
        var report = shares.Report;
        var result = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["role"] = "writer",
            ["instances"] = ids.Count,
            ["rate_per_instance"] = args.Rate,
            ["frame_bytes"] = args.Size,
            ["seconds"] = Math.Round(wall, 1),
            ["assigned"] = writers.Sum(w => w.Queue.AssignedQ),
            ["completed"] = writers.Sum(w => w.Queue.CompletedQ),
            ["share_bytes"] = report.ShareBytes,
            ["total_bytes"] = report.TotalBytes,
            ["share_instances"] = report.Instances,
            ["share_below_min"] = report.BelowMinimum,
            ["writer_states"] = writers.Select(w => w.State.ToString()).Distinct().Order().ToList(),
            ["writers_paused"] = writers.Count(w => w.HasBeenIn(ObservationWriterState.Paused)),
            ["queue_drained"] = drained,
            ["checkpoints_accepted"] = checkpointers.Sum(c => c.Accepted),
            ["checkpoint_bytes"] = args.CheckpointBytes,
            ["checkpoint_seconds"] = args.CheckpointSeconds,
            ["host_cpu_seconds"] = Math.Round(cpuSeconds, 2),
            ["host_cpu_pct"] = percent,
        };

        foreach (var checkpointer in checkpointers) checkpointer.Dispose();
        foreach (var writer in writers) await writer.DisposeAsync();
        return result;
    }

    private static async Task<bool> DrainAsync(IReadOnlyList<ObservationSessionWriter> writers, BenchArgs args,
        CancellationToken ct)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(args.DrainTimeoutSeconds * (double)Stopwatch.Frequency);
        while (writers.Any(w => w.Queue.Count > 0))
        {
            if (ct.IsCancellationRequested || Stopwatch.GetTimestamp() > deadline) return false;
            await Task.Delay(20, ct);
        }

        return true;
    }

    private static async Task OpenAllAsync(IReadOnlyList<ObservationSessionWriter> writers, BenchArgs args,
        CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(args.OpenTimeoutSeconds));
        try
        {
            foreach (var writer in writers) await writer.WaitForStateAsync(ObservationWriterState.Open, deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            var states = string.Join(", ", writers.Select(w => w.State.ToString()).Distinct().Order());
            throw new TimeoutException(
                $"No writer opened within {args.OpenTimeoutSeconds}s; the writers stand at {states}.");
        }
    }

    private static async Task FeedAsync(ObservationSessionWriter writer, BenchArgs args, CancellationToken ct)
    {
        var payload = BenchFrames.Payload(args.Size);
        var tick = TimeSpan.FromMilliseconds(args.Options.BatchIntervalMilliseconds);
        var deadline = Stopwatch.GetTimestamp() + (long)(args.Seconds * (double)Stopwatch.Frequency);
        var owed = 0d;
        var sequence = 0L;
        var next = Stopwatch.GetTimestamp();
        while (!ct.IsCancellationRequested && Stopwatch.GetTimestamp() < deadline)
        {
            owed += args.Rate * tick.TotalSeconds;
            var due = (int)owed;
            owed -= due;
            for (var i = 0; i < due; i++)
            {
                var messageId = $"m{++sequence}";
                var q = writer.Assign(BenchFrames.Kind, messageId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), payload);
                if (args.DispatchMs > 0) await Task.Delay(args.DispatchMs, ct).ConfigureAwait(false);
                writer.Completed(q);
            }

            next += (long)(tick.TotalSeconds * Stopwatch.Frequency);
            var wait = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), next);
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct).ConfigureAwait(false);
        }
    }
}
