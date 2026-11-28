namespace Reeve.PluginAbstractions;

/// <summary>Baseline facade resolving the Service-DNS host of one of the plugin's OWN workloads, whose name embeds
/// a random per-install discriminator the plugin cannot compute. Bound to the caller, so it sees only its own.</summary>
public interface IWorkloadEndpointResolver
{
    /// <summary>Resolves the caller's own workload host, or <see langword="null"/> when no such instance exists.
    /// Deliberately the HOST only: the port lives in the caller's manifest, not the persisted row.</summary>
    Task<string?> TryResolveWorkloadHostAsync(string workloadId, CancellationToken cancellationToken = default);
}
