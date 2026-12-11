using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Persistence;

public sealed class PluginUninstallTombstone
{
    private PluginUninstallTombstone() { }

    public PluginUninstallTombstone(string typeId)
    {
        TypeId = PluginTypeIdForm.Require(typeId, nameof(typeId));
    }

    public string TypeId { get; private set; } = string.Empty;

    public DateTimeOffset UninstalledUtc { get; private set; } = DateTimeOffset.MinValue;
}
