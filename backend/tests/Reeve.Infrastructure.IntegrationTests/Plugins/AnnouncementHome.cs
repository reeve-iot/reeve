using System.Security.Claims;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Onboarding;
using Reeve.Contracts;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Changes;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.IntegrationTests.Devices;
using Reeve.Infrastructure.IntegrationTests.Devices.Live;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

internal sealed class AnnouncementHome : IAsyncDisposable
{
    private static readonly DateTimeOffset At = new(2026, 12, 30, 9, 0, 0, TimeSpan.Zero);

    private readonly ReeveDbContext database;
    private readonly List<AnnouncementReplica> replicas = [];

    private AnnouncementHome(ReeveDbContext database) => this.database = database;

    public Guid Instance { get; } = Guid.NewGuid();

    public Guid PeerInstance { get; } = Guid.NewGuid();

    public TestClock Clock { get; } = new(At);

    public static async Task<AnnouncementHome> CreateAsync()
    {
        var home = new AnnouncementHome(await TestDbContextFactory.CreateAsync());
        home.database.SeedPluginInstance(home.Instance);
        home.database.SeedPluginInstance(home.PeerInstance);
        await home.database.SaveChangesAsync();
        return home;
    }

    public static DiscoveredLightDevice Lamp(string sourceId, string? name = null, bool dimmable = false) =>
        new(sourceId, name ?? $"Lamp {sourceId}", $"topic/{sourceId}", new DiscoveredToggleFeature("state", "State", true),
            dimmable ? new DiscoveredNumericFeature("brightness", "Brightness", true, 0, 100) : null);

    public async Task<AnnouncementReplica> StartReplicaAsync()
    {
        var replica = await AnnouncementReplica.StartAsync(this, database.Database.GetConnectionString()!);
        replicas.Add(replica);
        return replica;
    }

    public async Task<T> ReadAsync<T>(Func<ReeveDbContext, Task<T>> read)
    {
        database.ChangeTracker.Clear();
        return await read(database);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var replica in replicas)
        {
            await replica.DisposeAsync();
        }

        await database.DisposeAsync();
    }
}

internal sealed class AnnouncementReplica : IAsyncDisposable
{
    private readonly AnnouncementHome home;
    private readonly ServiceProvider services;
    private readonly List<InfrastructureDeviceEventSink> sinks = [];

    private AnnouncementReplica(AnnouncementHome home, ServiceProvider services)
    {
        this.home = home;
        this.services = services;
    }

    public CorrelationProbe Correlation { get; } = new();

    public FakeClusterBus Bus => services.GetRequiredService<FakeClusterBus>();

    public DeviceIngestViewCache Views => services.GetRequiredService<DeviceIngestViewCache>();

    public static async Task<AnnouncementReplica> StartAsync(AnnouncementHome home, string connectionString)
    {
        AnnouncementReplica? started = null;
        var services = new ServiceCollection();
        GateTestKit.AddGate(services);
        services.AddLogging();
        services.AddDeviceSnapshot(connectionString);
        services.AddIngestViewCaching();
        services.AddDbContext<ReeveDbContext>((provider, options) => options
            .UseNpgsql(connectionString).UseTimescaleDb()
            .WithIngestViewCaching(provider));
        services.AddSingleton<ISystemClock>(home.Clock);
        services.AddSingleton<IDeviceRealtimeNotifier, NoOpDeviceRealtimeNotifier>();
        services.AddSingleton<ILogicalDeviceRealtimeNotifier, NoOpLogicalDeviceRealtimeNotifier>();
        services.AddSingleton(Substitute.For<IDeviceViewerSnapshotProvider>());
        services.AddSingleton(Substitute.For<IDeviceModelAlerts>());
        services.AddSingleton(NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>());
        services.AddSingleton(Substitute.For<Reeve.Application.Helpers.IHelperDeviceRenameHandler>());
        services.AddSingleton<IOnboardingCorrelationService>(_ => started!.Correlation);
        services.AddScoped<IPluginDeviceRuntimeService, PluginDeviceRuntimeService>();
        services.AddSingleton<IActiveSourceSwitches, RecordingSourceSwitches>();
        services.AddScoped<IPluginInstanceOutage, PluginInstanceOutage>();
        services.AddSingleton<TelemetryLastValues>();
        started = new AnnouncementReplica(home, services.BuildServiceProvider());
        await started.ReloadDevicesAsync();
        return started;
    }

    public InfrastructureDeviceEventSink Connect(Guid instanceId)
    {
        var sink = new InfrastructureDeviceEventSink(
            instanceId,
            services.GetRequiredService<IServiceScopeFactory>(),
            services.GetRequiredService<DeviceIngestViewCache>(),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance),
            home.Clock,
            NullLogger<InfrastructureDeviceEventSink>.Instance,
            ownershipIndex: services.GetRequiredService<PluginDeviceOwnershipIndex>());
        sinks.Add(sink);
        return sink;
    }

    public async Task ChangeAsync(Func<ReeveDbContext, Task> change)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await change(db);
        await db.SaveChangesAsync();
    }

    public async Task ManageAsync(Func<LogicalDeviceService, Task> act)
    {
        await using var scope = services.CreateAsyncScope();
        var user = Substitute.For<ICurrentUserAccessor>();
        user.UserId.Returns(Guid.NewGuid());
        user.Principal.Returns((ClaimsPrincipal?)null);
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.GetEffectiveDeviceAccessAsync(Arg.Any<Guid>(), Arg.Any<Guid>())
            .Returns(call => Task.FromResult(new EffectiveDeviceAccessResponse((Guid)call[1], true, true, "RolePermissions", null)));
        authorization.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(["devices.view", "devices.control", "devices.manage"]));
        await act(new LogicalDeviceService(
            scope.ServiceProvider.GetRequiredService<ReeveDbContext>(),
            scope.ServiceProvider.GetRequiredService<IDeviceModelGate>(),
            Substitute.For<IDeviceModelJobSignal>(),
            home.Clock,
            new NoOpLogicalDeviceRealtimeNotifier(),
            NullLogger<LogicalDeviceService>.Instance,
            user,
            authorization,
            Substitute.For<IDeviceModelAlerts>(), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(),
            Substitute.For<ISourceRemovalNotifier>(),
            new NoWorkflowDraftRewrites(),
            new FakeLiveDeviceStates(),
            new RecordingSourceSwitches(), new RecordingDefinitionAnnouncer(), PluginViews.Over(scope.ServiceProvider.GetRequiredService<ReeveDbContext>()), global::NSubstitute.Substitute.For<global::Reeve.Application.Devices.IDeviceViewerSnapshotProvider>()));
    }

    public async Task RecordOutageAsync(Guid instanceId)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IPluginInstanceOutage>().RecordAsync(instanceId, CancellationToken.None);
    }

    public async Task HearAsync(AnnouncementReplica other)
    {
        var published = other.Bus.Published.ToArray();
        other.Bus.Published.Clear();
        foreach (var (channel, payload) in published)
        {
            await Bus.DeliverAsync(channel, payload);
            if (channel == ClusterChannels.Changes)
            {
                await ReloadDevicesAsync();
            }
        }
    }

    public Task ReloadDevicesAsync() => services.GetRequiredService<IConfigSnapshot>().ReloadAsync(CancellationToken.None);

    public async ValueTask DisposeAsync()
    {
        foreach (var sink in sinks)
        {
            await sink.DisposeAsync();
        }

        await services.DisposeAsync();
    }
}

internal sealed class CorrelationProbe : IOnboardingCorrelationService
{
    public Func<Task>? Next { get; set; }

    public async Task CorrelateDeviceAsync(
        Guid pluginInstanceId, string deviceExternalId, string deviceRef, CancellationToken cancellationToken = default)
    {
        var next = Next;
        Next = null;
        if (next is not null)
        {
            await next();
        }
    }

    public Task CorrelateCommissionedNodeAsync(Guid pluginInstanceId, string nodeId, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}
