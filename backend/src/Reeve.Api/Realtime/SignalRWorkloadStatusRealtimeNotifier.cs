using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Api.Hubs;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Api.Realtime;

public sealed class SignalRWorkloadStatusRealtimeNotifier(
    IHubContext<AdminUpdatesHub> hubContext,
    ILogger<SignalRWorkloadStatusRealtimeNotifier>? logger = null)
    : IWorkloadStatusRealtimeNotifier
{
    private readonly ILogger logger = logger ?? NullLogger<SignalRWorkloadStatusRealtimeNotifier>.Instance;

    public async Task NotifyStatusChangedAsync(WorkloadInstance instance, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(instance);

        var payload = new WorkloadStatusChangedEvent
        {
            Id = instance.Id,
            GroupInstanceId = instance.GroupInstanceId,
            GroupId = instance.GroupId,
            WorkloadId = instance.WorkloadId,
            State = instance.State.ToString(),
            StateReason = instance.StateReason.ToString(),
            StateMessage = instance.StateMessage,
        };

        try
        {
            await hubContext.Clients.Group(AdminHubGroups.Permission(PermissionCodes.IntegrationsManage))
                .SendAsync(AdminUpdatesHub.WorkloadStatusChangedMethod, payload, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to push WorkloadStatusChanged for instance {InstanceId}; the next operator read reconciles.",
                instance.Id);
        }
    }
}
