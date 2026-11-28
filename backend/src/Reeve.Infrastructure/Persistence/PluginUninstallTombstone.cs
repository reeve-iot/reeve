namespace Reeve.Infrastructure.Persistence;

public sealed class PluginUninstallTombstone
{
    private PluginUninstallTombstone() { }

    public PluginUninstallTombstone(string typeId)
    {
        TypeId = typeId.Trim().ToLowerInvariant();
    }

    public string TypeId { get; private set; } = string.Empty;

    public DateTimeOffset UninstalledUtc { get; private set; } = DateTimeOffset.MinValue;
}
