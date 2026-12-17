using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Envelope;

internal static class EnvelopeTargets
{
    public static readonly IReadOnlySet<string> InstanceLifecycle = new HashSet<string>(StringComparer.Ordinal)
    {
        LifecycleTargets.Describe,
        LifecycleTargets.Create,
        LifecycleTargets.Start,
        LifecycleTargets.Stop,
        LifecycleTargets.Dispose,
    };

    public static readonly IReadOnlySet<string> ScopeManagement = new HashSet<string>(StringComparer.Ordinal)
    {
        ScopeTargets.Open,
        ScopeTargets.Close,
        ScopeTargets.Release,
    };
}
