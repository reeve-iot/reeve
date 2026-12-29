using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Authorization;

namespace Reeve.Infrastructure.Automations;

public enum OwnerDeviceAnswer
{
    MayView,
    MayNotView,
    Unknown,
}

public interface IWorkflowOwnerDeviceView
{
    Task<OwnerDeviceAnswer> OwnerMayViewAsync(Guid ownerId, Guid deviceId);

    Task<IReadOnlySet<Guid>> DevicesOwnerMayViewAsync(
        Guid ownerId, IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken);

    Task<IReadOnlySet<Guid>> OwnersWhoMayViewAsync(
        IReadOnlyCollection<Guid> ownerIds, Guid deviceId, CancellationToken cancellationToken);
}

public sealed class WorkflowOwnerDeviceView(
    IServiceScopeFactory scopeFactory,
    ILogger<WorkflowOwnerDeviceView> logger) : IWorkflowOwnerDeviceView
{
    public Task<OwnerDeviceAnswer> OwnerMayViewAsync(Guid ownerId, Guid deviceId) =>
        WithoutAmbientCaller(async () =>
        {
            try
            {
                var viewing = await OwnersWhoMayViewCoreAsync([ownerId], deviceId, CancellationToken.None).ConfigureAwait(false);
                return viewing.Contains(ownerId) ? OwnerDeviceAnswer.MayView : OwnerDeviceAnswer.MayNotView;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception,
                    "Could not read whether user {OwnerId} may view device {DeviceId}; the fire on it is dropped.",
                    ownerId, deviceId);
                return OwnerDeviceAnswer.Unknown;
            }
        });

    public async Task<IReadOnlySet<Guid>> DevicesOwnerMayViewAsync(
        Guid ownerId, IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken)
    {
        if (deviceIds.Count == 0) return new HashSet<Guid>();

        var visible = await WithoutAmbientCaller(() => ViewableAsync(
            deviceIds.Distinct().Select(deviceId => new DeviceViewer(ownerId, deviceId)).ToArray(), cancellationToken)).ConfigureAwait(false);
        return visible.Select(viewer => viewer.DeviceId).ToHashSet();
    }

    public Task<IReadOnlySet<Guid>> OwnersWhoMayViewAsync(
        IReadOnlyCollection<Guid> ownerIds, Guid deviceId, CancellationToken cancellationToken) =>
        ownerIds.Count == 0
            ? Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>())
            : WithoutAmbientCaller(() => OwnersWhoMayViewCoreAsync(ownerIds, deviceId, cancellationToken));

    private static Task<T> WithoutAmbientCaller<T>(Func<Task<T>> lookup)
    {
        if (ExecutionContext.IsFlowSuppressed())
        {
            return Task.Run(lookup);
        }

        using var flow = ExecutionContext.SuppressFlow();
        return Task.Run(lookup);
    }

    private async Task<IReadOnlySet<Guid>> OwnersWhoMayViewCoreAsync(
        IReadOnlyCollection<Guid> ownerIds, Guid deviceId, CancellationToken cancellationToken)
    {
        var viewers = await ViewableAsync(
            ownerIds.Distinct().Select(ownerId => new DeviceViewer(ownerId, deviceId)).ToArray(), cancellationToken).ConfigureAwait(false);
        return viewers.Select(viewer => viewer.UserId).ToHashSet();
    }

    private async Task<IReadOnlySet<DeviceViewer>> ViewableAsync(
        IReadOnlyCollection<DeviceViewer> viewers, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IAuthorizationService>()
            .FilterViewersAsync(viewers, cancellationToken)
            .ConfigureAwait(false);
    }
}
