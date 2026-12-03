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
    private readonly TimeSpan retry;
    private readonly string? holdRelease;
    private Task? holding;

    public LeasePlugin(IReadOnlyDictionary<string, string> config, IPluginHostServices host)
    {
        ownership = host.TryGet<IPluginConnectionOwnership>() ?? throw new InvalidOperationException("The host offers no connection ownership.");
        resource = config["resource"];
        probe = config["probe"];
        retry = TimeSpan.FromMilliseconds(config.TryGetValue("retry-ms", out var value) ? int.Parse(value) : 50);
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
                    await Task.Delay(retry, stop);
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
                while (holdRelease is not null && !File.Exists(holdRelease))
                {
                    await Task.Delay(retry, stop);
                }

                await lease.DisposeAsync();
                Write("released");
                await Task.Delay(retry, stop);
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
                    await Task.Delay(retry, stop);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private void Write(string line)
    {
        lock (probeGate)
        {
            File.AppendAllText(probe, line + Environment.NewLine);
        }
    }
}
