namespace Reeve.Infrastructure.Plugins.Runtime;

public enum ReplicaTypeState
{
    Booting,
    Starting,
    LoadedAt,
    LoadedAtNeedsRestart,
    RegisteredAtNothingRunning,
    Mixed,
    NotRegistered,
}

public sealed record TypeStateInput(
    bool BootFinished,
    bool HasFactory,
    string? FactoryVersion,
    IReadOnlyCollection<InstanceRecord> Instances,
    RegisteredParts? RegisteredParts);

public sealed record TypeState(ReplicaTypeState State, string? Version);

public static class ReplicaTypeStateFunction
{
    public static TypeState Compute(TypeStateInput input)
    {
        if (!input.BootFinished)
        {
            return new(ReplicaTypeState.Booting, null);
        }

        if (!input.HasFactory)
        {
            return new(ReplicaTypeState.NotRegistered, null);
        }

        if (input.Instances.Any(i => i.Status == InstanceStatus.Starting))
        {
            return new(ReplicaTypeState.Starting, null);
        }

        var running = input.Instances.Where(i => i.Status == InstanceStatus.Running).ToList();
        if (running.Any(i => !string.Equals(i.Version, input.FactoryVersion, StringComparison.Ordinal)))
        {
            return new(ReplicaTypeState.Mixed, null);
        }

        if (running.Count == 0)
        {
            return new(ReplicaTypeState.RegisteredAtNothingRunning, input.FactoryVersion);
        }

        if (input.RegisteredParts is { } parts
            && parts.BehindOf(PluginPartKinds.None, input.FactoryVersion) != PluginPartKinds.None)
        {
            return new(ReplicaTypeState.LoadedAtNeedsRestart, input.FactoryVersion);
        }

        return new(ReplicaTypeState.LoadedAt, input.FactoryVersion);
    }
}
