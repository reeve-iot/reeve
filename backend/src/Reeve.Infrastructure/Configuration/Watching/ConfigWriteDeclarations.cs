using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Generations;

namespace Reeve.Infrastructure.Configuration.Watching;

internal static class ConfigWriteDeclarations
{
    private static readonly ConditionalWeakTable<DbContext, IReadOnlySet<ConfigGroup>> Declared = [];

    public static IReadOnlySet<ConfigGroup>? DeclaredOn(DbContext context) =>
        Declared.TryGetValue(context, out var groups) ? groups : null;

    public static Task WritingConfigAsync(this DbContext context, ConfigGroup group, Func<Task> write) =>
        context.WritingConfigAsync([group], write);

    public static Task<TResult> WritingConfigAsync<TResult>(this DbContext context, ConfigGroup group, Func<Task<TResult>> write) =>
        context.WritingConfigAsync([group], write);

    public static async Task WritingConfigAsync(this DbContext context, IReadOnlyCollection<ConfigGroup> groups, Func<Task> write)
    {
        using var declaration = context.DeclareConfigWrite(groups);
        await write().ConfigureAwait(false);
    }

    public static async Task<TResult> WritingConfigAsync<TResult>(
        this DbContext context, IReadOnlyCollection<ConfigGroup> groups, Func<Task<TResult>> write)
    {
        using var declaration = context.DeclareConfigWrite(groups);
        return await write().ConfigureAwait(false);
    }

    public static Declaration DeclareConfigWrite(this DbContext context, IReadOnlyCollection<ConfigGroup> groups) =>
        Declared.TryAdd(context, groups.ToHashSet())
            ? new Declaration(context)
            : throw new InvalidOperationException("A configuration write is already declared on this context.");

    internal readonly struct Declaration(DbContext context) : IDisposable
    {
        public void Dispose() => Declared.Remove(context);
    }
}
