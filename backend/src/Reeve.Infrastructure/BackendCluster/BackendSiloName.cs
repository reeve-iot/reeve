using Reeve.Infrastructure.Cluster;

namespace Reeve.Infrastructure.BackendCluster;

internal sealed record BackendSiloName(string Build, string ReplicaId)
{
    public const int MaxLength = 150;

    private const string Prefix = "backend/";

    public static BackendSiloName? Parse(string siloName)
    {
        if (!siloName.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var parts = siloName[Prefix.Length..].Split('/', 2);
        return parts.Length == 2 ? new BackendSiloName(parts[0], parts[1]) : null;
    }

    public string Format()
    {
        var name = $"{Prefix}{Build}/{ReplicaId}";
        return name.Length <= MaxLength
            ? name
            : throw new InvalidOperationException(
                $"The silo name '{name}' of this replica has {name.Length} characters and the cluster store holds {MaxLength}: set a shorter {ReplicaIdResolver.EnvironmentKey}.");
    }
}
