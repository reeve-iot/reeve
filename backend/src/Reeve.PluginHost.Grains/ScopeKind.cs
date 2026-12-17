using Orleans;

namespace Reeve.PluginHost.Grains;

[GenerateSerializer, Alias("reeve.pool.ScopeKind")]
public enum ScopeKind
{
    Run,
    Flow,
    Trigger,
    AlertSubscriber,
}
