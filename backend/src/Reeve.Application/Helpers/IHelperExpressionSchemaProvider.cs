using Reeve.Contracts;

namespace Reeve.Application.Helpers;

public interface IHelperExpressionSchemaProvider
{
    Task<IReadOnlyList<ExpressionContextSchemaNode>> GetHelperSchemaAsync(
        Guid userId,
        CancellationToken cancellationToken);

    Task<ExpressionContextSchemaNode> GetWorkflowHelperSchemaAsync(
        Guid userId,
        CancellationToken cancellationToken);
}
