using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Onboarding;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Onboarding;

public sealed class OnboardingSessionOptions
{
    public const string SectionName = "Onboarding:Session";

    public int PendingIdleTtlMinutes { get; set; } = 24 * 60;

    public int AdapterTimeoutMinutes { get; set; } = 5;

    public int CommissioningHardDeadlineMinutes { get; set; } = 30;

    public int CorrelationWaitMinutes { get; set; } = 15;

    public int TerminalRetentionMinutes { get; set; } = 7 * 24 * 60;

    public int SweepIntervalSeconds { get; set; } = 60;
}

public sealed class OnboardingSessionStore : IOnboardingSessionStore
{
    private const int ReclaimConcurrencyAttempts = 3;

    private readonly ReeveDbContext _db;
    private readonly ISystemClock _clock;
    private readonly OnboardingSessionOptions _options;

    public OnboardingSessionStore(
        ReeveDbContext db,
        ISystemClock clock,
        IOptions<OnboardingSessionOptions> options)
    {
        _db = db;
        _clock = clock;
        _options = options.Value;
    }

    public async Task<OnboardingSession> CreateAsync(
        Guid principalId,
        string kind,
        Guid pluginInstanceId,
        CancellationToken cancellationToken = default)
    {
        var session = OnboardingSession.Create(
            NewSessionId(), principalId, kind, pluginInstanceId, _clock.UtcNow);

        _db.OnboardingSessions.Add(session);
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return session;
    }

    public Task<OnboardingSession?> GetAsync(string sessionId, Guid principalId, CancellationToken cancellationToken = default)
        => _db.OnboardingSessions
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == sessionId && s.PrincipalId == principalId, cancellationToken);

    public Task<OnboardingSession?> GetForSystemAsync(string sessionId, CancellationToken cancellationToken = default)
        => _db.OnboardingSessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken);

    public async Task BeginCommissioningAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        var session = await RequireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        session.BeginCommissioning(_clock.UtcNow);
        await SaveMutationAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ReopenForRetryAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        var session = await RequireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        session.ReopenForRetry(_clock.UtcNow);
        await SaveMutationAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task CancelAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        var session = await RequireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        session.Cancel(_clock.UtcNow);
        await SaveMutationAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task TouchAsync(string sessionId, Guid principalId, CancellationToken cancellationToken = default)
    {
        var session = await _db.OnboardingSessions
            .FirstOrDefaultAsync(s => s.Id == sessionId && s.PrincipalId == principalId, cancellationToken)
            .ConfigureAwait(false);
        if (session is null)
        {
            return;
        }

        session.Touch(_clock.UtcNow);
        if (_db.Entry(session).State != EntityState.Modified)
        {
            return;
        }

        try
        {
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException race) when (DatabaseContention.IsLostOptimisticRace(race))
        {
            _db.ChangeTracker.Clear();
        }
    }

    public async Task RecordCommissionedNodeAsync(string sessionId, string nodeId, CancellationToken cancellationToken = default)
    {
        var session = await RequireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        session.RecordCommissionedNode(nodeId, _clock.UtcNow);
        await SaveMutationAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ReclaimForCommissionedNodeAsync(string sessionId, string nodeId, CancellationToken cancellationToken = default)
    {
        for (var attempt = 1; ; attempt++)
        {
            var session = await RequireAsync(sessionId, cancellationToken).ConfigureAwait(false);
            session.ReclaimForCommissionedNode(nodeId, _clock.UtcNow);
            try
            {
                await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (DbUpdateConcurrencyException race)
                when (attempt < ReclaimConcurrencyAttempts && DatabaseContention.IsLostOptimisticRace(race))
            {
                _db.ChangeTracker.Clear();
            }
            catch (DbUpdateConcurrencyException race) when (DatabaseContention.IsLostOptimisticRace(race))
            {
                _db.ChangeTracker.Clear();
                throw;
            }
        }
    }

    public async Task SucceedAsync(string sessionId, string deviceRef, CancellationToken cancellationToken = default)
    {
        var session = await RequireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        session.Succeed(deviceRef, _clock.UtcNow);
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<OnboardingSession?> FindCommissionedForDeviceAsync(
        Guid pluginInstanceId, string deviceExternalId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(deviceExternalId))
        {
            return null;
        }

        var externalId = deviceExternalId.Trim();
        var candidates = await _db.OnboardingSessions
            .Where(s => s.Status == OnboardingSessionStatus.Commissioning
                        && s.PluginInstanceId == pluginInstanceId
                        && s.NodeId != null)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return candidates
            .Where(s => NodeIdBoundary.Matches(externalId, s.NodeId!))
            .OrderByDescending(s => s.NodeCommissionedAtUtc)
            .FirstOrDefault();
    }

    public async Task FailAsync(string sessionId, OnboardingFailureKind kind, string reason, CancellationToken cancellationToken = default)
    {
        var session = await RequireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        session.Fail(kind, reason, _clock.UtcNow);
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task EscalateRetryableFailureToTerminalAsync(
        string sessionId, string reason, CancellationToken cancellationToken = default)
    {
        var session = await RequireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        session.EscalateRetryableFailureToTerminal(reason, _clock.UtcNow);
        if (_db.Entry(session).State != EntityState.Modified)
        {
            return;
        }

        try
        {
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException race) when (DatabaseContention.IsLostOptimisticRace(race))
        {
            _db.ChangeTracker.Clear();
        }
    }

    public async Task<bool> FailIfPendingAsync(
        string sessionId, OnboardingFailureKind kind, string reason, CancellationToken cancellationToken = default)
    {
        var session = await RequireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (session.Status != OnboardingSessionStatus.Pending)
        {
            return false;
        }

        session.Fail(kind, reason, _clock.UtcNow);
        try
        {
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateConcurrencyException race) when (DatabaseContention.IsLostOptimisticRace(race))
        {
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    public async Task<int> ExpireIdlePendingAsync(CancellationToken cancellationToken = default)
    {
        var now = _clock.UtcNow;
        var cutoff = now - TimeSpan.FromMinutes(_options.PendingIdleTtlMinutes);
        var stale = await _db.OnboardingSessions
            .Where(s => s.Status == OnboardingSessionStatus.Pending && s.LastActivityAtUtc < cutoff)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var session in stale)
        {
            session.Fail(OnboardingFailureKind.Terminal,
                "Onboarding abandoned: the pending session was idle past its TTL.", now);
        }

        return await SaveSweepAsync(stale.Count, cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> TimeOutStuckCommissioningAsync(CancellationToken cancellationToken = default)
    {
        var now = _clock.UtcNow;
        var softCutoff = now - TimeSpan.FromMinutes(_options.AdapterTimeoutMinutes);
        var hardCutoff = now - TimeSpan.FromMinutes(_options.CommissioningHardDeadlineMinutes);
        var stuck = await _db.OnboardingSessions
            .Where(s => s.Status == OnboardingSessionStatus.Commissioning
                        && s.NodeCommissionedAtUtc == null
                        && s.CommissioningStartedAtUtc != null
                        && s.CommissioningStartedAtUtc < softCutoff)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var session in stuck)
        {
            var terminal = session.CommissioningStartedAtUtc <= hardCutoff;
            session.Fail(
                terminal ? OnboardingFailureKind.Terminal : OnboardingFailureKind.Retryable,
                terminal
                    ? "Onboarding failed: commissioning exceeded the hard deadline without a commissioned node."
                    : "Onboarding timed out: the adapter did not report a commissioned node in time.",
                now);
        }

        return await SaveSweepAsync(stuck.Count, cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> TimeOutUncorrelatedCommissioningAsync(CancellationToken cancellationToken = default)
    {
        var now = _clock.UtcNow;
        var cutoff = now - TimeSpan.FromMinutes(_options.CorrelationWaitMinutes);
        var uncorrelated = await _db.OnboardingSessions
            .Where(s => s.Status == OnboardingSessionStatus.Commissioning
                        && s.NodeCommissionedAtUtc != null
                        && s.NodeCommissionedAtUtc < cutoff)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var session in uncorrelated)
        {
            session.Fail(OnboardingFailureKind.Terminal,
                "Onboarding failed: the commissioned node was never correlated to a device within the correlation window.",
                now);
        }

        return await SaveSweepAsync(uncorrelated.Count, cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> PurgeTerminalAsync(CancellationToken cancellationToken = default)
    {
        var cutoff = _clock.UtcNow - TimeSpan.FromMinutes(_options.TerminalRetentionMinutes);
        var expired = await _db.OnboardingSessions
            .Where(s => s.CompletedAtUtc != null
                        && s.CompletedAtUtc < cutoff
                        && (s.Status == OnboardingSessionStatus.Succeeded
                            || s.Status == OnboardingSessionStatus.Failed
                            || s.Status == OnboardingSessionStatus.Cancelled))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (expired.Count > 0)
        {
            _db.OnboardingSessions.RemoveRange(expired);
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return expired.Count;
    }

    private async Task<int> SaveSweepAsync(int transitioned, CancellationToken cancellationToken)
    {
        if (transitioned == 0)
        {
            return 0;
        }

        try
        {
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return transitioned;
        }
        catch (DbUpdateConcurrencyException race) when (DatabaseContention.IsLostOptimisticRace(race))
        {
            _db.ChangeTracker.Clear();
            return 0;
        }
    }

    private async Task SaveMutationAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException race) when (DatabaseContention.IsLostOptimisticRace(race))
        {
            _db.ChangeTracker.Clear();
            throw;
        }
    }

    private async Task<OnboardingSession> RequireAsync(string sessionId, CancellationToken cancellationToken)
    {
        var session = await _db.OnboardingSessions
            .FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken)
            .ConfigureAwait(false);
        return session ?? throw new InvalidOperationException($"Onboarding session '{sessionId}' was not found.");
    }

    private static string NewSessionId()
    {
        var bytes = new byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }
}
