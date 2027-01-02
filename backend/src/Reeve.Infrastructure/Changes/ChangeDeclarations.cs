using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Generations;

namespace Reeve.Infrastructure.Changes;

internal static class ChangeDeclarations
{
    private static readonly ConditionalWeakTable<DbContext, ChangeSet> Declared = [];

    public static ChangeSet? DeclaredOn(DbContext context) =>
        Declared.TryGetValue(context, out var changes) ? changes : null;

    public static Task WritingAsync(this DbContext context, ConfigGroup group, Func<Task> write) =>
        context.WritingAsync(ChangeSet.Of(group), write);

    public static Task<TResult> WritingAsync<TResult>(this DbContext context, ConfigGroup group, Func<Task<TResult>> write) =>
        context.WritingAsync(ChangeSet.Of(group), write);

    public static async Task WritingAsync(this DbContext context, ChangeSet changes, Func<Task> write)
    {
        using var declaration = context.DeclareWrite(changes);
        await write().ConfigureAwait(false);
    }

    public static async Task<TResult> WritingAsync<TResult>(this DbContext context, ChangeSet changes, Func<Task<TResult>> write)
    {
        using var declaration = context.DeclareWrite(changes);
        return await write().ConfigureAwait(false);
    }

    public static Declaration DeclareWrite(this DbContext context, ChangeSet changes) =>
        Declared.TryAdd(context, changes)
            ? new Declaration(context)
            : throw new InvalidOperationException("A write is already declared on this context.");

    internal readonly struct Declaration(DbContext context) : IDisposable
    {
        public void Dispose() => Declared.Remove(context);
    }
}
