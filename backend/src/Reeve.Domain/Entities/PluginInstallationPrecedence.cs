namespace Reeve.Domain.Entities;

public static class PluginInstallationPrecedence
{
    public static PluginInstallation? Pick(IEnumerable<PluginInstallation> installations, string pluginTypeId)
    {
        ArgumentNullException.ThrowIfNull(installations);

        var wanted = pluginTypeId?.Trim();
        return installations
            .Where(i => string.Equals(i.PluginTypeId?.Trim(), wanted, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(i => i.UpdatedAtUtc)
            .ThenBy(i => i.RepositoryId)
            .FirstOrDefault();
    }
}
