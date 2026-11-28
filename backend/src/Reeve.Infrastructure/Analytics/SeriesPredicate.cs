using System.Linq.Expressions;

namespace Reeve.Infrastructure.Analytics;

internal static class SeriesPredicate
{
    public static Expression<Func<TRow, bool>> AnyOf<TRow>(
        IEnumerable<(Guid LogicalDeviceId, string MetricName)> series,
        Func<(Guid LogicalDeviceId, string MetricName), Expression<Func<TRow, bool>>> clauseOf)
    {
        var row = Expression.Parameter(typeof(TRow), "row");
        Expression? disjunction = null;

        foreach (var pair in series)
        {
            var clause = clauseOf(pair);
            var body = new ParameterRebinder(clause.Parameters[0], row).Visit(clause.Body)!;
            disjunction = disjunction is null ? body : Expression.OrElse(disjunction, body);
        }

        return Expression.Lambda<Func<TRow, bool>>(disjunction!, row);
    }

    private sealed class ParameterRebinder(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : base.VisitParameter(node);
    }
}
