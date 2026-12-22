using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Automations.Marks;

internal sealed class TriggerMarks(IServiceScopeFactory scopeFactory, TimeProvider timeProvider) : ITriggerMarks
{
    public Task<bool> TryAdvanceAsync(Guid triggerId, DateTimeOffset handledUpToUtc, CancellationToken cancellationToken)
    {
        var at = handledUpToUtc.ToUniversalTime();
        return WriteAsync(
            $"""
            INSERT INTO automations.trigger_marks (trigger_id, subject, at_utc)
            VALUES ({triggerId}, '', {at})
            ON CONFLICT (trigger_id, subject) DO UPDATE SET at_utc = EXCLUDED.at_utc
            WHERE trigger_marks.at_utc < EXCLUDED.at_utc
            """,
            cancellationToken);
    }

    public Task<bool> TryTakeIntervalAsync(Guid triggerId, string subject, TimeSpan interval, CancellationToken cancellationToken)
    {
        var key = KeyOf(subject);
        var now = timeProvider.GetUtcNow();
        var latestTaken = now - interval;
        return WriteAsync(
            $"""
            INSERT INTO automations.trigger_marks (trigger_id, subject, at_utc)
            VALUES ({triggerId}, {key}, {now})
            ON CONFLICT (trigger_id, subject) DO UPDATE SET at_utc = EXCLUDED.at_utc
            WHERE trigger_marks.at_utc <= {latestTaken}
            """,
            cancellationToken);
    }

    private static string KeyOf(string subject)
    {
        var key = subject.ToLowerInvariant();
        return key.Length <= TriggerMark.SubjectMaxLength
            ? key
            : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    }

    private async Task<bool> WriteAsync(FormattableString statement, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        try
        {
            return await db.Database.ExecuteSqlAsync(statement, cancellationToken).ConfigureAwait(false) > 0;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            return false;
        }
    }
}
