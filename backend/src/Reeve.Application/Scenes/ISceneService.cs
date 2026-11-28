using Reeve.Contracts;

namespace Reeve.Application.Scenes;

public interface ISceneService
{
    Task<IReadOnlyCollection<SceneSummaryResponse>> GetScenesAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<SceneResponse> GetSceneAsync(Guid userId, Guid sceneId, CancellationToken cancellationToken = default);

    Task<SceneResponse> CreateSceneAsync(Guid userId, CreateSceneRequest request, CancellationToken cancellationToken = default);

    Task EnsureCanCreateSceneAsync(Guid userId, IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken = default);

    Task<SceneResponse> UpdateSceneAsync(Guid userId, Guid sceneId, UpdateSceneRequest request, CancellationToken cancellationToken = default);

    Task DeleteSceneAsync(Guid userId, Guid sceneId, CancellationToken cancellationToken = default);

    Task<SceneActivationResult> ActivateSceneAsync(Guid userId, Guid sceneId, CancellationToken cancellationToken = default);

    Task SetSceneEnabledAsync(Guid userId, Guid sceneId, bool enabled, CancellationToken cancellationToken = default);

    Task<SceneDefinitionResponse> GenerateSceneDefinitionFromCurrentStateAsync(Guid userId, SceneDefinitionRequest request, CancellationToken cancellationToken = default);
}
