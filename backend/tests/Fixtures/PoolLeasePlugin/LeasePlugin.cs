using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;

namespace PoolLeasePlugin;

public sealed class LeasePlugin : IInputPlugin
{
    private readonly object probeGate = new();
    private readonly CancellationTokenSource stopping = new();
    private readonly IPluginConnectionOwnership ownership;
    private readonly string resource;
    private readonly string probe;
    private readonly string retryGate;
    private readonly string? holdRelease;
    private Task? holding;
    private long retriesSeen;

    public LeasePlugin(IReadOnlyDictionary<string, string> config, IPluginHostServices host)
    {
        ownership = host.TryGet<IPluginConnectionOwnership>() ?? throw new InvalidOperationException("The host offers no connection ownership.");
        resource = config["resource"];
        probe = config["probe"];
        retryGate = config["retry-gate"];
        holdRelease = config.GetValueOrDefault("hold-release");
    }

    public bool SupportsTypedCommands => true;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        holding = Task.Run(() => HoldAsync(stopping.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => EndAsync();

    public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);

    public Task TriggerResyncAsync(CancellationToken cancellationToken)
    {
        Write("resync");
        return Task.CompletedTask;
    }

    public async Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken)
    {
        if (commandName != "relay")
        {
            Write($"command:{deviceSourceId}");
            return;
        }

        try
        {
            await ownership.SendDeviceCommandToHolderAsync(resource, deviceSourceId, payloadJson.Trim('"'), "{}", cancellationToken);
            Write("relayed");
        }
        catch (Exception exception)
        {
            Write(exception.GetType().Name);
            if (exception is PluginHolderCallFailedException failed)
            {
                Write($"reason:{failed.ReasonCode}");
            }

            throw;
        }
    }

    public Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        Write($"command:{deviceSourceId}");
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await EndAsync();
        stopping.Dispose();
    }

    private async Task EndAsync()
    {
        await stopping.CancelAsync();
        if (holding is { } running)
        {
            await running;
        }
    }

    private async Task HoldAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var lease = await ownership.TryAcquireAsync(resource, stop);
                if (lease is null)
                {
                    await NextRetryAsync(stop);
                    continue;
                }

                Write("acquired");
                var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = lease.Lost.Register(() => lost.TrySetResult());
                using var ended = CancellationTokenSource.CreateLinkedTokenSource(stop);
                var first = await Task.WhenAny(lost.Task, Task.Delay(Timeout.Infinite, ended.Token));
                await ended.CancelAsync();
                if (first != lost.Task)
                {
                    return;
                }

                Write("lost");
                if (holdRelease is not null)
                {
                    await FileSignals.WaitForFileAsync(holdRelease, stop);
                }

                await lease.DisposeAsync();
                Write("released");
                await NextRetryAsync(stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                Write($"failed:{exception.GetType().Name}");
                try
                {
                    await NextRetryAsync(stop);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private async Task NextRetryAsync(CancellationToken stop) =>
        retriesSeen = await FileSignals.WaitForCounterAboveAsync(retryGate, retriesSeen, stop);

    private void Write(string line)
    {
        lock (probeGate)
        {
            File.AppendAllText(probe, line + Environment.NewLine);
        }
    }
}
