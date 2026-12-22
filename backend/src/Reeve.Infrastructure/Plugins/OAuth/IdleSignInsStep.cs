using Microsoft.EntityFrameworkCore;
using Reeve.Application.Common;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins.OAuth;

public sealed class IdleSignInsStep(ReeveDbContext dbContext, IBackendCluster cluster, TimeProvider time) : IMaintenanceStep
{
    private static readonly TimeSpan IdleAfter = TimeSpan.FromDays(7);

    public async Task<StepOutcome> RunAsync(CancellationToken stop)
    {
        var idleSince = time.GetUtcNow() - IdleAfter;
        var idle = await (
            from token in dbContext.OAuthClientTokens
            join instance in dbContext.PluginInstances on token.PluginInstanceId equals instance.Id
            where instance.IsEnabled && token.RefreshTokenEncrypted != null && token.UpdatedAtUtc < idleSince
            orderby token.UpdatedAtUtc
            select new { instance.Id, instance.DisplayName })
            .ToListAsync(stop).ConfigureAwait(false);

        var (renewed, unreachable, signInRequired, notRunning) = (0, 0, 0, 0);
        var failures = new List<Exception>();
        foreach (var plugin in idle)
        {
            try
            {
                switch (await cluster.Grains.GetGrain<IPluginOAuthGrain>(plugin.Id).EnsureFreshAsync(force: true).WaitAsync(stop).ConfigureAwait(false))
                {
                    case OAuthFreshness.Fresh:
                        renewed++;
                        break;
                    case OAuthFreshness.ProviderUnreachable:
                        unreachable++;
                        break;
                    case OAuthFreshness.SignInRequired:
                        signInRequired++;
                        break;
                    case OAuthFreshness.InstanceNotRunning:
                        notRunning++;
                        break;
                    case OAuthFreshness.Refused refused:
                        throw new InvalidOperationException($"the provider refused to renew the sign-in: {refused.Reason}");
                }
            }
            catch (Exception failure) when (!stop.IsCancellationRequested)
            {
                failures.Add(new InvalidOperationException(
                    LogValue.Safe($"{plugin.DisplayName} ({plugin.Id}): {failure.Message}"), failure));
            }
        }

        if (failures.Count > 0)
        {
            throw new AggregateException($"The idle sign-in of {failures.Count} plugin instance(s) could not be renewed.", failures);
        }

        return new StepOutcome.Done(idle.Count == 0
            ? null
            : $"Idle plugin sign-ins: {renewed} renewed, {unreachable} with an unreachable provider, "
                + $"{signInRequired} in need of a new sign-in, {notRunning} of a plugin that is not running.");
    }
}
