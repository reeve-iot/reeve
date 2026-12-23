using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginNative;

namespace NativePluginTwin;

public sealed partial class TwinPlugin
{
    private Task<string>? DeviceAsync(string operation, string request, CancellationToken cancellationToken) => operation switch
    {
        "host.info" => AnswerAsync(Task.FromResult(Info())),
        "devices.list" => AnswerAsync(ListAsync(null, cancellationToken)),
        "devices.get" => AnswerAsync(GetAsync(NativeJson.Read<DeviceIdRequest>(request), cancellationToken)),
        "devices.list_for_user" => AnswerAsync(ListAsync(NativeJson.Read<UserIdRequest>(request).UserId, cancellationToken)),
        "devices.get_for_user" => AnswerAsync(GetForUserAsync(NativeJson.Read<DevicesGetForUserRequest>(request), cancellationToken)),
        "devices.command" => AnswerAsync(CommandAsync(NativeJson.Read<DeviceCommandRequest>(request), cancellationToken)),
        "devices.command_for_user" => AnswerAsync(CommandForUserAsync(NativeJson.Read<DeviceCommandForUserRequest>(request), cancellationToken)),
        "devices.raw_properties" => AnswerAsync(SetPropertiesAsync(NativeJson.Read<DeviceRawPropertiesRequest>(request), cancellationToken)),
        "devices.contribute_event" => AnswerAsync(ContributeAsync(NativeJson.Read<DeviceContributeEventRequest>(request), cancellationToken)),
        "devices.metadata.get" => AnswerAsync(GetMetadataAsync(NativeJson.Read<DeviceIdRequest>(request), cancellationToken)),
        "devices.metadata.set" => AnswerAsync(SetMetadataAsync(NativeJson.Read<DeviceMetadataSetRequest>(request), cancellationToken)),
        "devices.metadata.delete" => AnswerAsync(DeleteMetadataAsync(NativeJson.Read<DeviceIdRequest>(request), cancellationToken)),
        "devices.metadata.all" => AnswerAsync(GetAllMetadataAsync(cancellationToken)),
        "devices.feed.subscribe" => AnswerAsync(SubscribeAsync(NativeJson.Read<FeedRequest>(request).Feed)),
        "devices.feed.unsubscribe" => AnswerAsync(UnsubscribeAsync(NativeJson.Read<FeedRequest>(request).Feed)),
        _ => null,
    };

    private IDeviceReadAccess Devices => Service<IDeviceReadAccess>(NativeServices.DevicesRead);

    private IDeviceControlAccess Control => Service<IDeviceControlAccess>(NativeServices.DevicesControl);

    private async Task<DeviceListResponse> ListAsync(Guid? userId, CancellationToken cancellationToken) =>
        new([.. userId is { } user ? await Devices.GetVisibleDevicesForUserAsync(user, cancellationToken) : await Devices.GetVisibleDevicesAsync(cancellationToken)]);

    private async Task<DeviceGetResponse> GetAsync(DeviceIdRequest request, CancellationToken cancellationToken) =>
        new(await Devices.GetDeviceAsync(request.DeviceId, cancellationToken));

    private async Task<DeviceDetailsResponse> GetForUserAsync(DevicesGetForUserRequest request, CancellationToken cancellationToken) =>
        new([.. await Devices.GetVisibleDevicesForUserAsync(request.UserId, request.DeviceIds, cancellationToken)]);

    private async Task<DeviceCommandResult> CommandAsync(DeviceCommandRequest request, CancellationToken cancellationToken) =>
        await Control.SendCanonicalCommandAsync(request.DeviceId, request.Command, cancellationToken);

    private async Task<DeviceCommandResult> CommandForUserAsync(DeviceCommandForUserRequest request, CancellationToken cancellationToken) =>
        await Control.SendCanonicalCommandForUserAsync(request.UserId, request.DeviceId, request.Command, cancellationToken);

    private async Task<DeviceCommandResult> SetPropertiesAsync(DeviceRawPropertiesRequest request, CancellationToken cancellationToken) =>
        await Control.SetRawPropertiesAsync(request.DeviceId, request.Properties, cancellationToken);

    private async Task<DeviceContributeEventResponse> ContributeAsync(DeviceContributeEventRequest request, CancellationToken cancellationToken) =>
        new(await Service<IDeviceEventContribution>(NativeServices.DevicesEvents).ContributeEventAsync(request.DeviceId, request.Event, request.ObservedAtUtc, cancellationToken));

    private async Task<DeviceMetadataResponse> GetMetadataAsync(DeviceIdRequest request, CancellationToken cancellationToken) =>
        new((await Devices.DeviceMetadata.GetAsync(request.DeviceId, cancellationToken))?.RootElement);

    private async Task SetMetadataAsync(DeviceMetadataSetRequest request, CancellationToken cancellationToken) =>
        await Devices.DeviceMetadata.SetAsync(request.DeviceId, request.Metadata is { } json ? JsonDocument.Parse(json.GetRawText()) : null, cancellationToken);

    private async Task DeleteMetadataAsync(DeviceIdRequest request, CancellationToken cancellationToken) =>
        await Devices.DeviceMetadata.DeleteAsync(request.DeviceId, cancellationToken);

    private async Task<DeviceMetadataAllResponse> GetAllMetadataAsync(CancellationToken cancellationToken) =>
        new((await Devices.DeviceMetadata.GetAllAsync(cancellationToken)).ToDictionary(entry => entry.Key, entry => entry.Value?.RootElement));

    private async Task SubscribeAsync(FeedKind feed)
    {
        await Task.CompletedTask;
        if (feed == FeedKind.State)
        {
            Devices.StateFeed.Subscribe(TakeStateAsync);
        }
        else
        {
            Devices.TypedStateFeed.Subscribe(TakeTypedAsync);
        }
    }

    private async Task UnsubscribeAsync(FeedKind feed)
    {
        await Task.CompletedTask;
        if (feed == FeedKind.State)
        {
            Devices.StateFeed.Unsubscribe(TakeStateAsync);
        }
        else
        {
            Devices.TypedStateFeed.Unsubscribe(TakeTypedAsync);
        }
    }

    private Task TakeStateAsync(DeviceStateSnapshot state, CancellationToken cancellationToken)
    {
        host.Logger.LogInformation("State of {Device}: {State}", state.SourceId, state.StateJson);
        return state.SourceId == "broken" ? throw new InvalidOperationException("The state is refused.") : Task.CompletedTask;
    }

    private Task TakeTypedAsync(TypedDeviceSnapshot state, CancellationToken cancellationToken)
    {
        host.Logger.LogInformation("{Type} {Device}: {Properties}", state.DeviceType, state.SourceId, JsonSerializer.Serialize(state.Properties));
        return Task.CompletedTask;
    }

    private HostInfo Info()
    {
        (string Name, object? Facade)[] services =
        [
            (NativeServices.DevicesRead, host.TryGet<IDeviceReadAccess>()),
            (NativeServices.Settings, host.TryGet<ISettingsStoreAccess>()),
            (NativeServices.ConnectionOwnership, host.TryGet<IPluginConnectionOwnership>()),
        ];
        return new HostInfo(
            HostScope.Instance,
            host.ReplicaId,
            host.TryGet<IPluginConnectionOwnership>()!.IsMultiReplica,
            [.. host.GrantedPermissions],
            host.GrantedDeviceTypes.IsAllTypes,
            [.. host.GrantedDeviceTypes.AllowedTypes],
            [.. services.Where(service => service.Facade is not null).Select(service => service.Name)])
        {
            InstanceId = instanceId,
        };
    }
}
