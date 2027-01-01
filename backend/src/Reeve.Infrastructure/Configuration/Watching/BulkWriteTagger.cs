using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using Reeve.Application.Generations;

namespace Reeve.Infrastructure.Configuration.Watching;

internal sealed class BulkWriteTagger : IQueryExpressionInterceptor
{
    private const string Mark = "reeve-config: ";
    private const string CommentStart = "-- ";

    private static readonly MethodInfo TagWith =
        typeof(EntityFrameworkQueryableExtensions).GetMethod(nameof(EntityFrameworkQueryableExtensions.TagWith))!;

    private BulkWriteTagger()
    {
    }

    public static BulkWriteTagger Shared { get; } = new();

    public Expression QueryCompilationStarting(Expression queryExpression, QueryExpressionEventData eventData) =>
        queryExpression is MethodCallExpression
        {
            Method.Name: nameof(EntityFrameworkQueryableExtensions.ExecuteUpdate)
                or nameof(EntityFrameworkQueryableExtensions.ExecuteDelete),
        } bulk && bulk.Method.DeclaringType == typeof(EntityFrameworkQueryableExtensions)
            ? Tagged(bulk, eventData.Context!.Model)
            : queryExpression;

    public static IReadOnlySet<ConfigGroup>? GroupsOf(string commandText)
    {
        if (!commandText.StartsWith(CommentStart, StringComparison.Ordinal))
        {
            return null;
        }

        foreach (var line in commandText.AsSpan().EnumerateLines())
        {
            if (line.IsEmpty)
            {
                continue;
            }

            if (!line.StartsWith(CommentStart))
            {
                break;
            }

            var comment = line[CommentStart.Length..];
            if (comment.StartsWith(Mark))
            {
                return comment[Mark.Length..].ToString().Split(',').Select(Enum.Parse<ConfigGroup>).ToHashSet();
            }
        }

        return null;
    }

    private static MethodCallExpression Tagged(MethodCallExpression bulk, IModel model)
    {
        var row = bulk.Method.GetGenericArguments()[0];
        var entity = model.FindEntityType(row) ?? throw Unreadable($"a bulk statement over {row.Name}, which is not an entity");
        IReadOnlySet<ConfigGroup> groups = bulk.Method.Name switch
        {
            nameof(EntityFrameworkQueryableExtensions.ExecuteDelete) => ConfigTables.OfDelete(entity),
            _ when ConfigTables.OfRow(entity).Any() => ConfigTables.OfUpdate(entity, AssignedBy(bulk.Arguments[1])).ToHashSet(),
            _ => new HashSet<ConfigGroup>(),
        };
        if (groups.Count == 0)
        {
            return bulk;
        }

        var source = Expression.Call(
            TagWith.MakeGenericMethod(row), bulk.Arguments[0], Expression.Constant(Mark + string.Join(',', groups.Order())));
        return bulk.Update(bulk.Object, [source, .. bulk.Arguments.Skip(1)]);
    }

    private static HashSet<string> AssignedBy(Expression setters) =>
        setters is NewArrayExpression list
            ? list.Expressions.Select(PropertyAssignedBy).ToHashSet()
            : throw Unreadable($"the setters {setters}");

    private static string PropertyAssignedBy(Expression setter) =>
        setter is NewExpression { Arguments: [var selector, ..] } && Unwrapped(selector) is LambdaExpression lambda
            ? PropertyReadBy(lambda.Body, lambda.Parameters[0])
            : throw Unreadable($"the setter {setter}");

    private static string PropertyReadBy(Expression body, ParameterExpression row) => Unwrapped(body) switch
    {
        MemberExpression member when member.Expression is { } owner && Unwrapped(owner) == row => member.Member.Name,
        MemberExpression { Expression: { } owner } => PropertyReadBy(owner, row),
        MethodCallExpression { Method.Name: nameof(EF.Property), Arguments: [var owner, ConstantExpression { Value: string name }] }
            when Unwrapped(owner) == row => name,
        _ => throw Unreadable($"the property selector {body}"),
    };

    private static Expression Unwrapped(Expression expression) =>
        expression is UnaryExpression unary ? Unwrapped(unary.Operand) : expression;

    private static InvalidOperationException Unreadable(string what) =>
        new($"The configuration groups cannot be told from {what}; name the property directly in the statement.");
}
