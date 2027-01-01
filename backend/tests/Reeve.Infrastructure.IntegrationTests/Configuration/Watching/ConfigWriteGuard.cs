using System.Data.Common;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Watching;

namespace Reeve.Infrastructure.IntegrationTests.Configuration.Watching;

internal sealed class ConfigWriteGuard : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>
{
    private const string LibraryUpsertAlias = " AS \"T\" (";

    [ModuleInitializer]
    internal static void Activate() => DiagnosticListener.AllListeners.Subscribe(new ConfigWriteGuard());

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
            .OfType<ConfigChangeInterceptor>().Any() is true;

    public void OnCompleted()
    {
    }

    public void OnError(Exception error)
    {
    }

    private static void Check(DbContext context, DbCommand command, CommandEventData eventData)
    {
        var missing = RawWriteSearch.For(context.Model).GroupsWrittenBy(command.CommandText)
            .Except(ConfigChangeInterceptor.WrittenBy(command, eventData))
            .ToList();
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"The command writes configuration of {string.Join(", ", missing)} and declares nothing of it; "
                + $"declare it with {nameof(ConfigWriteDeclarations.WritingConfigAsync)}. Command ({eventData.CommandSource}):\n"
                + command.CommandText);
        }
    }
}

internal static class ConfigWritesByHand
{
    public static Task<int> ArrangeByHandAsync(this DbContext context, Func<Task<int>> write) =>
        context.WritingConfigAsync(Enum.GetValues<ConfigGroup>(), write);
}
