using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Lifecycle;

internal sealed partial class InstanceLifecycle(
    Guid instanceId,
    IInstanceRuntime runtime,
    IInstanceSpecs specs,
    IDrainStore drain,
    TimeProvider clock,
    ILogger logger)
{
    internal static readonly TimeSpan DrainCaptureBudget = TimeSpan.FromSeconds(5);

    private static readonly IReadOnlyDictionary<string, string> NoData = new Dictionary<string, string>();

    private readonly SemaphoreSlim gate = new(1, 1);
    private Live? live;

    public bool IsRunning => Volatile.Read(ref live) is not null;

    public Task<InstanceState> StartAsync(InstanceBuild build) =>
        SerializedAsync(async () => live is { } running ? RunningState(running) : await BeginAsync(build, null).ConfigureAwait(true));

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

    private async Task<InstanceState> StopLiveAsync()
    {
        var captured = await CaptureAsync().ConfigureAwait(true);
        if (await DisposeLiveAsync().ConfigureAwait(true) is { } failed)
        {
            return failed;
        }

        await KeepAsync(captured).ConfigureAwait(true);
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
            await KeepAsync(captured).ConfigureAwait(true);
        }

        return began;
    }

    private async Task<InstanceState> BeginAsync(InstanceBuild build, byte[]? carried)
    {
        Guid? binding = null;
        var created = false;
        try
        {
            var spec = await specs.PullAsync(instanceId, build, CancellationToken.None).ConfigureAwait(true) switch
            {
                InstanceSpecResult.Spec pulled => pulled.Create,
                InstanceSpecResult.Refused refused => throw new StartRefused(refused.Fault),
                var other => throw new InvalidOperationException($"The spec result {other.GetType().Name} is not a known case."),
            };
            binding = spec.BindingId;
            var capabilities = await runtime.CreateAsync(spec, CancellationToken.None).ConfigureAwait(true);
            created = true;
            var health = await runtime.StartAsync(instanceId, CancellationToken.None).ConfigureAwait(true);
            await RestoreAsync(carried).ConfigureAwait(true);
            var running = new Live(build, spec.BindingId, capabilities, HealthOf(health));
            Volatile.Write(ref live, running);
            return RunningState(running);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogStartFailed(logger, exception, instanceId);
            await AbandonAsync(created, binding).ConfigureAwait(true);
            return new InstanceState.Failed(FaultOf(exception));
        }
    }

    private async Task AbandonAsync(bool created, Guid? binding)
    {
        await QuietlyAsync(created ? runtime.DisposeAsync(instanceId, CancellationToken.None) : Task.CompletedTask).ConfigureAwait(true);
        await QuietlyAsync(binding is { } bound ? specs.ReleaseAsync(instanceId, bound, CancellationToken.None) : Task.CompletedTask).ConfigureAwait(true);
    }

    private async Task<InstanceState.Failed?> DisposeLiveAsync()
    {
        if (live is not { } running)
        {
            return null;
        }

        try
        {
            await runtime.DisposeAsync(instanceId, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogStopFailed(logger, exception, instanceId);
            return new InstanceState.Failed(new Fault(InstanceFaults.StopFailed, $"Stopping the instance failed: {exception.GetType().Name}.", NoData));
        }

        Volatile.Write(ref live, null);
        await QuietlyAsync(specs.ReleaseAsync(instanceId, running.Binding, CancellationToken.None)).ConfigureAwait(true);
        return null;
    }

    private async Task<byte[]?> CaptureAsync()
    {
        using var budget = new CancellationTokenSource(DrainCaptureBudget, clock);
        try
        {
            return await runtime.CaptureDrainAsync(instanceId, budget.Token).WaitAsync(budget.Token).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || budget.IsCancellationRequested)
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
            await runtime.RestoreDrainAsync(instanceId, state, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogRestoreFailed(logger, exception, instanceId);
        }

        if (drain.Held is not null)
        {
            await drain.DiscardAsync().ConfigureAwait(true);
        }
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
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogCleanupFailed(logger, exception, instanceId);
        }
    }

    private static InstanceState.Running RunningState(Live running) =>
        new(
            running.Capabilities.Contracts,
            running.Build,
            JsonSerializer.SerializeToUtf8Bytes(running.Capabilities.Facts, PoolPluginJson.Default.InstanceFacts),
            running.Health);

    private static InstanceHealth HealthOf(PluginHealthReport report) =>
        new(Enum.Parse<InstanceHealthStatus>(report.Status.ToString()), report.Message, report.CheckedAtUtc);

    private static Fault FaultOf(Exception exception) => exception switch
    {
        StartRefused refused => refused.Fault,
        PoolCallException call => new Fault(call.Code, call.Message, call.Data),
        _ => new Fault(InstanceFaults.StartFailed, $"Starting the instance failed: {exception.GetType().Name}.", NoData),
    };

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

    private sealed record Live(InstanceBuild Build, Guid Binding, InstanceCapabilities Capabilities, InstanceHealth Health);

    private sealed class StartRefused(Fault fault) : Exception(fault.Message)
    {
        public Fault Fault { get; } = fault;
    }
}
