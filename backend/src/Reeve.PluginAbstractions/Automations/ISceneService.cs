using Reeve.Contracts;

namespace Reeve.PluginAbstractions.Automations;

public interface ISceneService
{
    Task<IReadOnlyCollection<SceneSummaryResponse>> GetScenesAsync(CancellationToken cancellationToken = default);

    Task ActivateSceneAsync(Guid sceneId, CancellationToken cancellationToken = default);
}
