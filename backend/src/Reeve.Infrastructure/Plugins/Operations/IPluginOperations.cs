using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Plugins.Operations;

public interface IPluginOperations
{
    Task<PluginOperation> BeginAsync(PluginOperationStart start, CancellationToken cancellationToken);

    Task EnterPoolAsync(Guid operationId, CancellationToken cancellationToken);

    Task RequestAbandonAsync(Guid intentId, CancellationToken cancellationToken);

    Task<bool> ConcludeAsync(
        PluginOperation judged, PluginOperationOutcome outcome, string? reasonCode, string? reason, CancellationToken cancellationToken);

    Task DoneAsync(Guid operationId, CancellationToken cancellationToken);

    Task<bool> FailAsync(Guid operationId, string reasonCode, string reason, CancellationToken cancellationToken);

    Task<IReadOnlyList<PluginOperation>> OpenAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<PluginOperation>> LatestPerTypeAsync(CancellationToken cancellationToken);
}
