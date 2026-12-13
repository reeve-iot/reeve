using System.Text.Json;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal sealed class ReloadPreviewHostTarget(Lazy<IPluginInstanceManager> plugins, IPluginAssemblyChangeStore changes) : IForwardHostTargets
{
    public IReadOnlyCollection<string> Targets { get; } = [PoolForwardTargets.ReloadPreviewRead];

    public Task<JsonElement> RunAsync(PoolForwardRequest request, CancellationToken cancellationToken)
    {
        var assemblyPath = plugins.Value.GetHealthSnapshot(request.InstanceId).AssemblyPath;
        var answer = assemblyPath is null
            ? new ReloadPreviewBuildAnswer(null, null)
            : new ReloadPreviewBuildAnswer(plugins.Value.GetLoadedAssemblySha(assemblyPath), changes.GetPendingSha(assemblyPath));
        return Task.FromResult(JsonSerializer.SerializeToElement(answer, PoolForwardJsonContext.Default.ReloadPreviewBuildAnswer));
    }
}
