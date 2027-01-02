using Reeve.Application.Generations;
using Reeve.Infrastructure.Plugins.Cluster;

namespace Reeve.Tests.Shared;

internal sealed class FakePluginConfigView : IConfigView<PluginConfig>
{
    private PluginConfig? current;
    private CancellationTokenSource superseded = new();

    public event Action? Changed;

    public PluginConfig? TryGet() => current;

    public CancellationToken Superseded => superseded.Token;

    public PluginConfig Publish(
        PluginInstanceState? instances = null,
        PluginPoolAssignmentState? assignments = null,
        PluginTypeState? types = null,
        PluginGrantState? grants = null,
        PluginPoolState? pools = null)
    {
        var next = Config(
            instances ?? current?.Instances,
            assignments ?? current?.Assignments,
            types ?? current?.Types,
            grants ?? current?.Grants,
            pools ?? current?.Pools);
        current = next;
        var replaced = superseded;
        superseded = new CancellationTokenSource();
        replaced.Cancel();
        Changed?.Invoke();
        return next;
    }

    public void Unload() => current = null;

    public static PluginConfig Config(
        PluginInstanceState? instances = null,
        PluginPoolAssignmentState? assignments = null,
        PluginTypeState? types = null,
        PluginGrantState? grants = null,
        PluginPoolState? pools = null) => new(
        instances ?? PluginInstanceState.Build([], null),
        assignments ?? PluginPoolAssignmentState.Build([], null),
        types ?? PluginTypeState.Build([]),
        grants ?? PluginGrantState.Build([], null),
        pools ?? PluginPoolState.Build([], null));
}
