using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Automations.Marks;

internal sealed class TriggerMarks(IServiceScopeFactory scopeFactory, TimeProvider timeProvider) : ITriggerMarks
{
    private const int RememberedLimit = 10_000;

    [SingleNodeState("When the interval that counts began, per trigger and subject, as this replica last read it. A replica that has not read it asks the database, which decides.")]
    private readonly ConcurrentDictionary<(Guid TriggerId, string Subject), DateTimeOffset> _taken = new();

    public async Task<bool> TryAdvanceAsync(Guid triggerId, DateTimeOffset handledUpToUtc, CancellationToken cancellationToken)
    {
        var at = handledUpToUtc.ToUniversalTime();
        FormattableString statement =
            $"""
            INSERT INTO automations.trigger_marks (trigger_id, subject, at_utc)
            VALUES ({triggerId}, '', {at})
            ON CONFLICT (trigger_id, subject) DO UPDATE SET at_utc = EXCLUDED.at_utc
            WHERE trigger_marks.at_utc < EXCLUDED.at_utc
            """;
        return await OnDatabaseAsync(
            async db => await db.Database.ExecuteSqlAsync(statement, cancellationToken).ConfigureAwait(false) > 0,
            false).ConfigureAwait(false);
    }

    public async Task<bool> TryTakeIntervalAsync(Guid triggerId, string subject, TimeSpan interval, CancellationToken cancellationToken)
    {
        var key = KeyOf(subject);
        var now = timeProvider.GetUtcNow();
        var latestTaken = now - interval;
        if (_taken.TryGetValue((triggerId, key), out var held) && held > latestTaken)
        {
            return false;
        }

        FormattableString statement =
            $"""
            WITH taken AS (
                INSERT INTO automations.trigger_marks (trigger_id, subject, at_utc)
                VALUES ({triggerId}, {key}, {now})
                ON CONFLICT (trigger_id, subject) DO UPDATE SET at_utc = EXCLUDED.at_utc
                WHERE trigger_marks.at_utc <= {latestTaken}
                RETURNING at_utc
            )
            SELECT at_utc AS "AtUtc", TRUE AS "Taken" FROM taken
            UNION ALL
            SELECT at_utc AS "AtUtc", FALSE AS "Taken" FROM automations.trigger_marks
            WHERE trigger_id = {triggerId} AND subject = {key} AND NOT EXISTS (SELECT 1 FROM taken)
            """;
        var mark = await OnDatabaseAsync(
            async db => (await db.Database.SqlQuery<IntervalMark>(statement).ToListAsync(cancellationToken).ConfigureAwait(false))
                .SingleOrDefault(),
            null).ConfigureAwait(false);
        if (mark is null)
        {
            return false;
        }

        if (_taken.Count >= RememberedLimit && !_taken.ContainsKey((triggerId, key)))
        {
            _taken.Clear();
        }

        _taken[(triggerId, key)] = mark.AtUtc;
        return mark.Taken;
    }

    private static string KeyOf(string subject)
    {
        var key = subject.ToLowerInvariant();
        return key.Length <= TriggerMark.SubjectMaxLength
            ? key
            : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    }

    private async Task<T> OnDatabaseAsync<T>(Func<ReeveDbContext, Task<T>> write, T whenTheTriggerIsGone)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        try
        {
            return await write(db).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            return whenTheTriggerIsGone;
        }
    }

    private sealed record IntervalMark(DateTimeOffset AtUtc, bool Taken);
}
