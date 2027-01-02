using CmdScale.EntityFrameworkCore.TimescaleDB;
using System.Text.Json;
using Reeve.Infrastructure.Configuration.Managed;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Automations;
using Reeve.Application.Configuration;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Automations.Scripting;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Persistence.SeedData.DemoContent;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Devices;
using CanonicalDeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;
using CanonicalSensorDevice = Reeve.Contracts.Devices.Canonical.SensorDevice;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Blocks;
using IDeviceService = Reeve.Application.Devices.IDeviceService;
using IWorkflowService = Reeve.Application.Automations.IWorkflowService;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed partial class DemoContentBuilderTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private static readonly (string SourceId, string Type, string Room)[] Catalog =
    [
        ("living-room-ceiling-light", "light", "Living Room"),
        ("living-room-floor-lamp", "light", "Living Room"),
        ("living-room-tv-plug", "outlet", "Living Room"),
        ("living-room-blinds", "cover", "Living Room"),
        ("living-room-motion-sensor", "sensor", "Living Room"),
        ("living-room-ac", "climate", "Living Room"),
        ("living-room-tv", "mediaplayer", "Living Room"),
        ("living-room-vacuum", "vacuum", "Living Room"),
        ("kitchen-ceiling-spots", "switch", "Kitchen"),
        ("kitchen-coffee-outlet", "outlet", "Kitchen"),
        ("kitchen-leak-sensor", "sensor", "Kitchen"),
        ("kitchen-smoke-co-alarm", "smokecodetector", "Kitchen"),
        ("kitchen-gas-detector", "gasdetector", "Kitchen"),
        ("bedroom-bedside-lamp", "light", "Bedroom"),
        ("bedroom-climate-sensor", "sensor", "Bedroom"),
        ("bedroom-trv", "climate", "Bedroom"),
        ("bedroom-curtains", "cover", "Bedroom"),
        ("bedroom-humidifier", "humidifier", "Bedroom"),
        ("bathroom-dehumidifier", "humidifier", "Bathroom"),
        ("bathroom-towel-rail", "switch", "Bathroom"),
        ("bathroom-water-heater", "waterheater", "Bathroom"),
        ("bathroom-leak-sensor", "sensor", "Bathroom"),
        ("hallway-smoke-detector", "smokedetector", "Hallway"),
        ("front-door-lock", "lock", "Hallway"),
        ("front-door-contact", "sensor", "Hallway"),
        ("hallway-scene-controller", "scenecontroller", "Hallway"),
        ("hallway-alarm-panel", "alarmcontrolpanel", "Hallway"),
        ("garage-door", "cover", "Garage"),
        ("garden-outdoor-light", "light", "Garden"),
        ("garden-weather-station", "sensor", "Garden"),
        ("garden-soil-probe", "sensor", "Garden"),
        ("garden-irrigation-valve", "valve", "Garden"),
        ("garden-siren", "siren", "Garden"),
        ("utility-energy-meter", "sensor", "Utility"),
        ("utility-water-main-valve", "valve", "Utility"),
    ];

    internal static async Task<(DemoContentTarget Target, Dictionary<string, Guid> Inventory, Dictionary<string, string> Rooms)>
        SeedInventoryAsync(ReeveDbContext dbContext)
    {
        var home = new Home(Guid.NewGuid(), "Owner Home", Now);
        dbContext.Homes.Add(home);
        var owner = new User(Guid.NewGuid(), "owner", "Owner", "owner@test.local", UserStatus.Active, false);
        dbContext.Users.Add(owner);

        var instance = await dbContext.PluginInstances.FirstOrDefaultAsync(p => p.PluginTypeId == "virtual-devices");
        if (instance is null)
        {
            instance = new PluginInstance(Guid.NewGuid(), "virtual-devices", "System Virtual Plugin", true, Now);
            dbContext.PluginInstances.Add(instance);
        }

        await dbContext.SaveChangesAsync();

        var inventory = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var rooms = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (sourceId, type, room) in Catalog)
        {
            var source = new DeviceSource(instance.Id, sourceId, type, null, Now);
            dbContext.DeviceSources.Add(source);
            await dbContext.SaveChangesAsync();
            var device = new LogicalDevice(Guid.NewGuid(), type, sourceId, null, source, Now);
            dbContext.LogicalDevices.Add(device);
            inventory[sourceId] = device.Id;
            rooms[sourceId] = room;
        }

        await dbContext.SaveChangesAsync();

        var target = new DemoContentTarget(home.Id, owner.Id, owner.Id, ManageFavorites: true);
        return (target, inventory, rooms);
    }

    internal static DemoContentBuilder CreateBuilder(
        ReeveDbContext dbContext,
        ReeveWorkflow.Core.Hosting.IWorkflowDefinitionSecrets? secrets = null,
        Reeve.Application.Auditing.IAuditWriter? audit = null,
        Reeve.Application.Automations.IAutomationService? automations = null,
        WorkflowBlockRegistry? blocks = null,
        Reeve.Infrastructure.BusinessEvents.IBusinessEvents? events = null,
        ISystemClock? clock = null) =>
        new(dbContext, dbContext.WorkflowStore(), WorkflowContextForTests.TransactionFor(dbContext),
            clock ?? new TestClock(Now),
            WorkflowContextForTests.DraftPublisherFor(dbContext, blocks ?? DemoBlocks()),
            secrets ?? new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(blocks ?? DemoBlocks(), null),
            audit ?? Substitute.For<Reeve.Application.Auditing.IAuditWriter>(),
            automations ?? Substitute.For<Reeve.Application.Automations.IAutomationService>(),
            events ?? Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(),
            Substitute.For<ILogger<DemoContentBuilder>>());

    internal static WorkflowBlockRegistry DemoBlocks() => new(
        [
            new IfElseBlockFactory(),
            new SendNotificationBlockFactory(),
            new ActivateSceneBlockFactory(),
            new WaitForDurationBlockFactory(),
            new SetPropertyBlockFactory(),
            new GetPropertyBlockFactory(),
            new AuthorizingSubWorkflowBlockFactory(),
            new IncrementHelperBlockFactory(),
        ],
        [], true);

    [Theory]
    [InlineData(false, "Demo house meter")]
    [InlineData(true, "Own meter")]
    public async Task BuildAsync_marks_the_demo_energy_meter_only_in_a_home_without_an_electricity_meter(bool hasOwnMeter, string expected)
    {
        var name = $"{nameof(BuildAsync_marks_the_demo_energy_meter_only_in_a_home_without_an_electricity_meter)}_{hasOwnMeter}";
        using var dbContext = TestDbContextFactory.Create(name, ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        var (target, inventory, rooms) = await SeedInventoryAsync(dbContext);
        if (hasOwnMeter)
        {
            dbContext.UtilityMeters.Add(new UtilityMeter(Guid.NewGuid(), "Own meter", Reeve.Domain.Entities.UtilityType.Electricity,
                inventory["utility-energy-meter"], "sensor.energy", "watt_hour", Reeve.Domain.Entities.MeasurementKind.CumulativeCounter, null, null, true, null, Now));
            await dbContext.SaveChangesAsync();
        }

        await CreateBuilder(dbContext).BuildAsync(target, inventory, rooms, CancellationToken.None);
        await CreateBuilder(dbContext).BuildAsync(target, inventory, rooms, CancellationToken.None);

        var meter = (await dbContext.UtilityMeters.AsNoTracking().ToListAsync()).Should().ContainSingle().Which;
        meter.Name.Should().Be(expected);
        meter.SourceDeviceId.Should().Be(inventory["utility-energy-meter"]);
        meter.MeasuresWholeSupply.Should().Be(!hasOwnMeter);
    }

    [Fact]
    public async Task BuildAsync_seeds_no_workflow_that_holds_the_script_block_and_publishes_every_one_without_it_registered()
    {
        var name = nameof(BuildAsync_seeds_no_workflow_that_holds_the_script_block_and_publishes_every_one_without_it_registered);
        using var dbContext = TestDbContextFactory.Create(name, ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        var (target, inventory, rooms) = await SeedInventoryAsync(dbContext);

        await CreateBuilder(dbContext).BuildAsync(target, inventory, rooms, CancellationToken.None);

        var stored = await dbContext.WorkflowStore().Workflows.AsNoTracking().Include(w => w.CurrentVersion).ToListAsync();
        stored.Should().NotBeEmpty().And.OnlyContain(w => w.CurrentVersion != null && !WorkflowScriptingSwitch.Holds(w.CurrentVersion.DefinitionJson));
        DemoBlocks().Find(WorkflowScriptingSwitch.ScriptBlockTypeId).Should().BeNull();
    }

    [Fact]
    public async Task BuildAsync_stores_each_seeded_workflow_as_the_secret_rules_answer_it_and_audits_the_bindings_after_the_commit()
    {
        var name = nameof(BuildAsync_stores_each_seeded_workflow_as_the_secret_rules_answer_it_and_audits_the_bindings_after_the_commit);
        using var dbContext = TestDbContextFactory.Create(name, ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        var (target, inventory, rooms) = await SeedInventoryAsync(dbContext);
        var secrets = new AnsweringSecrets();
        var audit = Substitute.For<IAuditWriter>();
        var committedWhenAudited = new List<int>();
        audit.When(a => a.WriteAsync(Arg.Any<Reeve.Application.Auditing.AuditEntry>(), Arg.Any<CancellationToken>())).Do(_ =>
        {
            using var reader = TestDbContextFactory.Create(name, ensureFresh: false, ensureCreated: false);
            committedWhenAudited.Add(reader.WorkflowStore().WorkflowVersions.Count());
        });

        await CreateBuilder(dbContext, secrets: secrets, audit: audit).BuildAsync(target, inventory, rooms, CancellationToken.None);

        var stored = await dbContext.WorkflowStore().Workflows.AsNoTracking().Include(w => w.CurrentVersion).ToListAsync();
        stored.Should().NotBeEmpty();
        secrets.Saves.Select(save => save.WorkflowId).Should().BeEquivalentTo(stored.Select(w => w.Id));
        secrets.Saves.Should().NotBeEmpty().And.OnlyContain(save => save.UserId == target.WorkflowOwnerUserId && save.Origin == WorkflowDefinitionOrigin.Edited);
        stored.Should().NotBeEmpty().And.OnlyContain(w => System.Text.Json.Nodes.JsonNode.DeepEquals(
                System.Text.Json.Nodes.JsonNode.Parse(w.CurrentVersion!.DefinitionJson), System.Text.Json.Nodes.JsonNode.Parse(secrets.Answers[w.Id])),
            "the version holds the definition the secret rules answered, not the one the seed wrote");
        var bound = audit.ReceivedCalls().Select(c => (Reeve.Application.Auditing.AuditEntry)c.GetArguments()[0]!).Where(e => e.Action == "secrets.bind").ToList();
        bound.Should().HaveCount(stored.Count).And.NotBeEmpty().And.OnlyContain(e => e.ActorUserId == target.WorkflowOwnerUserId);
        committedWhenAudited.Should().NotBeEmpty().And.OnlyContain(count => count >= stored.Count, "the bindings are audited once the seed has committed");
    }

    [Fact]
    public async Task BuildAsync_fails_whole_when_the_secret_rules_refuse_a_seeded_workflow()
    {
        var name = nameof(BuildAsync_fails_whole_when_the_secret_rules_refuse_a_seeded_workflow);
        using var dbContext = TestDbContextFactory.Create(name, ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        var (target, inventory, rooms) = await SeedInventoryAsync(dbContext);
        var audit = Substitute.For<IAuditWriter>();

        var act = () => CreateBuilder(dbContext, secrets: new RefusingSecrets(), audit: audit).BuildAsync(target, inventory, rooms, CancellationToken.None);

        await act.Should().ThrowAsync<WorkflowSecretSaveRefusedException>();
        using var reader = TestDbContextFactory.Create(name, ensureFresh: false, ensureCreated: false);
        (await reader.WorkflowStore().Workflows.CountAsync()).Should().Be(0, "a refused seed leaves no half-built content");
        (await reader.Automations.CountAsync()).Should().Be(0);
        audit.ReceivedCalls().Should().BeEmpty();
    }

    private sealed class AnsweringSecrets : IWorkflowDefinitionSecrets
    {
        public List<WorkflowSecretSave> Saves { get; } = [];

        public Dictionary<Guid, string> Answers { get; } = [];

        public ValueTask<WorkflowSecretAdmission> AdmitAsync(
            WorkflowSecretSave save, string? replacedDefinition, string definition, CancellationToken cancellationToken)
        {
            replacedDefinition.Should().BeNull("a seed writes a new workflow");
            Saves.Add(save);
            var document = System.Text.Json.Nodes.JsonNode.Parse(definition)!;
            var moved = document["nodes"]!.AsArray().OfType<System.Text.Json.Nodes.JsonObject>().First(node => node["position"] is System.Text.Json.Nodes.JsonObject);
            moved["position"]!["x"] = moved["position"]!["x"]!.GetValue<double>() + 1000;
            Answers[save.WorkflowId] = document.ToJsonString();
            return ValueTask.FromResult(new WorkflowSecretAdmission(Answers[save.WorkflowId], ["ref:vault:app/seed#value"], []));
        }

        public string Mask(string definitionJson) => definitionJson;

        public ValueTask<WorkflowSecretAdmission> AdmitRestoredAsync(
            WorkflowSecretSave save, string? replacedDefinition, string definition, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public IReadOnlyList<ReeveWorkflow.Abstractions.WorkflowDroppedSecret> PredictImportDrops(string definitionJson) => [];
    }

    private sealed class RefusingSecrets : IWorkflowDefinitionSecrets
    {
        public ValueTask<WorkflowSecretAdmission> AdmitAsync(
            WorkflowSecretSave save, string? replacedDefinition, string definition, CancellationToken cancellationToken) =>
            throw new WorkflowSecretSaveRefusedException("secret-refused", "A secret reference was refused.");

        public string Mask(string definitionJson) => definitionJson;

        public ValueTask<WorkflowSecretAdmission> AdmitRestoredAsync(
            WorkflowSecretSave save, string? replacedDefinition, string definition, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public IReadOnlyList<ReeveWorkflow.Abstractions.WorkflowDroppedSecret> PredictImportDrops(string definitionJson) => [];
    }

    [Fact]
    public async Task BuildAsync_creates_rooms_and_assigns_every_synced_device()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(BuildAsync_creates_rooms_and_assigns_every_synced_device), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        var (target, inventory, rooms) = await SeedInventoryAsync(dbContext);

        await CreateBuilder(dbContext).BuildAsync(target, inventory, rooms, CancellationToken.None);

        var createdRooms = await dbContext.Rooms.Where(r => r.HomeId == target.HomeId).ToListAsync();
        createdRooms.Select(r => r.Name).Should().Contain(new[] { "Living Room", "Kitchen", "Bedroom", "Hallway", "Garage", "Garden", "Utility" });

        var devices = await dbContext.LogicalDevices.Where(d => inventory.Values.Contains(d.Id)).ToListAsync();
        devices.Should().NotBeEmpty().And.OnlyContain(d => d.RoomId != null, "every synced device is assigned to its simulator-declared room");
    }

    [Fact]
    public async Task BuildAsync_assigns_a_room_to_a_device_that_was_updated_after_the_run_began()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(BuildAsync_assigns_a_room_to_a_device_that_was_updated_after_the_run_began), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        var (target, inventory, rooms) = await SeedInventoryAsync(dbContext);
        var updatedId = inventory["front-door-lock"];
        (await dbContext.LogicalDevices.SingleAsync(device => device.Id == updatedId)).Rename("Lock", Now.AddMinutes(1));
        await dbContext.SaveChangesAsync();

        await CreateBuilder(dbContext, clock: new SteppingClock(Now, TimeSpan.FromMinutes(2)))
            .BuildAsync(target, inventory, rooms, CancellationToken.None);

        var updated = await dbContext.LogicalDevices.AsNoTracking().SingleAsync(device => device.Id == updatedId);
        updated.RoomId.Should().NotBeNull();
        updated.UpdatedAtUtc.Should().BeAfter(Now.AddMinutes(1));
    }

    private sealed class SteppingClock(DateTimeOffset start, TimeSpan step) : ISystemClock
    {
        private DateTimeOffset next = start;

        public DateTimeOffset UtcNow
        {
            get
            {
                var read = next;
                next = read + step;
                return read;
            }
        }
    }

    [Fact]
    public async Task BuildAsync_creates_scenes_whose_actions_all_reference_real_synced_devices()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(BuildAsync_creates_scenes_whose_actions_all_reference_real_synced_devices), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        var (target, inventory, rooms) = await SeedInventoryAsync(dbContext);

        await CreateBuilder(dbContext).BuildAsync(target, inventory, rooms, CancellationToken.None);

        var scenes = await dbContext.Scenes.Include(s => s.DeviceActions).ToListAsync();
        scenes.Select(s => s.Name).Should().Contain(new[] { "Movie Night", "Good Morning", "Good Night", "Away Mode", "Welcome Home" });

        var deviceIds = inventory.Values.ToHashSet();
        foreach (var action in scenes.SelectMany(s => s.DeviceActions))
        {
            deviceIds.Should().Contain(action.LogicalDeviceId, "every scene action targets a real synced device");
            using var doc = JsonDocument.Parse(action.TargetValueJson);
            doc.RootElement.TryGetProperty("kind", out _).Should().BeTrue();
        }

        scenes.Should().NotBeEmpty().And.OnlyContain(s => s.DeviceActions.Count > 0, "no empty scenes are persisted");
        scenes.Should().NotBeEmpty().And.OnlyContain(s => !s.BypassExecutorPermissions, "a demo scene runs with the permissions of whoever activates it");
    }

    [Fact]
    public async Task BuildAsync_creates_automations_with_trigger_rows_and_valid_workflow_definitions()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(BuildAsync_creates_automations_with_trigger_rows_and_valid_workflow_definitions), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        var (target, inventory, rooms) = await SeedInventoryAsync(dbContext);

        await CreateBuilder(dbContext).BuildAsync(target, inventory, rooms, CancellationToken.None);

        var automations = await dbContext.Automations.ToListAsync();
        automations.Should().NotBeEmpty();

        foreach (var automation in automations)
        {
            var triggers = await dbContext.AutomationTriggers.CountAsync(t => t.AutomationId == automation.Id);
            triggers.Should().BeGreaterThan(0, $"automation '{automation.Name}' must have a trigger");
        }

        var workflows = await dbContext.WorkflowStore().Workflows.ToListAsync();
        workflows.Should().NotBeEmpty().And.OnlyContain(w => w.CurrentVersionId != null, "each demo workflow has a current published version");

        var stateChangeTriggers = await dbContext.AutomationTriggers.Where(t => t.TriggerTypeId == "StateChange").ToListAsync();
        var leakTrigger = stateChangeTriggers.FirstOrDefault(t => t.ConfigurationJson.Contains("leakDetected", StringComparison.Ordinal));
        leakTrigger.Should().NotBeNull();
        using var cfg = JsonDocument.Parse(leakTrigger!.ConfigurationJson);
        cfg.RootElement.TryGetProperty("deviceId", out var deviceId).Should().BeTrue();
        Guid.TryParse(deviceId.GetString(), out var parsed).Should().BeTrue();
        inventory.Values.Should().Contain(parsed);
    }

    [Fact]
    public async Task BuildAsync_lays_out_workflow_blocks_with_a_visible_horizontal_gap()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(BuildAsync_lays_out_workflow_blocks_with_a_visible_horizontal_gap), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        var (target, inventory, rooms) = await SeedInventoryAsync(dbContext);

        await CreateBuilder(dbContext).BuildAsync(target, inventory, rooms, CancellationToken.None);

        var versions = await dbContext.WorkflowStore().WorkflowVersions.ToListAsync();
        versions.Should().NotBeEmpty();

        const int nodeWidth = 220;
        var multiNode = 0;

        foreach (var version in versions)
        {
            using var doc = JsonDocument.Parse(version.DefinitionJson);
            var xs = doc.RootElement.GetProperty("nodes").EnumerateArray()
                .Select(n => n.GetProperty("position").GetProperty("x").GetDouble())
                .OrderBy(x => x)
                .ToList();

            if (xs.Count > 1)
            {
                multiNode++;
            }

            for (var i = 1; i < xs.Count; i++)
            {
                var gap = xs[i] - xs[i - 1];
                gap.Should().BeGreaterThan(
                    nodeWidth,
                    $"workflow {version.WorkflowId} blocks must not render edge-to-edge (step {gap}px must exceed the {nodeWidth}px node width)");
            }
        }

        multiNode.Should().BeGreaterThan(0, "the demo seed includes multi-block linear workflows whose spacing this test protects");
    }

    [Fact]
    public async Task BuildAsync_creates_one_default_dashboard_and_sets_favourites()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(BuildAsync_creates_one_default_dashboard_and_sets_favourites), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        var (target, inventory, rooms) = await SeedInventoryAsync(dbContext);

        await CreateBuilder(dbContext).BuildAsync(target, inventory, rooms, CancellationToken.None);

        var dashboards = await dbContext.SharedDashboards.ToListAsync();
        dashboards.Select(d => d.Name).Should().Contain(new[] { "Home Overview", "Climate & Energy", "Security" });
        dashboards.Count(d => d.IsDefault).Should().Be(1, "exactly one dashboard is the default a fresh user auto-pins");

        var prefs = await dbContext.UserPreferences.FirstOrDefaultAsync(p => p.UserId == target.OwnerUserId);
        prefs.Should().NotBeNull();
        prefs!.FavoriteDeviceIds.Should().NotBeEmpty();
        prefs.FavoriteDeviceIds.Should().NotBeEmpty().And.OnlyContain(id => inventory.Values.Contains(id));
    }

    [Fact]
    public async Task BuildAsync_for_two_owners_against_the_same_devices_shares_content_without_unique_name_clashes()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(BuildAsync_for_two_owners_against_the_same_devices_shares_content_without_unique_name_clashes), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        var (targetA, inventory, rooms) = await SeedInventoryAsync(dbContext);

        var homeB = new Home(Guid.NewGuid(), "Second Home", Now);
        dbContext.Homes.Add(homeB);
        var ownerB = new User(Guid.NewGuid(), "owner-b", "Owner B", "owner-b@test.local", UserStatus.Active, false);
        dbContext.Users.Add(ownerB);
        await dbContext.SaveChangesAsync();
        var targetB = new DemoContentTarget(homeB.Id, ownerB.Id, ownerB.Id, ManageFavorites: true);

        var builder = CreateBuilder(dbContext);
        await builder.BuildAsync(targetA, inventory, rooms, CancellationToken.None);
        await builder.BuildAsync(targetB, inventory, rooms, CancellationToken.None);

        (await dbContext.Scenes.CountAsync(s => s.Name == "Movie Night")).Should().Be(1, "the globally-unique scene is shared, not duplicated");
        (await dbContext.Helpers.CountAsync(h => h.Name == "vacation_mode")).Should().Be(1, "the globally-unique helper is shared, not duplicated");

        (await dbContext.UserPreferences.CountAsync(p => p.UserId == targetA.OwnerUserId)).Should().Be(1);
        (await dbContext.UserPreferences.CountAsync(p => p.UserId == ownerB.Id)).Should().Be(1);
        (await dbContext.Rooms.CountAsync(r => r.HomeId == homeB.Id)).Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task BuildAsync_gives_an_automation_over_another_users_workflow_to_that_workflows_owner()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(BuildAsync_gives_an_automation_over_another_users_workflow_to_that_workflows_owner), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        var (target, inventory, rooms) = await SeedInventoryAsync(dbContext);
        var other = new User(Guid.NewGuid(), "other", "Other", "other@test.local", UserStatus.Active, false);
        dbContext.Users.Add(other);
        await dbContext.SaveChangesAsync();
        var existing = SeededWorkflow.New(Guid.NewGuid(), "Doorbell", null, "{}", null, null, true, other.Id, Now);
        await dbContext.SeedWorkflowAsync(existing);

        await CreateBuilder(dbContext).BuildAsync(target, inventory, rooms, CancellationToken.None);

        var automations = await dbContext.Automations.AsNoTracking().ToListAsync();
        automations.Where(automation => automation.WorkflowId == existing.Id)
            .Should().NotBeEmpty().And.OnlyContain(automation => automation.CreatedByUserId == other.Id);
        automations.Where(automation => automation.WorkflowId != existing.Id)
            .Should().NotBeEmpty().And.OnlyContain(automation => automation.CreatedByUserId == target.OwnerUserId);
    }

    [Fact]
    public async Task BuildAsync_is_idempotent()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(BuildAsync_is_idempotent), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        var (target, inventory, rooms) = await SeedInventoryAsync(dbContext);

        var builder = CreateBuilder(dbContext);
        await builder.BuildAsync(target, inventory, rooms, CancellationToken.None);
        var scenesAfterFirst = await dbContext.Scenes.CountAsync();
        var automationsAfterFirst = await dbContext.Automations.CountAsync();
        var roomsAfterFirst = await dbContext.Rooms.CountAsync(r => r.HomeId == target.HomeId);

        await builder.BuildAsync(target, inventory, rooms, CancellationToken.None);

        (await dbContext.Scenes.CountAsync()).Should().Be(scenesAfterFirst, "scenes are not duplicated on a second run");
        (await dbContext.Automations.CountAsync()).Should().Be(automationsAfterFirst, "automations are not duplicated");
        (await dbContext.Rooms.CountAsync(r => r.HomeId == target.HomeId)).Should().Be(roomsAfterFirst, "rooms are not duplicated");
    }

    [Fact]
    public async Task BuildAsync_seeds_input_driven_run_a_scene_workflow_bound_by_the_remote_automation()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(BuildAsync_seeds_input_driven_run_a_scene_workflow_bound_by_the_remote_automation), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        var (target, inventory, rooms) = await SeedInventoryAsync(dbContext);

        await CreateBuilder(dbContext).BuildAsync(target, inventory, rooms, CancellationToken.None);

        var runScene = await dbContext.WorkflowStore().Workflows
            .Where(w => w.Name == "Run a scene")
            .Join(dbContext.WorkflowStore().WorkflowVersions, w => w.CurrentVersionId, v => v.Id, (w, v) => v)
            .SingleOrDefaultAsync();
        runScene.Should().NotBeNull("the 'Run a scene' library workflow is seeded with a published current version");

        runScene!.InputParametersJson.Should().NotBeNullOrEmpty();
        using var inputs = JsonDocument.Parse(runScene.InputParametersJson!);
        inputs.RootElement.ValueKind.Should().Be(JsonValueKind.Array);
        inputs.RootElement.EnumerateArray()
            .Select(p => p.GetProperty("name").GetString())
            .Should().Contain("Scene", "the scene to run is a typed workflow input, not hardcoded");

        using var definition = JsonDocument.Parse(runScene.DefinitionJson);
        definition.RootElement.GetProperty("nodes").EnumerateArray()
            .Select(n => n.GetProperty("blockTypeId").GetString())
            .Should().Contain("WorkflowInput", "the inputs reach the canvas through a WorkflowInput node");

        var welcomeHomeSceneId = (await dbContext.Scenes.SingleAsync(s => s.Name == "Welcome Home")).Id;
        var remote = await dbContext.Automations.SingleOrDefaultAsync(a => a.Name == "Remote 1 → Welcome Home");
        remote.Should().NotBeNull("the remote button-1 automation is bound to the 'Run a scene' workflow");
        remote!.WorkflowId.Should().Be(runScene.WorkflowId, "the automation references the 'Run a scene' library workflow");

        remote.InputParametersJson.Should().NotBeNullOrEmpty();
        using var binding = JsonDocument.Parse(remote.InputParametersJson!);
        binding.RootElement.GetProperty("Scene").GetString().Should().Be(
            welcomeHomeSceneId.ToString(), "the binding resolves the 'Welcome Home' scene's real GUID");
    }

    [Fact]
    public async Task SeededMotionLightWorkflow_when_dark_switches_the_forwarded_light_on()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SeededMotionLightWorkflow_when_dark_switches_the_forwarded_light_on), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        var (target, inventory, rooms) = await SeedInventoryAsync(dbContext);

        await CreateBuilder(dbContext).BuildAsync(target, inventory, rooms, CancellationToken.None);

        var harness = new RecordingDeviceHarness(dbContext);

        await harness.GrantDeviceControlAsync(target.WorkflowOwnerUserId);

        var sensorId = harness.AddSensorWithIlluminance(illuminanceLux: 5);
        var lamp = harness.AddControllableLight("light.isOn");

        await RunSeededWorkflowByNameAsync(dbContext, harness, "Motion light (when dark)",
            new Dictionary<string, object?> { ["MotionSensor"] = new PropertyRef(sensorId, "sensor.illuminance"), ["DarkBelow"] = 1000.0, ["Light"] = new PropertyRef(lamp.DeviceId, "light.isOn") });

        lamp.Plugin.ReceivedCommands.Should().ContainSingle("dark → the Then branch must switch the forwarded light on");
        var command = lamp.Plugin.ReceivedCommands.Single();
        command.SourceId.Should().Be(lamp.ExternalId, "the command targets the forwarded light, not a null/other device");
        command.Command.Values.Should().ContainSingle();
        command.Command.Values[0].Key.Should().Be("light.isOn");
        command.Command.Values[0].Kind.Should().Be(CapabilityKind.Toggle);
        command.Command.Values[0].BoolValue.Should().Be(true);

        await RunSeededWorkflowByNameAsync(dbContext, harness, "Motion light (when dark)",
            new Dictionary<string, object?> { ["MotionSensor"] = new PropertyRef(sensorId, "sensor.illuminance"), ["DarkBelow"] = 0.0, ["Light"] = new PropertyRef(lamp.DeviceId, "light.isOn") });

        lamp.Plugin.ReceivedCommands.Should().ContainSingle("a false condition takes the empty Else branch and dispatches nothing new");
    }

    [Fact]
    public async Task SeededMotionLightWorkflow_executes_when_numeric_parameter_arrives_as_JsonElement()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SeededMotionLightWorkflow_executes_when_numeric_parameter_arrives_as_JsonElement), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        var (target, inventory, rooms) = await SeedInventoryAsync(dbContext);
        await CreateBuilder(dbContext).BuildAsync(target, inventory, rooms, CancellationToken.None);

        var harness = new RecordingDeviceHarness(dbContext);
        await harness.GrantDeviceControlAsync(target.WorkflowOwnerUserId);

        var sensorId = harness.AddSensorWithIlluminance(illuminanceLux: 5);
        var lamp = harness.AddControllableLight("light.isOn");

        var darkBelow = JsonElement.Parse("1000");

        await RunSeededWorkflowByNameAsync(dbContext, harness, "Motion light (when dark)",
            new Dictionary<string, object?> { ["MotionSensor"] = new PropertyRef(sensorId, "sensor.illuminance"), ["DarkBelow"] = darkBelow, ["Light"] = new PropertyRef(lamp.DeviceId, "light.isOn") });

        lamp.Plugin.ReceivedCommands.Should().ContainSingle(
            "${parameter.DarkBelow} must resolve as a Number (not the string \"1000\") so the dark condition is true and the Then branch switches the light on");
        lamp.Plugin.ReceivedCommands.Single().Command.Values[0].BoolValue.Should().Be(true);
    }


    private static async Task RunSeededWorkflowByNameAsync(
        ReeveDbContext db,
        RecordingDeviceHarness harness,
        string workflowName,
        Dictionary<string, object?> inputs,
        Reeve.Application.Scenes.ISceneService? sceneService = null,
        IAutomationNotificationService? notificationService = null)
    {
        var run = await DriveSeededWorkflowByNameAsync(db, harness, workflowName, inputs, sceneService, notificationService);
        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
    }

    private static async Task<MachineDriveResult> DriveSeededWorkflowByNameAsync(
        ReeveDbContext db,
        RecordingDeviceHarness harness,
        string workflowName,
        Dictionary<string, object?> inputs,
        Reeve.Application.Scenes.ISceneService? sceneService = null,
        IAutomationNotificationService? notificationService = null)
    {
        var workflowId = (await db.WorkflowStore().Workflows.AsNoTracking().SingleAsync(w => w.Name == workflowName)).Id;
        return await StoredWorkflowRuns.RunAsync(db, DemoBlocks(), workflowId, new ReeveMachineWorldOptions
        {
            Parameters = inputs,
            Configure = (services, _) =>
            {
                services.AddDbContext<ReeveDbContext>(o => o.UseNpgsql(db.Database.GetConnectionString()).UseTimescaleDb());
                services.AddIngestViewCaching();
                services.AddSingleton(harness.DeviceService);
                services.AddSingleton(harness.PluginManager);
                services.AddSingleton<IAuthorizationService>(harness.AuthorizationService);
                if (sceneService is not null)
                    services.AddSingleton(sceneService);
                if (notificationService is not null)
                    services.AddSingleton(notificationService);
            },
        });
    }

    private sealed class RecordingDeviceHarness
    {
        private static readonly JsonSerializerOptions SinkOptions = new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        private readonly ReeveDbContext _db;
        private readonly TestClock _clock = new(DateTimeOffset.UtcNow);

        public IPluginInstanceManager PluginManager { get; } = Substitute.For<IPluginInstanceManager>();
        public IDeviceService DeviceService { get; }

        public AuthorizationService AuthorizationService { get; }

        public RecordingDeviceHarness(ReeveDbContext db)
        {
            _db = db;
            AuthorizationService = new AuthorizationService(db, AccessViews.Over(db), HomeConfigs.Over(db), _clock);
            DeviceService = TestDeviceServices.Create(
                db,
                _clock,
                plugins: PluginManager,
                notifier: new NoOpRealtimeNotifier(),
                authorization: AuthorizationService);
        }

        public async Task GrantDeviceControlAsync(Guid userId)
        {
            var alreadyHas = await _db.UserRoles.AnyAsync(r => r.UserId == userId && r.RoleId == SeedIds.HouseholdMemberRoleId);
            if (!alreadyHas)
            {
                _db.UserRoles.Add(new UserRole(userId, SeedIds.HouseholdMemberRoleId, _clock.UtcNow));
                await _db.SaveChangesAsync();
            }
        }

        public Guid AddSensorWithCanonicalState(Func<CanonicalSensorDevice, CanonicalSensorDevice> configure, string readKey)
        {
            var deviceId = Guid.NewGuid();
            var externalId = $"0x{deviceId:N}".Substring(0, 18);
            var device = LogicalDeviceTestBuilder.AddLogicalDevice(
                _db, deviceId, externalId, "Recording Sensor", "Sensor", null,
                DeviceAvailability.Online, _clock.UtcNow, pluginInstanceId: Guid.NewGuid());

            var canonical = configure(new CanonicalSensorDevice(deviceId, externalId, "Recording Sensor", true, _clock.UtcNow));
            var typedStateJson = JsonSerializer.SerializeToDocument(canonical, canonical.GetType(), SinkOptions);
            var activeSourceId = device.Sources.First(s => s.Id == device.ActiveSourceId).Id;
            var descriptor = new CapabilityAvailabilityDescriptor(
                CanonicalDeviceType.Sensor,
                new[] { new CapabilityAvailability(readKey, CapabilityKind.Number, Controllable: false, readKey) });
            _db.DeviceCurrentStates.Add(new DeviceCurrentState(
                activeSourceId, JsonDocument.Parse("{\"garbage\":1}"), _clock.UtcNow, _clock.UtcNow, typedStateJson,
                capabilityDescriptorJson: JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options)));
            _db.SaveChanges();
            return deviceId;
        }

        public Guid AddSensorWithIlluminance(double illuminanceLux) =>
            AddSensorWithCanonicalState(s => s with { Illuminance = illuminanceLux }, "sensor.illuminance");

        public Guid AddSoilSensor(double soilMoisture) =>
            AddSensorWithCanonicalState(s => s with { SoilMoisture = soilMoisture }, "sensor.soilMoisture");

        public RecordingDevice AddControllableLight(string capabilityKey)
        {
            var deviceId = Guid.NewGuid();
            var externalId = $"0x{deviceId:N}".Substring(0, 18);
            var instanceId = Guid.NewGuid();
            var device = LogicalDeviceTestBuilder.AddLogicalDevice(
                _db, deviceId, externalId, "Recording Light", "Light", null,
                DeviceAvailability.Online, _clock.UtcNow, pluginInstanceId: instanceId);

            var descriptor = new CapabilityAvailabilityDescriptor(
                CanonicalDeviceType.Light,
                new[] { new CapabilityAvailability(capabilityKey, CapabilityKind.Toggle, Controllable: true, "Is on") });
            var descriptorDoc = JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options);
            var activeSourceId = device.Sources.First(s => s.Id == device.ActiveSourceId).Id;
            _db.DeviceCurrentStates.Add(new DeviceCurrentState(
                activeSourceId, null, _clock.UtcNow, _clock.UtcNow, capabilityDescriptorJson: descriptorDoc));
            _db.SaveChanges();

            var plugin = new RecordingPlugin();
            PluginManager.GetInputPlugin(instanceId).Returns(plugin);
            PluginManager.GetPluginTypeId(instanceId).Returns("test.plugin");
            return new RecordingDevice(deviceId, externalId, plugin);
        }

        public RecordingDevice AddControllableDevice(
            CanonicalDeviceType deviceType,
            string deviceTypeName,
            string capabilityKey,
            CapabilityKind kind,
            string label,
            IReadOnlyList<string>? allowedTokens = null)
        {
            var deviceId = Guid.NewGuid();
            var externalId = $"0x{deviceId:N}".Substring(0, 18);
            var instanceId = Guid.NewGuid();
            var device = LogicalDeviceTestBuilder.AddLogicalDevice(
                _db, deviceId, externalId, $"Recording {deviceTypeName}", deviceTypeName, null,
                DeviceAvailability.Online, _clock.UtcNow, pluginInstanceId: instanceId);

            var descriptor = new CapabilityAvailabilityDescriptor(
                deviceType,
                new[] { new CapabilityAvailability(capabilityKey, kind, Controllable: true, label, AllowedTokens: allowedTokens) });
            var descriptorDoc = JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options);
            var activeSourceId = device.Sources.First(s => s.Id == device.ActiveSourceId).Id;
            _db.DeviceCurrentStates.Add(new DeviceCurrentState(
                activeSourceId, null, _clock.UtcNow, _clock.UtcNow, capabilityDescriptorJson: descriptorDoc));
            _db.SaveChanges();

            var plugin = new RecordingPlugin();
            PluginManager.GetInputPlugin(instanceId).Returns(plugin);
            PluginManager.GetPluginTypeId(instanceId).Returns("test.plugin");
            return new RecordingDevice(deviceId, externalId, plugin);
        }

        public RecordingDevice AddControllableSiren() =>
            AddControllableDevice(CanonicalDeviceType.Siren, "Siren", "siren.isOn", CapabilityKind.Toggle, "Is on");

        public RecordingDevice AddControllableValve() =>
            AddControllableDevice(CanonicalDeviceType.Valve, "Valve", "valve.isOpen", CapabilityKind.Toggle, "Is open");

        public RecordingDevice AddControllableCover() =>
            AddControllableDevice(CanonicalDeviceType.Cover, "Cover", "cover.position", CapabilityKind.Number, "Position");

        public RecordingDevice AddControllableLock() =>
            AddControllableDevice(CanonicalDeviceType.Lock, "Lock", "lock.lockState", CapabilityKind.Enum, "Lock state",
                allowedTokens: new[] { "locked", "unlocked" });
    }

    private sealed record RecordingDevice(Guid DeviceId, string ExternalId, RecordingPlugin Plugin);

    private sealed class NoOpRealtimeNotifier : IDeviceRealtimeNotifier
    {
        public Task NotifyDeviceStateChangedAsync(DeviceStateChangedEvent payload, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task NotifyDeviceSourceStateChangedAsync(DeviceSourceStateChangedEvent payload, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task NotifyDeviceDefinitionChangedAsync(DeviceDefinitionChangedEvent payload, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task NotifyDeviceAvailabilityChangedAsync(DeviceAvailabilityChangedEvent payload, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task NotifyDeviceCommandStatusChangedAsync(DeviceCommandStatusChangedEvent payload, Guid? requestedByUserId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task NotifyDeviceEventOccurredAsync(DeviceEventOccurredEvent payload, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    [Fact]
    public async Task BuildAsync_seeds_threat_response_workflow_bound_by_gas_and_co_automations()
    {
        using var dbContext = TestDbContextFactory.Create(
            nameof(BuildAsync_seeds_threat_response_workflow_bound_by_gas_and_co_automations), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        var (target, inventory, rooms) = await SeedInventoryAsync(dbContext);

        await CreateBuilder(dbContext).BuildAsync(target, inventory, rooms, CancellationToken.None);

        var threatResponse = await dbContext.WorkflowStore().Workflows
            .Where(w => w.Name == "Threat response")
            .Join(dbContext.WorkflowStore().WorkflowVersions, w => w.CurrentVersionId, v => v.Id, (w, v) => new { Workflow = w, Version = v })
            .SingleOrDefaultAsync();
        threatResponse.Should().NotBeNull("the 'Threat response' library workflow must be seeded with a published current version");

        var threatWorkflowId = threatResponse!.Workflow.Id;

        var boundAutomations = await dbContext.Automations
            .Where(a => a.WorkflowId == threatWorkflowId)
            .ToListAsync();
        boundAutomations.Should().HaveCount(2, "exactly two automations bind the 'Threat response' workflow");
        boundAutomations.Select(a => a.Name).Should().Contain("Gas leak response");
        boundAutomations.Select(a => a.Name).Should().Contain("CO alarm response");

        foreach (var (automation, expectedKey) in new[]
        {
            (boundAutomations.Single(a => a.Name == "Gas leak response"),    "gasdetector.gasDetected"),
            (boundAutomations.Single(a => a.Name == "CO alarm response"),     "smokecodetector.coDetected"),
        })
        {
            var trigger = await dbContext.AutomationTriggers
                .Where(t => t.AutomationId == automation.Id && t.TriggerTypeId == "StateChange")
                .SingleOrDefaultAsync();
            trigger.Should().NotBeNull($"automation '{automation.Name}' must have a StateChange trigger");

            using var cfg = JsonDocument.Parse(trigger!.ConfigurationJson);
            cfg.RootElement.TryGetProperty("canonicalCapabilityKey", out var keyProp).Should().BeTrue(
                $"automation '{automation.Name}' trigger must carry the canonical capability key");
            keyProp.GetString().Should().Be(expectedKey,
                $"automation '{automation.Name}' fires on the correct capability");

            cfg.RootElement.TryGetProperty("deviceId", out var deviceIdProp).Should().BeTrue(
                $"automation '{automation.Name}' trigger must carry a resolved device GUID");
            Guid.TryParse(deviceIdProp.GetString(), out var parsedDeviceId).Should().BeTrue(
                $"automation '{automation.Name}' trigger deviceId must be a valid GUID");
            inventory.Values.Should().Contain(parsedDeviceId,
                $"automation '{automation.Name}' trigger deviceId must be a synced device from the inventory");
        }
    }

    [Fact]
    public async Task SeededEmergencyVisualWorkflow_activates_the_scene_and_sounds_the_siren_in_both_branches()
    {
        using var dbContext = TestDbContextFactory.Create(
            nameof(SeededEmergencyVisualWorkflow_activates_the_scene_and_sounds_the_siren_in_both_branches), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        var (target, inventory, rooms) = await SeedInventoryAsync(dbContext);

        await CreateBuilder(dbContext).BuildAsync(target, inventory, rooms, CancellationToken.None);

        var sceneService = Substitute.For<Reeve.Application.Scenes.ISceneService>();
        sceneService.ActivateSceneAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new SceneActivationResult(1, []));
        var harness = new RecordingDeviceHarness(dbContext);

        await harness.GrantDeviceControlAsync(target.WorkflowOwnerUserId);

        var siren = harness.AddControllableSiren();
        var escapeLight = harness.AddControllableLight("light.isOn");
        var cover = harness.AddControllableCover();
        var @lock = harness.AddControllableLock();
        var sceneId = Guid.NewGuid();

        await RunSeededWorkflowByNameAsync(dbContext, harness, "Emergency response (visual)",
            new Dictionary<string, object?>
            {
                ["Scene"] = sceneId,
                ["Siren"] = new PropertyRef(siren.DeviceId, "siren.isOn"),
                ["EscapeLight"] = new PropertyRef(escapeLight.DeviceId, "light.isOn"),
                ["Cover"] = new PropertyRef(cover.DeviceId, "cover.position"),
                ["Lock"] = new PropertyRef(@lock.DeviceId, "lock.lockState"),
            }, sceneService: sceneService);

        await sceneService.Received(1).ActivateSceneAsync(target.WorkflowOwnerUserId, sceneId, Arg.Any<CancellationToken>());

        siren.Plugin.ReceivedCommands.Should().ContainSingle("both branches sound the siren on emergency");
        var sirenCommand = siren.Plugin.ReceivedCommands.Single();
        sirenCommand.SourceId.Should().Be(siren.ExternalId, "the siren command targets the forwarded siren");
        sirenCommand.Command.Values.Should().ContainSingle();
        sirenCommand.Command.Values[0].Key.Should().Be("siren.isOn");
        sirenCommand.Command.Values[0].Kind.Should().Be(CapabilityKind.Toggle);
        sirenCommand.Command.Values[0].BoolValue.Should().Be(true);
    }

    [Fact]
    public async Task SeededWaterLeakWorkflow_activates_scene_shuts_valve_sounds_siren_and_notifies()
    {
        using var dbContext = TestDbContextFactory.Create(
            nameof(SeededWaterLeakWorkflow_activates_scene_shuts_valve_sounds_siren_and_notifies), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        var (target, inventory, rooms) = await SeedInventoryAsync(dbContext);

        await CreateBuilder(dbContext).BuildAsync(target, inventory, rooms, CancellationToken.None);

        var leakSceneService = Substitute.For<Reeve.Application.Scenes.ISceneService>();
        leakSceneService.ActivateSceneAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new SceneActivationResult(0, []));
        var notifications = Substitute.For<IAutomationNotificationService>();
        var harness = new RecordingDeviceHarness(dbContext);

        await harness.GrantDeviceControlAsync(target.WorkflowOwnerUserId);

        var valve = harness.AddControllableValve();
        var siren = harness.AddControllableSiren();
        var sceneId = Guid.NewGuid();

        await RunSeededWorkflowByNameAsync(dbContext, harness, "Emergency response (water leak)",
            new Dictionary<string, object?>
            {
                ["Scene"] = sceneId,
                ["Valve"] = new PropertyRef(valve.DeviceId, "valve.isOpen"),
                ["Siren"] = new PropertyRef(siren.DeviceId, "siren.isOn"),
            }, sceneService: leakSceneService, notificationService: notifications);

        await leakSceneService.Received(1).ActivateSceneAsync(target.WorkflowOwnerUserId, sceneId, Arg.Any<CancellationToken>());

        valve.Plugin.ReceivedCommands.Should().ContainSingle("the emergency response shuts the water-main valve");
        var valveCommand = valve.Plugin.ReceivedCommands.Single();
        valveCommand.SourceId.Should().Be(valve.ExternalId, "the valve command targets the forwarded valve");
        valveCommand.Command.Values.Should().ContainSingle();
        valveCommand.Command.Values[0].Key.Should().Be("valve.isOpen");
        valveCommand.Command.Values[0].Kind.Should().Be(CapabilityKind.Toggle);
        valveCommand.Command.Values[0].BoolValue.Should().Be(false);

        siren.Plugin.ReceivedCommands.Should().ContainSingle("the emergency response sounds the siren");
        var sirenCommand = siren.Plugin.ReceivedCommands.Single();
        sirenCommand.SourceId.Should().Be(siren.ExternalId, "the siren command targets the forwarded siren");
        sirenCommand.Command.Values.Should().ContainSingle();
        sirenCommand.Command.Values[0].Key.Should().Be("siren.isOn");
        sirenCommand.Command.Values[0].Kind.Should().Be(CapabilityKind.Toggle);
        sirenCommand.Command.Values[0].BoolValue.Should().Be(true);

        await notifications.Received(1).SendNotificationAsync(
            target.WorkflowOwnerUserId,
            "Water leak",
            "Water leak detected: Away Mode is on, the water main is shut and the siren is sounding.",
            Arg.Any<string?>(),
            null,
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SeededWaterLeakWorkflow_shuts_valve_and_sounds_siren_when_the_scene_cannot_be_delivered()
    {
        using var dbContext = TestDbContextFactory.Create(
            nameof(SeededWaterLeakWorkflow_shuts_valve_and_sounds_siren_when_the_scene_cannot_be_delivered), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        var (target, inventory, rooms) = await SeedInventoryAsync(dbContext);

        await CreateBuilder(dbContext).BuildAsync(target, inventory, rooms, CancellationToken.None);

        var leakSceneService = Substitute.For<Reeve.Application.Scenes.ISceneService>();
        leakSceneService.ActivateSceneAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new SceneActivationResult(0,
                [new SkippedSceneAction(Guid.NewGuid(), "light.isOn", SkippedSceneActionReason.ValidationRejected, null)]));
        var notifications = Substitute.For<IAutomationNotificationService>();
        var harness = new RecordingDeviceHarness(dbContext);

        await harness.GrantDeviceControlAsync(target.WorkflowOwnerUserId);

        var valve = harness.AddControllableValve();
        var siren = harness.AddControllableSiren();

        var run = await DriveSeededWorkflowByNameAsync(dbContext, harness, "Emergency response (water leak)",
            new Dictionary<string, object?>
            {
                ["Scene"] = Guid.NewGuid(),
                ["Valve"] = new PropertyRef(valve.DeviceId, "valve.isOpen"),
                ["Siren"] = new PropertyRef(siren.DeviceId, "siren.isOn"),
            }, sceneService: leakSceneService, notificationService: notifications);
        run.Outcome.Should().BeOfType<MachineOutcome.Failed>();

        valve.Plugin.ReceivedCommands.Should().ContainSingle("the valve shuts before the scene is attempted")
            .Which.Command.Values[0].BoolValue.Should().Be(false);
        siren.Plugin.ReceivedCommands.Should().ContainSingle("the siren sounds before the scene is attempted")
            .Which.Command.Values[0].BoolValue.Should().Be(true);
    }

    [Fact]
    public async Task SeededSmartWateringWorkflow_when_soil_below_threshold_opens_then_closes_the_forwarded_valve_across_the_wait()
    {
        using var dbContext = TestDbContextFactory.Create(
            nameof(SeededSmartWateringWorkflow_when_soil_below_threshold_opens_then_closes_the_forwarded_valve_across_the_wait), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        var (target, inventory, rooms) = await SeedInventoryAsync(dbContext);

        await CreateBuilder(dbContext).BuildAsync(target, inventory, rooms, CancellationToken.None);

        var harness = new RecordingDeviceHarness(dbContext);

        await harness.GrantDeviceControlAsync(target.WorkflowOwnerUserId);

        var soilId = harness.AddSoilSensor(soilMoisture: 31);
        var valve = harness.AddControllableValve();

        await RunSeededWorkflowByNameAsync(dbContext, harness, "Smart watering",
            new Dictionary<string, object?>
            {
                ["SoilSensor"] = new PropertyRef(soilId, "sensor.soilMoisture"),
                ["MoistureBelow"] = 35.0,
                ["Valve"] = new PropertyRef(valve.DeviceId, "valve.isOpen"),
                ["DurationMs"] = 0L,
            });

        valve.Plugin.ReceivedCommands.Should().HaveCount(2,
            "dry soil → the Then branch opens the valve, waits, then closes it across the wait");
        valve.Plugin.ReceivedCommands.Should().NotBeEmpty().And.OnlyContain(
            c => c.SourceId == valve.ExternalId,
            "both the open and the forwarded close target the SAME valve, not a null/other device");

        var openCommand = valve.Plugin.ReceivedCommands[0];
        openCommand.Command.Values.Should().ContainSingle();
        openCommand.Command.Values[0].Key.Should().Be("valve.isOpen");
        openCommand.Command.Values[0].Kind.Should().Be(CapabilityKind.Toggle);
        openCommand.Command.Values[0].BoolValue.Should().Be(true, "the first command opens the valve");

        var closeCommand = valve.Plugin.ReceivedCommands[1];
        closeCommand.Command.Values.Should().ContainSingle();
        closeCommand.Command.Values[0].Key.Should().Be("valve.isOpen");
        closeCommand.Command.Values[0].Kind.Should().Be(CapabilityKind.Toggle);
        closeCommand.Command.Values[0].BoolValue.Should().Be(false,
            "the close reads the valve forwarded THROUGH the Wait node (FromOutput(\"Valve\")) and shuts it");

        await RunSeededWorkflowByNameAsync(dbContext, harness, "Smart watering",
            new Dictionary<string, object?>
            {
                ["SoilSensor"] = new PropertyRef(soilId, "sensor.soilMoisture"),
                ["MoistureBelow"] = 0.0,
                ["Valve"] = new PropertyRef(valve.DeviceId, "valve.isOpen"),
                ["DurationMs"] = 0L,
            });

        valve.Plugin.ReceivedCommands.Should().HaveCount(2,
            "a false condition takes the empty Else branch and dispatches nothing new");
    }

    [Fact]
    public async Task SeededAutoLockWorkflow_after_the_wait_locks_the_forwarded_lock()
    {
        using var dbContext = TestDbContextFactory.Create(
            nameof(SeededAutoLockWorkflow_after_the_wait_locks_the_forwarded_lock), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        var (target, inventory, rooms) = await SeedInventoryAsync(dbContext);

        await CreateBuilder(dbContext).BuildAsync(target, inventory, rooms, CancellationToken.None);

        var harness = new RecordingDeviceHarness(dbContext);

        await harness.GrantDeviceControlAsync(target.WorkflowOwnerUserId);

        var @lock = harness.AddControllableLock();

        await RunSeededWorkflowByNameAsync(dbContext, harness, "Auto-lock",
            new Dictionary<string, object?> { ["Lock"] = new PropertyRef(@lock.DeviceId, "lock.lockState"), ["DelayMs"] = 0L });

        @lock.Plugin.ReceivedCommands.Should().ContainSingle(
            "after the wait the lock node must lock the forwarded door");
        var command = @lock.Plugin.ReceivedCommands.Single();
        command.SourceId.Should().Be(@lock.ExternalId,
            "the lock command targets the forwarded lock (read back through the Wait passthrough), not a null/other device");
        command.Command.Values.Should().ContainSingle();
        command.Command.Values[0].Key.Should().Be("lock.lockState");
        command.Command.Values[0].Kind.Should().Be(CapabilityKind.Enum);
        command.Command.Values[0].TokenValue.Should().Be("locked");
    }

    [Fact]
    public async Task BuildAsync_seeds_open_too_long_workflow_bound_by_the_garage_automation()
    {
        using var dbContext = TestDbContextFactory.Create(
            nameof(BuildAsync_seeds_open_too_long_workflow_bound_by_the_garage_automation), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        var (target, inventory, rooms) = await SeedInventoryAsync(dbContext);

        await CreateBuilder(dbContext).BuildAsync(target, inventory, rooms, CancellationToken.None);

        var openTooLong = await dbContext.WorkflowStore().Workflows
            .Where(w => w.Name == "Open-too-long alert")
            .Join(dbContext.WorkflowStore().WorkflowVersions, w => w.CurrentVersionId, v => v.Id, (w, v) => new { Workflow = w, Version = v })
            .SingleOrDefaultAsync();
        openTooLong.Should().NotBeNull("the 'Open-too-long alert' library workflow must be seeded with a published current version");

        using var definition = JsonDocument.Parse(openTooLong!.Version.DefinitionJson);
        var topLevelBlockTypes = definition.RootElement.GetProperty("nodes").EnumerateArray()
            .Select(n => n.GetProperty("blockTypeId").GetString())
            .ToList();
        topLevelBlockTypes.Should().Contain("IfElse",
            "the still-open decision is an IfElse that gates the notification");

        var readsNumber = definition.RootElement.GetProperty("nodes").EnumerateArray().Any(n =>
            n.GetProperty("blockTypeId").GetString() == "GetProperty" &&
            n.TryGetProperty("typeArguments", out var typeArguments) &&
            typeArguments.TryGetProperty("T", out var term) &&
            term.GetString() == "Number");
        readsNumber.Should().BeTrue("the workflow re-reads the cover's position through a GetProperty of Number after the wait");

        var garageAlert = await dbContext.Automations.SingleOrDefaultAsync(a => a.Name == "Garage left open → alert");
        garageAlert.Should().NotBeNull("the garage-left-open automation is bound to the 'Open-too-long alert' workflow");
        garageAlert!.WorkflowId.Should().Be(openTooLong.Workflow.Id,
            "the automation references the 'Open-too-long alert' library workflow");

        using var garageBinding = JsonDocument.Parse(garageAlert.InputParametersJson!);
        var opening = garageBinding.RootElement.GetProperty("Opening");
        opening.GetProperty("key").GetString().Should().Be("cover.position", "the re-read targets the garage door's position");
        opening.GetProperty("deviceId").GetString().Should().Be(inventory["garage-door"].ToString("D"),
            "the Opening binding names the synced garage door");

        var trigger = await dbContext.AutomationTriggers
            .Where(t => t.AutomationId == garageAlert.Id && t.TriggerTypeId == "StateChange")
            .SingleOrDefaultAsync();
        trigger.Should().NotBeNull("the garage automation fires on a StateChange");

        using var cfg = JsonDocument.Parse(trigger!.ConfigurationJson);
        cfg.RootElement.TryGetProperty("canonicalCapabilityKey", out var keyProp).Should().BeTrue();
        keyProp.GetString().Should().Be("cover.state", "the garage automation fires when the garage door state goes open");
        cfg.RootElement.TryGetProperty("toValue", out var toValueProp).Should().BeTrue();
        toValueProp.GetString().Should().Be("open");
        cfg.RootElement.TryGetProperty("deviceId", out var deviceIdProp).Should().BeTrue(
            "the StateChange trigger must carry a resolved device GUID");
        Guid.TryParse(deviceIdProp.GetString(), out var parsedDeviceId).Should().BeTrue();
        inventory.Values.Should().Contain(parsedDeviceId,
            "the trigger deviceId must be a synced device from the inventory");
    }

    [Fact]
    public async Task BuildAsync_does_not_seed_the_device_iterating_turn_off_all_workflow_or_its_automation()
    {
        using var dbContext = TestDbContextFactory.Create(
            nameof(BuildAsync_does_not_seed_the_device_iterating_turn_off_all_workflow_or_its_automation), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        var (target, inventory, rooms) = await SeedInventoryAsync(dbContext);

        await CreateBuilder(dbContext).BuildAsync(target, inventory, rooms, CancellationToken.None);

        (await dbContext.WorkflowStore().Workflows.AnyAsync(w => w.Name == "Turn off all of type")).Should().BeFalse();
        (await dbContext.Automations.AnyAsync(a => a.Name == "Turn off all lights")).Should().BeFalse();

        var blockTypes = (await dbContext.WorkflowStore().WorkflowVersions.ToListAsync())
            .SelectMany(v => WalkNodes(JsonElement.Parse(v.DefinitionJson)))
            .Select(n => n.GetProperty("blockTypeId").GetString())
            .ToHashSet();
        blockTypes.Should().NotContain(new[] { "GetDevices", "IterateOver", "SetDeviceState", "GetDeviceNumberProperty", "GetDeviceBoolProperty" },
            "the retired device blocks are not in any seeded definition");
    }

    [Fact]
    public async Task SeededEveningRoutineWorkflow_composes_the_atoms_via_subworkflows_closing_covers_lighting_and_alerting()
    {
        using var dbContext = TestDbContextFactory.Create(
            nameof(SeededEveningRoutineWorkflow_composes_the_atoms_via_subworkflows_closing_covers_lighting_and_alerting), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        var (target, inventory, rooms) = await SeedInventoryAsync(dbContext);

        await CreateBuilder(dbContext).BuildAsync(target, inventory, rooms, CancellationToken.None);

        var notifications = Substitute.For<IAutomationNotificationService>();
        var harness = new RecordingDeviceHarness(dbContext);

        await harness.GrantDeviceControlAsync(target.WorkflowOwnerUserId);

        var blinds = harness.AddControllableCover();
        var curtains = harness.AddControllableCover();
        var outdoorLight = harness.AddControllableLight("light.isOn");

        await RunSeededWorkflowByNameAsync(dbContext, harness, "Evening routine",
            new Dictionary<string, object?>
            {
                ["Blinds"] = new PropertyRef(blinds.DeviceId, "cover.position"),
                ["Curtains"] = new PropertyRef(curtains.DeviceId, "cover.position"),
                ["OutdoorLight"] = new PropertyRef(outdoorLight.DeviceId, "light.isOn"),
            }, notificationService: notifications);

        foreach (var (cover, which) in new[] { (blinds, "Blinds"), (curtains, "Curtains") })
        {
            cover.Plugin.ReceivedCommands.Should().ContainSingle(
                $"the 'Set a cover' sub-workflow closed the {which} cover");
            var coverCommand = cover.Plugin.ReceivedCommands.Single();
            coverCommand.SourceId.Should().Be(cover.ExternalId, $"the {which} command targets the forwarded cover");
            coverCommand.Command.Values.Should().ContainSingle();
            coverCommand.Command.Values[0].Key.Should().Be("cover.position");
            coverCommand.Command.Values[0].Kind.Should().Be(CapabilityKind.Number);
            coverCommand.Command.Values[0].NumberValue.Should().Be(0, "the evening routine closes the cover fully");
        }

        outdoorLight.Plugin.ReceivedCommands.Should().ContainSingle(
            "the 'Set a switch' sub-workflow turned the outdoor light on");
        var lightCommand = outdoorLight.Plugin.ReceivedCommands.Single();
        lightCommand.SourceId.Should().Be(outdoorLight.ExternalId, "the command targets the forwarded outdoor light");
        lightCommand.Command.Values.Should().ContainSingle();
        lightCommand.Command.Values[0].Key.Should().Be("light.isOn");
        lightCommand.Command.Values[0].Kind.Should().Be(CapabilityKind.Toggle);
        lightCommand.Command.Values[0].BoolValue.Should().Be(true);

        await notifications.Received(1).SendNotificationAsync(
            target.WorkflowOwnerUserId,
            "Evening routine",
            "Blinds and curtains closed, the outdoor light is on.",
            Arg.Any<string?>(),
            null,
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BuildAsync_seeds_welcome_routines_and_wakeups_bound_by_their_automations()
    {
        using var dbContext = TestDbContextFactory.Create(
            nameof(BuildAsync_seeds_welcome_routines_and_wakeups_bound_by_their_automations), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        var (target, inventory, rooms) = await SeedInventoryAsync(dbContext);

        await CreateBuilder(dbContext).BuildAsync(target, inventory, rooms, CancellationToken.None);

        async Task<Guid> AssertWorkflowSeeded(string name)
        {
            var wf = await dbContext.WorkflowStore().Workflows
                .Where(w => w.Name == name)
                .Join(dbContext.WorkflowStore().WorkflowVersions, w => w.CurrentVersionId, v => v.Id, (w, v) => new { Workflow = w, Version = v })
                .SingleOrDefaultAsync();
            wf.Should().NotBeNull($"the '{name}' library workflow must be seeded with a published current version");
            wf!.Version.InputParametersJson.Should().NotBeNullOrEmpty($"'{name}' carries typed input parameters");
            return wf.Workflow.Id;
        }

        var welcomeId = await AssertWorkflowSeeded("Welcome (time-aware)");
        var eveningId = await AssertWorkflowSeeded("Evening routine");
        var runSceneCountId = await AssertWorkflowSeeded("Run scene & count");
        var morningId = await AssertWorkflowSeeded("Morning routine");
        var weekdayId = await AssertWorkflowSeeded("Weekday wake-up");

        async Task AssertAutomationBound(string automationName, Guid expectedWorkflowId, string expectedTriggerType)
        {
            var automation = await dbContext.Automations.SingleOrDefaultAsync(a => a.Name == automationName);
            automation.Should().NotBeNull($"the '{automationName}' automation must be seeded");
            automation!.WorkflowId.Should().Be(expectedWorkflowId,
                $"'{automationName}' references its library workflow by id");
            var trigger = await dbContext.AutomationTriggers
                .Where(t => t.AutomationId == automation.Id && t.TriggerTypeId == expectedTriggerType)
                .SingleOrDefaultAsync();
            trigger.Should().NotBeNull($"'{automationName}' fires on a {expectedTriggerType} trigger");
        }

        await AssertAutomationBound("Welcome home", welcomeId, "GeofenceEnter");
        await AssertAutomationBound("Evening routine", eveningId, "Sun");
        await AssertAutomationBound("Remote 3 → Party", runSceneCountId, "DeviceEvent");
        await AssertAutomationBound("Morning routine", morningId, "Sun");
        await AssertAutomationBound("Weekday wake-up", weekdayId, "Cron");

        async Task AssertSunEvent(string automationName, string expectedEvent, int expectedOffset)
        {
            var automation = await dbContext.Automations.SingleAsync(a => a.Name == automationName);
            var trigger = await dbContext.AutomationTriggers.SingleAsync(t => t.AutomationId == automation.Id && t.TriggerTypeId == "Sun");
            using var cfg = JsonDocument.Parse(trigger.ConfigurationJson);
            cfg.RootElement.GetProperty("event").GetString().Should().Be(expectedEvent,
                $"'{automationName}' fires on {expectedEvent}");
            cfg.RootElement.GetProperty("offsetMinutes").ValueKind.Should().Be(JsonValueKind.Number,
                "the sun-trigger editor writes the offset as a number");
            Reeve.Infrastructure.Automations.Clock.ClockSchedule.OffsetMinutesOf(TriggerConfiguration.Parse(trigger.ConfigurationJson))
                .Should().Be(expectedOffset);
        }

        await AssertSunEvent("Evening routine", "Sunset", -15);
        await AssertSunEvent("Morning routine", "Sunrise", 30);

        var party = await dbContext.Automations.SingleAsync(a => a.Name == "Remote 3 → Party");
        var partyTrigger = await dbContext.AutomationTriggers.SingleAsync(t => t.AutomationId == party.Id && t.TriggerTypeId == "DeviceEvent");
        using (var partyCfg = JsonDocument.Parse(partyTrigger.ConfigurationJson))
        {
            partyCfg.RootElement.GetProperty("buttonIndex").GetString().Should().Be("2", "remote button 3 is index 2");
            Guid.TryParse(partyCfg.RootElement.GetProperty("deviceId").GetString(), out var partyDeviceId).Should().BeTrue();
            inventory.Values.Should().Contain(partyDeviceId, "the scene controller is a synced device");
        }

        var weekday = await dbContext.Automations.SingleAsync(a => a.Name == "Weekday wake-up");
        var cronTrigger = await dbContext.AutomationTriggers.SingleAsync(t => t.AutomationId == weekday.Id && t.TriggerTypeId == "Cron");
        using (var cronCfg = JsonDocument.Parse(cronTrigger.ConfigurationJson))
        {
            cronCfg.RootElement.GetProperty("cronExpression").GetString().Should().Be("30 6 * * 1-5",
                "the weekday wake-up runs 06:30 Mon–Fri");
        }

        var setSwitchId = (await dbContext.WorkflowStore().Workflows.SingleAsync(w => w.Name == "Set a switch")).Id;
        var setCoverId = (await dbContext.WorkflowStore().Workflows.SingleAsync(w => w.Name == "Set a cover")).Id;
        var sendAlertId = (await dbContext.WorkflowStore().Workflows.SingleAsync(w => w.Name == "Send an alert")).Id;

        var eveningVersion = await dbContext.WorkflowStore().WorkflowVersions
            .SingleAsync(v => v.WorkflowId == eveningId && v.Id == dbContext.WorkflowStore().Workflows.Single(w => w.Id == eveningId).CurrentVersionId);
        using var eveningDef = JsonDocument.Parse(eveningVersion.DefinitionJson);
        var subWorkflowChildIds = eveningDef.RootElement.GetProperty("nodes").EnumerateArray()
            .Where(n => n.GetProperty("blockTypeId").GetString() == "SubWorkflow")
            .Select(n => Guid.Parse(n.GetProperty("configuration").GetProperty("WorkflowId").GetString()!))
            .ToList();
        subWorkflowChildIds.Should().HaveCount(4, "W15 composes four SubWorkflow nodes");
        subWorkflowChildIds.Should().Contain(setCoverId, "two SubWorkflow nodes run the 'Set a cover' atom");
        subWorkflowChildIds.Should().Contain(setSwitchId, "one SubWorkflow node runs the 'Set a switch' atom");
        subWorkflowChildIds.Should().Contain(sendAlertId, "one SubWorkflow node runs the 'Send an alert' atom");
    }

    [Fact]
    public async Task BuildAsync_seeds_low_battery_alert_automation_with_four_battery_low_state_change_triggers()
    {
        using var dbContext = TestDbContextFactory.Create(
            nameof(BuildAsync_seeds_low_battery_alert_automation_with_four_battery_low_state_change_triggers), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        var (target, inventory, rooms) = await SeedInventoryAsync(dbContext);

        await CreateBuilder(dbContext).BuildAsync(target, inventory, rooms, CancellationToken.None);

        var sendAlertWorkflow = await dbContext.WorkflowStore().Workflows.SingleOrDefaultAsync(w => w.Name == "Send an alert");
        sendAlertWorkflow.Should().NotBeNull("the 'Send an alert' library workflow must be seeded");

        var lowBattery = await dbContext.Automations.SingleOrDefaultAsync(a => a.Name == "Low battery alert");
        lowBattery.Should().NotBeNull("the 'Low battery alert' automation must be seeded");
        lowBattery!.WorkflowId.Should().Be(sendAlertWorkflow!.Id,
            "the 'Low battery alert' automation binds the 'Send an alert' workflow");

        var triggers = await dbContext.AutomationTriggers
            .Where(t => t.AutomationId == lowBattery.Id)
            .ToListAsync();
        triggers.Should().HaveCountGreaterThanOrEqualTo(4,
            "the low-battery alert fires on at least 4 batteryLow state changes (lock, leak sensor, smoke-co, climate sensor)");
        triggers.Should().NotBeEmpty().And.OnlyContain(t => t.TriggerTypeId == "StateChange",
            "all low-battery triggers are StateChange triggers");

        var inventorySet = inventory.Values.ToHashSet();
        foreach (var trigger in triggers)
        {
            using var cfg = JsonDocument.Parse(trigger.ConfigurationJson);

            cfg.RootElement.TryGetProperty("canonicalCapabilityKey", out var keyProp).Should().BeTrue(
                "every low-battery trigger must carry a canonicalCapabilityKey");
            var key = keyProp.GetString();
            key.Should().EndWith(".batteryLow",
                $"every trigger's capability key must end with '.batteryLow', got: '{key}'");

            cfg.RootElement.TryGetProperty("deviceId", out var deviceIdProp).Should().BeTrue(
                "every low-battery trigger must carry a resolved device GUID (deviceId)");
            Guid.TryParse(deviceIdProp.GetString(), out var parsedDeviceId).Should().BeTrue(
                "every low-battery trigger's deviceId must be a valid GUID");
            inventorySet.Should().Contain(parsedDeviceId,
                "every low-battery trigger must reference a synced device from the inventory");
        }
    }

    [GeneratedRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex GuidLiteral { get; }

    private static IEnumerable<JsonElement> WalkNodes(JsonElement root)
    {
        if (!root.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (var node in nodes.EnumerateArray())
        {
            yield return node;

            if (node.TryGetProperty("subCanvases", out var subCanvases) && subCanvases.ValueKind == JsonValueKind.Object)
            {
                foreach (var canvas in subCanvases.EnumerateObject())
                {
                    foreach (var nested in WalkNodes(canvas.Value))
                    {
                        yield return nested;
                    }
                }
            }
        }
    }

    private static IEnumerable<JsonElement> WalkEdges(JsonElement root)
    {
        if (root.TryGetProperty("edges", out var edges) && edges.ValueKind == JsonValueKind.Array)
        {
            foreach (var edge in edges.EnumerateArray())
            {
                yield return edge;
            }
        }

        if (root.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array)
        {
            foreach (var node in nodes.EnumerateArray())
            {
                if (node.TryGetProperty("subCanvases", out var subCanvases) && subCanvases.ValueKind == JsonValueKind.Object)
                {
                    foreach (var canvas in subCanvases.EnumerateObject())
                    {
                        foreach (var nested in WalkEdges(canvas.Value))
                        {
                            yield return nested;
                        }
                    }
                }
            }
        }
    }

    [Fact]
    public async Task No_workflow_definition_contains_a_device_or_scene_guid_literal()
    {
        using var dbContext = TestDbContextFactory.Create(
            nameof(No_workflow_definition_contains_a_device_or_scene_guid_literal), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        var (target, inventory, rooms) = await SeedInventoryAsync(dbContext);

        await CreateBuilder(dbContext).BuildAsync(target, inventory, rooms, CancellationToken.None);

        var versions = await dbContext.WorkflowStore().WorkflowVersions.ToListAsync();
        versions.Should().NotBeEmpty();

        var skippedSubWorkflowRefs = 0;

        foreach (var version in versions)
        {
            using var doc = JsonDocument.Parse(version.DefinitionJson);

            foreach (var node in WalkNodes(doc.RootElement))
            {
                var blockTypeId = node.GetProperty("blockTypeId").GetString();
                var isSubWorkflow = blockTypeId == "SubWorkflow";

                if (!node.TryGetProperty("configuration", out var config) || config.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                foreach (var prop in config.EnumerateObject())
                {
                    if (isSubWorkflow && prop.NameEquals("WorkflowId"))
                    {
                        skippedSubWorkflowRefs++;
                        continue;
                    }

                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        var value = prop.Value.GetString();
                        GuidLiteral.IsMatch(value ?? string.Empty).Should().BeFalse(
                            $"workflow version {version.Id} node '{node.GetProperty("id").GetString()}' config key " +
                            $"'{prop.Name}' must not carry a device/scene GUID literal (found in: '{value}')");
                    }
                }
            }

            foreach (var edge in WalkEdges(doc.RootElement))
            {
                if (!edge.TryGetProperty("mappings", out var mappings) || mappings.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                foreach (var mapping in mappings.EnumerateObject())
                {
                    if (mapping.Value.ValueKind == JsonValueKind.Object &&
                        mapping.Value.TryGetProperty("literalValue", out var literal) &&
                        literal.ValueKind == JsonValueKind.String)
                    {
                        var value = literal.GetString();
                        GuidLiteral.IsMatch(value ?? string.Empty).Should().BeFalse(
                            $"workflow version {version.Id} edge '{edge.GetProperty("id").GetString()}' mapping " +
                            $"'{mapping.Name}' must not carry a device/scene GUID literal (found: '{value}')");
                    }
                }
            }
        }

        skippedSubWorkflowRefs.Should().BeGreaterThanOrEqualTo(2,
            "the SubWorkflow.WorkflowId carve-out must have skipped genuine child-workflow references");
    }

    [Fact]
    public async Task Every_automation_binding_covers_its_workflow_required_inputs()
    {
        using var dbContext = TestDbContextFactory.Create(
            nameof(Every_automation_binding_covers_its_workflow_required_inputs), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        var (target, inventory, rooms) = await SeedInventoryAsync(dbContext);

        await CreateBuilder(dbContext).BuildAsync(target, inventory, rooms, CancellationToken.None);

        var automations = await dbContext.Automations.ToListAsync();
        automations.Should().NotBeEmpty();

        foreach (var automation in automations)
        {
            var workflow = await dbContext.WorkflowStore().Workflows.SingleAsync(w => w.Id == automation.WorkflowId);
            workflow.CurrentVersionId.Should().NotBeNull(
                $"automation '{automation.Name}' binds a workflow that must have a published current version");
            var version = await dbContext.WorkflowStore().WorkflowVersions.SingleAsync(v => v.Id == workflow.CurrentVersionId!.Value);

            var requiredInputs = new List<string>();
            if (!string.IsNullOrEmpty(version.InputParametersJson))
            {
                using var inputDoc = JsonDocument.Parse(version.InputParametersJson!);
                foreach (var param in inputDoc.RootElement.EnumerateArray())
                {
                    if (param.TryGetProperty("isRequired", out var req) && req.GetBoolean())
                    {
                        requiredInputs.Add(param.GetProperty("name").GetString()!);
                    }
                }
            }

            using var bindingDoc = JsonDocument.Parse(
                string.IsNullOrEmpty(automation.InputParametersJson) ? "{}" : automation.InputParametersJson!);

            foreach (var required in requiredInputs)
            {
                bindingDoc.RootElement.TryGetProperty(required, out var bound).Should().BeTrue(
                    $"automation '{automation.Name}' must bind the required input '{required}' of workflow '{workflow.Name}'");

                var hasValue = bound.ValueKind switch
                {
                    JsonValueKind.Null => false,
                    JsonValueKind.String => !string.IsNullOrWhiteSpace(bound.GetString()),
                    JsonValueKind.Undefined => false,
                    _ => true,
                };
                hasValue.Should().BeTrue(
                    $"automation '{automation.Name}' binding for required input '{required}' must carry a non-empty value");
            }
        }
    }

    [Fact]
    public async Task Every_property_parameter_is_bound_to_a_synced_device_and_a_key_of_its_declared_term()
    {
        using var dbContext = TestDbContextFactory.Create(
            nameof(Every_property_parameter_is_bound_to_a_synced_device_and_a_key_of_its_declared_term), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        var (target, inventory, rooms) = await SeedInventoryAsync(dbContext);

        await CreateBuilder(dbContext).BuildAsync(target, inventory, rooms, CancellationToken.None);

        var checkedBindings = 0;
        foreach (var automation in await dbContext.Automations.ToListAsync())
        {
            var workflow = await dbContext.WorkflowStore().Workflows.SingleAsync(w => w.Id == automation.WorkflowId);
            var version = await dbContext.WorkflowStore().WorkflowVersions.SingleAsync(v => v.Id == workflow.CurrentVersionId!.Value);
            if (string.IsNullOrEmpty(version.InputParametersJson))
            {
                continue;
            }

            using var parameters = JsonDocument.Parse(version.InputParametersJson!);
            using var binding = JsonDocument.Parse(automation.InputParametersJson!);
            foreach (var parameter in parameters.RootElement.EnumerateArray())
            {
                var name = parameter.GetProperty("name").GetString()!;
                if (!PropertyTargets.TryReadArgument(parameter.GetProperty("type").GetString()!, out string? term))
                {
                    continue;
                }

                var bound = binding.RootElement.GetProperty(name);
                PropertyTargets.TryRead(bound, out var reference).Should().BeTrue(
                    $"'{automation.Name}' binds '{name}' as {{deviceId, key}}, not a bare device id");
                inventory.Values.Should().Contain(reference!.DeviceId, $"'{automation.Name}' binds '{name}' to a synced device");
                PropertyTargets.TryResolveKey(reference.Key, out var entry).Should().BeTrue(
                    $"'{automation.Name}' binds '{name}' to a catalogue key, got '{reference.Key}'");
                entry!.Term.Should().Be(term, $"'{automation.Name}' key '{reference.Key}' gives the term '{name}' declares");
                checkedBindings++;
            }
        }

        checkedBindings.Should().BeGreaterThan(0, "the demo automations drive devices through Property parameters");
    }

    [Fact]
    public async Task BuildAsync_binds_the_demo_property_parameters_to_the_devices_and_keys_the_scenario_names()
    {
        using var dbContext = TestDbContextFactory.Create(
            nameof(BuildAsync_binds_the_demo_property_parameters_to_the_devices_and_keys_the_scenario_names), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        var (target, inventory, rooms) = await SeedInventoryAsync(dbContext);

        await CreateBuilder(dbContext).BuildAsync(target, inventory, rooms, CancellationToken.None);

        foreach (var (automationName, parameter, sourceId, key) in new[]
        {
            ("Doorbell", "Light", "garden-outdoor-light", "light.isOn"),
            ("Smoke emergency", "Lock", "front-door-lock", "lock.lockState"),
            ("Weekday wake-up", "CoffeeOutlet", "kitchen-coffee-outlet", "outlet.channels[0].isOn"),
        })
        {
            var automation = await dbContext.Automations.SingleAsync(a => a.Name == automationName);
            using var binding = JsonDocument.Parse(automation.InputParametersJson!);
            var bound = binding.RootElement.GetProperty(parameter);
            bound.GetProperty("deviceId").GetString().Should().Be(inventory[sourceId].ToString("D"),
                $"'{automationName}' binds '{parameter}' to {sourceId}");
            bound.GetProperty("key").GetString().Should().Be(key);
        }
    }

    [Fact]
    public async Task BuildAsync_seeds_the_helpers_in_their_stored_form()
    {
        using var dbContext = TestDbContextFactory.Create(
            nameof(BuildAsync_seeds_the_helpers_in_their_stored_form), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        var (target, inventory, rooms) = await SeedInventoryAsync(dbContext);

        await CreateBuilder(dbContext).BuildAsync(target, inventory, rooms, CancellationToken.None);

        var helpers = await dbContext.Helpers.ToDictionaryAsync(h => h.Name, h => h.ValueJson);
        helpers["vacation_mode"].Should().Be("false", "a Boolean helper stores the bare JSON boolean");
        helpers["guest_mode"].Should().Be("false");
        helpers["party_counter"].Should().Be("0", "a Counter helper stores the bare JSON number");
    }

    [Fact]
    public async Task SubWorkflow_nodes_reference_existing_library_workflows()
    {
        using var dbContext = TestDbContextFactory.Create(
            nameof(SubWorkflow_nodes_reference_existing_library_workflows), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        var (target, inventory, rooms) = await SeedInventoryAsync(dbContext);

        await CreateBuilder(dbContext).BuildAsync(target, inventory, rooms, CancellationToken.None);

        var seededWorkflowIds = (await dbContext.WorkflowStore().Workflows.Select(w => w.Id).ToListAsync()).ToHashSet();
        seededWorkflowIds.Should().NotBeEmpty();

        var versions = await dbContext.WorkflowStore().WorkflowVersions.ToListAsync();
        var subWorkflowNodesFound = 0;

        foreach (var version in versions)
        {
            using var doc = JsonDocument.Parse(version.DefinitionJson);

            foreach (var node in WalkNodes(doc.RootElement))
            {
                if (node.GetProperty("blockTypeId").GetString() != "SubWorkflow")
                {
                    continue;
                }

                subWorkflowNodesFound++;

                node.TryGetProperty("configuration", out var config).Should().BeTrue(
                    $"SubWorkflow node '{node.GetProperty("id").GetString()}' in version {version.Id} must carry a configuration");
                config.TryGetProperty("WorkflowId", out var childIdProp).Should().BeTrue(
                    $"SubWorkflow node '{node.GetProperty("id").GetString()}' must carry a WorkflowId");
                Guid.TryParse(childIdProp.GetString(), out var childId).Should().BeTrue(
                    $"SubWorkflow node '{node.GetProperty("id").GetString()}' WorkflowId must be a valid GUID");

                seededWorkflowIds.Should().Contain(childId,
                    $"SubWorkflow node '{node.GetProperty("id").GetString()}' in version {version.Id} must reference an existing seeded library workflow");
            }
        }

        subWorkflowNodesFound.Should().BeGreaterThanOrEqualTo(2,
            "the demo seed includes SubWorkflow-composing workflows whose child refs this test protects");
    }

    private sealed class RecordingPlugin : IInputPlugin
    {
        public List<(string SourceId, DeviceCommand Command)> ReceivedCommands { get; } = [];

        public bool SupportsTypedCommands => true;

        public Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
        {
            ReceivedCommands.Add((deviceSourceId, command));
            return Task.CompletedTask;
        }

        public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task TriggerResyncAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
