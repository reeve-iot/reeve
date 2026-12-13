using System.Text.Json;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledDiagnostics(IPooledInstance owner) : IPluginDiagnostics
{
    public async Task<IReadOnlyDictionary<string, object?>> CollectAsync(CancellationToken ct)
    {
        var answer = await owner.CallAsync(
            DiagnosticsTargets.Collect,
            new InstanceRef(owner.InstanceId),
            PoolPluginJson.Default.InstanceRef,
            PoolPluginJson.Default.DiagnosticsData,
            PooledDeadlines.Over(owner.ContractBound),
            ct).ConfigureAwait(false);
        var values = new Dictionary<string, object?>(answer.Values.Count, StringComparer.Ordinal);
        foreach (var (key, value) in answer.Values)
        {
            values[key] = ToValue(value);
        }

        return values;
    }

    private static object? ToValue(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.Object => element.EnumerateObject().ToDictionary(property => property.Name, property => ToValue(property.Value), StringComparer.Ordinal),
            JsonValueKind.Array => element.EnumerateArray().Select(ToValue).ToList(),
            JsonValueKind.String => element.GetString(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => element.TryGetInt64(out var whole) ? whole : element.GetDouble(),
            _ => null,
        };
}
