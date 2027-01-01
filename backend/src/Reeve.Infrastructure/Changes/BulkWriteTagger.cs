using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using Reeve.Api.Contracts.Changes;
using Reeve.Application.Generations;

namespace Reeve.Infrastructure.Changes;

internal sealed class BulkWriteTagger : IQueryExpressionInterceptor
{
    private const string Mark = "reeve-changes: ";
    private const string CommentStart = "-- ";
    private const char Separator = ';';
    private const char Part = '/';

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

    public static ChangeSet? ChangesOf(string commandText)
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
                return Read(comment[Mark.Length..].ToString());
            }
        }

        return null;
    }

    private static MethodCallExpression Tagged(MethodCallExpression bulk, IModel model)
    {
        var row = bulk.Method.GetGenericArguments()[0];
        var entity = model.FindEntityType(row) ?? throw Unreadable($"a bulk statement over {row.Name}, which is not an entity");
        var changes = new ChangeSet();
        var catalogue = ChangeCatalogue.Product;
        if (bulk.Method.Name == nameof(EntityFrameworkQueryableExtensions.ExecuteDelete))
        {
            catalogue.Deleted(entity, Unknown, changes);
        }
        else if (catalogue.Find(entity.ClrType) is { } entry && (entry.Groups.Count > 0 || entry.Kinds.Count > 0))
        {
            catalogue.Modified(entity, AssignedBy(bulk.Arguments[1]), Unknown, Unknown, changes);
        }

        if (changes.IsEmpty)
        {
            return bulk;
        }

        var source = Expression.Call(TagWith.MakeGenericMethod(row), bulk.Arguments[0], Expression.Constant(Mark + Write(changes)));
        return bulk.Update(bulk.Object, [source, .. bulk.Arguments.Skip(1)]);
    }

    private static IReadOnlyList<Guid?> Unknown(string? property) => [null];

    private static string Write(ChangeSet changes)
    {
        var groups = changes.Groups.SelectMany(group => changes.EntitiesOf(group)!.Select(entity => $"{group}{Part}{entity.Name}"));
        var kinds = changes.Changes.Select(change => $"{change.Kind}{Part}{Part}{change.Removed}");
        return string.Join(Separator, groups.Concat(kinds).Order(StringComparer.Ordinal));
    }

    private static ChangeSet Read(string tag)
    {
        var changes = new ChangeSet();
        foreach (var item in tag.Split(Separator))
        {
            switch (item.Split(Part))
            {
                case [var group, var entity]:
                    changes.Add(Enum.Parse<ConfigGroup>(group), ChangeCatalogue.Product.EntityNamed(entity));
                    break;
                case [var kind, _, var removed]:
                    changes.Add(new Change(Enum.Parse<ChangeKind>(kind), Removed: bool.Parse(removed)));
                    break;
            }
        }

        return changes;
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
        new($"What a statement changes cannot be told from {what}; name the property directly in the statement.");
}
