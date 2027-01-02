using System.Text.Json;
using Microsoft.Extensions.Options;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Contracts.Devices;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Devices.ModelChanges;

public sealed class DeviceRediscoveryService(
    IDeviceModelRedescribeSourceResolver sources,
    IPluginInstanceManager plugins,
    IDeviceModelJobStore jobs,
    ICurrentUserAccessor currentUser,
    IAuthorizationService authorization,
    IOptions<DeviceModelOptions> modelOptions) : IDeviceRediscoveryService
{
    private static readonly TimeSpan PickupAllowance = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<RediscoveryJobResponse> StartAsync(Guid sourceId, RediscoverRequest request, CancellationToken cancellationToken)
    {
        var userId = await RequirePermissionAsync(PermissionCodes.DevicesManage, cancellationToken).ConfigureAwait(false);
        var source = await sources.ResolveAsync(sourceId, cancellationToken).ConfigureAwait(false)
            ?? throw new DeviceSourceNotFoundException(Guid.Empty, sourceId);
        if (!await CanSeeAsync(userId, source.LogicalDeviceId, cancellationToken).ConfigureAwait(false))
            throw new DeviceSourceNotFoundException(source.LogicalDeviceId, sourceId);
        if (plugins.GetInputPlugin(source.PluginInstanceId) is { SupportsRedescribe: false })
            throw new RedescribeNotSupportedException(sourceId);

        var options = JsonSerializer.Serialize(new RedescribeOptions(request.Interview, request.IncludeHistory), JsonOptions);
        var job = await jobs.EnqueueRedescribeAsync(sourceId, source.LogicalDeviceId, options, userId, Deadline(), cancellationToken)
            .ConfigureAwait(false);
        return ToResponse(job);
    }

    public async Task<RediscoveryJobResponse?> GetAsync(Guid sourceId, Guid jobId, CancellationToken cancellationToken)
    {
        var userId = await RequirePermissionAsync(PermissionCodes.DevicesView, cancellationToken).ConfigureAwait(false);
        var job = await jobs.ReadAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (job is null || job.Kind != DeviceModelJobKinds.Redescribe || job.SourceId != sourceId) return null;
        return await CanSeeAsync(userId, job.DeviceId, cancellationToken).ConfigureAwait(false) ? ToResponse(job) : null;
    }

    private TimeSpan Deadline() => modelOptions.Value.RedescribeCallTimeout + PickupAllowance;

    private async Task<Guid> RequirePermissionAsync(string code, CancellationToken cancellationToken)
    {
        var userId = currentUser.UserId ?? throw new LogicalDeviceForbiddenException(Guid.Empty, Guid.Empty);
        var permissions = await authorization.GetPermissionCodesAsync(userId, cancellationToken).ConfigureAwait(false);
        if (!permissions.Contains(code)) throw new LogicalDeviceForbiddenException(Guid.Empty, userId);
        return userId;
    }

    private async Task<bool> CanSeeAsync(Guid userId, Guid logicalDeviceId, CancellationToken cancellationToken)
    {
        if (currentUser.Principal is { } principal
            && !await authorization.IsDeviceWithinPatScopeAsync(principal, logicalDeviceId, cancellationToken).ConfigureAwait(false))
            return false;
        return (await authorization.GetEffectiveDeviceAccessAsync(userId, logicalDeviceId, cancellationToken).ConfigureAwait(false)).CanView;
    }

    private static RediscoveryJobResponse ToResponse(DeviceModelJob job)
    {
        var revalidation = job.State != DeviceModelJobStates.Applied || job.ModelEventId is null ? null : RediscoveryRevalidationStates.Done;
        return new RediscoveryJobResponse(job.Id, job.SourceId ?? Guid.Empty, job.State, job.ResultReason, job.ModelEventId,
            revalidation, job.CreatedAtUtc, job.UpdatedAtUtc, job.DeadlineUtc);
    }
}
