using Orleans;

namespace Reeve.PluginHost.Grains;

[GenerateSerializer]
public enum ScopeKind
{
    Run,
    Flow,
    Trigger,
    AlertSubscriber,
}
