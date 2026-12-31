using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginHost.Lifecycle;

internal sealed partial class InstanceLifecycle(
    Guid instanceId,
    IInstanceRuntime runtime,
    IInstanceSpecs specs,
    IDrainStore drain,
    TimeProvider clock,
    ILogger logger,
    Func<long, Fault, Task>? ended = null)
{
    private static readonly IReadOnlyDictionary<string, string> NoData = new Dictionary<string, string>();

    private static long tokens = DateTime.UtcNow.Ticks;

    private readonly SemaphoreSlim gate = new(1, 1);
    private Live? live;

    public bool IsRunning => Volatile.Read(ref live) is not null;

    public InstanceBuild? RunningBuild => Volatile.Read(ref live)?.Build;

    public long? RunningIncarnation => Volatile.Read(ref live)?.Incarnation;

    public Task<InstanceState> StartAsync(InstanceBuild build) =>
        SerializedAsync(async () => live is { } running ? await ConfirmAsync(running, build).ConfigureAwait(true) : await BeginAsync(build, null).ConfigureAwait(true));

    public Task<InstanceState> StopAsync() =>
        SerializedAsync(async () => live is null ? new InstanceState.Stopped() : await StopLiveAsync().ConfigureAwait(true));

    public Task<InstanceState> ReloadAsync(InstanceBuild build) =>
        SerializedAsync(() => ReloadCoreAsync(build));

    public async Task<InstanceHealth> HealthAsync()
    {
        var current = Volatile.Read(ref live);
        return current is null
            ? new InstanceHealth(InstanceHealthStatus.Unknown, "The instance is not running.", clock.GetUtcNow())
            : HealthOf(await runtime.HealthAsync(instanceId, CancellationToken.None).ConfigureAwait(true));
    }

    private async Task<InstanceState> SerializedAsync(Func<Task<InstanceState>> step)
    {
        await gate.WaitAsync().ConfigureAwait(true);
        try
        {
            return await step().ConfigureAwait(true);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<InstanceState> ConfirmAsync(Live running, InstanceBuild build)
    {
        try
        {
            var refreshed = running with { Health = HealthOf(await BoundAsync(token => runtime.HealthAsync(instanceId, token)).ConfigureAwait(true)) };
            Volatile.Write(ref live, refreshed);
            return RunningState(refreshed);
        }
        catch (PoolCallException exception) when (exception.Code == PluginCallCodes.InstanceUnknown)
        {
            LogSlotGone(logger, instanceId);
            Volatile.Write(ref live, null);
            return await BeginAsync(build, null).ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            LogCleanupFailed(logger, exception, instanceId);
            return RunningState(running);
        }
    }

    private async Task<InstanceState> StopLiveAsync()
    {
        var captured = await CaptureAsync().ConfigureAwait(true);
        if (await DisposeLiveAsync().ConfigureAwait(true) is { } failed)
        {
            return failed;
        }

        await QuietlyAsync(BoundAsync(_ => KeepAsync(captured))).ConfigureAwait(true);
        return new InstanceState.Stopped();
    }

    private async Task<InstanceState> ReloadCoreAsync(InstanceBuild build)
    {
        var captured = live is null ? null : await CaptureAsync().ConfigureAwait(true);
        if (await DisposeLiveAsync().ConfigureAwait(true) is { } failed)
        {
            return failed;
        }

        var began = await BeginAsync(build, captured).ConfigureAwait(true);
        if (began is InstanceState.Failed && captured is not null)
        {
            await QuietlyAsync(BoundAsync(_ => KeepAsync(captured))).ConfigureAwait(true);
        }

        return began;
    }

    private async Task<InstanceState> BeginAsync(InstanceBuild build, byte[]? carried)
    {
        var attempted = false;
        LogStarting(logger, instanceId, build.PluginTypeId);
        try
        {
            var description = await DescribeAsync(build).ConfigureAwait(true);
            var pulled = await BoundAsync(token => specs.PullAsync(instanceId, build, description, token)).ConfigureAwait(true) switch
            {
                InstanceSpecResult.Spec issued => issued,
                InstanceSpecResult.Refused refused => throw new StartRefusedException(refused.Fault),
                var other => throw new InvalidOperationException($"The spec result {other.GetType().Name} is not a known case."),
            };
            var spec = pulled.Create;
            attempted = true;
            var capabilities = await BoundAsync(token => runtime.CreateAsync(spec, token)).ConfigureAwait(true);
            var end = runtime.EndOf(instanceId);
            var health = await BoundAsync(token => runtime.StartAsync(instanceId, token)).ConfigureAwait(true);
            var running = new Live(build, capabilities, HealthOf(health), Interlocked.Increment(ref tokens));
            Volatile.Write(ref live, running);
            await RestoreAsync(carried).ConfigureAwait(true);
            if (end is not null)
            {
                _ = ReportEndAsync(running.Incarnation, end);
            }

            return RunningState(running);
        }
        catch (Exception exception)
        {
            LogStartFailed(logger, exception, instanceId);
            Volatile.Write(ref live, null);
            if (attempted)
            {
                await QuietlyAsync(BoundAsync(token => runtime.DisposeAsync(instanceId, token))).ConfigureAwait(true);
            }

            return new InstanceState.Failed(FaultOf(exception));
        }
    }

    private async Task ReportEndAsync(long incarnation, Task<Fault> end)
    {
        var fault = await end.ConfigureAwait(true);
        if (Volatile.Read(ref live)?.Incarnation != incarnation)
        {
            return;
        }

        LogEnded(logger, instanceId, fault.Message);
        Volatile.Write(ref live, null);
        await QuietlyAsync(ended?.Invoke(incarnation, fault) ?? Task.CompletedTask).ConfigureAwait(true);
    }

    private async Task<TypeDescription> DescribeAsync(InstanceBuild build)
    {
        try
        {
            return new TypeDescription.Described(await BoundAsync(token => runtime.DescribeAsync(build, null, token)).ConfigureAwait(true));
        }
        catch (PoolCallException exception) when (DescribeFaults.Judges(exception.Code))
        {
            return exception.Code switch
            {
                PluginCallCodes.TypeNotFound => new TypeDescription.NotExported(new DescribeRefusal(exception.Code, exception.Message)),
                _ => throw new StartRefusedException(new Fault(InstanceFaults.NotStartable, exception.Message, exception.Data)),
            };
        }
    }

    private static async Task<T> BoundAsync<T>(Func<CancellationToken, Task<T>> step, TimeProvider time)
    {
        using var budget = new CancellationTokenSource(SupervisorTimings.StepBudget, time);
        try
        {
            return await step(budget.Token).WaitAsync(budget.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            throw new TimeoutException($"A lifecycle step did not finish within {SupervisorTimings.StepBudget}.");
        }
    }

    private Task<T> BoundAsync<T>(Func<CancellationToken, Task<T>> step) => BoundAsync(step, clock);

    private async Task BoundAsync(Func<CancellationToken, Task> step) =>
        await BoundAsync<int>(async token =>
        {
            await step(token).ConfigureAwait(true);
            return 0;
        }).ConfigureAwait(true);

    private async Task<InstanceState.Failed?> DisposeLiveAsync()
    {
        if (live is null)
        {
            return null;
        }

        try
        {
            await BoundAsync(token => runtime.DisposeAsync(instanceId, token)).ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            LogStopFailed(logger, exception, instanceId);
            return new InstanceState.Failed(new Fault(InstanceFaults.StopFailed, $"Stopping the instance failed: {exception.GetType().Name}.", NoData));
        }

        Volatile.Write(ref live, null);
        return null;
    }

    private async Task<byte[]?> CaptureAsync()
    {
        using var budget = new CancellationTokenSource(SupervisorTimings.CaptureBudget, clock);
        try
        {
            return await runtime.CaptureDrainAsync(instanceId, budget.Token).WaitAsync(budget.Token).ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            LogCaptureFailed(logger, exception, instanceId);
            return null;
        }
    }

    private async Task RestoreAsync(byte[]? carried)
    {
        var state = carried ?? drain.Held;
        if (state is null)
        {
            return;
        }

        try
        {
            await BoundAsync(token => runtime.RestoreDrainAsync(instanceId, state, token)).ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            LogRestoreFailed(logger, exception, instanceId);
        }

        await QuietlyAsync(BoundAsync(_ => DiscardAsync())).ConfigureAwait(true);
    }

    private Task KeepAsync(byte[]? captured) => captured switch
    {
        null => DiscardAsync(),
        { Length: > DrainLimits.MaxBytes } => RefuseAsync(captured.Length),
        _ => drain.KeepAsync(captured),
    };

    private Task DiscardAsync() => drain.Held is null ? Task.CompletedTask : drain.DiscardAsync();

    private async Task RefuseAsync(int length)
    {
        LogDrainRefused(logger, instanceId, length, DrainLimits.MaxBytes);
        await DiscardAsync().ConfigureAwait(true);
    }

    private async Task QuietlyAsync(Task work)
    {
        try
        {
            await work.ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            LogCleanupFailed(logger, exception, instanceId);
        }
    }

    private static InstanceState.Running RunningState(Live running) =>
        new(
            running.Capabilities.Contracts,
            running.Build,
            JsonSerializer.SerializeToUtf8Bytes(running.Capabilities.Facts, PoolPluginJson.Default.InstanceFacts),
            running.Health,
            running.Incarnation);

    private static InstanceHealth HealthOf(PluginHealthReport report) =>
        new(Enum.Parse<InstanceHealthStatus>(report.Status.ToString()), report.Message, report.CheckedAtUtc);

    private static Fault FaultOf(Exception exception) => exception switch
    {
        StartRefusedException refused => refused.Fault,
        PoolCallException call => new Fault(call.Code, call.Message, call.Data),
        TimeoutException => new Fault(InstanceFaults.LifecycleTimeout, $"A lifecycle step of the instance did not finish within {SupervisorTimings.StepBudget}.", NoData),
        _ => new Fault(InstanceFaults.StartFailed, $"Starting the instance failed: {exception.GetType().Name}.", NoData),
    };

    [LoggerMessage(Level = LogLevel.Information, Message = "The instance {InstanceId} of the plugin type '{PluginTypeId}' is starting.")]
    private static partial void LogStarting(ILogger logger, Guid instanceId, string pluginTypeId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The pool holds no slot for the instance {InstanceId} that the grain believed running; it is begun again.")]
    private static partial void LogSlotGone(ILogger logger, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The instance {InstanceId} ended by itself: {Reason}")]
    private static partial void LogEnded(ILogger logger, Guid instanceId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Starting the instance {InstanceId} failed.")]
    private static partial void LogStartFailed(ILogger logger, Exception exception, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stopping the instance {InstanceId} failed.")]
    private static partial void LogStopFailed(ILogger logger, Exception exception, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Capturing the drain state of the instance {InstanceId} failed; it goes on without one.")]
    private static partial void LogCaptureFailed(ILogger logger, Exception exception, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Restoring the drain state of the instance {InstanceId} failed; it goes on without it.")]
    private static partial void LogRestoreFailed(ILogger logger, Exception exception, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The drain state of the instance {InstanceId} is {Bytes} bytes, over the {Limit} bytes a pool keeps; it is not kept and the next start has none. Reduce the state the plugin drains.")]
    private static partial void LogDrainRefused(ILogger logger, Guid instanceId, int bytes, int limit);

    [LoggerMessage(Level = LogLevel.Debug, Message = "A cleanup step of the instance {InstanceId} failed.")]
    private static partial void LogCleanupFailed(ILogger logger, Exception exception, Guid instanceId);

    private sealed record Live(InstanceBuild Build, InstanceCapabilities Capabilities, InstanceHealth Health, long Incarnation);

    private sealed class StartRefusedException(Fault fault) : Exception(fault.Message)
    {
        public Fault Fault { get; } = fault;
    }
}
