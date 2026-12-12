using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Reeve.Application.Authentication;
using Reeve.Contracts;

namespace Reeve.Infrastructure.Authentication;

internal sealed record OidcSessionRefreshTimings(TimeSpan LeaseTtl, TimeSpan IdpTimeout, TimeSpan WaitBudget, TimeSpan PollInterval)
{
    public static readonly OidcSessionRefreshTimings Default = new(
        TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(15), TimeSpan.FromMilliseconds(100));
}

internal enum OidcSessionRefreshVerdict
{
    Current,

    Ended,

    Unavailable,
}

internal readonly record struct OidcSessionRefreshOutcome(OidcSessionRefreshVerdict Verdict, StoredSession? Session)
{
    public static OidcSessionRefreshOutcome Current(StoredSession session) =>
        new(OidcSessionRefreshVerdict.Current, session);

    public static readonly OidcSessionRefreshOutcome Ended = new(OidcSessionRefreshVerdict.Ended, null);

    public static readonly OidcSessionRefreshOutcome Unavailable = new(OidcSessionRefreshVerdict.Unavailable, null);
}

internal sealed partial class OidcSessionRefresh(
    ISessionStore sessionStore,
    IOidcRefreshLease lease,
    IOidcBackchannelClient backchannel,
    ILogger logger,
    OidcSessionRefreshTimings timings)
{
    private const int RotatedTokenStoreAttempts = 2;

    public delegate Task<CurrentUserResponse> ApplyRoles(OidcExchangeResult refreshed, StoredSession session, CancellationToken cancellationToken);

    public async Task<OidcSessionRefreshOutcome> RunAsync(
        string sessionId,
        StoredSession session,
        OidcRefreshRequest request,
        ApplyRoles applyRoles,
        CancellationToken cancellationToken)
    {
        var observed = session;
        if (observed.IdpRefreshToken is null)
        {
            throw new ArgumentException("Only a session holding a refresh token is refreshed.", nameof(session));
        }

        var waited = Stopwatch.StartNew();

        while (true)
        {
            var holder = Guid.NewGuid().ToString("N");
            var takenOrFailed = await TryTakeLeaseAsync(sessionId, holder, cancellationToken);
            if (takenOrFailed is not { } taken)
            {
                return OidcSessionRefreshOutcome.Unavailable;
            }

            if (taken == OidcRefreshLeaseOutcome.Taken)
            {
                return await RefreshUnderLeaseAsync(sessionId, holder, observed, request, applyRoles, cancellationToken);
            }

            if (taken == OidcRefreshLeaseOutcome.Refused)
            {
                return OidcSessionRefreshOutcome.Unavailable;
            }

            var (read, current) = await TryReadSessionWhileWaitingAsync(sessionId, cancellationToken);
            if (!read)
            {
                return OidcSessionRefreshOutcome.Unavailable;
            }

            if (current is null || Completed(current, observed))
            {
                return Resolve(current, observed);
            }

            if (waited.Elapsed >= timings.WaitBudget)
            {
                logger.LogWarning(
                    "A peer's OIDC refresh of session {SessionFingerprint} did not finish in time.",
                    SessionIdFingerprint.Of(sessionId));
                return OidcSessionRefreshOutcome.Unavailable;
            }

            await Task.Delay(timings.PollInterval, cancellationToken);
        }
    }

    private async Task<OidcRefreshLeaseOutcome?> TryTakeLeaseAsync(string sessionId, string holder, CancellationToken cancellationToken)
    {
        try
        {
            return await lease.TryTakeAsync(sessionId, holder, timings.LeaseTtl, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await ReleaseLeaseAsync(sessionId, holder);
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception, "Taking the OIDC refresh lease of session {SessionFingerprint} failed.", SessionIdFingerprint.Of(sessionId));
            await ReleaseLeaseAsync(sessionId, holder);
            return null;
        }
    }

    private async Task<(bool Read, StoredSession? Current)> TryReadSessionWhileWaitingAsync(string sessionId, CancellationToken cancellationToken)
    {
        try
        {
            return (true, await sessionStore.GetSessionAsync(sessionId, cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception, "Reading session {SessionFingerprint} while waiting for its OIDC refresh failed.", SessionIdFingerprint.Of(sessionId));
            return (false, null);
        }
    }

    private async Task<OidcSessionRefreshOutcome> RefreshUnderLeaseAsync(
        string sessionId,
        string holder,
        StoredSession observed,
        OidcRefreshRequest request,
        ApplyRoles applyRoles,
        CancellationToken cancellationToken)
    {
        var handedOver = false;
        try
        {
            StoredSession? current;
            try
            {
                current = await sessionStore.GetSessionAsync(sessionId, CancellationToken.None);
            }
            catch (Exception exception)
            {
                logger.LogWarning(
                    exception, "Reading session {SessionFingerprint} under the OIDC refresh lease failed.", SessionIdFingerprint.Of(sessionId));
                return OidcSessionRefreshOutcome.Unavailable;
            }

            if (current is null || Completed(current, observed))
            {
                return Resolve(current, observed);
            }

            if (current.IdpRefreshToken is not { Length: > 0 } spentToken)
            {
                return Resolve(current, observed);
            }

            var spend = SpendAsync(sessionId, spentToken, request, observed);
            SpendResult spent;
            try
            {
                spent = await spend.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                handedOver = true;
                _ = spend.ContinueWith(
                    task => ReleaseAfterSpendAsync(sessionId, holder, task),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default).Unwrap();
                throw;
            }

            if (spent.Verdict is { } verdict)
            {
                return verdict;
            }

            return await ApplyRolesAndStoreAsync(sessionId, spent.Refreshed!, spent.StoredToken!, current, observed, applyRoles);
        }
        finally
        {
            if (!handedOver)
            {
                await ReleaseLeaseAsync(sessionId, holder);
            }
        }
    }

    private async Task ReleaseAfterSpendAsync(string sessionId, string holder, Task<SpendResult> spend)
    {
        if (spend.IsFaulted)
        {
            _ = spend.Exception;
        }

        await ReleaseLeaseAsync(sessionId, holder);
    }

    private async Task<SpendResult> SpendAsync(
        string sessionId,
        string spentToken,
        OidcRefreshRequest request,
        StoredSession observed)
    {
        try
        {
            OidcExchangeResult refreshed;
            string rotatedToken;
            using (var bounded = new CancellationTokenSource(timings.IdpTimeout))
            {
                var answer = await backchannel.RefreshTokensAsync(request with { RefreshToken = spentToken }, bounded.Token);
                rotatedToken = answer.RefreshToken;

                if (!await StoreRotatedTokenAsync(sessionId, spentToken, rotatedToken))
                {
                    return SpendResult.Resolved(await ResolveByRereadAsync(sessionId, observed));
                }

                refreshed = await backchannel.ValidateRefreshAsync(request with { RefreshToken = spentToken }, answer, bounded.Token);
            }

            return SpendResult.Answered(refreshed, rotatedToken);
        }
        catch (OidcRefreshTokenRejectedException exception)
        {
            return SpendResult.Resolved(await EndIfStillTheTokenAsync(sessionId, spentToken, observed, exception));
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception, "OIDC refresh of session {SessionFingerprint} failed; the session is kept.", SessionIdFingerprint.Of(sessionId));
            return SpendResult.Resolved(OidcSessionRefreshOutcome.Unavailable);
        }
    }

    private async Task<bool> StoreRotatedTokenAsync(string sessionId, string spentToken, string rotatedToken)
    {
        for (var attempt = 0; attempt < RotatedTokenStoreAttempts; attempt++)
        {
            try
            {
                if (await sessionStore.ReplaceIdpRefreshTokenAsync(sessionId, spentToken, rotatedToken, CancellationToken.None))
                {
                    return true;
                }

                return string.Equals(
                    (await sessionStore.GetSessionAsync(sessionId, CancellationToken.None))?.IdpRefreshToken, rotatedToken, StringComparison.Ordinal);
            }
            catch (Exception exception)
            {
                logger.LogWarning(
                    exception, "Storing the rotated OIDC token of session {SessionFingerprint} failed.", SessionIdFingerprint.Of(sessionId));
            }
        }

        return false;
    }

    private async Task<OidcSessionRefreshOutcome> ApplyRolesAndStoreAsync(
        string sessionId,
        OidcExchangeResult refreshed,
        string storedToken,
        StoredSession current,
        StoredSession observed,
        ApplyRoles applyRoles)
    {
        CurrentUserResponse user;
        using (var bounded = new CancellationTokenSource(timings.IdpTimeout))
        {
            try
            {
                user = await applyRoles(refreshed, current, bounded.Token);
            }
            catch (Exception exception)
            {
                logger.LogWarning(
                    exception, "The OIDC role sync of session {SessionFingerprint} failed; the rotated token is kept.", SessionIdFingerprint.Of(sessionId));
                return OidcSessionRefreshOutcome.Unavailable;
            }
        }

        try
        {
            if (!await sessionStore.WriteIdpRefreshAsync(
                    sessionId, storedToken, user, storedToken, refreshed.IdpAccessTokenExpiresAt, DateTimeOffset.UtcNow, CancellationToken.None)
                && logger.IsEnabled(LogLevel.Information))
            {
                var sessionFingerprint = SessionIdFingerprint.Of(sessionId);
                LogRefreshSuperseded(logger, sessionFingerprint);
            }
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception, "Storing the refreshed OIDC session {SessionFingerprint} failed.", SessionIdFingerprint.Of(sessionId));
        }

        return await ResolveByRereadAsync(sessionId, observed);
    }

    private async Task<OidcSessionRefreshOutcome> EndIfStillTheTokenAsync(
        string sessionId, string refreshToken, StoredSession observed, OidcRefreshTokenRejectedException refusal)
    {
        bool deleted;
        try
        {
            deleted = await sessionStore.DeleteSessionIfRefreshTokenAsync(sessionId, refreshToken, CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception, "Ending session {SessionFingerprint} after a refused OIDC refresh failed.", SessionIdFingerprint.Of(sessionId));
            return OidcSessionRefreshOutcome.Unavailable;
        }

        if (deleted)
        {
            logger.LogWarning(
                refusal, "The identity provider refused the refresh token of session {SessionFingerprint}; the session ended.", SessionIdFingerprint.Of(sessionId));
            return OidcSessionRefreshOutcome.Ended;
        }

        return await ResolveByRereadAsync(sessionId, observed);
    }

    private async Task<OidcSessionRefreshOutcome> ResolveByRereadAsync(string sessionId, StoredSession observed)
    {
        StoredSession? current;
        try
        {
            current = await sessionStore.GetSessionAsync(sessionId, CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception, "Reading session {SessionFingerprint} to settle a failed OIDC refresh write failed.", SessionIdFingerprint.Of(sessionId));
            return OidcSessionRefreshOutcome.Unavailable;
        }

        return Resolve(current, observed);
    }

    private async Task ReleaseLeaseAsync(string sessionId, string holder)
    {
        try
        {
            await lease.ReleaseAsync(sessionId, holder, CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception, "Could not release the OIDC refresh lease of session {SessionFingerprint}; it expires on its own.", SessionIdFingerprint.Of(sessionId));
        }
    }

    private static bool Completed(StoredSession current, StoredSession observed) =>
        current.LastOidcRoleSyncAt is not null && current.LastOidcRoleSyncAt != observed.LastOidcRoleSyncAt;

    private static OidcSessionRefreshOutcome Resolve(StoredSession? current, StoredSession observed) =>
        current is null
            ? OidcSessionRefreshOutcome.Ended
            : Completed(current, observed)
                ? OidcSessionRefreshOutcome.Current(current)
                : OidcSessionRefreshOutcome.Unavailable;

    private sealed record SpendResult(OidcExchangeResult? Refreshed, string? StoredToken, OidcSessionRefreshOutcome? Verdict)
    {
        public static SpendResult Answered(OidcExchangeResult refreshed, string storedToken) => new(refreshed, storedToken, null);

        public static SpendResult Resolved(OidcSessionRefreshOutcome verdict) => new(null, null, verdict);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "OIDC refresh of session {SessionFingerprint} was superseded; the stored session stands.")]
    private static partial void LogRefreshSuperseded(ILogger logger, string sessionFingerprint);
}
