namespace Reeve.PluginAbstractions;

/// <summary>Optional interface making a plugin instance PEER-CALLABLE by another plugin. MUST live in
/// Reeve.PluginAbstractions so the is-cast resolves to ONE Type across plugin AssemblyLoadContexts; only <see cref="string"/> crosses the boundary, so a producer's collectible ALC still unloads cleanly.</summary>
public interface IPeerCallHandler
{
    /// <summary>True when this instance currently accepts peer calls. Native implementers default true; the
    /// WASM proxy overrides it with the guest's declarative opt-in so a non-exposing module isn't advertised.</summary>
    bool ExposesPeerCalls => true;

    /// <summary>Handles one peer call; the producer owns the meaning of <paramref name="payload"/> and the
    /// reply. Throwing surfaces as a generic <see cref="PeerInvokeException"/> — the host never leaks the producer's internal message or stack.</summary>
    Task<string> HandlePeerCallAsync(PeerCallContext caller, string payload, CancellationToken ct);
}

/// <summary>Identity of the plugin instance that initiated a peer call.</summary>
public sealed record PeerCallContext(string CallerPluginTypeId, Guid CallerInstanceId);
