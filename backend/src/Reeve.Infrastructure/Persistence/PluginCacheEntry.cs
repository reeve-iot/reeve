namespace Reeve.Infrastructure.Persistence;

public sealed class PluginCacheEntry
{
    private PluginCacheEntry() { }

    public Guid InstanceId { get; private set; }

    public string Key { get; private set; } = string.Empty;

    public string Value { get; private set; } = string.Empty;

    public DateTimeOffset ExpiresAtUtc { get; private set; }
}
