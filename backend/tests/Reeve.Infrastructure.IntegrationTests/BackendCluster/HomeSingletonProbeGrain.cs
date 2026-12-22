using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Runtime;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.BackendCluster.Singletons;

namespace Reeve.Infrastructure.IntegrationTests.BackendCluster;

[Alias("reeve.test.IHomeSingletonProbeGrain")]
public interface IHomeSingletonProbeGrain : IHomeSingletonGrain
{
    [Alias("Where")]
    Task<LocalProbeAnswer> WhereAsync();
}

internal sealed class HomeSingletonProbeGrain(
    ILocalSiloDetails silo,
    HomeSingletonRecorder recorder,
    IApplicationClock clock,
    ILogger<HomeSingletonProbeGrain> logger) : HomeSingletonGrain(clock, logger), IHomeSingletonProbeGrain
{
    public const string Quick = "quick";
    public const string Endless = "endless";

    private static readonly TimeSpan Period = TimeSpan.FromMilliseconds(20);

    private readonly LocalProbeAnswer self = new(silo.Name, Guid.NewGuid());

    public Task<LocalProbeAnswer> WhereAsync() => Task.FromResult(self);

    protected override void Configure()
    {
        Every(Quick, Period, _ =>
        {
            Record(HomeSingletonStep.Quick);
            return recorder.Fault is { } fault ? Task.FromException(new InvalidOperationException(fault)) : Task.CompletedTask;
        });
        Every(Endless, Period, async cancelled =>
        {
            Record(HomeSingletonStep.EndlessBegan);
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancelled);
            }
            finally
            {
                Record(HomeSingletonStep.EndlessEnded);
            }
        });
    }

    protected override Task OnStartingAsync(CancellationToken cancellationToken)
    {
        Record(HomeSingletonStep.Starting);
        return Task.CompletedTask;
    }

    protected override Task OnStoppingAsync(DeactivationReason reason, CancellationToken cancellationToken)
    {
        Record(HomeSingletonStep.Stopping);
        return Task.CompletedTask;
    }

    private void Record(HomeSingletonStep step) => recorder.Add(self, step);
}

public enum HomeSingletonStep
{
    Starting,
    Quick,
    EndlessBegan,
    EndlessEnded,
    Stopping,
}

public sealed class HomeSingletonRecorder
{
    private readonly ConcurrentQueue<(LocalProbeAnswer Where, HomeSingletonStep Step)> steps = new();

    private volatile string? fault;

    public string? Fault
    {
        get => fault;
        set => fault = value;
    }

    public IReadOnlyList<LocalProbeAnswer> Activations =>
        [.. steps.Where(entry => entry.Step == HomeSingletonStep.Starting).Select(entry => entry.Where)];

    public IReadOnlyList<HomeSingletonStep> StepsOf(LocalProbeAnswer activation) =>
        [.. steps.Where(entry => entry.Where == activation).Select(entry => entry.Step)];

    public int Count(LocalProbeAnswer activation, HomeSingletonStep step) => StepsOf(activation).Count(taken => taken == step);

    public void Add(LocalProbeAnswer where, HomeSingletonStep step) => steps.Enqueue((where, step));
}
