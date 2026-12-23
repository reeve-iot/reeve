using System.Text.Json;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginNative;
using ReeveWorkflow.Abstractions;

namespace Reeve.PluginHost.Native;

internal sealed class DeviceOperations : OperationGroup
{
    private static readonly IReadOnlyList<(string Name, Func<NativeHost, object?> Find)> Services =
    [
        (NativeServices.DevicesRead, host => host.Find<IDeviceReadAccess>()),
        (NativeServices.DevicesControl, host => host.Find<IDeviceControlAccess>()),
        (NativeServices.DevicesEvents, host => host.Find<IDeviceEventContribution>()),
        (NativeServices.Scenes, host => host.Find<ISceneControlAccess>()),
        (NativeServices.Settings, host => host.Find<ISettingsStoreAccess>()),
        (NativeServices.OAuthTokens, host => host.Find<IOAuthClientTokenAccess>()),
        (NativeServices.Cache, host => host.Find<IPluginDistributedCache>()),
        (NativeServices.Storage, host => host.Find<IObjectStorageAccess>()),
        (NativeServices.PushDevices, host => host.Find<IPushDeviceAccess>()),
        (NativeServices.Peers, host => host.Find<IPeerPluginInvoke>()),
        (NativeServices.HttpEgress, host => host.Find<IHttpEgress>()),
        (NativeServices.TlsTrust, host => host.Find<IHostTlsTrust>()),
        (NativeServices.ConnectionOwnership, host => host.Find<IPluginConnectionOwnership>()),
        (NativeServices.Script, host => host.Run is null ? null : host.Find<IScriptHostServices>()),
    ];

    public override void Register(OperationRegistry operations)
    {
        operations.Handle(NativeOperations.HostInfo, (host, _, _) => Task.FromResult(InfoOf(host)));
        RegisterReading(operations);
        RegisterMetadata(operations);
        RegisterControl(operations);
        operations.Answered(NativeOperations.FeedEvent);
        operations.Handle(NativeOperations.DevicesFeedSubscribe, (host, request, _) => SubscribeAsync(host.Plugin!, Read(host.Holder), request.Feed));
        operations.Handle(NativeOperations.DevicesFeedUnsubscribe, (host, request, _) => UnsubscribeAsync(host.Plugin!, Read(host.Holder), request.Feed));
    }

    private static void RegisterReading(OperationRegistry operations)
    {
        operations.Handle(NativeOperations.DevicesList, async (host, _, token) =>
            new DeviceListResponse([.. await Read(host).GetVisibleDevicesAsync(token).ConfigureAwait(false)]));
        operations.Handle(NativeOperations.DevicesGet, async (host, request, token) =>
            new DeviceGetResponse(await Read(host).GetDeviceAsync(request.DeviceId, token).ConfigureAwait(false)));
        operations.Handle(NativeOperations.DevicesListForUser, async (host, request, token) =>
            new DeviceListResponse([.. await Read(host).GetVisibleDevicesForUserAsync(request.UserId, token).ConfigureAwait(false)]));
        operations.Handle(NativeOperations.DevicesGetForUser, async (host, request, token) =>
            new DeviceDetailsResponse([.. await Read(host).GetVisibleDevicesForUserAsync(request.UserId, request.DeviceIds, token).ConfigureAwait(false)]));
    }

    private static void RegisterMetadata(OperationRegistry operations)
    {
        operations.Handle(NativeOperations.DevicesMetadataGet, async (host, request, token) =>
            new DeviceMetadataResponse(Taken(await Read(host).DeviceMetadata.GetAsync(request.DeviceId, token).ConfigureAwait(false))));
        operations.Handle(NativeOperations.DevicesMetadataSet, async (host, request, token) =>
        {
            using var metadata = request.Metadata is { } json ? JsonDocument.Parse(json.GetRawText()) : null;
            await Read(host).DeviceMetadata.SetAsync(request.DeviceId, metadata, token).ConfigureAwait(false);
        });
        operations.Handle(NativeOperations.DevicesMetadataDelete, (host, request, token) => Read(host).DeviceMetadata.DeleteAsync(request.DeviceId, token));
        operations.Handle(NativeOperations.DevicesMetadataAll, async (host, _, token) =>
        {
            var all = await Read(host).DeviceMetadata.GetAllAsync(token).ConfigureAwait(false);
            return new DeviceMetadataAllResponse(all.ToDictionary(entry => entry.Key, entry => Taken(entry.Value)));
        });
    }

    private static void RegisterControl(OperationRegistry operations)
    {
        operations.Handle(NativeOperations.DevicesCommand, (host, request, token) => Control(host).SendCanonicalCommandAsync(request.DeviceId, request.Command, token));
        operations.Handle(NativeOperations.DevicesCommandForUser, (host, request, token) => Control(host).SendCanonicalCommandForUserAsync(request.UserId, request.DeviceId, request.Command, token));
        operations.Handle(NativeOperations.DevicesRawProperties, (host, request, token) => Control(host).SetRawPropertiesAsync(request.DeviceId, request.Properties, token));
        operations.Handle(NativeOperations.DevicesContributeEvent, async (host, request, token) =>
            new DeviceContributeEventResponse(await host.Service<IDeviceEventContribution>(NativeServices.DevicesEvents)
                .ContributeEventAsync(request.DeviceId, request.Event, request.ObservedAtUtc, token).ConfigureAwait(false)));
    }

    private static IDeviceReadAccess Read(NativeHost host) => host.Service<IDeviceReadAccess>(NativeServices.DevicesRead);

    private static IDeviceControlAccess Control(NativeHost host) => host.Service<IDeviceControlAccess>(NativeServices.DevicesControl);

    private static JsonElement? Taken(JsonDocument? document)
    {
        using (document)
        {
            return document?.RootElement.Clone();
        }
    }

    private static Task SubscribeAsync(NativePlugin plugin, IDeviceReadAccess devices, FeedKind feed)
    {
        plugin.RequireFeed();
        if (feed == FeedKind.State)
        {
            devices.StateFeed.Subscribe(plugin.TakeStateAsync);
        }
        else
        {
            devices.TypedStateFeed.Subscribe(plugin.TakeTypedStateAsync);
        }

        return Task.CompletedTask;
    }

    private static Task UnsubscribeAsync(NativePlugin plugin, IDeviceReadAccess devices, FeedKind feed)
    {
        if (feed == FeedKind.State)
        {
            devices.StateFeed.Unsubscribe(plugin.TakeStateAsync);
        }
        else
        {
            devices.TypedStateFeed.Unsubscribe(plugin.TakeTypedStateAsync);
        }

        return Task.CompletedTask;
    }

    private static HostInfo InfoOf(NativeHost host)
    {
        var types = host.Services.GrantedDeviceTypes;
        return new HostInfo(
            ScopeOf(host.Scope),
            host.Services.ReplicaId,
            host.Find<IPluginConnectionOwnership>()?.IsMultiReplica ?? true,
            [.. host.Services.GrantedPermissions],
            types.IsAllTypes,
            [.. types.AllowedTypes],
            [.. Services.Where(service => service.Find(host) is not null).Select(service => service.Name)])
        {
            InstanceId = host.InstanceId,
            Run = host.Run is { } run ? new HostRun(run.ExecutionId, run.UserId) : null,
        };
    }

    private static HostScope ScopeOf(NativeScopes scope) => scope switch
    {
        NativeScopes.Instance => HostScope.Instance,
        NativeScopes.Type => HostScope.Type,
        _ => HostScope.Run,
    };
}

internal sealed partial class NativePlugin
{
    public Task TakeStateAsync(DeviceStateSnapshot state, CancellationToken cancellationToken) =>
        states.InTurnAsync(() => AskToTheEndAsync(NativeOperations.FeedEvent, new FeedEventRequest { State = state }, cancellationToken), cancellationToken);

    public void RequireFeed()
    {
        if (!type.Answers(NativeOperations.FeedEvent))
        {
            throw new InvalidOperationException($"The plugin does not answer '{NativeOperations.FeedEvent.Name}', so it cannot subscribe to a feed.");
        }
    }

    public Task TakeTypedStateAsync(TypedDeviceSnapshot state, CancellationToken cancellationToken) =>
        typedStates.InTurnAsync(() => AskToTheEndAsync(NativeOperations.FeedEvent, new FeedEventRequest { Typed = state }, cancellationToken), cancellationToken);
}
