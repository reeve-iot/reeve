namespace Reeve.PluginHost.Protocol.Plugins;

public static class RemovalTargets
{
    public const string Describe = "plugin.source.describe-removal";
    public const string Removed = "plugin.source.removed";
}

public static class InstanceRemovalTargets
{
    public const string Describe = "plugin.instance.describe-removal";
    public const string Removing = "plugin.instance.removing";
}

public sealed record RemovalDescribeRequest(Guid InstanceId, string SourceId);

public sealed record RemovalNotice(string? Text);

public sealed record SourcesRemovedRequest(
    Guid InstanceId,
    IReadOnlyList<string> RemovedSourceIds,
    IReadOnlyList<string> RemainingSourceIds,
    Guid? ActorUserId);
