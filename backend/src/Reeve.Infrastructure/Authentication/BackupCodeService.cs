using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Application.Configuration;
using AppAuditEntry = Reeve.Application.Auditing.AuditEntry;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Auditing;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Authentication;

public sealed class BackupCodeService : IBackupCodeService
{
    private const int BackupCodeCount = 10;
    private const int BackupCodeBodyLength = 10;
    private const string BackupCodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    private const int Argon2MemoryKiB = 19456;
    private const int Argon2Iterations = 2;
    private const int Argon2Parallelism = 1;
    private const int Argon2HashLength = 32;
    private const int BackupCodeSaltBytes = 12;

    private readonly ReeveDbContext dbContext;
    private readonly ISystemClock systemClock;
    private readonly IDeploymentCapabilities capabilities;
    private readonly int argon2MemoryKiB;
    private readonly int argon2Iterations;

    public BackupCodeService(ReeveDbContext dbContext, ISystemClock systemClock, IDeploymentCapabilities capabilities)
        : this(dbContext, systemClock, capabilities, Argon2MemoryKiB, Argon2Iterations)
    {
    }

    internal BackupCodeService(
        ReeveDbContext dbContext,
        ISystemClock systemClock,
        IDeploymentCapabilities capabilities,
        int argon2MemoryKiB,
        int argon2Iterations)
    {
        this.dbContext = dbContext;
        this.systemClock = systemClock;
        this.capabilities = capabilities;
        this.argon2MemoryKiB = argon2MemoryKiB;
        this.argon2Iterations = argon2Iterations;
    }

    public async Task<IReadOnlyList<string>> EnsureCodesAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var codes = await StageEnsureCodesAsync(userId, cancellationToken);
        if (codes.Count > 0)
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        return codes;
    }

    public async Task<IReadOnlyList<string>> StageEnsureCodesAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var existing = await dbContext.UserBackupCodeSets
            .SingleOrDefaultAsync(s => s.UserId == userId, cancellationToken);
        if (existing is not null && dbContext.Entry(existing).State == EntityState.Deleted)
        {
            existing = null;
        }

        if (existing is not null && existing.RemainingCount > 0)
        {
            return [];
        }

        return StageMint(userId, existing, "auth.2fa.backup_codes_generated");
    }

    public async Task<IReadOnlyList<string>> RegenerateAsync(Guid userId, Func<CancellationToken, Task<bool>>? commitGate = null, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.AccountSelfService, caller, "Regenerating backup codes is refused.");
        if (!await HasConfirmedFactorAsync(userId, cancellationToken))
        {
            throw new NoConfirmedSecondFactorException();
        }

        await using var gate = await StepUpGate.PassAsync(dbContext, commitGate, cancellationToken);

        var existing = await dbContext.UserBackupCodeSets
            .SingleOrDefaultAsync(s => s.UserId == userId, cancellationToken);

        var codes = StageMint(userId, existing, "auth.2fa.backup_codes_regenerated");
        await dbContext.SaveChangesAsync(cancellationToken);
        await gate.CommitAsync(cancellationToken);
        return codes;
    }

    private string[] StageMint(Guid userId, UserBackupCodeSet? existing, string auditAction)
    {
        var rawCodes = GenerateBackupCodes();
        var entries = rawCodes.Select(code =>
        {
            var salt = new byte[BackupCodeSaltBytes];
            RandomNumberGenerator.Fill(salt);
            var hash = HashBackupCode(code, salt, argon2MemoryKiB, argon2Iterations);
            return new BackupCodeEntry(
                Hash: Convert.ToBase64String(hash),
                Salt: Convert.ToBase64String(salt));
        }).ToList();

        var now = systemClock.UtcNow;

        if (existing is not null)
        {
            dbContext.UserBackupCodeSets.Remove(existing);
        }

        dbContext.UserBackupCodeSets.Add(
            UserBackupCodeSet.Create(Guid.NewGuid(), userId, entries, now));
        dbContext.AuditEntries.Add(AuditWriter.Entity(
            new AppAuditEntry(userId, auditAction, "User", userId,
                new { count = entries.Count }),
            now));

        return rawCodes;
    }

    public async Task<bool> HasConfirmedFactorAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var totpConfirmed = await dbContext.UserTotpEnrollments
            .AnyAsync(e => e.UserId == userId && e.ConfirmedAtUtc != null, cancellationToken);
        if (totpConfirmed)
        {
            return true;
        }

        return await dbContext.UserWebAuthnCredentials
            .AnyAsync(c => c.UserId == userId && c.RevokedAtUtc == null, cancellationToken);
    }

    public async Task<int> GetRemainingCountAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var set = await dbContext.UserBackupCodeSets
            .SingleOrDefaultAsync(s => s.UserId == userId, cancellationToken);
        return set?.RemainingCount ?? 0;
    }

    public async Task<bool> HasUnusedCodesAsync(Guid userId, CancellationToken cancellationToken = default)
        => await GetRemainingCountAsync(userId, cancellationToken) > 0;

    public async Task<bool> TryConsumeAsync(Guid userId, string rawCode, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawCode))
        {
            return false;
        }

        var normalized = rawCode.Trim().ToUpperInvariant();

        for (var attempt = 0; ; attempt++)
        {
            var set = await dbContext.UserBackupCodeSets
                .SingleOrDefaultAsync(s => s.UserId == userId, cancellationToken);
            if (set is null)
            {
                return false;
            }

            var matched = FindMatch(set, normalized);
            if (matched is null)
            {
                return false;
            }

            set.Consume(matched.Hash);
            try
            {
                await dbContext.SaveChangesAsync(cancellationToken);
                return true;
            }
            catch (DbUpdateConcurrencyException ex)
                when (attempt < MaxConsumeAttempts - 1 && DatabaseContention.IsLostOptimisticRace(ex))
            {
                foreach (var entry in ex.Entries)
                {
                    entry.State = EntityState.Detached;
                }
            }
        }
    }

    private const int MaxConsumeAttempts = 5;

    private BackupCodeEntry? FindMatch(UserBackupCodeSet set, string normalized)
    {
        foreach (var entry in set.GetCodes())
        {
            var salt = Convert.FromBase64String(entry.Salt);
            var candidateHash = HashBackupCode(normalized, salt, argon2MemoryKiB, argon2Iterations);
            var storedHash = Convert.FromBase64String(entry.Hash);

            if (CryptographicOperations.FixedTimeEquals(candidateHash, storedHash))
            {
                return entry;
            }
        }

        return null;
    }

    public async Task<bool> PruneIfNoFactorsRemainAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        if (!await StagePruneIfNoFactorsRemainAsync(userId, cancellationToken))
        {
            return false;
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<bool> StagePruneIfNoFactorsRemainAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var set = await dbContext.UserBackupCodeSets
            .SingleOrDefaultAsync(s => s.UserId == userId, cancellationToken);
        if (set is null || dbContext.Entry(set).State == EntityState.Deleted)
        {
            return false;
        }

        if (await HasFactorAfterPendingChangesAsync(userId, cancellationToken))
        {
            return false;
        }

        dbContext.UserBackupCodeSets.Remove(set);
        dbContext.AuditEntries.Add(AuditWriter.Entity(
            new AppAuditEntry(userId, "auth.2fa.backup_codes_cleared", "User", userId,
                new { reason = "no_factors_remain" }),
            systemClock.UtcNow));

        return true;
    }

    private async Task<bool> HasFactorAfterPendingChangesAsync(Guid userId, CancellationToken cancellationToken)
    {
        var confirmedTotp = await dbContext.UserTotpEnrollments
            .Where(e => e.UserId == userId && e.ConfirmedAtUtc != null)
            .ToListAsync(cancellationToken);
        if (confirmedTotp.Any(e => dbContext.Entry(e).State != EntityState.Deleted))
        {
            return true;
        }

        var activeWebAuthn = await dbContext.UserWebAuthnCredentials
            .Where(c => c.UserId == userId && c.RevokedAtUtc == null)
            .ToListAsync(cancellationToken);
        return activeWebAuthn.Any(c => c.RevokedAtUtc == null && dbContext.Entry(c).State != EntityState.Deleted);
    }

    internal static string[] GenerateBackupCodes()
    {
        var codes = new string[BackupCodeCount];
        var alphabetLength = BackupCodeAlphabet.Length;

        for (var i = 0; i < BackupCodeCount; i++)
        {
            var randomBytes = new byte[BackupCodeBodyLength];
            RandomNumberGenerator.Fill(randomBytes);

            var body = new char[BackupCodeBodyLength];
            for (var j = 0; j < BackupCodeBodyLength; j++)
            {
                body[j] = BackupCodeAlphabet[randomBytes[j] % alphabetLength];
            }

            codes[i] = $"{new string(body[..5])}-{new string(body[5..])}";
        }

        return codes;
    }

    internal static byte[] HashBackupCode(string code, byte[] salt)
        => HashBackupCode(code, salt, Argon2MemoryKiB, Argon2Iterations);

    private static byte[] HashBackupCode(string code, byte[] salt, int memoryKiB, int iterations)
    {
        var normalized = code.Replace("-", "", StringComparison.Ordinal).ToUpperInvariant();
        var codeBytes = Encoding.UTF8.GetBytes(normalized);

        using var argon2 = new Argon2id(codeBytes)
        {
            Salt = salt,
            MemorySize = memoryKiB,
            Iterations = iterations,
            DegreeOfParallelism = Argon2Parallelism
        };

        return argon2.GetBytes(Argon2HashLength);
    }
}
