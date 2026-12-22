using System.Collections.Frozen;
using System.Text.Json;
using NSubstitute;
using Reeve.Application.Generations;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Integrations.MatterBridge.Link;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;

namespace Reeve.Infrastructure.Tests.Integrations.MatterBridge;

internal static class MatterGenerationRig
{
    public static MatterBridgeConfigViews Views(IClusterGenerations generations) => new(
        new GenerationView<MatterBridgeState>(generations, MatterBridgeReconciler.Type),
        new GenerationView<DeviceState>(generations, DeviceReconciler.Type),
        new GenerationView<AccessState>(generations, AccessReconciler.Type),
        new GrantsView(generations));

    public static AccessState Access() => AccessState.Build(new AccessRows([], [], [], [], []), 1);

    public static (string Type, object State)[] States(MatterBridgeState bridge, DeviceState devices) =>
        States(bridge, devices, NoGrants());

    public static (string Type, object State)[] States(MatterBridgeState bridge, DeviceState devices, PluginGrantState grants) =>
    [
        (MatterBridgeReconciler.Type, bridge),
        (DeviceReconciler.Type, devices),
        (AccessReconciler.Type, Access()),
        (PluginGrantConvergence.AggregateType, grants),
        (PluginInstanceConvergence.AggregateType, PluginInstanceState.Build([], null)),
        (PluginPoolAssignmentState.AggregateType, PluginPoolAssignmentState.Build([], null)),
        (PluginTypeCatchUp.AggregateType, PluginTypeState.Build([], [], null)),
        (PluginPoolState.AggregateType, PluginPoolState.Build([], null)),
    ];

    public static PluginGrantState NoGrants() => PluginGrantState.Build([], null);

    public static PluginGrantState GrantedTypes(params string[] deviceTypes) =>
        PluginGrantState.Build(
            [new PluginGrant(
                PluginGrant.BundledRepositoryId, MatterBridgeWellKnownIds.AdapterType,
                [PluginPermissions.DevicesRead, PluginPermissions.DevicesControl, PluginPermissions.ScenesControl, PluginPermissions.Settings],
                deviceTypes, [], DateTimeOffset.UnixEpoch)],
            null);

    public static MatterBridgeState BridgeState(
        MatterBridgeOptions options,
        IEnumerable<Guid>? exposed = null,
        IEnumerable<(Guid Id, string Name, bool Enabled)>? scenes = null) =>
        new(options,
            (exposed ?? []).ToFrozenDictionary(id => id, _ => new MatterDeviceExposure(null, null, null)),
            (scenes ?? []).ToFrozenDictionary(scene => scene.Id, scene => new MatterSceneExposure(scene.Name, scene.Enabled)));

    public static DeviceState DeviceStateOf(params TypedDeviceSummaryResponse[] devices) =>
        DeviceState.Load([.. devices.Select(device => new DeviceRow(device.Id, device.FriendlyName, device.DeviceType, device.RetiredAtUtc, []))], 1, 0);

    public static DeviceState DeviceStateOf(IEnumerable<Reeve.Contracts.Devices.DeviceSummary> devices) =>
        DeviceState.Load([.. devices.Select(device => new DeviceRow(device.Id, device.FriendlyName, device.DeviceType, device.RetiredAtUtc, []))], 1, 0);

    private sealed class GenerationView<TState>(IClusterGenerations generations, string type) : IConfigView<TState>
        where TState : class
    {
        public TState? TryGet() => generations.TryPin()?.Get<TState>(type);
    }

    private sealed class GrantsView(IClusterGenerations generations) : IConfigView<PluginConfig>
    {
        public PluginConfig? TryGet() => generations.TryPin()?.Get<PluginGrantState>(PluginGrantConvergence.AggregateType) is { } grants
            ? new PluginConfig(1, null!, null!, null!, grants, null!)
            : null;
    }
}

internal sealed class DerivedMatterGenerations : IConfigView<MatterBridgeState>
{
    private readonly FakeGenerationStore store = new();
    private readonly Guid bridgeUserId;
    private readonly MatterBridgeOptions options;
    private readonly IDeviceReadAccess inner;
    private readonly ISceneControlAccess scenes;
    private readonly Func<IReadOnlySet<Guid>> exportedSceneIds;
    private IReadOnlyCollection<Reeve.Contracts.Devices.DeviceSummary>? derivedVisible;
    private string? published;

    public DerivedMatterGenerations(
        Guid bridgeUserId, MatterBridgeOptions options, IDeviceReadAccess inner, ISceneControlAccess scenes,
        Func<IReadOnlySet<Guid>> exportedSceneIds)
    {
        this.bridgeUserId = bridgeUserId;
        this.options = options;
        this.inner = inner;
        this.scenes = scenes;
        this.exportedSceneIds = exportedSceneIds;
        var read = Substitute.For<IDeviceReadAccess>();
        read.GetVisibleDevicesForUserAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var held = Interlocked.Exchange(ref derivedVisible, null);
            return held is null
                ? inner.GetVisibleDevicesForUserAsync(call.ArgAt<Guid>(0), call.ArgAt<CancellationToken>(1))
                : Task.FromResult(held);
        });
        read.DeviceMetadata.Returns(_ => inner.DeviceMetadata);
        Read = read;
    }

    public IDeviceReadAccess Read { get; }

    public MatterBridgeConfigViews Views => MatterGenerationRig.Views(store) with { Bridge = this };

    public MatterBridgeState? TryGet()
    {
        var visible = inner.GetVisibleDevicesForUserAsync(bridgeUserId, CancellationToken.None).GetAwaiter().GetResult();
        var exposure = new Dictionary<Guid, MatterDeviceExposure>();
        foreach (var (id, document) in inner.DeviceMetadata.GetAllAsync(CancellationToken.None).GetAwaiter().GetResult())
        {
            try
            {
                if (MatterBridgeStateLoader.ExposureOf(document) is { } found) exposure[id] = found;
            }
            finally { document?.Dispose(); }
        }

        var exported = exportedSceneIds();
        var listed = scenes
            .WithSceneServiceAsync<IReadOnlyCollection<Reeve.Contracts.Scenes.SceneSummary>>((service, token) => service.GetScenesAsync(token), CancellationToken.None)
            .GetAwaiter().GetResult();
        var exportedScenes = listed.Where(scene => exported.Contains(scene.Id))
            .ToFrozenDictionary(scene => scene.Id, scene => new MatterSceneExposure(scene.Name, scene.IsEnabled));

        derivedVisible = visible;
        var devices = MatterGenerationRig.DeviceStateOf(visible);
        var fingerprint = string.Join(
            '|',
            exposure.OrderBy(pair => pair.Key).Select(pair => $"e:{pair.Key}:{pair.Value}")
                .Concat(exportedScenes.OrderBy(pair => pair.Key).Select(pair => $"s:{pair.Key}:{pair.Value}"))
                .Concat(visible.OrderBy(device => device.Id).Select(device => $"d:{device.Id}:{device.FriendlyName}:{device.DeviceType}:{device.RetiredAtUtc}")));
        if (store.Current is { } current && fingerprint == published) return current.Get<MatterBridgeState>(MatterBridgeReconciler.Type);
        published = fingerprint;
        var state = new MatterBridgeState(options, exposure.ToFrozenDictionary(), exportedScenes);
        store.Publish(MatterGenerationRig.States(state, devices));
        return state;
    }
}
