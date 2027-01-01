using System.Data.Common;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Reeve.Api.Contracts.Changes;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Changes;

namespace Reeve.Infrastructure.IntegrationTests.Changes;

internal sealed class ChangeWriteGuard : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>
{
    private const string LibraryUpsertAlias = " AS \"T\" (";

    [ModuleInitializer]
    internal static void Activate() => DiagnosticListener.AllListeners.Subscribe(new ChangeWriteGuard());

    public void OnNext(DiagnosticListener value) => value.Subscribe(this, name => name == RelationalEventId.CommandExecuting.Name);

    public void OnNext(KeyValuePair<string, object?> value)
    {
        if (value.Key == RelationalEventId.CommandExecuting.Name
            && value.Value is CommandEventData
            {
                CommandSource: CommandSource.ExecuteSqlRaw or CommandSource.FromSqlQuery, Context: { } context,
            } eventData
            && (!eventData.Command.CommandText.Contains(LibraryUpsertAlias, StringComparison.Ordinal) || Announces(context)))
        {
            Check(context, eventData.Command, eventData);
        }
    }

    private static bool Announces(DbContext context) =>
        context.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.Interceptors?
            .OfType<ChangeInterceptor>().Any() is true;

    public void OnCompleted()
    {
    }

    public void OnError(Exception error)
    {
    }

    private static void Check(DbContext context, DbCommand command, CommandEventData eventData)
    {
        var search = RawWriteSearch.For(context.Model);
        var declared = ChangeInterceptor.WrittenBy(command, eventData);
        var missing = search.GroupsWrittenBy(command.CommandText).Except(declared.Groups).Select(group => group.ToString())
            .Concat(search.KindsWrittenBy(command.CommandText).Except(declared.Changes.Select(change => change.Kind))
                .Select(kind => kind.ToString()))
            .ToList();
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"The command writes data of {string.Join(", ", missing)} and declares nothing of it; "
                + $"declare it with {nameof(ChangeDeclarations.WritingAsync)}. Command ({eventData.CommandSource}):\n"
                + command.CommandText);
        }
    }
}

internal static class ConfigWritesByHand
{
    public static Task<int> ArrangeByHandAsync(this DbContext context, Func<Task<int>> write) =>
        context.WritingAsync(
            ChangeSet.Of(Enum.GetValues<ConfigGroup>()).With([.. Enum.GetValues<ChangeKind>().Select(kind => new Change(kind))]),
            write);
}
