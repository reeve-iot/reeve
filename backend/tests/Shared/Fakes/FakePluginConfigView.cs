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
        PluginPoolState? pools = null,
        long? number = null)
    {
        var next = Config(
            number ?? (current?.Number ?? 0) + 1,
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
        long number = 1,
        PluginInstanceState? instances = null,
        PluginPoolAssignmentState? assignments = null,
        PluginTypeState? types = null,
        PluginGrantState? grants = null,
        PluginPoolState? pools = null) => new(
        number,
        instances ?? PluginInstanceState.Build([], null),
        assignments ?? PluginPoolAssignmentState.Build([], null),
        types ?? PluginTypeState.Build([], [], null),
        grants ?? PluginGrantState.Build([], null),
        pools ?? PluginPoolState.Build([], null));
}
