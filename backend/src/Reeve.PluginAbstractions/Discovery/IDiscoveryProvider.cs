namespace Reeve.PluginAbstractions.Discovery;

/// <summary>Contract implemented by discovery providers. A built-in provider runs in the backend; a plugin's provider
/// is trusted code that runs in the pool process of its type and is called through the host.</summary>
public interface IDiscoveryProvider
{
    /// <summary>Gets the provider type identifier, e.g. "mdns", "ssdp", "bluetooth".</summary>
    string ProviderType { get; }

    /// <summary>Performs a single scan. Must honour the cancellation token; partial results are
    /// acceptable when cancelled.</summary>
    Task<IReadOnlyList<DiscoveredCandidate>> DiscoverAsync(CancellationToken ct);
}
