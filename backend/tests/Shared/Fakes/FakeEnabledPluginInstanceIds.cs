using Reeve.Infrastructure.Plugins;

namespace Reeve.Tests.Shared.Fakes;

internal sealed class FakeEnabledPluginInstanceIds : IEnabledPluginInstanceIds
{
    private readonly Dictionary<string, List<Guid>> ids = new(StringComparer.Ordinal);
    private readonly Lock gate = new();

    public Func<Exception>? Fault { get; set; }

    public void Enable(string pluginTypeId, params Guid[] instanceIds)
    {
        lock (gate)
        {
            if (!ids.TryGetValue(pluginTypeId, out var list))
                ids[pluginTypeId] = list = [];
            list.AddRange(instanceIds);
        }
    }

    public Task<IReadOnlyList<Guid>> ReadAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        if (Fault is { } fault)
            return Task.FromException<IReadOnlyList<Guid>>(fault());

        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<Guid>>(ids.TryGetValue(pluginTypeId, out var list) ? [.. list] : []);
        }
    }
}
