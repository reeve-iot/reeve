using Reeve.PluginAbstractions;

namespace PluginForPool;

public sealed partial class PoolFixturePlugin : IPeerCallHandler
{
    private const string RelayPrefix = "relay=";

    public bool ExposesPeerCalls => Setting("peer", "") is { Length: > 0 } mode && mode != "hidden";

    public async Task<string> HandlePeerCallAsync(PeerCallContext caller, string payload, CancellationToken ct)
    {
        var mode = Setting("peer", "");
        switch (mode)
        {
            case "echo":
                return $"{caller.CallerPluginTypeId}:{caller.CallerInstanceId:N}:{payload}";
            case "process":
                return $"{Environment.ProcessId}:{caller.CallerPluginTypeId}:{caller.CallerInstanceId:N}:{payload}";
            case ThrowSetting:
                throw new InvalidOperationException("peer handler refused");
            case "block":
                Probe("peer-entered");
                var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var gate = _config["facade-gate"];
                _background.Start(token =>
                {
                    try
                    {
                        FixtureGates.WaitForFile(gate, FixtureGates.Bound, token);
                        released.TrySetResult();
                    }
                    catch (OperationCanceledException)
                    {
                        released.TrySetCanceled(token);
                    }
                    catch (TimeoutException exception)
                    {
                        released.TrySetException(exception);
                    }

                    return Task.CompletedTask;
                });
                await released.Task;
                return payload;
            case "null":
                return null!;
            case "cancel":
                throw new OperationCanceledException("peer handler cancelled itself");
            case "audit":
                await _host.AuditSink.WriteAsync("fixture.peer", "fixture", null, null, null, ct);
                return payload;
        }

        if (!mode.StartsWith(RelayPrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"The fixture has no peer mode {mode}.");
        }

        Guid? instanceId = _config.TryGetValue("relay-instance", out var relayInstance) ? Guid.Parse(relayInstance) : null;
        return await _host.TryGet<IPeerPluginInvoke>()!.InvokeAsync(mode[RelayPrefix.Length..], payload, instanceId, ct);
    }
}
