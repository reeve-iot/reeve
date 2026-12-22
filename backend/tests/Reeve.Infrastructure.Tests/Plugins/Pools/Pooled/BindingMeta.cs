using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal static class BindingMeta
{
    public static IReadOnlyDictionary<string, string> Of(PooledBinding binding) => Of(binding.BindingId);

    public static IReadOnlyDictionary<string, string> Of(Guid bindingId) =>
        new Dictionary<string, string> { [PoolRequestMeta.Binding] = bindingId.ToString("N") };

    public static IReadOnlyDictionary<string, string>? For<TRequest>(IReadOnlyCollection<PooledBinding> bound, PoolReplicaId replicaId, TRequest request, JsonTypeInfo<TRequest> requestInfo)
    {
        var element = JsonSerializer.SerializeToElement(request, requestInfo);
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, "instanceId", StringComparison.OrdinalIgnoreCase)
                    && property.Value.TryGetGuid(out var instanceId)
                    && bound.LastOrDefault(candidate => candidate.SubjectId == instanceId && candidate.ReplicaId == replicaId && !candidate.Ended.IsCancellationRequested) is { } binding)
                {
                    return Of(binding);
                }
            }
        }

        return null;
    }
}
