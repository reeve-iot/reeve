using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Units;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

internal sealed class ProbeTenure(string replicaId, OwnedContext context, long acquiredAt)
{
    private long stopping;
    private long lost;

    public string ReplicaId { get; } = replicaId;

    public OwnedContext Context { get; } = context;

    public long Token { get; } = context.Token;

    public long AcquiredAt { get; } = acquiredAt;

    public long? StoppingAt => Interlocked.Read(ref stopping) is var at and not 0 ? at : null;

    public long? LostAt => Interlocked.Read(ref lost) is var at and not 0 ? at : null;

    internal void Stopping() => Interlocked.CompareExchange(ref stopping, Stopwatch.GetTimestamp(), 0);

    internal void Lost() => Interlocked.CompareExchange(ref lost, Stopwatch.GetTimestamp(), 0);
}

internal sealed class UnitJournal
{
    public const string Kind = "acceptance-probe";

    private readonly object sync = new();
    private readonly List<ProbeTenure> tenures = [];
    private long stopTicks;

    internal TimeSpan StopTime
    {
        get => TimeSpan.FromTicks(Interlocked.Read(ref stopTicks));
        set => Interlocked.Exchange(ref stopTicks, value.Ticks);
    }

    internal IReadOnlyList<ProbeTenure> Tenures
    {
        get
        {
            lock (sync)
            {
                return [.. tenures];
            }
        }
    }

    internal async Task<ProbeTenure> RunningOnAsync(string replicaId)
    {
        ProbeTenure? found = null;
        await Waits.UntilAsync(
            () => (found = Tenures.LastOrDefault(tenure => tenure.ReplicaId == replicaId && tenure.StoppingAt is null)) is not null,
            $"the probe runs on {replicaId}");
        return found!;
    }

    internal async Task<ProbeTenure> NextAfterAsync(ProbeTenure previous, TimeSpan bound)
    {
        ProbeTenure? found = null;
        await Waits.UntilAsync(
            () => (found = Tenures.FirstOrDefault(tenure => tenure.Token > previous.Token)) is not null,
            $"a tenure of the probe after token {previous.Token} starts",
            bound);
        return found!;
    }

    internal ProbeTenure Begin(string replicaId, OwnedContext context)
    {
        var tenure = new ProbeTenure(replicaId, context, Stopwatch.GetTimestamp());
        lock (sync)
        {
            tenures.Add(tenure);
        }

        return tenure;
    }
}

internal sealed class AcceptanceProbeUnit(
    UnitJournal journal,
    IOptions<ClusterOptions> cluster,
    HeldUnitKinds held,
    TimeProvider time,
    ILogger<AcceptanceProbeUnit> logger) : OwnedUnitHost(held, time, logger)
{
    private ProbeTenure? current;

    protected override Task StartCoreAsync(OwnedContext context, CancellationToken stop)
    {
        var tenure = journal.Begin(cluster.Value.ReplicaId!, context);
        stop.Register(tenure.Stopping);
        current = tenure;
        return Task.CompletedTask;
    }

    protected override async Task StopCoreAsync()
    {
        if (journal.StopTime > TimeSpan.Zero)
        {
            await Task.Delay(journal.StopTime);
        }

        current?.Lost();
        current = null;
    }
}
