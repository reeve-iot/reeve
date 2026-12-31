using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Expressions;

namespace Reeve.Infrastructure.IntegrationTests.Helpers;

internal static class ExpressionHelperSeed
{
    public static Guid AddExpressionHelper(this ReeveDbContext db, Guid userId, string expression, DateTimeOffset now)
    {
        var id = Guid.NewGuid();
        var helper = new Helper(id, HelperType.ExpressionDerived, $"reader_{id:N}", "Reader", "null", "{}", null, userId, now,
            resultType: "Boolean?");
        helper.SetExpression(expression, 100, now);
        db.Helpers.Add(helper);
        foreach (var key in ExpressionDependencyWalker.Instance.DependenciesFromSource(expression))
            db.HelperExpressionDependencies.Add(new HelperExpressionDependency(Guid.NewGuid(), id, key, now));
        return id;
    }

    public static async Task<(string? Body, List<string> Keys)> ReadExpressionAsync(this ReeveDbContext db, Guid helperId) => (
        await db.Helpers.AsNoTracking().Where(helper => helper.Id == helperId).Select(helper => helper.ExpressionBody).SingleAsync(),
        await db.HelperExpressionDependencies.AsNoTracking().Where(row => row.HelperId == helperId)
            .Select(row => row.DependencyKey).ToListAsync());
}
