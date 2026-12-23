using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginStartWait
{
    public static readonly TimeSpan Longest = TimeSpan.FromMinutes(2);

    public static bool IncludesAdapters(IBackendReplicas replicas, DateTimeOffset now) =>
        replicas.Active.Count == 1 && now - replicas.Self.StartedAt < Longest;
}
