namespace Reeve.PluginHost.Protocol.Plugins;

public sealed record OpenScopeRequest(Guid BindingId, Guid SubjectId, ScopeGrant Grant);

public sealed record ScopeRef(Guid BindingId);

public sealed record TypeReleaseRequest(string PluginTypeId);

public static class ScopeTargets
{
    public const string Open = "plugin.scope.open";
    public const string Close = "plugin.scope.close";
    public const string Release = "plugin.type.release";
}
