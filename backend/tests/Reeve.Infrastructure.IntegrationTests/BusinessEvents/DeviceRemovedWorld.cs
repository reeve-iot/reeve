using System.Data.Common;
using System.Security.Claims;
using System.Threading.Channels;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Plugins;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Changes;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.IntegrationTests.Devices;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Reeve.Workloads.Testing;
using TestPluginFlows = Reeve.Infrastructure.IntegrationTests.Plugins.TestPluginFlows;
using TestPluginHealth = Reeve.Infrastructure.IntegrationTests.Plugins.TestPluginHealth;

namespace Reeve.Infrastructure.IntegrationTests.BusinessEvents;

internal sealed class DeviceRemovedWorld : IAsyncDisposable
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);

    public static readonly DateTimeOffset Now = new(2026, 10, 8, 12, 0, 0, TimeSpan.Zero);

    private readonly Channel<IReadOnlyList<Guid>> removed = Channel.CreateUnbounded<IReadOnlyList<Guid>>();
    private readonly TestClock clock = new(Now);

    public BackendTestCluster Cluster { get; private set; } = null!;

    public AlertChanges Changes { get; } = new();

    public FailingAlertWrite Faults { get; } = new();

    public IServiceProvider Main => Cluster.Silos[0].Main;

    public static async Task<DeviceRemovedWorld> StartAsync()
    {
        var world = new DeviceRemovedWorld();
        world.Cluster = await BackendTestCluster.StartAsync(0, new SiloSetup
        {
            Services = world.ConfigureMain,
            Silo = BusinessEventChannel.Add,
        });
        try
        {
            await world.Cluster.AddSiloAsync();
        }
        catch
        {
            await world.Cluster.DisposeAsync();
            throw;
        }

        return world;
    }

    public ReeveDbContext Open() =>
        new(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(Cluster.ConnectionString).UseTimescaleDb()
            .WithApplicationServices().Options);

    public async Task<LogicalDevice> AddDeviceAsync(params Guid[] instanceIds)
    {
        await using var db = Open();
        var instances = instanceIds.Length == 0 ? [Guid.NewGuid()] : instanceIds;
        foreach (var instanceId in instances)
        {
            if (!await db.PluginInstances.AnyAsync(instance => instance.Id == instanceId))
            {
                db.SeedPluginInstance(instanceId);
            }
        }

        var device = new LogicalDevice(Guid.NewGuid(), "Light", "Lamp", null,
            new DeviceSource(instances[0], Guid.NewGuid().ToString("N"), "Light", "1.0.0", Now), Now);
        foreach (var instanceId in instances.Skip(1))
        {
            device.AttachSource(new DeviceSource(instanceId, Guid.NewGuid().ToString("N"), "Light", "1.0.0", Now), Now);
        }

        db.LogicalDevices.Add(device);
        await db.SaveChangesAsync();
        return device;
    }

    public async Task RaiseAlertAsync(Guid deviceId)
    {
        var kind = AlertKindCatalog.All["device.dependencies_broken"];
        await Main.GetRequiredService<IAlertRegistry>().RaiseAsync(new AlertRaiseRequest(
            DeviceModelAlerts.FingerprintOfDevice(deviceId), IssueSeverity.Error,
            new AlertPayload("Broken.", null, null, kind.DocumentationPath, null), Now));
        await Changes.NextAsync();
    }

    public async Task<bool> AlertOpenAsync(Guid deviceId)
    {
        var hash = DeviceModelAlerts.FingerprintOfDevice(deviceId).Hash;
        await using var db = Open();
        return await db.AlertRows.AsNoTracking().AnyAsync(row => row.Fingerprint == hash && row.Active);
    }

    public async Task<IReadOnlyList<Guid>> RemovedAsync()
    {
        using var hang = new CancellationTokenSource(Generous);
        return await removed.Reader.ReadAsync(hang.Token);
    }

    public bool HeardNothingMore() => !removed.Reader.TryPeek(out _);

    public async Task<int> WaitingEventsAsync()
    {
        await using var db = Open();
        return await db.Set<BusinessEventRow>().CountAsync();
    }

    public Task AllDeliveredAsync() => Spin.UntilAsync(async () => await WaitingEventsAsync() == 0, Generous);

    public Task WaitsForALockOrEndedAsync(Task operation) =>
        Spin.UntilAsync(
            async () =>
            {
                if (operation.IsCompleted)
                {
                    return true;
                }

                await using var db = Open();
                return await db.Database.SqlQueryRaw<int>(
                    "SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'")
                    .SingleAsync() > 0;
            },
            Generous);

    public LogicalDeviceService LogicalDevices(IServiceProvider scope)
    {
        var db = scope.GetRequiredService<ReeveDbContext>();
        var currentUser = Substitute.For<ICurrentUserAccessor>();
        currentUser.UserId.Returns(Guid.NewGuid());
        currentUser.Principal.Returns((ClaimsPrincipal?)null);
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.GetEffectiveDeviceAccessAsync(Arg.Any<Guid>(), Arg.Any<Guid>())
            .Returns(call => Task.FromResult(
                new Reeve.Contracts.EffectiveDeviceAccessResponse((Guid)call[1], true, true, "RolePermissions", null)));
        authorization.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(["devices.view", "devices.control", "devices.manage"]));
        return new LogicalDeviceService(db, Substitute.For<IDeviceModelGate>(), Substitute.For<IDeviceModelJobSignal>(), clock,
            Substitute.For<ILogicalDeviceRealtimeNotifier>(), NullLogger<LogicalDeviceService>.Instance, currentUser, authorization,
            Substitute.For<IDeviceModelAlerts>(), scope.GetRequiredService<IBusinessEvents>(),
            Substitute.For<ISourceRemovalNotifier>(), new NoWorkflowDraftRewrites(), new FakeLiveDeviceStates(),
            new RecordingSourceSwitches(), new RecordingDefinitionAnnouncer(), PluginViews.Over(db),
            Substitute.For<IDeviceViewerSnapshotProvider>());
    }

    public PluginManagementService Plugins(IServiceProvider scope)
    {
        var db = scope.GetRequiredService<ReeveDbContext>();
        var instances = Substitute.For<IPluginInstanceManager>();
        return new PluginManagementService(
            db,
            Substitute.For<IDeviceModelGate>(),
            Substitute.For<IDeviceModelJobSignal>(),
            new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]), instancelessPluginTypeIds: null),
            new Reeve.Infrastructure.Secrets.SecretProviderRegistry([]),
            instances,
            Substitute.For<Reeve.Infrastructure.Plugins.Operations.IPluginOperations>(),
            Substitute.For<IAuditWriter>(),
            IntegrationSettingsStoreTestFactory.Create(db, TestDbContextFactory.DataProtectionProvider, NullLogger<IntegrationSettingsStore>.Instance),
            Substitute.For<IAuthorizationService>(),
            clock,
            new FixedOptions(new PluginsOptions()),
            HostModuleStore.ConsentStore(db),
            HostModuleStore.InstanceRepository(db),
            HostModuleStore.Context(db),
            replicaIdentity: Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>(),
            activeUpdates: Substitute.For<IActivePluginUpdates>(),
            consentEnforcer: null,
            workloadParameterSecretCodec: new Reeve.Workloads.Core.WorkloadParameterSecretCodec(
                Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("plugin-management-tests")),
            businessEvents: scope.GetRequiredService<IBusinessEvents>(),
            artifactStore: Substitute.For<IPluginArtifactStore>(),
            pluginTypes: Substitute.For<IPluginTypeView>(),
            pluginHealthView: TestPluginHealth.Local(Substitute.For<IPluginInstanceManager>()),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All,
            providerSwitchGate: Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(),
            flows: TestPluginFlows.InProcess(instances),
            switches: new RecordingSourceSwitches(),
            oauthTokenStore: TestPluginSignIn.Tokens(),
            reauthAlert: TestPluginSignIn.Alert());
    }

    public InfrastructureDeviceEventSink Sink(Guid instanceId) =>
        new(
            instanceId,
            Main.GetRequiredService<IServiceScopeFactory>(),
            Main.GetRequiredService<DeviceIngestViewCache>(),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance),
            clock,
            NullLogger<InfrastructureDeviceEventSink>.Instance,
            pluginTypeId: null);

    public ValueTask DisposeAsync() => Cluster.DisposeAsync();

    private void ConfigureMain(IServiceCollection services)
    {
        GateTestKit.AddGate(services);
        services.AddLogging();
        services.AddSingleton<IAlertChangeNotifier>(Changes);
        services.AddAlertStore();
        services.AddSingleton<IOpenAlertReader, EfOpenAlertReader>();
        services.AddSingleton<IClusterBus>(new FakeClusterBus());
        services.AddSingleton<IChangeChannel, ChangeChannel>();
        services.AddChangeWatch();
        services.AddIngestViewCaching();
        services.AddSingleton<IInterceptor>(Faults);
        services.AddDbContext<ReeveDbContext>((provider, options) => options
            .UseNpgsql(Cluster.ConnectionString)
            .UseTimescaleDb()
            .WithIngestViewCaching(provider)
            .AddInterceptors(provider.GetServices<IInterceptor>()));
        services.AddSingleton<ISystemClock>(clock);
        services.AddSingleton<IDeviceRealtimeNotifier, NoOpDeviceRealtimeNotifier>();
        services.AddSingleton(Substitute.For<ILogicalDeviceRealtimeNotifier>());
        services.AddSingleton(Substitute.For<IDeviceViewerSnapshotProvider>());
        services.AddScoped<IPluginDeviceRuntimeService, PluginDeviceRuntimeService>();
        services.AddSingleton(Substitute.For<IDeviceModelAlerts>());
        services.AddSingleton(Substitute.For<Reeve.Application.Helpers.IHelperDeviceRenameHandler>());
        services.AddSingleton(Substitute.For<Reeve.Infrastructure.Devices.MissingReferences.IDeviceKeptForMetersAlerts>());
        services.AddSingleton<TelemetryLastValues>();
        services.AddSingleton(removed.Writer);
        services.AddBusinessEvents();
        services.AddBusinessEvent<DeviceRemoved>("devices.removed");
        services.AddFollower<AlertsDomainGrain, DeviceRemoved, RemovedDeviceAlerts>();
        services.AddFollower<FirstDomainGrain, DeviceRemoved, HearsRemovals>();
    }

    private sealed class FixedOptions(PluginsOptions value) : IOptionsMonitor<PluginsOptions>
    {
        public PluginsOptions CurrentValue => value;

        public PluginsOptions Get(string? name) => value;

        public IDisposable? OnChange(Action<PluginsOptions, string?> listener) => null;
    }
}

internal sealed class HearsRemovals(ChannelWriter<IReadOnlyList<Guid>> heard) : IFollow<DeviceRemoved>
{
    public Task HandleAsync(DeviceRemoved happened, IEventContext context, CancellationToken ct)
    {
        context.AfterCommit(_ =>
        {
            heard.TryWrite(happened.DeviceIds);
            return Task.CompletedTask;
        });
        return Task.CompletedTask;
    }
}

internal sealed class AlertChanges : IAlertChangeNotifier
{
    private static readonly TimeSpan HangBound = TimeSpan.FromSeconds(60);

    private readonly Channel<AlertChange> changes = Channel.CreateUnbounded<AlertChange>();

    public Task NotifyAsync(AlertChange change, CancellationToken cancellationToken)
    {
        changes.Writer.TryWrite(change);
        return Task.CompletedTask;
    }

    public async Task<AlertChange> NextAsync()
    {
        using var hang = new CancellationTokenSource(HangBound);
        return await changes.Reader.ReadAsync(hang.Token);
    }
}

internal sealed class FailingAlertWrite : DbCommandInterceptor
{
    private int toFail;
    private int failed;

    public int Failed => Volatile.Read(ref failed);

    public void FailOnce() => Interlocked.Exchange(ref toFail, 1);

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Check(command);
        return ValueTask.FromResult(result);
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        Check(command);
        return ValueTask.FromResult(result);
    }

    private void Check(DbCommand command)
    {
        if (command.CommandText.Contains("UPDATE core.alerts ", StringComparison.Ordinal)
            && Interlocked.Exchange(ref toFail, 0) == 1)
        {
            Interlocked.Increment(ref failed);
            throw new TimeoutException("The database is away.");
        }
    }
}
