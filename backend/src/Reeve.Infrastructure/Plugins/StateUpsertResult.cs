namespace Reeve.Infrastructure.Plugins;

internal sealed class StateUpsertResult
{
    public long StateVersion { get; set; }

    public string? OldTypedStateJson { get; set; }
}
