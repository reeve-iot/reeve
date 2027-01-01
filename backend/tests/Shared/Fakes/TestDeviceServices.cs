using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Generations;
using Reeve.Application.Telemetry;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Cameras.Motion;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.CommandLog;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Devices.Reading;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Tests.Shared.Fakes;
using DeviceService = Reeve.Infrastructure.Devices.DeviceService;

namespace Reeve.Tests.Shared;

internal static partial class TestDeviceServices
{
    public static DeviceService Create(
        ReeveDbContext db,
        ISystemClock clock,
        IPluginInstanceManager? plugins = null,
        IDeviceRealtimeNotifier? notifier = null,
        CommandLogWriter? commandLog = null,
        IAuthorizationService? authorization = null,
        ICurrentUserAccessor? accessor = null,
        DeviceAccessContextProvider? accessContexts = null,
        ICameraPtzQuietWindow? ptzQuietWindow = null,
        ILogger<DeviceService>? logger = null,
        SessionLossReader? sessionLoss = null,
        ILiveDeviceStates? liveStates = null,
        IConfigView<PluginConfig>? pluginConfig = null,
        IConfigView<DeviceState>? deviceState = null,
        IConfigView<AccessState>? access = null,
        DeviceIngestViewCache? ingestViews = null)
    {
        authorization ??= new AuthorizationService(db, AccessViews.Over(db), HomeConfigs.Over(db), clock);
        accessor ??= AccessorWithoutPrincipal();
        access ??= AccessViews.Over(db);
        accessContexts ??= new DeviceAccessContextProvider(
            access, authorization, accessor, HomeConfigs.Over(db), NullLogger<DeviceAccessContextProvider>.Instance);
        sessionLoss ??= new SessionLossReader(
            Substitute.For<IAdapterSessionPresence>(),
            new SettableConfigView<DeploymentState>(DeploymentStates.Of()),
            NullLogger<SessionLossReader>.Instance);
        liveStates ??= new FakeLiveDeviceStates(StoredRowsOf(db)) { HoldsStoredCommands = true };
        pluginConfig ??= PluginViews.Over(db);
        var reads = StoredRowsOf(db) ?? new ServiceCollection().AddSingleton(db).BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();
        deviceState ??= new ComputedConfigView<DeviceState>(() => ReadDeviceState(reads));
        ingestViews ??= new DeviceIngestViewCache(
            reads, clock, new FakeClusterBus(), new DeviceIngestViewPending(), deviceState);
        var details = new DeviceDetails(
            deviceState, access, pluginConfig, ingestViews, liveStates, sessionLoss, accessContexts, clock);
        return new DeviceService(
            db,
            clock,
            plugins ?? Substitute.For<IPluginInstanceManager>(),
            notifier ?? Substitute.For<IDeviceRealtimeNotifier>(),
            new DomainMetrics(new TestMeterFactory()),
            commandLog ?? DefaultCommandLog(db),
            authorization,
            accessor,
            accessContexts,
            ptzQuietWindow ?? Substitute.For<ICameraPtzQuietWindow>(),
            logger ?? NullLogger<DeviceService>.Instance,
            sessionLoss,
            liveStates,
            pluginConfig,
            details);
    }

    internal static DeviceState ReadDeviceState(IServiceScopeFactory scopes)
    {
        using var scope = scopes.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return DeviceState.Load(DeviceStateLoader.LoadAsync(database, CancellationToken.None).GetAwaiter().GetResult());
    }

    private static partial CommandLogWriter DefaultCommandLog(ReeveDbContext db);

    private static ICurrentUserAccessor AccessorWithoutPrincipal()
    {
        var accessor = Substitute.For<ICurrentUserAccessor>();
        accessor.Principal.Returns((System.Security.Claims.ClaimsPrincipal?)null);
        return accessor;
    }

    private static IServiceScopeFactory? StoredRowsOf(ReeveDbContext db)
    {
        if (!db.Database.IsNpgsql())
        {
            return null;
        }

        var connectionString = db.Database.GetConnectionString();
        return new ServiceCollection()
            .AddScoped(_ => new ReeveDbContext(
                new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).UseTimescaleDb().Options))
            .BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();
    }
}
