using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReeveWorkflow.Core.Expressions;
using Reeve.Application.Helpers;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Plugins;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Tests.Shared;
using AwesomeAssertions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;

namespace Reeve.Infrastructure.IntegrationTests.Machine;

internal sealed record SeededOwner(Guid UserId, string DatabaseName);

internal static class ReeveMachinePostgresWorlds
{
    private static readonly JsonSerializerOptions SinkOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static SeededOwner SeedOwner(string databaseName, bool memberOfTheHousehold = true)
    {
        var db = TestDbContextFactory.Create(databaseName);
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        if (memberOfTheHousehold)
        {
            db.UserRoles.Add(new UserRole(userId, SeedIds.HouseholdMemberRoleId, DateTimeOffset.UtcNow));
            db.SaveChanges();
        }

        return new SeededOwner(userId, databaseName);
    }

    public static async Task<Guid> SeedTriggerAsync(string databaseName, Guid ownerId)
    {
        var db = TestDbContextFactory.Create(databaseName, ensureFresh: false, ensureCreated: false);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Trigger host", null, "{}", null, null, true, ownerId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);
        var triggerId = Guid.NewGuid();
        await db.SeedWaitableTriggerAsync(workflow.Id, ownerId, triggerId);
        return triggerId;
    }

    public static Guid SeedLight(
        string databaseName, int brightness, Guid? roomId = null, bool isOn = true, IReadOnlyList<CanonicalUnmappedProperty>? unmapped = null)
    {
        var db = TestDbContextFactory.Create(databaseName, ensureFresh: false, ensureCreated: false);
        var now = DateTimeOffset.UtcNow;
        var deviceId = Guid.NewGuid();
        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var source = new DeviceSource(instanceId, $"ext-{deviceId:N}", nameof(DeviceType.Light), "1.0", now);
        db.LogicalDevices.Add(new LogicalDevice(deviceId, nameof(DeviceType.Light), "Lamp", roomId: roomId, source, now));
        db.SaveChanges();

        var state = new LightDevice(deviceId, source.ExternalId, "Lamp", Online: true, LastUpdateUtc: now, IsOn: isOn, Brightness: brightness, UnmappedProperties: unmapped);
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
        [
            new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, true, "light.isOn"),
            new CapabilityAvailability("light.brightness", CapabilityKind.Number, true, "light.brightness"),
        ]);
        db.DeviceCurrentStates.Add(new DeviceCurrentState(
            source.Id,
            JsonDocument.Parse("{}"),
            now,
            now,
            JsonSerializer.SerializeToDocument(state, state.GetType(), SinkOptions),
            capabilityDescriptorJson: JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options)));
        db.SaveChanges();
        return deviceId;
    }

    public static Guid SeedHelper(string databaseName, HelperType type, string valueJson, Guid ownerId)
    {
        var db = TestDbContextFactory.Create(databaseName, ensureFresh: false, ensureCreated: false);
        var id = Guid.NewGuid();
        db.Helpers.Add(new Helper(id, type, $"h{id:N}", "Helper", valueJson, "{}", null, ownerId, DateTimeOffset.UtcNow));
        db.SaveChanges();
        return id;
    }

    public static MachineWorld Build(
        SeededOwner owner, WorkflowDefinition graph, ReeveMachineEffects effects, ReeveMachineWorldOptions? options = null) =>
        ReeveMachineWorlds.Build(graph, effects, InDatabase(owner, options));

    public static MachineWorld Build(
        SeededOwner owner, MachineCompiledWorkflow compiled, ReeveMachineEffects effects, ReeveMachineWorldOptions? options = null) =>
        ReeveMachineWorlds.Build(compiled, effects, InDatabase(owner, options));

    public static Task<MachineCompiledWorkflow> CompileAsync(SeededOwner owner, WorkflowDefinition graph, ReeveMachineWorldOptions? options = null) =>
        ReeveMachineWorlds.CompileAsync(graph, InDatabase(owner, options));

    public static Func<TimeProvider, IHelperResolver> HelpersOver(SeededOwner owner) =>
        _ => HelperContexts.Resolver(new DatabaseScopeFactory(TestDbContextFactory.ConnectionStringForTestDatabase(owner.DatabaseName)));

    public static async Task<RecordedRun> RecordAsync(
        string name, Func<ReeveMachineEffects, MachineWorld> build, bool cut)
    {
        var run = await ReeveMachineChecks.RecordAsync(name, build);
        if (cut)
        {
            var report = await MachineHarness.CutAnywhereAsync(new MachineScenario(name, () => build(new ReeveMachineEffects())));
            report.Cuts.Should().BeGreaterThan(0);
        }

        return run;
    }

    private static ReeveMachineWorldOptions InDatabase(SeededOwner owner, ReeveMachineWorldOptions? options)
    {
        options ??= new();
        return options with
        {
            Owner = owner.UserId,
            Mode = MachineLeafMode.Awaited,
            Configure = (services, built) =>
            {
                services.AddScoped(_ => TestDbContextFactory.Create(owner.DatabaseName, ensureFresh: false, ensureCreated: false));
                services.AddScoped<IAuthorizationService>(provider =>
                {
                    var db = provider.GetRequiredService<ReeveDbContext>();
                    return new AuthorizationService(db, AccessViews.Over(db), HomeConfigs.Over(db), provider.GetRequiredService<ISystemClock>());
                });
                services.AddSingleton(TestMatchGate.NothingProjected);
                services.AddIngestViewCaching();
                options.Configure?.Invoke(services, built);
            },
        };
    }
}

internal sealed class DatabaseScopeFactory(string connectionString) : IServiceScopeFactory
{
    public IServiceScope CreateScope() =>
        new ContextScope(new ReeveDbContext(TestContextOptions.Plain(connectionString).Options));

    private sealed class ContextScope(ReeveDbContext context) : IServiceScope, IServiceProvider
    {
        public IServiceProvider ServiceProvider => this;

        public object? GetService(Type serviceType) => serviceType == typeof(ReeveDbContext) ? context : null;

        public void Dispose() => context.Dispose();
    }
}

internal sealed class ReeveMachineHelpers(string databaseName, Guid helperId, string initialValueJson)
{
    private bool begun;

    public List<string> Finished { get; } = [];

    public void BeginWorld()
    {
        CloseWorld();
        begun = true;
        using var db = TestDbContextFactory.Create(databaseName, ensureFresh: false, ensureCreated: false);
        db.Helpers.Where(helper => helper.Id == helperId).ExecuteUpdate(set => set.SetProperty(helper => helper.ValueJson, initialValueJson));
    }

    public void CloseWorld()
    {
        if (!begun)
            return;
        begun = false;
        using var db = TestDbContextFactory.Create(databaseName, ensureFresh: false, ensureCreated: false);
        Finished.Add(db.Helpers.AsNoTracking().Single(helper => helper.Id == helperId).ValueJson);
    }

    public void Register(IServiceCollection services, ReeveMachineEffects effects) =>
        services.AddSingleton<IHelperService>(provider =>
            new HelperService(
                new DatabaseScopeFactory(TestDbContextFactory.ConnectionStringForTestDatabase(databaseName)),
                new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
                provider.GetRequiredService<Reeve.Application.Abstractions.ISystemClock>(),
                Options.Create(new HelpersOptions { MaxHelpers = 500 }),
                ExpressionDependencyWalker.Instance,
                new NoOpHelperEvaluationRequests(),
                new HelperTypedTreeCache(),
                HelperContexts.Builder(new DatabaseScopeFactory(TestDbContextFactory.ConnectionStringForTestDatabase(databaseName)), provider.GetRequiredService<Reeve.Application.Abstractions.ISystemClock>(), HomeConfigs.Default),
                new FakeLiveHelperValues(new DatabaseScopeFactory(TestDbContextFactory.ConnectionStringForTestDatabase(databaseName))),
                HelperContexts.Devices(new DatabaseScopeFactory(TestDbContextFactory.ConnectionStringForTestDatabase(databaseName))),
                HelperContexts.Helpers(new DatabaseScopeFactory(TestDbContextFactory.ConnectionStringForTestDatabase(databaseName))), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>()));
}
