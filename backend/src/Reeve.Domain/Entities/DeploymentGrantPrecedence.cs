namespace Reeve.Domain.Entities;

public static class DeploymentGrantPrecedence
{
    public const string DeployCode = "workloads.deploy";

    public static IReadOnlyList<PluginGrant> Order(IEnumerable<PluginGrant> grants, string moduleId)
    {
        ArgumentNullException.ThrowIfNull(grants);

        return grants
            .Where(g => MatchesModule(g, moduleId))
            .OrderBy(g => g.InstalledVersion == null)
            .ThenBy(g => g.RepositoryId == PluginGrant.BundledRepositoryId)
            .ThenByDescending(g => g.UpdatedAtUtc)
            .ThenBy(g => g.RepositoryId)
            .ToList();
    }

    public static IReadOnlyList<PluginGrant> OrderForConsent(IEnumerable<PluginGrant> grants, string moduleId)
        => Order(grants, moduleId).Where(PermitsDeployment).ToList();

    public static PluginGrant? ForSource(IEnumerable<PluginGrant> grants, Guid sourceId, string moduleId)
        => Order(grants, moduleId).FirstOrDefault(g => g.RepositoryId == sourceId);

    public static PluginGrant? ForSourceForConsent(IEnumerable<PluginGrant> grants, Guid sourceId, string moduleId)
        => OrderForConsent(grants, moduleId).FirstOrDefault(g => g.RepositoryId == sourceId);

    public static bool IsFor(PluginGrant grant, Guid sourceId, string moduleId)
    {
        ArgumentNullException.ThrowIfNull(grant);
        return grant.RepositoryId == sourceId && MatchesModule(grant, moduleId);
    }

    private static bool MatchesModule(PluginGrant grant, string moduleId)
        => string.Equals(grant.PluginTypeId, moduleId?.Trim(), StringComparison.OrdinalIgnoreCase);

    public static bool PermitsDeployment(PluginGrant grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        return grant.GrantedCodes().Contains(DeployCode, StringComparer.Ordinal);
    }
}
