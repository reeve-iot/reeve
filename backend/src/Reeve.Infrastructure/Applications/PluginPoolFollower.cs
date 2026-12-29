using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Applications;

public enum PluginPoolFollowOutcome
{
    BuildsDiffer,
    NothingToUpdate,
    Updating,
    NeedsReview,
    Started,
    Refused,
    NotLoaded,
}

public sealed partial class PluginPoolFollower(
    IBackendReplicas replicas,
    IServiceScopeFactory scopes,
    IPluginSystemUserResolver systemUsers,
    IConfigView<DeploymentState> deployments,
    ILogger<PluginPoolFollower> logger)
{
    private string? settled;

    public async Task<PluginPoolFollowOutcome> FollowAsync(CancellationToken cancellationToken)
    {
        if (replicas.Active.Any(replica => replica.Build != replicas.Self.Build))
        {
            return PluginPoolFollowOutcome.BuildsDiffer;
        }

        if (deployments.TryGet() is not { } state)
        {
            return PluginPoolFollowOutcome.NotLoaded;
        }

        var judged = Judged(state);
        if (judged == settled)
        {
            return PluginPoolFollowOutcome.NothingToUpdate;
        }

        await using var scope = scopes.CreateAsyncScope();
        var applications = scope.ServiceProvider.GetRequiredService<IWorkloadApplicationService>();
        try
        {
            var listed = await applications.ListAsync(cancellationToken).ConfigureAwait(false);
            if (listed.Any(application => application.TypeId == PluginPoolApplication.TypeId && application.UpdateIntentId is not null))
            {
                return PluginPoolFollowOutcome.Updating;
            }

            var preview = await applications.PreviewPluginPoolsUpdateAsync(cancellationToken).ConfigureAwait(false);
            if (preview is null)
            {
                settled = judged;
                return PluginPoolFollowOutcome.NothingToUpdate;
            }

            if (!preview.Automatic)
            {
                LogNeedsReview(logger, preview.FromVersion, preview.ToVersion);
                return PluginPoolFollowOutcome.NeedsReview;
            }

            var actor = await systemUsers.GetSystemUserIdAsync(cancellationToken).ConfigureAwait(false);
            var cohortId = await applications.UpdatePluginPoolsAsync(
                    actor,
                    preview.Pools.ToDictionary(pool => pool.ApplicationId, pool => pool.RequirementsFingerprint!),
                    cancellationToken,
                    CapabilityCaller.System)
                .ConfigureAwait(false);
            LogStarted(logger, preview.Pools.Count, preview.FromVersion, preview.ToVersion, cohortId);
            return PluginPoolFollowOutcome.Started;
        }
        catch (ApplicationRefusedException exception)
        {
            LogRefused(logger, exception.Code, exception.Message);
            return PluginPoolFollowOutcome.Refused;
        }
    }

    private static string Judged(DeploymentState state) => string.Join(
        ',',
        state.ApplicationsOfType(PluginPoolApplication.TypeId).Select(application => application.Id).Order()
            .Select(id => $"{id:N}:{state.WorkloadsOf(id).Count > 0}")
            .Prepend(state.Group(PluginPoolApplication.TypeId)?.InstalledVersion ?? string.Empty));

    [LoggerMessage(Level = LogLevel.Debug, Message = "The plugin pools lag this build's manifest ({FromVersion} to {ToVersion}), and the update widens their consent or is held, so it waits for a review in Extensions > Plugins > Pools.")]
    private static partial void LogNeedsReview(ILogger logger, string fromVersion, string toVersion);

    [LoggerMessage(Level = LogLevel.Information, Message = "Started bringing {Count} plugin pools from version {FromVersion} to {ToVersion} on its own, in cohort {CohortId}.")]
    private static partial void LogStarted(ILogger logger, int count, string fromVersion, string toVersion, Guid? cohortId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The plugin pools were not brought to this build ({Code}): {Reason}")]
    private static partial void LogRefused(ILogger logger, string code, string reason);
}
