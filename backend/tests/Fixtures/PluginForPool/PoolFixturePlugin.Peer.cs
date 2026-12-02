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
            case "throw":
                throw new InvalidOperationException("peer handler refused");
            case "block":
                Probe("peer-entered");
                await Task.Run(() => FixtureGates.WaitForFile(_config["facade-gate"]));
                return payload;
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
