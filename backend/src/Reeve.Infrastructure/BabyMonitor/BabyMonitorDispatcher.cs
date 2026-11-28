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
        AsyncServiceScope? scope = null;
        try
        {
            var verdicts = new Dictionary<Guid, bool>();
            var revokedSent = new HashSet<Guid>();
            var accessUnavailable = false;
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
                    if (deliveryToken.IsCancellationRequested) { Abandon(profile.Id); return; }
                    if (!endedForRemovedCamera)
                    {
                        var known = verdicts.TryGetValue(userId, out var allowed);
                        if (!known && accessUnavailable) allowed = true;
                        else if (!known)
                        {
                            scope ??= scopes.CreateAsyncScope();
                            using var timeout = new CancellationTokenSource(CheckTimeout, time);
                            using var checkBudget = CancellationTokenSource.CreateLinkedTokenSource(deliveryToken, timeout.Token);
                            Task<bool>? check = null;
                            try
                            {
                                check = IsAllowedAsync(scope.Value.ServiceProvider.GetRequiredService<IBabyMonitorUseAccess>(), userId, profile, checkBudget.Token);
                                allowed = await check.WaitAsync(checkBudget.Token);
                            }
                            catch (Exception) when (deliveryToken.IsCancellationRequested) { Abandon(profile.Id); return; }
                            catch (Exception ex)
                            {
                                accessUnavailable = timeout.IsCancellationRequested;
                                logger.LogWarning(ex, "Baby monitor access check failed for recipient {UserId}; delivering the message.", userId);
                                allowed = true;
                            }
                            finally
                            {
                                if (check is { IsCompleted: false }) { _ = DisposeAfterAsync(check, scope.Value); scope = null; }
                            }
                            verdicts[userId] = allowed;
                        }
                        if (profile.CameraDeviceId is null) continue;
                        if (deliveryToken.IsCancellationRequested) { Abandon(profile.Id); return; }
                        if (!allowed)
                        {
                            if (revokedSent.Add(userId))
                            {
                                var revoked = new BabyMonitorMessage(profile.Id, BabyMonitorMessageKinds.Revoked, item.Message.SentAtUtc)
                                {
                                    ProfileName = profile.Name, Reason = BabyMonitorReasons.Access
                                };
                                if (!await TrySendAsync(userId, revoked, deliveryToken)) { Abandon(profile.Id); return; }
                                if (!await TryDeleteSessionsAsync(profile.Id, userId, sessions, deliveryToken)) { Abandon(profile.Id); return; }
                            }
                            continue;
                        }
                    }
                    if (!await TrySendAsync(userId, item.Message, deliveryToken)) { Abandon(profile.Id); return; }
                }
            }
        }
        finally
        {
            if (scope is { } open) await open.DisposeAsync();
        }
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
