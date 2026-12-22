using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Authentication.OneTime;

public sealed class PostgresOneTimeTokens(
    ReeveDbContext db,
    IDataProtectionProvider dataProtection,
    ISystemClock clock) : IOneTimeTokens
{
    private const string ProtectorPurpose = "Reeve.OneTimeTokens.v1";
    private const int ExpiredRowsPerPut = 500;

    public async Task PutAsync(
        string purpose, string token, byte[] payload, TimeSpan lifetime, CancellationToken cancellationToken = default)
    {
        var keyHash = HashOf(token);
        var encrypted = ProtectorFor(purpose).Protect(payload);
        var now = clock.UtcNow;
        var expiresAt = now + lifetime;

        await db.Database.ExecuteSqlAsync($"""
            WITH expired AS (
                SELECT "KeyHash", "Purpose" FROM auth.one_time_tokens
                WHERE "ExpiresAt" <= {now} AND ("KeyHash", "Purpose") <> ({keyHash}, {purpose})
                LIMIT {ExpiredRowsPerPut}
                FOR UPDATE SKIP LOCKED
            ), removed AS (
                DELETE FROM auth.one_time_tokens AS token USING expired
                WHERE token."KeyHash" = expired."KeyHash" AND token."Purpose" = expired."Purpose"
            )
            INSERT INTO auth.one_time_tokens ("KeyHash", "Purpose", "Payload", "Attempts", "ExpiresAt")
            VALUES ({keyHash}, {purpose}, {encrypted}, 0, {expiresAt})
            ON CONFLICT ("KeyHash", "Purpose") DO UPDATE
            SET "Payload" = EXCLUDED."Payload", "Attempts" = 0, "ExpiresAt" = EXCLUDED."ExpiresAt"
            """, cancellationToken);
    }

    public async Task<byte[]?> PeekAsync(string purpose, string token, CancellationToken cancellationToken = default)
    {
        var keyHash = HashOf(token);
        var now = clock.UtcNow;
        var encrypted = await db.OneTimeTokens
            .Where(row => row.KeyHash == keyHash && row.Purpose == purpose && row.ExpiresAt > now)
            .Select(row => row.Payload)
            .SingleOrDefaultAsync(cancellationToken);
        return encrypted is null ? null : ProtectorFor(purpose).Unprotect(encrypted);
    }

    public async Task<byte[]?> TakeAsync(string purpose, string token, CancellationToken cancellationToken = default)
    {
        var taken = await ReturnedRowAsync($"""
            DELETE FROM auth.one_time_tokens
            WHERE "KeyHash" = {HashOf(token)} AND "Purpose" = {purpose} AND "ExpiresAt" > {clock.UtcNow}
            RETURNING *
            """, cancellationToken);
        return taken is null ? null : ProtectorFor(purpose).Unprotect(taken.Payload);
    }

    public async Task<OneTimeAttempt?> AttemptAsync(string purpose, string token, CancellationToken cancellationToken = default)
    {
        var attempted = await ReturnedRowAsync($"""
            UPDATE auth.one_time_tokens SET "Attempts" = "Attempts" + 1
            WHERE "KeyHash" = {HashOf(token)} AND "Purpose" = {purpose} AND "ExpiresAt" > {clock.UtcNow}
            RETURNING *
            """, cancellationToken);
        return attempted is null
            ? null
            : new OneTimeAttempt(ProtectorFor(purpose).Unprotect(attempted.Payload), attempted.Attempts);
    }

    private async Task<OneTimeToken?> ReturnedRowAsync(FormattableString statement, CancellationToken cancellationToken)
    {
        var rows = await db.OneTimeTokens.FromSql(statement).AsNoTracking().ToListAsync(cancellationToken);
        return rows.SingleOrDefault();
    }

    private IDataProtector ProtectorFor(string purpose) => dataProtection.CreateProtector(ProtectorPurpose, purpose);

    private static string HashOf(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
