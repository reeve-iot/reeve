using ReeveWorkflow.Core.Expressions;

namespace Reeve.Infrastructure.Helpers;

internal interface IHelperIds
{
    Task<IReadOnlyDictionary<HelperPath, Guid>> ResolveIdsAsync(
        IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken);
}
