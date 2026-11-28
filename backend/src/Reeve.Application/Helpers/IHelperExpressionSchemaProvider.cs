using Reeve.Contracts;

namespace Reeve.Application.Helpers;

public interface IHelperExpressionSchemaProvider
{
    Task<IReadOnlyList<ExpressionContextSchemaNode>> GetHelperSchemaAsync(
        Guid userId,
        CancellationToken cancellationToken);
}
