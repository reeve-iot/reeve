using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Instances;

internal sealed partial class PoolInstance(
    Guid instanceId,
    IReevePlugin plugin,
    PoolPluginLoadContext context,
    IAsyncDisposable services,
    PoolInstanceSlot slot)
{
    private const int NotStarted = 0;
    private const int Started = 1;
    private const int StopBegun = 2;

    private readonly object healthGate = new();
    private Task<PluginHealthReport>? healthRead;
    private int lifecycle;

    public InstanceCapabilities Capabilities { get; } = new(
        plugin is IInputPlugin,
        plugin is IOutputPlugin,
        plugin is INotificationSink,
        plugin is IInputPlugin { SupportsTypedCommands: true },
        plugin is IInputPlugin { SupportsRedescribe: true },
        PeerCalls: false);

    public async Task<PluginHealthReport> StartAsync(TimeProvider time, CancellationToken cancellationToken)
    {
        await RunAsync(
                async token =>
                {
                    await plugin.StartAsync(token).ConfigureAwait(false);
                    Interlocked.CompareExchange(ref lifecycle, Started, NotStarted);
                },
                cancellationToken,
                slot.BeginCall(LifecycleKind.Start))
            .ConfigureAwait(false);
        var health = slot.BeginCall(LifecycleKind.Health);
        var read = CurrentHealthRead();
        health.Attach(read);
        try
        {
            return await read.WaitAsync(PoolInstanceHost.HealthDeadline, time, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException) when (!read.IsCompleted)
        {
            return new PluginHealthReport(
                PluginHealthStatus.Unhealthy,
                $"The plugin's health getter did not answer within {PoolInstanceHost.HealthDeadline.TotalSeconds:0} s.",
                time.GetUtcNow());
        }
        catch (Exception exception)
        {
            return new PluginHealthReport(PluginHealthStatus.Unhealthy, $"{exception.GetType().Name}: {exception.Message}", time.GetUtcNow());
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) =>
        RunAsync(
            token =>
            {
                Interlocked.CompareExchange(ref lifecycle, StopBegun, Started);
                return plugin.StopAsync(token);
            },
            cancellationToken,
            slot.BeginCall(LifecycleKind.Stop));

    private async Task StopIfStartedAsync(TimeProvider time, TimeSpan budget, ILogger logger, CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref lifecycle, StopBegun, Started) != Started)
        {
            return;
        }

        var cancellation = new CancellationTokenSource();
        var running = Task.Run(() => plugin.StopAsync(cancellation.Token), CancellationToken.None);
        try
        {
            await running.WaitAsync(budget, time, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when ((exception is TimeoutException or OperationCanceledException) && !running.IsCompleted)
        {
            await cancellation.CancelAsync().ConfigureAwait(false);
            if (exception is TimeoutException)
            {
                LogLateStopOverran(logger, instanceId, budget);
            }
            else
            {
                LogLateStopCutOff(logger, instanceId);
            }

            await running.ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogLateStopFailed(logger, exception, instanceId);
        }
        finally
        {
            cancellation.Dispose();
        }
    }

    public async Task DisposeAsync(LifecycleCall call, TimeProvider time, TimeSpan stopBudget, ILogger logger, CancellationToken cancellationToken)
    {
        var teardown = StopAndDisposeAsync(time, stopBudget, logger, cancellationToken);
        call.Attach(teardown);
        await teardown.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task StopAndDisposeAsync(TimeProvider time, TimeSpan stopBudget, ILogger logger, CancellationToken cancellationToken)
    {
        await StopIfStartedAsync(time, stopBudget, logger, cancellationToken).ConfigureAwait(false);
        await DisposeAndUnloadAsync().ConfigureAwait(false);
    }

    private async Task DisposeAndUnloadAsync()
    {
        try
        {
            await Task.Run(() => plugin.DisposeAsync().AsTask()).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            throw PluginFailures.ToCallException(exception);
        }
        finally
        {
            try
            {
                await services.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                context.Retire();
            }
        }
    }

    public async Task<PluginHealthReport> HealthAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await CurrentHealthRead().WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw PluginFailures.ToCallException(exception);
        }
    }

    public Task ResyncAsync(CancellationToken cancellationToken) =>
        RunAsync(Input(Capabilities.Input).TriggerResyncAsync, cancellationToken);

    public Task CommandAsync(RawCommandRequest request, CancellationToken cancellationToken) =>
        RunAsync(token => Input(Capabilities.Input).SendDeviceCommandAsync(request.DeviceSourceId, request.CommandName, request.PayloadJson, token), cancellationToken);

    public Task TypedCommandAsync(TypedCommandRequest request, CancellationToken cancellationToken) =>
        RunAsync(token => Input(Capabilities.TypedCommands).SendDeviceCommandAsync(request.DeviceSourceId, request.Command, token), cancellationToken);

    public async Task<RedescribeAnswer> RedescribeAsync(RedescribeRequest request, CancellationToken cancellationToken)
    {
        var input = Input(Capabilities.Redescribe);
        var result = await RunAsync(token => input.RedescribeDeviceAsync(request.SourceId, request.Options, token).AsTask(), cancellationToken).ConfigureAwait(false);
        return result switch
        {
            RedescribeResult.Described described => new RedescribeAnswer(RedescribeAnswer.Described, described.Devices, described.ReplacesSourceIds, described.Replacements, null),
            RedescribeResult.Unreachable unreachable => new RedescribeAnswer(RedescribeAnswer.Unreachable, null, null, null, unreachable.Reason),
            RedescribeResult.NotOwner => new RedescribeAnswer(RedescribeAnswer.NotOwner, null, null, null, null),
            RedescribeResult.NotSupported notSupported => new RedescribeAnswer(RedescribeAnswer.NotSupported, null, null, null, notSupported.Reason),
            _ => throw new PoolCallException(PluginCallCodes.PluginFailed, $"The plugin answered a redescribe result of an unknown kind {result.GetType().Name}."),
        };
    }

    public Task NotifyAsync(NotifyRequest request, CancellationToken cancellationToken) =>
        RunAsync(token => Sink().SendNotificationAsync(request.Title, request.Message, request.Level, request.UserId, token), cancellationToken);

    public async Task<TestNotifyResponse> TestNotifyAsync(NotifyRequest request, CancellationToken cancellationToken)
    {
        var sink = Sink();
        var results = await RunAsync(token => sink.TestNotificationAsync(request.Title, request.Message, request.Level, request.UserId, token), cancellationToken).ConfigureAwait(false);
        return new TestNotifyResponse(results.ToList());
    }

    private IInputPlugin Input(bool present) =>
        present && plugin is IInputPlugin input ? input : throw CapabilityMissing();

    private INotificationSink Sink() =>
        Capabilities.NotificationSink && plugin is INotificationSink sink ? sink : throw CapabilityMissing();

    private PoolCallException CapabilityMissing() =>
        new(PluginCallCodes.CapabilityMissing, $"The instance {instanceId:N} does not have the capability this call needs.");

    private Task<PluginHealthReport> CurrentHealthRead()
    {
        lock (healthGate)
        {
            if (healthRead is null || healthRead.IsCompleted)
            {
                healthRead = Task.Run(plugin.GetHealth);
            }

            return healthRead;
        }
    }

    private async Task RunAsync(Func<CancellationToken, Task> call, CancellationToken cancellationToken, LifecycleCall? tracked = null) =>
        await RunAsync<object?>(
                async token =>
                {
                    await call(token).ConfigureAwait(false);
                    return null;
                },
                cancellationToken,
                tracked)
            .ConfigureAwait(false);

    private async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> call, CancellationToken cancellationToken, LifecycleCall? tracked = null)
    {
        Task<T> task;
        try
        {
            task = call(cancellationToken);
        }
        catch (Exception exception)
        {
            task = Task.FromException<T>(exception);
        }

        tracked?.Attach(task);

        try
        {
            return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw PluginFailures.ToCallException(exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The StopAsync of the instance {InstanceId} before its dispose did not return within {Budget}; the dispose waits for it.")]
    private static partial void LogLateStopOverran(ILogger logger, Guid instanceId, TimeSpan budget);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The StopAsync of the instance {InstanceId} before its dispose was cut off by the cancellation of the dispose call; the dispose waits for it.")]
    private static partial void LogLateStopCutOff(ILogger logger, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The StopAsync of the instance {InstanceId} before its dispose failed.")]
    private static partial void LogLateStopFailed(ILogger logger, Exception exception, Guid instanceId);
}
