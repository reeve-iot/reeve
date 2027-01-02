using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Reeve.Infrastructure.IntegrationTests.Locks;

internal sealed class ParkOnCommand(Func<DbCommand, bool> matches) : DbCommandInterceptor
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    private readonly TaskCompletionSource parked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int seen;

    public Task Parked => parked.Task;

    public static bool LocksAutomationRows(DbCommand command) =>
        command.CommandText.Contains("FROM automation.automations", StringComparison.Ordinal)
        && command.CommandText.Contains("FOR UPDATE", StringComparison.Ordinal);

    public void Release() => released.TrySetResult();

    private async Task ParkAsync(DbCommand command)
    {
        if (!matches(command) || Interlocked.Increment(ref seen) != 1) return;
        parked.TrySetResult();
        await released.Task.WaitAsync(Bound);
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
        InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        await ParkAsync(command);
        return result;
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
        InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        await ParkAsync(command);
        return result;
    }
}
