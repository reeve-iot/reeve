using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.BabyMonitor;
using Reeve.Contracts;

namespace Reeve.Infrastructure.BabyMonitor;

public enum BabyMonitorAudience { AllLive, SessionOwner }
public sealed record BabyMonitorOutgoing(BabyMonitorMessage Message, BabyMonitorAudience Audience, Guid? SessionId = null, Guid? UserId = null);
public interface IBabyMonitorDispatcher
{
    Task DispatchAsync(BabyMonitorProfileSnapshot profile, BabyMonitorSessionList sessions, IReadOnlyList<BabyMonitorOutgoing> outgoing, CancellationToken deliveryToken);
}
public sealed class BabyMonitorDispatcher(IServiceScopeFactory scopes, IBabyMonitorMessageSender sender, IBabyMonitorSessionStore sessionStore, TimeProvider time, ILogger<BabyMonitorDispatcher> logger) : IBabyMonitorDispatcher
{
    internal static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan DeleteTimeout = TimeSpan.FromSeconds(1);

    public async Task DispatchAsync(BabyMonitorProfileSnapshot profile, BabyMonitorSessionList sessions, IReadOnlyList<BabyMonitorOutgoing> outgoing, CancellationToken deliveryToken)
    {
        var state = new DeliveryState();
        try
        {
            foreach (var item in outgoing)
            {
                var candidates = item.Audience switch
                {
                    BabyMonitorAudience.SessionOwner => sessions.Live.Where(s => s.SessionId == item.SessionId && (item.UserId is null || s.UserId == item.UserId)),
                    _ => sessions.Live,
                };
                var endedForRemovedCamera = profile.CameraDeviceId is null
                    && item.Message.Kind == BabyMonitorMessageKinds.Ended
                    && item.Message.Reason == BabyMonitorReasons.ProfileChanged;
                foreach (var userId in candidates.Select(s => s.UserId).Distinct())
                {
                    if (!await DeliverToRecipientAsync(profile, sessions, item, userId, endedForRemovedCamera, state, deliveryToken))
                        return;
                }
            }
        }
        finally
        {
            if (state.Scope is { } open) await open.DisposeAsync();
        }
    }

    private async Task<bool> DeliverToRecipientAsync(
        BabyMonitorProfileSnapshot profile, BabyMonitorSessionList sessions, BabyMonitorOutgoing item, Guid userId,
        bool endedForRemovedCamera, DeliveryState state, CancellationToken deliveryToken)
    {
        if (deliveryToken.IsCancellationRequested) { Abandon(profile.Id); return false; }
        if (!endedForRemovedCamera)
        {
            var verdict = await ResolveVerdictAsync(profile, userId, state, deliveryToken);
            if (verdict is null) return false;
            if (profile.CameraDeviceId is null) return true;
            if (deliveryToken.IsCancellationRequested) { Abandon(profile.Id); return false; }
            if (!verdict.Value)
            {
                if (state.RevokedSent.Add(userId))
                    return await RevokeRecipientAsync(profile, sessions, item, userId, deliveryToken);
                return true;
            }
        }
        if (!await TrySendAsync(userId, item.Message, deliveryToken)) { Abandon(profile.Id); return false; }
        return true;
    }

    private async Task<bool> RevokeRecipientAsync(
        BabyMonitorProfileSnapshot profile, BabyMonitorSessionList sessions, BabyMonitorOutgoing item, Guid userId, CancellationToken deliveryToken)
    {
        var revoked = new BabyMonitorMessage(profile.Id, BabyMonitorMessageKinds.Revoked, item.Message.SentAtUtc)
        {
            ProfileName = profile.Name, Reason = BabyMonitorReasons.Access
        };
        if (!await TrySendAsync(userId, revoked, deliveryToken)) { Abandon(profile.Id); return false; }
        if (!await TryDeleteSessionsAsync(profile.Id, userId, sessions, deliveryToken)) { Abandon(profile.Id); return false; }
        return true;
    }

    private async Task<bool?> ResolveVerdictAsync(BabyMonitorProfileSnapshot profile, Guid userId, DeliveryState state, CancellationToken deliveryToken)
    {
        if (state.Verdicts.TryGetValue(userId, out var known)) return known;
        if (state.AccessUnavailable) return true;
        bool allowed;
        state.Scope ??= scopes.CreateAsyncScope();
        var scope = state.Scope.Value;
        using var timeout = new CancellationTokenSource(CheckTimeout, time);
        using var checkBudget = CancellationTokenSource.CreateLinkedTokenSource(deliveryToken, timeout.Token);
        Task<bool>? check = null;
        try
        {
            check = IsAllowedAsync(scope.ServiceProvider.GetRequiredService<IBabyMonitorUseAccess>(), userId, profile, checkBudget.Token);
            allowed = await check.WaitAsync(checkBudget.Token);
        }
        catch (Exception) when (deliveryToken.IsCancellationRequested) { Abandon(profile.Id); return null; }
        catch (Exception ex)
        {
            state.AccessUnavailable = timeout.IsCancellationRequested;
            logger.LogWarning(ex, "Baby monitor access check failed for recipient {UserId}; delivering the message.", userId);
            allowed = true;
        }
        finally
        {
            if (check is { IsCompleted: false }) { _ = DisposeAfterAsync(check, scope); state.Scope = null; }
        }
        state.Verdicts[userId] = allowed;
        return allowed;
    }

    private sealed class DeliveryState
    {
        public AsyncServiceScope? Scope { get; set; }
        public Dictionary<Guid, bool> Verdicts { get; } = new();
        public HashSet<Guid> RevokedSent { get; } = new();
        public bool AccessUnavailable { get; set; }
    }

    private static async Task<bool> IsAllowedAsync(IBabyMonitorUseAccess access, Guid userId, BabyMonitorProfileSnapshot profile, CancellationToken token)
    {
        var verdict = await access.CheckAsync(userId, profile.CameraDeviceId, profile.Members.Keys.ToArray(), token);
        if (verdict == BabyMonitorUseVerdict.NotMember) verdict = (await access.CheckAsync(userId, profile.Id, token)).Verdict;
        return verdict == BabyMonitorUseVerdict.Allowed;
    }

    private async Task<bool> TryDeleteSessionsAsync(Guid profileId, Guid userId, BabyMonitorSessionList sessions, CancellationToken deliveryToken)
    {
        using var timeout = new CancellationTokenSource(DeleteTimeout, time);
        using var deleteBudget = CancellationTokenSource.CreateLinkedTokenSource(deliveryToken, timeout.Token);
        try
        {
            foreach (var session in sessions.Live.Where(s => s.UserId == userId))
                await sessionStore.DeleteAsync(profileId, session.SessionId, deleteBudget.Token).WaitAsync(deleteBudget.Token);
        }
        catch (Exception) when (deliveryToken.IsCancellationRequested) { return false; }
        catch (Exception ex) { logger.LogWarning(ex, "Baby monitor could not delete the sessions of revoked recipient {UserId}; the phone's DELETE or next heartbeat removes them.", userId); }
        return true;
    }

    private async Task<bool> TrySendAsync(Guid userId, BabyMonitorMessage message, CancellationToken deliveryToken)
    {
        using var timeout = new CancellationTokenSource(SendTimeout, time);
        using var sendBudget = CancellationTokenSource.CreateLinkedTokenSource(deliveryToken, timeout.Token);
        try { await sender.SendAsync(userId, message, sendBudget.Token).WaitAsync(sendBudget.Token); }
        catch (Exception) when (deliveryToken.IsCancellationRequested) { return false; }
        catch (Exception ex) { logger.LogWarning(ex, "Baby monitor message delivery failed for recipient {UserId}; the phone reconciles from State.", userId); }
        return true;
    }

    private void Abandon(Guid profileId)
        => logger.LogWarning("Baby monitor delivery budget expired for profile {ProfileId}; remaining recipients abandoned, phones reconcile from State.", profileId);

    private static async Task DisposeAfterAsync(Task check, AsyncServiceScope scope)
    {
        await check.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await scope.DisposeAsync();
    }
}
