using System.Collections.Frozen;
using System.Text.Json;
using NSubstitute;
using Reeve.Application.Generations;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Integrations.MatterBridge.Link;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;

namespace Reeve.Infrastructure.Tests.Integrations.MatterBridge;

internal sealed class MatterViews
{
    public FakeConfigView<MatterBridgeState> Matter { get; } = new();
    public FakeConfigView<DeviceState> Devices { get; } = new();
    public FakeConfigView<AccessState> Access { get; } = new();
    public FakePluginConfigView Plugins { get; } = new();

    public MatterBridgeConfigViews OfLink => new(Matter, Devices, Access, Plugins);

    public static MatterViews Of(MatterBridgeState matter, DeviceState devices, PluginGrantState? grants = null)
    {
        var views = new MatterViews();
        views.Load(matter, devices, grants);
        return views;
    }

    public void Load(MatterBridgeState matter, DeviceState devices, PluginGrantState? grants = null)
    {
        Devices.Publish(devices);
        Access.Publish(AccessOfNobody());
        Plugins.Publish(grants: grants);
        Matter.Publish(matter);
    }

    public static AccessState AccessOfNobody() => AccessState.Build(new AccessRows([], [], [], [], []));

    public static PluginGrantState GrantedTypes(params string[] deviceTypes) =>
        PluginGrantState.Build(
            [new PluginGrant(
                PluginGrant.BundledRepositoryId, MatterBridgeWellKnownIds.AdapterType,
                [PluginPermissions.DevicesRead, PluginPermissions.DevicesControl, PluginPermissions.ScenesControl, PluginPermissions.Settings],
                deviceTypes, [], DateTimeOffset.UnixEpoch)],
            null);

    public static MatterBridgeState BridgeState(MatterBridgeOptions options, IEnumerable<Guid>? exposed = null) =>
        new(options,
            (exposed ?? []).ToFrozenDictionary(id => id, _ => new MatterDeviceExposure(null, null, null)),
            FrozenDictionary<Guid, MatterSceneExposure>.Empty);

    public static DeviceState DeviceStateOf(params TypedDeviceSummaryResponse[] devices) =>
        DeviceState.Load([.. devices.Select(device => new DeviceRow(device.Id, device.FriendlyName, device.DeviceType, device.RetiredAtUtc, []))]);

    public static DeviceState DeviceStateOf(IEnumerable<Reeve.Contracts.Devices.DeviceSummary> devices) =>
        DeviceState.Load([.. devices.Select(device => new DeviceRow(device.Id, device.FriendlyName, device.DeviceType, device.RetiredAtUtc, []))]);
}

internal sealed class ComputedConfigView<TState>(Func<TState?> read) : IConfigView<TState>
    where TState : class
{
    public event Action? Changed;

    public TState? TryGet() => read();

    public void RaiseChanged() => Changed?.Invoke();
}

internal sealed class DerivedMatterViews
{
    private readonly Guid bridgeUserId;
    private readonly MatterBridgeOptions options;
    private readonly IDeviceReadAccess inner;
    private readonly ISceneControlAccess scenes;
    private readonly Func<IReadOnlySet<Guid>> exportedSceneIds;
    private readonly FakePluginConfigView plugins = new();
    private readonly FakeConfigView<AccessState> access = new(MatterViews.AccessOfNobody());
    private IReadOnlyCollection<Reeve.Contracts.Devices.DeviceSummary>? derivedVisible;
    private DeviceState devices = MatterViews.DeviceStateOf();

    public DerivedMatterViews(
        Guid bridgeUserId, MatterBridgeOptions options, IDeviceReadAccess inner, ISceneControlAccess scenes,
        Func<IReadOnlySet<Guid>> exportedSceneIds)
    {
        this.bridgeUserId = bridgeUserId;
        this.options = options;
        this.inner = inner;
        this.scenes = scenes;
        this.exportedSceneIds = exportedSceneIds;
        plugins.Publish();
        Matter = new ComputedConfigView<MatterBridgeState>(Derive);
        Devices = new ComputedConfigView<DeviceState>(() => Volatile.Read(ref devices));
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

    public IConfigView<MatterBridgeState> Matter { get; }

    public IConfigView<DeviceState> Devices { get; }

    public MatterBridgeConfigViews OfLink => new(Matter, Devices, access, plugins);

    private MatterBridgeState Derive()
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
        Volatile.Write(ref devices, MatterViews.DeviceStateOf(visible));
        return new MatterBridgeState(options, exposure.ToFrozenDictionary(), exportedScenes);
    }
}
