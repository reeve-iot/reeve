namespace Reeve.Infrastructure.Automations.Triggers;

public sealed class DeviceStateWrite(Guid deviceSourceId, long version, Func<string, (bool Found, string? Value)>? replaced = null)
{
    public Guid DeviceSourceId { get; } = deviceSourceId;

    public long Version { get; } = version;

    public Func<string, (bool Found, string? Value)>? Replaced { get; } = replaced;

    public bool SwitchedTheActiveSource { get; init; }
}
