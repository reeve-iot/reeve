namespace Reeve.Domain.Entities;

public static class PluginInstallationPrecedence
{
    public static PluginInstallation? Pick(IEnumerable<PluginInstallation> installations, string pluginTypeId)
    {
        ArgumentNullException.ThrowIfNull(installations);

        return installations
            .Where(i => string.Equals(i.PluginTypeId, pluginTypeId, StringComparison.Ordinal))
            .OrderByDescending(i => i.UpdatedAtUtc)
            .ThenBy(i => i.RepositoryId)
            .FirstOrDefault();
    }
}
