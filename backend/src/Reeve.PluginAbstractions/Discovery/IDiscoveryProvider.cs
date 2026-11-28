namespace Reeve.PluginAbstractions.Discovery;

/// <summary>Contract implemented by discovery providers. Providers run in-process as trusted plugin DLLs.</summary>
public interface IDiscoveryProvider
{
    /// <summary>Gets the provider type identifier, e.g. "mdns", "ssdp", "bluetooth".</summary>
    string ProviderType { get; }

    /// <summary>Performs a single scan. Must honour the cancellation token; partial results are
    /// acceptable when cancelled.</summary>
    Task<IReadOnlyList<DiscoveredCandidate>> DiscoverAsync(CancellationToken ct);
}
