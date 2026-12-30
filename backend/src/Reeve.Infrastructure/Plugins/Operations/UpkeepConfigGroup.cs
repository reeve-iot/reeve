using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Generations;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration.Live;

namespace Reeve.Infrastructure.Plugins.Operations;

public sealed record UpkeepState(
    bool OperationsOpen,
    bool GrantsStaged,
    IReadOnlyList<PluginUpdateEnded> EndedUpdates,
    bool OnboardingOpen,
    TrustedKeysConfig TrustedKeys);

public static class UpkeepConfigGroup
{
    public static IServiceCollection AddUpkeepConfigGroup(this IServiceCollection services) =>
        services.AddConfigSnapshot<UpkeepState, UpkeepState>(ConfigGroup.Upkeep, LoadAsync, (stored, _) => stored);

    internal static async Task<UpkeepState> LoadAsync(ConfigurationRead read, CancellationToken cancellationToken)
    {
        var since = read.Time.GetUtcNow() - StagedUpdateGrant.UnobservedRolloutLimit;
        var operationsOpen = await read.Db.PluginOperations
            .AnyAsync(operation => operation.FinishedUtc == null, cancellationToken).ConfigureAwait(false);
        var grantsStaged = await read.Db.PluginGrants
            .AnyAsync(grant => grant.UpdateRestorePointJson != null, cancellationToken).ConfigureAwait(false);
        var ended = await read.Workloads.WorkloadUpdateIntents
            .Where(intent => intent.CompletedAtUtc != null && intent.CompletedAtUtc > since)
            .OrderBy(intent => intent.Id)
            .Select(intent => new PluginUpdateEnded(intent.GroupInstanceId, intent.CompletedAtUtc!.Value))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var onboardingOpen = await read.Db.OnboardingSessions
            .AnyAsync(
                session => session.Status == OnboardingSessionStatus.Pending || session.Status == OnboardingSessionStatus.Commissioning,
                cancellationToken)
            .ConfigureAwait(false);
        var trustedKeys = await TrustedKeysConfigLoader.LoadAsync(read.Db, cancellationToken).ConfigureAwait(false);
        return new UpkeepState(operationsOpen, grantsStaged, ended, onboardingOpen, trustedKeys);
    }
}
