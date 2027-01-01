using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orleans;
using Orleans.Hosting;
using Orleans.Metadata;
using Orleans.Runtime;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Generations;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.CommandLog;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains;

internal sealed record SeededDevice(Guid DeviceId, Guid SourceId, Guid PluginInstanceId, string ExternalId, string Name);

public sealed class LiveDeviceWorld : IAsyncLifetime
{
    private static readonly JsonSerializerOptions StateOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private BackendTestCluster cluster = null!;
    private CommandLogWriter? commandLog;

    internal static DateTimeOffset ReportedAt => DeviceRows.Start.AddMinutes(1);

    internal WatchedTime Time { get; } = new();

    internal CommandCounter Commands { get; } = new();

    internal CommandCounter SiloCommands { get; } = new();

    internal HeldStatement SiloHold { get; } = new();

    internal ActivationTurns Activations { get; } = new();

    internal TestClock Clock { get; } = new(DeviceRows.Start);

    internal string ConnectionString => cluster.ConnectionString;

    internal DeviceStateWriter Writer => cluster.Silos[0].Main.GetRequiredService<DeviceStateWriter>();

    internal IBackendCluster Backend => cluster.Silos[0].Main.GetRequiredService<IBackendCluster>();

    internal GrainDeviceStates States => new(Backend, Writer, Replicas, Lifetime);

    internal BackendReplicas Replicas => cluster.Silos[0].Replicas;

    internal IHostApplicationLifetime Lifetime => cluster.Silos[0].Main.GetRequiredService<IHostApplicationLifetime>();

    internal CommandLogWriter CommandLog => commandLog ??= TestCommandLogs.Over(() => Options([]).Options);

    public async ValueTask InitializeAsync()
    {
        cluster = await BackendTestCluster.StartAsync(0, new SiloSetup
        {
            Clock = Time,
            Services = services => DeviceRows.AddDeviceServices(services, DeviceRows.Pooled(cluster.ConnectionString), SiloCommands, SiloHold),
            Silo = silo => silo.Services.AddSingleton<IConfigureGrainContextProvider>(Activations),
        });
        await cluster.AddSiloAsync();
    }

    public async ValueTask DisposeAsync()
    {
        SiloHold.Release();
        await cluster.DisposeAsync();
    }

    internal ReeveDbContext Database(params IInterceptor[] interceptors) => new(Options(interceptors).Options);

    internal ServiceProvider Services(ILiveDeviceStates states, Action<IServiceCollection>? more = null)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => Database());
        services.AddSingleton(states);
        services.AddSingleton<ISystemClock>(Clock);
        more?.Invoke(services);
        return services.BuildServiceProvider();
    }

    internal ServiceProvider InvalidatingServices(Action<IServiceCollection>? more = null)
    {
        var services = new ServiceCollection();
        GateTestKit.AddGate(services);
        services.AddLogging();
        services.AddSingleton<ILiveDeviceStates>(States);
        services.AddIngestViewCaching();
        services.AddScoped(provider =>
        {
            var options = Options([]);
            options.WithIngestViewCaching(provider);
            return new ReeveDbContext(options.Options);
        });
        services.AddSingleton<ISystemClock>(Clock);
        more?.Invoke(services);
        return services.BuildServiceProvider();
    }

    internal void Offer(SeededDevice device, CanonicalContracts.CanonicalDevice state, long version) =>
        Writer.Offer(
            new DeviceStateRow(device.SourceId, device.DeviceId, null, Json(state), ReportedAt, null, version), true);

    internal DeviceIngestViewCache IngestViews(IServiceProvider services) =>
        new(
            services.GetRequiredService<IServiceScopeFactory>(),
            Clock,
            new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus(),
            new DeviceIngestViewPending(),
            new FakeDeviceView());

    internal static string Json(CanonicalContracts.CanonicalDevice state) =>
        JsonSerializer.Serialize(state, state.GetType(), StateOptions);

    internal static string Json(CapabilityAvailabilityDescriptor descriptor) =>
        JsonSerializer.Serialize(descriptor, CapabilityDescriptorSerialization.Options);

    internal async Task<SeededDevice> SeedAsync(
        CanonicalContracts.CanonicalDevice stored,
        CapabilityAvailabilityDescriptor? descriptor = null,
        string? raw = null,
        string? name = null,
        SourceHealth health = SourceHealth.Online,
        Guid? pluginInstanceId = null)
    {
        var seeded = new SeededDevice(
            Guid.NewGuid(), Guid.Empty, pluginInstanceId ?? Guid.NewGuid(), Guid.NewGuid().ToString("N"),
            name ?? $"Device-{Guid.NewGuid():N}");
        await using var database = Database();
        if (pluginInstanceId is null)
        {
            database.SeedPluginInstance(seeded.PluginInstanceId);
        }

        var type = stored.Type.ToString();
        var source = new DeviceSource(seeded.PluginInstanceId, seeded.ExternalId, type, "1.0", DeviceRows.Start);
        var device = new LogicalDevice(seeded.DeviceId, type, seeded.Name, null, source, DeviceRows.Start);
        device.RecordSourceHealth(source.Id, health, DeviceRows.Start);
        database.LogicalDevices.Add(device);
        database.DeviceCurrentStates.Add(new DeviceCurrentState(
            source.Id,
            raw is null ? null : JsonDocument.Parse(raw),
            DeviceRows.Start,
            DeviceRows.Start,
            JsonDocument.Parse(Json(stored)),
            capabilityDescriptorJson: descriptor is null ? null : JsonDocument.Parse(Json(descriptor))));
        await database.SaveChangesAsync();
        return seeded with { SourceId = source.Id };
    }

    internal async Task<long> ReportAsync(SeededDevice device, CanonicalContracts.CanonicalDevice? state, string? raw = null, DateTimeOffset? reportedAtUtc = null)
    {
        var before = await RowAsync(device.SourceId);
        var answers = await Grain(device.DeviceId).ReportAsync(
        [
            new DeviceReport(device.SourceId, raw, state is null ? null : Json(state), ReportedAt, null, [], reportedAtUtc),
        ]);
        var accepted = answers.Should().ContainSingle().Which.Should().BeOfType<DeviceReportAnswer.Accepted>().Subject;
        (await RowAsync(device.SourceId)).Should().Be(before, "the writer never stores while the clock stands still");
        return accepted.StateVersion;
    }

    internal IDeviceGrain Grain(Guid deviceId) => Backend.Grains.GetGrain<IDeviceGrain>(deviceId);

    internal Task<StoredRow?> RowAsync(Guid sourceId) => DeviceRows.ReadAsync(ConnectionString, sourceId);

    internal async Task<HeldSourceState> HeldAsync(Guid deviceId, Guid sourceId) =>
        (await Grain(deviceId).ReadAsync([sourceId])).Sources.Single(source => source.SourceId == sourceId);

    internal async Task<Guid> SeedMemberAsync(Guid? role = null, string name = "Member")
    {
        await using var database = Database();
        var id = Guid.NewGuid();
        database.Users.Add(new User(id, $"user-{id:N}", name, null, UserStatus.Active, false));
        database.UserRoles.Add(new UserRole(id, role ?? SeedIds.HouseholdMemberRoleId, DeviceRows.Start));
        await database.SaveChangesAsync();
        return id;
    }

    internal async Task<Guid> SeedAuditReaderAsync()
    {
        var userId = await SeedMemberAsync(name: "Auditor");
        await using var database = Database();
        var role = new Role(Guid.NewGuid(), $"audit-{userId:N}", "Reads the audit log", false);
        database.Roles.Add(role);
        database.RolePermissions.Add(new RolePermission(role.Id, SeedIds.PermissionAuditViewId));
        database.UserRoles.Add(new UserRole(userId, role.Id, DeviceRows.Start));
        await database.SaveChangesAsync();
        return userId;
    }

    internal AuthorizationService Authorization(ReeveDbContext database) =>
        new(database, AccessViews.Over(database), HomeConfigs.Over(database), Clock);

    internal DeviceService DeviceService(
        ReeveDbContext database, IPluginInstanceManager plugins, ILiveDeviceStates states, SessionLossReader? sessionLoss = null,
        IConfigView<PluginConfig>? pluginConfig = null)
    {
        var authorization = Authorization(database);
        return TestDeviceServices.Create(
            database,
            Clock,
            plugins: plugins,
            commandLog: CommandLog,
            authorization: authorization,
            sessionLoss: sessionLoss,
            liveStates: states,
            pluginConfig: pluginConfig);
    }

    internal static (IPluginInstanceManager Manager, IInputPlugin Plugin, List<DeviceCommand> Sent) Plugin(SeededDevice device)
    {
        var sent = new List<DeviceCommand>();
        var plugin = Substitute.For<IInputPlugin>();
        plugin.SupportsTypedCommands.Returns(true);
        plugin.SendDeviceCommandAsync(Arg.Any<string>(), Arg.Do<DeviceCommand>(sent.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetInputPlugin(device.PluginInstanceId).Returns(plugin);
        manager.GetPluginTypeId(device.PluginInstanceId).Returns("test.plugin");
        return (manager, plugin, sent);
    }

    private DbContextOptionsBuilder<ReeveDbContext> Options(IInterceptor[] interceptors)
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>();
        options.UseNpgsql(ConnectionString).UseTimescaleDb().AddInterceptors([Commands, .. interceptors]);
        options.WithApplicationServices();
        return options;
    }
}

internal sealed class CommandCounter : DbCommandInterceptor
{
    private int commands;

    public int Count => Volatile.Read(ref commands);

    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        Interlocked.Increment(ref commands);
        return result;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref commands);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        Interlocked.Increment(ref commands);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref commands);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<object> ScalarExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    {
        Interlocked.Increment(ref commands);
        return result;
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref commands);
        return ValueTask.FromResult(result);
    }
}

internal sealed class ActivationTurns : IConfigureGrainContextProvider, IConfigureGrainContext
{
    private int ended;

    public int Ended => Volatile.Read(ref ended);

    public bool TryGetConfigurator(GrainType grainType, GrainProperties properties, out IConfigureGrainContext configurator)
    {
        configurator = this;
        return grainType == GrainType.Create("device");
    }

    public void Configure(IGrainContext context) =>
        context.ObservableLifecycle.Subscribe(
            nameof(ActivationTurns), GrainLifecycleStage.Last, cancelled =>
            {
                _ = Task.Factory.StartNew(
                    () => Interlocked.Increment(ref ended), CancellationToken.None, TaskCreationOptions.None,
                    TaskScheduler.Current);
                return Task.CompletedTask;
            });
}

internal sealed class HeldStatement : DbCommandInterceptor
{
    private TaskCompletionSource? released;
    private int armed;

    public void HoldNext()
    {
        released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref armed, 1);
    }

    public void Release() => released?.TrySetResult();

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref armed, 0) == 1)
        {
            await released!.Task.WaitAsync(cancellationToken);
        }

        return result;
    }
}
