using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;

namespace Reeve.Infrastructure.Changes;

internal static class CommittedWork
{
    private static readonly ConditionalWeakTable<DbContext, Leased> Pending = [];

    public static void OnceCommitted(this DbContext context, Func<Task> work)
    {
        if (!Pending.TryGetValue(context, out var waiting) || waiting.Lease != context.ContextId)
        {
            waiting = new Leased(context.ContextId, []);
            Pending.AddOrUpdate(context, waiting);
        }

        waiting.Work.Add(work);
    }

    public static IReadOnlyList<Func<Task>> TakeCommittedWork(this DbContext context) =>
        Pending.TryGetValue(context, out var waiting) && Pending.Remove(context) && waiting.Lease == context.ContextId
            ? waiting.Work
            : [];

    private sealed record Leased(DbContextId Lease, List<Func<Task>> Work);
}
