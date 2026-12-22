using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Runtime;

namespace Reeve.Infrastructure.BackendCluster.Singletons;

[KeepAlive]
public abstract partial class HomeSingletonGrain(IApplicationClock clock, ILogger logger) : Grain, IHomeSingletonGrain
{
    private const string AliveReminder = "alive";

    private static readonly TimeSpan AlivePeriod = TimeSpan.FromMinutes(1);

    private readonly CancellationTokenSource stopping = new();
    private readonly List<ScheduledWork> scheduled = [];

    public sealed override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        await EnsureRunning();
        await OnStartingAsync(cancellationToken);
        Configure();
    }

    public sealed override async Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken)
    {
        await stopping.CancelAsync();
        try
        {
            await Task.WhenAll(scheduled.Select(work => work.Run)).WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            LogStillRunning(logger, GetType().Name);
        }

        await OnStoppingAsync(reason, cancellationToken);
        stopping.Dispose();
    }

    public Task EnsureRunning()
    {
        if (ServiceProvider.GetRequiredService<ISiloStatusOracle>().CurrentStatus.IsTerminating())
        {
            throw new InvalidOperationException($"{GetType().Name} does not stay here: its replica is stopping.");
        }

        return this.RegisterOrUpdateReminder(AliveReminder, AlivePeriod, AlivePeriod, stopping.Token);
    }

    public Task<IReadOnlyList<HomeSingletonWork>> Report() =>
        Task.FromResult<IReadOnlyList<HomeSingletonWork>>(scheduled.Select(work => work.Result).ToArray());

    public Task ReceiveReminder(string reminderName, TickStatus status) => Task.CompletedTask;

    protected abstract void Configure();

    protected virtual Task OnStartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    protected virtual Task OnStoppingAsync(DeactivationReason reason, CancellationToken cancellationToken) => Task.CompletedTask;

    protected void Every(string name, TimeSpan period, Func<CancellationToken, Task> work)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(period, TimeSpan.Zero);
        if (scheduled.Any(existing => existing.Result.Name == name))
        {
            throw new InvalidOperationException($"{GetType().Name} already has a piece of work with the name '{name}'.");
        }

        var added = new ScheduledWork(name, work);
        scheduled.Add(added);
        this.RegisterGrainTimer(
            StartUnlessRunning,
            added,
            new GrainTimerCreationOptions(TimeSpan.Zero, period) { Interleave = true });
    }

    private Task StartUnlessRunning(ScheduledWork work, CancellationToken cancellationToken)
    {
        if (work.Run.IsCompleted)
        {
            work.Run = RunAsync(work);
        }

        return Task.CompletedTask;
    }

    private async Task RunAsync(ScheduledWork work)
    {
        try
        {
            await work.Body(stopping.Token);
            work.Result = work.Result with { LastSuccess = clock.Time.GetUtcNow(), LastError = null };
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            work.Result = work.Result with { LastError = exception.Message };
            LogWorkFailed(logger, exception, work.Result.Name, GetType().Name);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The work {Work} of the home singleton {Singleton} failed and runs again at its next period.")]
    private static partial void LogWorkFailed(ILogger logger, Exception exception, string work, string singleton);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The home singleton {Singleton} stopped while its work was still running: the work did not end when it was cancelled.")]
    private static partial void LogStillRunning(ILogger logger, string singleton);

    private sealed class ScheduledWork(string name, Func<CancellationToken, Task> body)
    {
        public Func<CancellationToken, Task> Body => body;

        public Task Run { get; set; } = Task.CompletedTask;

        public HomeSingletonWork Result { get; set; } = new(name, null, null);
    }
}
