using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

internal static class AutomationLockProbe
{
    public sealed class Held(ReeveDbContext holder, IDbContextTransaction transaction) : IAsyncDisposable
    {
        public ReeveDbContext Context => holder;

        public Task ReleaseAsync() => transaction.CommitAsync();

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await holder.DisposeAsync();
        }
    }

    public static async Task<Held> HoldAsync(string dbName, Guid automationId)
    {
        var holder = TestDbContextFactory.Create(dbName, ensureFresh: false);
        var transaction = await holder.Database.BeginTransactionAsync();
        await AutomationModelBlock.LockAsync(holder, [automationId], CancellationToken.None);
        return new Held(holder, transaction);
    }

    public static async Task WaitUntilWaitingOnALockAsync(string dbName, Task write, int waiters = 1)
    {
        await using var probe = TestDbContextFactory.Create(dbName, ensureFresh: false);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!write.IsCompleted && DateTime.UtcNow < deadline)
        {
            var waiting = await probe.Database.SqlQueryRaw<int>(
                "SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'").SingleAsync();
            if (waiting >= waiters) return;
            await Task.Delay(25);
        }

        if (!write.IsCompleted)
            throw new TimeoutException($"{waiters} session(s) did not wait on a lock within 30 s.");
    }

    public static async Task<bool> RowIsFreeAsync(string dbName, string table, Guid id)
    {
        await using var probe = TestDbContextFactory.Create(dbName, ensureFresh: false);
        await using var transaction = await probe.Database.BeginTransactionAsync();
        var sql = $"SELECT 1 FROM {table} WHERE \"Id\" = {{0}} FOR UPDATE NOWAIT";
        try
        {
            await probe.Database.ExecuteSqlRawAsync(sql, id);
            return true;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            return false;
        }
    }
}
