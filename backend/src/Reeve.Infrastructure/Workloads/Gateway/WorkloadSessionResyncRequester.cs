using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol.Session;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Persistence;
using Reeve.Workloads.EntityFrameworkCore.Persistence;

namespace Reeve.Infrastructure.Workloads.Gateway;

public sealed class WorkloadSessionResyncRequester(
    WorkloadsDbContext dbContext,
    IWorkloadSessionRegistry sessionRegistry,
    ILogger<WorkloadSessionResyncRequester> logger) : IWorkloadSessionResyncRequester
{
    public async ValueTask<int> RequestResyncAsync(Guid pluginInstanceId, CancellationToken cancellationToken = default)
    {
        var workloadInstanceIds = await dbContext.WorkloadInstances
            .AsNoTracking()
            .Where(w => w.GroupInstanceId == pluginInstanceId)
            .Select(w => w.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (workloadInstanceIds.Count == 0)
        {
            return 0;
        }

        var accepted = 0;
        foreach (var workloadInstanceId in workloadInstanceIds)
        {
            try
            {
                var locality = await sessionRegistry.GetLocalityAsync(workloadInstanceId, cancellationToken).ConfigureAwait(false);
                if (locality is WorkloadSessionLocality.NoSession or WorkloadSessionLocality.Remote)
                    continue;

                var delivered = await sessionRegistry.SendFrameAsync(
                    workloadInstanceId,
                    SessionProtocol.CreateClose(new CloseFrame("reeve: plugin instance started, reconnect for a fresh snapshot")),
                    cancellationToken).ConfigureAwait(false);

                if (delivered)
                {
                    accepted++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex,
                    "Resync nudge to workload instance {WorkloadInstanceId} failed; its devices will re-assert on the "
                    + "next natural reconnect.",
                    workloadInstanceId);
            }
        }

        if (accepted > 0)
        {
            logger.LogInformation(
                "Plugin instance {ModuleInstanceId} started: asked {Accepted} of {Total} owned workload session(s) to "
                + "reconnect and resend their full device state.",
                pluginInstanceId, accepted, workloadInstanceIds.Count);
        }

        return accepted;
    }
}
