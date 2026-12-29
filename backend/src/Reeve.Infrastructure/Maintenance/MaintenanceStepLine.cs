using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Maintenance;

internal sealed partial class MaintenanceStepLine(
    MaintenanceStepDefinition definition,
    IApplicationScopes scopes,
    TimeProvider time,
    CancellationToken stopping,
    ILogger logger)
{
    public static readonly TimeSpan AlertAfter = TimeSpan.FromHours(1);

    private static readonly TimeSpan ContinueAfter = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan RetryWithoutPeriodAfter = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan SoonestNext = TimeSpan.FromSeconds(1);

    private Task? running;
    private Task<StepRun>? queued;
    private Action<TimeSpan> arm = _ => { };
    private DateTimeOffset? lastSuccess;
    private DateTimeOffset? failingSince;
    private string? lastError;
    private DateTimeOffset? nextDue;
    private bool alertMayBeOpen = true;
    private bool alertRaised;

    public StepStatus Status => new(definition.Name, lastSuccess, failingSince, lastError, running is not null, nextDue);

    public void Start(TimeSpan firstRunIn, Action<TimeSpan> armTimer)
    {
        arm = armTimer;
        ArmIn(firstRunIn);
    }

    public Task RunDueAsync() => running is null ? RunAsync() : Task.CompletedTask;

    public Task<StepRun> RunFreshAsync() => running is null ? RunAsync() : queued ??= RunAfterCurrentAsync();

    private async Task<StepRun> RunAfterCurrentAsync()
    {
        while (running is { } current)
        {
            await current;
        }

        queued = null;
        return await RunAsync();
    }

    private async Task<StepRun> RunAsync()
    {
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        running = ended.Task;
        nextDue = null;
        try
        {
            return await RunStepAsync();
        }
        finally
        {
            running = null;
            ended.SetResult();
        }
    }

    private async Task<StepRun> RunStepAsync()
    {
        using var limit = new CancellationTokenSource(definition.TimeLimit ?? Timeout.InfiniteTimeSpan, time);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stopping, limit.Token);
        try
        {
            var outcome = await Task.Run(() => ExecuteAsync(stop.Token), stop.Token);
            await RecordSuccessAsync();
            ArmAfter(outcome);
            return new StepRun.Completed((outcome as StepOutcome.Done)?.Detail);
        }
        catch (Exception exception) when (stopping.IsCancellationRequested)
        {
            LogStopped(logger, exception, definition.Name);
            return new StepRun.Failed("The backend is stopping. Try again in a moment.");
        }
        catch (Exception exception)
        {
            var error = limit.IsCancellationRequested && exception is OperationCanceledException
                ? $"It did not finish within {definition.TimeLimit}."
                : exception.Message;
            await RecordFailureAsync(exception, error);
            ArmIn(definition.Period is null ? RetryWithoutPeriodAfter : Shorter(RetryAfter));
            return new StepRun.Failed(error);
        }
    }

    private async Task<StepOutcome> ExecuteAsync(CancellationToken stop)
    {
        await using var scope = scopes.Open();
        var step = (IMaintenanceStep)scope.ServiceProvider.GetRequiredService(definition.Step);
        return await step.RunAsync(stop);
    }

    private async Task RecordSuccessAsync()
    {
        lastSuccess = time.GetUtcNow();
        failingSince = null;
        lastError = null;
        if (alertMayBeOpen && await TellAlertAsync(alert => alert.ClearAsync(definition.Name, stopping)))
        {
            alertMayBeOpen = false;
            alertRaised = false;
        }
    }

    private async Task RecordFailureAsync(Exception exception, string error)
    {
        LogFailed(logger, exception, definition.Name, error);
        var now = time.GetUtcNow();
        failingSince ??= now;
        lastError = error;
        if (!alertRaised && now - failingSince >= AlertAfter)
        {
            alertMayBeOpen = true;
            alertRaised = await TellAlertAsync(alert => alert.RaiseAsync(definition.Name, error, stopping));
        }
    }

    private async Task<bool> TellAlertAsync(Func<MaintenanceStepAlert, Task> tell)
    {
        try
        {
            await using var scope = scopes.Open();
            await tell(scope.ServiceProvider.GetRequiredService<MaintenanceStepAlert>());
            return true;
        }
        catch (Exception exception)
        {
            LogAlertFailed(logger, exception, definition.Name);
            return false;
        }
    }

    private void ArmAfter(StepOutcome outcome)
    {
        var next = outcome switch
        {
            StepOutcome.MoreToDo => ContinueAfter,
            StepOutcome.Done { NextIn: { } nextIn } => nextIn > SoonestNext ? nextIn : SoonestNext,
            _ => definition.Period,
        };
        if (next is { } delay)
        {
            ArmIn(Shorter(delay));
        }
        else
        {
            arm(Timeout.InfiniteTimeSpan);
        }
    }

    private void ArmIn(TimeSpan delay)
    {
        nextDue = time.GetUtcNow() + delay;
        arm(delay);
    }

    private TimeSpan Shorter(TimeSpan delay) => definition.Period is { } period && period < delay ? period : delay;

    [LoggerMessage(Level = LogLevel.Information, Message = "The background step {Step} was stopped with the backend.")]
    private static partial void LogStopped(ILogger logger, Exception exception, string step);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The background step {Step} failed: {Error}")]
    private static partial void LogFailed(ILogger logger, Exception exception, string step, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The alert of the background step {Step} was not updated; the next run tries again.")]
    private static partial void LogAlertFailed(ILogger logger, Exception exception, string step);
}
