using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Configuration;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Entities;
using Reeve.EntityFrameworkCore.AdvisoryLocks;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Providers;

namespace Reeve.Infrastructure.Workloads;

public class WorkloadTokenService(
    ReeveDbContext dbContext,
    IWorkloadClock systemClock,
    IAuditWriter auditWriter,
    IWorkloadSessionTerminator sessionTerminator,
    IWorkloadInstanceRepository instanceRepository,
    IWorkloadProviderRegistry providerRegistry,
    IWorkloadReconcileNudge reconcileNudge,
    ILogger<WorkloadTokenService> logger,
    IDeploymentCapabilities capabilities) : IWorkloadTokenService
{
    private const int RawTokenByteLength = 32;

    public const string TokenPrefix = "rwt_";

    private const string AuditEntityType = "workload-token";

    private readonly ReeveDbContext dbContext = dbContext;
    private readonly IWorkloadClock systemClock = systemClock;
    private readonly IAuditWriter auditWriter = auditWriter;
    private readonly IWorkloadSessionTerminator sessionTerminator = sessionTerminator;
    private readonly IWorkloadInstanceRepository instanceRepository = instanceRepository;
    private readonly IWorkloadProviderRegistry providerRegistry = providerRegistry;
    private readonly IWorkloadReconcileNudge reconcileNudge = reconcileNudge;
    private readonly ILogger<WorkloadTokenService> logger = logger;

    public async Task<WorkloadTokenMintResult> MintAsync(
        Guid instanceId,
        DateTimeOffset? expiresAtUtc = null,
        CancellationToken cancellationToken = default)
    {
        if (instanceId == Guid.Empty)
        {
            throw new ArgumentException("Workload instance id is required.", nameof(instanceId));
        }

        var now = systemClock.UtcNow;
        if (expiresAtUtc.HasValue && expiresAtUtc.Value <= now)
        {
            throw new ArgumentException("ExpiresAtUtc must be in the future.", nameof(expiresAtUtc));
        }

        var (entity, rawToken) = await RunUnderRotateLockAsync(
            instanceId,
            ct => MintCoreAsync(instanceId, expiresAtUtc, now, ct),
            cancellationToken);

        await WriteAuditAsync("workloads.token.minted", instanceId, entity.Id, new { instanceId, tokenId = entity.Id }, actorUserId: null, cancellationToken);

        return new WorkloadTokenMintResult(rawToken, ToInfo(entity, now));
    }

    private async Task<(WorkloadToken Entity, string RawToken)> MintCoreAsync(
        Guid instanceId,
        DateTimeOffset? expiresAtUtc,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var entity = MintInternal(instanceId, expiresAtUtc, now, out var rawToken);
        dbContext.WorkloadTokens.Add(entity);
        await dbContext.SaveChangesAsync(cancellationToken);
        return (entity, rawToken);
    }

    public async Task<WorkloadTokenInfo> EnsureSeededTokenAsync(
        Guid instanceId,
        string rawToken,
        CancellationToken cancellationToken = default)
    {
        if (instanceId == Guid.Empty)
        {
            throw new ArgumentException("Workload instance id is required.", nameof(instanceId));
        }

        if (!TryComputeHash(rawToken, out var hash))
        {
            throw new ArgumentException(
                "The seeded workload token is malformed (expected a 'rwt_'-prefixed 256-bit URL-safe token).",
                nameof(rawToken));
        }

        var now = systemClock.UtcNow;

        var (entity, wasSeeded) = await RunUnderRotateLockAsync(
            instanceId,
            ct => SeedCoreAsync(instanceId, hash, now, ct),
            cancellationToken);

        if (wasSeeded)
        {
            await WriteAuditAsync(
                "workloads.token.seeded",
                instanceId,
                entity.Id,
                new { instanceId, tokenId = entity.Id, prefix = entity.Prefix },
                actorUserId: null,
                cancellationToken);
        }

        return ToInfo(entity, now);
    }

    private async Task<(WorkloadToken Entity, bool WasSeeded)> SeedCoreAsync(
        Guid instanceId,
        string hash,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var known = await dbContext.WorkloadTokens.FirstOrDefaultAsync(t => t.TokenHash == hash, cancellationToken);
        if (known is not null)
        {
            if (known.InstanceId == instanceId && known.IsActive(now))
            {
                return (known, WasSeeded: false);
            }
            throw new WorkloadSeedTokenRetiredException(instanceId, known.Prefix);
        }

        var active = await LoadActiveTokensAsync(instanceId, cancellationToken);
        RevokeActiveTokens(active, now);

        var prefix = TokenPrefix + hash[..4];
        var entity = WorkloadToken.Create(
            id: Guid.NewGuid(),
            instanceId: instanceId,
            tokenHash: hash,
            prefix: prefix,
            createdAtUtc: now,
            expiresAtUtc: null);
        dbContext.WorkloadTokens.Add(entity);

        await dbContext.SaveChangesAsync(cancellationToken);
        return (entity, WasSeeded: true);
    }

    public async Task<WorkloadTokenInfo?> ResolveAsync(string? rawToken, CancellationToken cancellationToken = default)
    {
        try
        {
            return await ResolveStrictAsync(rawToken, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Workload token resolution failed to query the store; treating as unresolved.");
            return null;
        }
    }

    public async Task<WorkloadTokenInfo?> ResolveStrictAsync(string? rawToken, CancellationToken cancellationToken = default)
    {
        if (!TryComputeHash(rawToken, out var hash))
        {
            return null;
        }

        var token = await dbContext.WorkloadTokens
            .AsNoTracking()
            .SingleOrDefaultAsync(t => t.TokenHash == hash, cancellationToken);
        if (token is null)
        {
            return null;
        }

        var now = systemClock.UtcNow;
        return token.IsActive(now) ? ToInfo(token, now) : null;
    }

    public async Task<WorkloadTokenMintResult> RotateAsync(
        Guid instanceId,
        Guid? actorUserId = null,
        DateTimeOffset? expiresAtUtc = null,
        CancellationToken cancellationToken = default,
        CapabilityCaller caller = CapabilityCaller.Actor)
    {
        capabilities.Ensure(CapabilitySwitches.WorkloadOperations, caller, "Rotating a workload token is refused.");
        if (instanceId == Guid.Empty)
        {
            throw new ArgumentException("Workload instance id is required.", nameof(instanceId));
        }

        var now = systemClock.UtcNow;
        if (expiresAtUtc.HasValue && expiresAtUtc.Value <= now)
        {
            throw new ArgumentException("ExpiresAtUtc must be in the future.", nameof(expiresAtUtc));
        }

        var (entity, revokedIds, rawToken) = await RunUnderRotateLockAsync(
            instanceId,
            ct => RevokeAllAndMintAsync(instanceId, expiresAtUtc, now, ct),
            cancellationToken);

        await WriteAuditAsync(
            "workloads.token.rotated",
            instanceId,
            entity.Id,
            new { instanceId, newTokenId = entity.Id, revokedTokenIds = revokedIds, revokedCount = revokedIds.Count },
            actorUserId,
            CancellationToken.None);

        try
        {
            await MarkForCredentialReapplyAsync(instanceId);
        }
        finally
        {
            await ForceCloseSessionAsync(instanceId, "token rotated", CancellationToken.None);
        }

        return new WorkloadTokenMintResult(rawToken, ToInfo(entity, now));
    }

    private async Task MarkForCredentialReapplyAsync(Guid instanceId)
    {
        var marked = false;
        await WorkloadInstanceWriteRetry.ExecuteAsync(
            instanceRepository,
            [instanceId],
            async () =>
            {
                var instance = await instanceRepository.ReloadAsync(instanceId, CancellationToken.None);
                if (instance?.Provider is not { } provider || !providerRegistry.Describe(provider).Materializes)
                {
                    return true;
                }

                instance.SetAppliedSpecHash(null, systemClock.UtcNow);
                await instanceRepository.UpdateAsync(instance, CancellationToken.None);
                marked = true;
                return true;
            },
            CancellationToken.None);
        if (!marked)
        {
            return;
        }

        try
        {
            await reconcileNudge.NudgeInstanceAsync(instanceId, "workload-token-rotated", CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to nudge a reconcile of workload instance {InstanceId} after a token rotation.", instanceId);
        }
    }

    private async Task<(WorkloadToken Entity, List<Guid> RevokedIds, string RawToken)> RevokeAllAndMintAsync(
        Guid instanceId,
        DateTimeOffset? expiresAtUtc,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var revokedIds = RevokeActiveTokens(await LoadActiveTokensAsync(instanceId, cancellationToken), now);

        var entity = MintInternal(instanceId, expiresAtUtc, now, out var rawToken);
        dbContext.WorkloadTokens.Add(entity);

        await dbContext.SaveChangesAsync(cancellationToken);
        return (entity, revokedIds, rawToken);
    }

    public async Task<WorkloadTokenRevocationResult> RevokeAllForInstanceAsync(
        Guid instanceId,
        Guid? actorUserId = null,
        CancellationToken cancellationToken = default,
        CapabilityCaller caller = CapabilityCaller.Actor)
    {
        capabilities.Ensure(CapabilitySwitches.WorkloadOperations, caller, "Revoking workload tokens is refused.");
        if (instanceId == Guid.Empty)
        {
            return WorkloadTokenRevocationResult.Empty(instanceId);
        }

        var now = systemClock.UtcNow;

        var revokedIds = await RunUnderRotateLockAsync(
            instanceId,
            ct => RevokeAllCoreAsync(instanceId, now, ct),
            cancellationToken);

        if (revokedIds.Count > 0)
        {
            await WriteAuditAsync(
                "workloads.token.revoked",
                instanceId,
                null,
                new { instanceId, revokedTokenIds = revokedIds, revokedCount = revokedIds.Count, scope = "instance" },
                actorUserId,
                cancellationToken);
        }

        await ForceCloseSessionAsync(instanceId, "token revoked", cancellationToken);

        return new WorkloadTokenRevocationResult(instanceId, revokedIds);
    }

    private async Task<List<Guid>> RevokeAllCoreAsync(Guid instanceId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var revokedIds = RevokeActiveTokens(await LoadActiveTokensAsync(instanceId, cancellationToken), now);
        if (revokedIds.Count > 0)
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        return revokedIds;
    }

    public async Task<WorkloadTokenRevocationResult> RevokeAsync(
        Guid instanceId,
        Guid tokenId,
        Guid? actorUserId = null,
        CancellationToken cancellationToken = default,
        CapabilityCaller caller = CapabilityCaller.Actor)
    {
        capabilities.Ensure(CapabilitySwitches.WorkloadOperations, caller, "Revoking a workload token is refused.");
        if (instanceId == Guid.Empty || tokenId == Guid.Empty)
        {
            return WorkloadTokenRevocationResult.Empty(instanceId);
        }

        var token = await dbContext.WorkloadTokens
            .SingleOrDefaultAsync(t => t.Id == tokenId && t.InstanceId == instanceId, cancellationToken);

        if (token is null)
        {
            return WorkloadTokenRevocationResult.Empty(instanceId);
        }

        var revokedIds = Array.Empty<Guid>();
        if (token.RevokedAtUtc is null)
        {
            token.Revoke(systemClock.UtcNow);
            await dbContext.SaveChangesAsync(cancellationToken);

            revokedIds = new[] { token.Id };
            await WriteAuditAsync(
                "workloads.token.revoked",
                instanceId,
                token.Id,
                new { instanceId, revokedTokenIds = revokedIds, revokedCount = 1, scope = "single" },
                actorUserId,
                cancellationToken);
        }

        await ForceCloseSessionAsync(instanceId, "token revoked", cancellationToken);

        return new WorkloadTokenRevocationResult(instanceId, revokedIds);
    }

    public async Task<IReadOnlyList<WorkloadTokenInfo>> ListForInstanceAsync(
        Guid instanceId,
        CancellationToken cancellationToken = default)
    {
        var now = systemClock.UtcNow;
        var tokens = await dbContext.WorkloadTokens
            .AsNoTracking()
            .Where(t => t.InstanceId == instanceId)
            .OrderByDescending(t => t.CreatedAtUtc)
            .ToListAsync(cancellationToken);

        return tokens.Select(t => ToInfo(t, now)).ToList();
    }

    public async Task<IReadOnlyList<WorkloadTokenInfo>> GetNearExpiryAsync(
        DateTimeOffset utcNow,
        TimeSpan window,
        CancellationToken cancellationToken = default)
    {
        if (window < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(window), "Window must be non-negative.");
        }

        var threshold = utcNow + window;

        var candidates = await dbContext.WorkloadTokens
            .AsNoTracking()
            .Where(t => t.RevokedAtUtc == null
                && t.ExpiresAtUtc != null
                && t.ExpiresAtUtc > utcNow
                && t.ExpiresAtUtc <= threshold)
            .OrderBy(t => t.ExpiresAtUtc)
            .ToListAsync(cancellationToken);

        return candidates
            .Where(t => t.IsNearExpiry(utcNow, window))
            .Select(t => ToInfo(t, utcNow))
            .ToList();
    }

    private Task<List<WorkloadToken>> LoadActiveTokensAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        var now = systemClock.UtcNow;
        return dbContext.WorkloadTokens
            .Where(t => t.InstanceId == instanceId
                && t.RevokedAtUtc == null
                && (t.ExpiresAtUtc == null || t.ExpiresAtUtc > now))
            .ToListAsync(cancellationToken);
    }

    private static List<Guid> RevokeActiveTokens(List<WorkloadToken> tokens, DateTimeOffset now)
    {
        var revokedIds = new List<Guid>(tokens.Count);
        foreach (var token in tokens)
        {
            token.Revoke(now);
            revokedIds.Add(token.Id);
        }

        return revokedIds;
    }

    private static WorkloadToken MintInternal(Guid instanceId, DateTimeOffset? expiresAtUtc, DateTimeOffset now, out string rawToken)
    {
        var rawTokenBody = GenerateRawTokenBody();
        rawToken = TokenPrefix + rawTokenBody;
        var hash = PersonalAccessTokenService.ComputeHash(rawToken);
        var prefix = BuildPrefix(rawTokenBody);

        return WorkloadToken.Create(
            id: Guid.NewGuid(),
            instanceId: instanceId,
            tokenHash: hash,
            prefix: prefix,
            createdAtUtc: now,
            expiresAtUtc: expiresAtUtc);
    }

    private static bool TryComputeHash(string? rawToken, out string hash)
    {
        hash = string.Empty;
        if (!PersonalAccessTokenService.TryParseRawTokenBody(rawToken, TokenPrefix, out _))
        {
            return false;
        }

        hash = PersonalAccessTokenService.ComputeHash(rawToken!);
        return true;
    }

    private static string GenerateRawTokenBody()
    {
        Span<byte> buffer = stackalloc byte[RawTokenByteLength];
        RandomNumberGenerator.Fill(buffer);
        return WebEncoders.Base64UrlEncode(buffer);
    }

    private static string BuildPrefix(string rawTokenBody)
    {
        var first = rawTokenBody.Length >= 4 ? rawTokenBody[..4] : rawTokenBody.PadRight(4, '0');
        return TokenPrefix + first;
    }

    private static WorkloadTokenInfo ToInfo(WorkloadToken token, DateTimeOffset now) => new(
        token.Id,
        token.InstanceId,
        token.Prefix,
        token.CreatedAtUtc,
        token.ExpiresAtUtc,
        token.RevokedAtUtc,
        token.IsActive(now));

    private async Task<T> RunUnderRotateLockAsync<T>(
        Guid instanceId,
        Func<CancellationToken, Task<T>> core,
        CancellationToken cancellationToken)
    {
        if (IsRelational(dbContext))
        {
            await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
            await AcquireRotateSerializationLockAsync(instanceId, cancellationToken);
            var result = await core(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return result;
        }

        await AcquireRotateSerializationLockAsync(instanceId, cancellationToken);
        return await core(cancellationToken);
    }

    protected virtual async ValueTask AcquireRotateSerializationLockAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        if (!IsRelational(dbContext))
        {
            return;
        }

        await dbContext.Database.AdvisoryXactLockAsync(RotateLockKey(instanceId), cancellationToken: cancellationToken);
    }

    internal static AdvisoryLockKey RotateLockKey(Guid instanceId) =>
        AdvisoryLockKey.FromHashedText($"workload-token-rotate:{instanceId:N}");

    private static bool IsRelational(ReeveDbContext dbContext)
        => dbContext.Database.ProviderName != "Microsoft.EntityFrameworkCore.InMemory";

    private async Task ForceCloseSessionAsync(Guid instanceId, string reason, CancellationToken cancellationToken)
    {
        try
        {
            await sessionTerminator.TerminateAsync(instanceId, reason, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to force-close the workload gateway session for instance {InstanceId} after {Reason}.", instanceId, reason);
        }
    }

    private async Task WriteAuditAsync(string action, Guid instanceId, Guid? tokenId, object metadata, Guid? actorUserId, CancellationToken cancellationToken)
    {
        try
        {
            await auditWriter.WriteAsync(
                new Reeve.Application.Auditing.AuditEntry(
                    ActorUserId: actorUserId,
                    Action: action,
                    EntityType: AuditEntityType,
                    EntityId: instanceId,
                    Metadata: metadata),
                cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to write workload-token audit entry {Action} for instance {InstanceId}.", action, instanceId);
        }
    }
}
