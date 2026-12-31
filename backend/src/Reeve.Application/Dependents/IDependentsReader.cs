using Reeve.Contracts;

namespace Reeve.Application.Dependents;

public interface IDependentsReader
{
    Task<IReadOnlyList<DependentResponse>> OfSceneAsync(Guid userId, Guid sceneId, CancellationToken cancellationToken);

    Task<IReadOnlyList<DependentResponse>> OfWorkflowAsync(Guid userId, Guid workflowId, CancellationToken cancellationToken);

    Task<IReadOnlyList<DependentResponse>> OfGeofenceAsync(Guid userId, Guid geofenceId, CancellationToken cancellationToken);
}
