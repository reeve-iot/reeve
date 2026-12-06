using Reeve.Contracts;
using Reeve.PluginAbstractions.Automations;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolSceneService(Guid instanceId, HostCalls calls) : ISceneService
{
    public async Task<IReadOnlyCollection<SceneSummaryResponse>> GetScenesAsync(CancellationToken cancellationToken = default)
    {
        var answer = await calls.CallAsync(
            SceneTargets.List,
            new InstanceRef(instanceId),
            PoolPluginJson.Default.InstanceRef,
            PoolPluginJson.Default.SceneListResponse,
            cancellationToken).ConfigureAwait(false);
        return PoolAnswers.Read<IReadOnlyCollection<SceneSummaryResponse>>(answer.Scenes, SceneTargets.List);
    }

    public Task ActivateSceneAsync(Guid sceneId, CancellationToken cancellationToken = default) =>
        calls.CallAsync(
            SceneTargets.Activate,
            new ScenesActivateRequest(instanceId, sceneId),
            PoolPluginJson.Default.ScenesActivateRequest,
            PoolProtocolJson.Default.PoolEmpty,
            cancellationToken);
}
