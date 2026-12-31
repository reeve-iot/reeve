using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Plugins.Operations;

public interface IPluginOperations
{
    Task<PluginOperation> BeginAsync(PluginOperationStart start, CancellationToken cancellationToken);

    Task EnterPoolAsync(Guid operationId, CancellationToken cancellationToken);

    Task AwaitContainersAsync(Guid operationId, Guid? workloadUpdateIntentId, CancellationToken cancellationToken);

    Task DoneAsync(Guid operationId, CancellationToken cancellationToken);

    Task FailAsync(Guid operationId, string reasonCode, string reason, CancellationToken cancellationToken);

    Task<IReadOnlyList<PluginOperation>> OpenAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<PluginOperation>> LatestPerTypeAsync(CancellationToken cancellationToken);
}
