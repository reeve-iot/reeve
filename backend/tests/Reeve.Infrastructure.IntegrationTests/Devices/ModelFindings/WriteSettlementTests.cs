using Reeve.Tests.Shared.Fakes;
using System.Linq.Expressions;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Automations;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Household;
using Reeve.Infrastructure.IntegrationTests.Automations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Scenes;
using Reeve.Infrastructure.Utility;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Blocks;

namespace Reeve.Infrastructure.IntegrationTests.Devices.ModelFindings;

file sealed class ReadTemperatureFactory : IWorkflowBlockFactory
{
    public string BlockTypeId => "GetDeviceNumberProperty";
    public string DisplayName => "Read";
    public string Description => "Test block";
    public string Category => "Test";
    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new BlockPortDefinition("Device", "Device", ReevePorts.Device, false),
        new BlockPortDefinition("CanonicalCapabilityKey", "Property", PortValueType.String, false),
    ];
    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
    public IWorkflowBlockPlugin Create() => throw new NotImplementedException();
}

[Collection("InfrastructureIntegration")]
public sealed class WriteSettlementTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private const string Harmless = """{"nodes":[{"id":"start","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}}],"edges":[]}""";

    private static WorkflowBlockRegistry Blocks() =>
        new([new ReadTemperatureFactory(), new AuthorizingSubWorkflowBlockFactory()], [], true);

    private static string ReadsTemperatureOf(Guid device) =>
        $$$"""{"nodes":[{"id":"start","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}},{"id":"read","blockTypeId":"GetDeviceNumberProperty","position":{"x":200,"y":0},"configuration":{"Device":"{{{device}}}","CanonicalCapabilityKey":"sensor.temperature"}}],"edges":[{"id":"e1","sourceNodeId":"start","targetNodeId":"read","mappings":{}}]}""";

    private static string CallerOf(Guid callee) =>
        $$$"""{"nodes":[{"id":"start","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}},{"id":"call","blockTypeId":"SubWorkflow","position":{"x":200,"y":0},"configuration":{"WorkflowId":"{{{callee}}}"}}],"edges":[{"id":"e1","sourceNodeId":"start","targetNodeId":"call","mappings":{}}]}""";

    private static ISystemClock Clock()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        return clock;
    }

    private static string Name() => $"write-settlement-{Guid.NewGuid():N}";

    private static async Task<(ReeveDbContext Db, string Database, Guid UserId)> ArrangeAsync()
    {
        var database = Name();
        var db = await TestDbContextFactory.CreateAsync(database);
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        return (db, database, userId);
    }

    private static Task<List<DeviceModelFinding>> OpenFindings(ReeveDbContext db) =>
        db.DeviceModelFindings.AsNoTracking().Where(finding => finding.ClearedAtUtc == null).ToListAsync();

    private static ObjectFindings Findings(ReeveDbContext db) => new(db, Substitute.For<IBusinessEvents>());

    private static WorkflowService Workflows(ReeveDbContext db)
    {
        var blocks = Blocks();
        return new WorkflowService(db, db.WorkflowStore(), WorkflowContextForTests.EditorFor(db, blocks), WorkflowContextForTests.CatalogOver(db, blocks),
            Clock(), blocks, Substitute.For<IAuditWriter>(), WorkflowContextForTests.SettlementsFor(db),
            new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(blocks, null), DeploymentCapabilities.All, WorkflowContextForTests.CompanionsFor(db),
            WorkflowContextForTests.NamesFor(db));
    }

    private static WorkflowBundleService Bundles(ReeveDbContext db)
    {
        var blocks = Blocks();
        return new WorkflowBundleService(db, db.WorkflowStore(), Clock(), Workflows(db),
            WorkflowContextForTests.DraftPublisherFor(db, blocks), Findings(db),
            new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(blocks, null), DeploymentCapabilities.All,
            Substitute.For<Reeve.Application.Scenes.ISceneService>(), Substitute.For<IBusinessEvents>(), WorkflowContextForTests.NamesFor(db));
    }

    private static SceneService Scenes(ReeveDbContext db) =>
        new(db, StoredViews.Devices(db), StoredViews.HeldObjects(db), Substitute.For<IBusinessEvents>(), Clock(), Substitute.For<IDeviceService>(), Substitute.For<IAuditWriter>(),
            findings: Findings(db), modelFindingQuery: Substitute.For<IDeviceModelFindingQuery>(),
            scopeFactory: Substitute.For<IServiceScopeFactory>());

    private const string On = """{"kind":"Toggle","boolValue":true}""";
    private const string Off = """{"kind":"Toggle","boolValue":false}""";

    private static UpdateSceneRequest Sets(Guid device, string value) =>
        new("Evening", null, null, null, true, [new CreateSceneDeviceActionRequest(device, "light.isOn", value)], false);

    private static async Task<Guid> SeedSceneAsync(ReeveDbContext db, Guid userId, Guid device)
    {
        var scene = new Scene(Guid.NewGuid(), "Evening", null, null, null, true, userId, Now);
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, device, "light.isOn", On, Now));
        db.Scenes.Add(scene);
        await db.SaveChangesAsync();
        return scene.Id;
    }

    [Fact]
    public async Task Two_saves_of_one_scene_at_once_keep_the_later_actions_and_their_findings()
    {
        var (seed, database, userId) = await ArrangeAsync();
        var device = await ModelFindingSaveScanTests.SeedDeviceAsync(seed, "light.isOn");
        var lacking = await ModelFindingSaveScanTests.SeedDeviceAsync(seed, "light.brightness");
        var sceneId = await SeedSceneAsync(seed, userId, device);
        var gate = new ModelFindingSaveScanTests.CommitGate();
        await using var firstDb = ModelFindingSaveScanTests.GatedContext(database, gate);
        await using var secondDb = ModelFindingSaveScanTests.GatedContext(database, null);
        var pid = await ModelFindingSaveScanTests.PinnedPidAsync(secondDb);
        var first = Task.Run(() => Scenes(firstDb).UpdateSceneAsync(userId, sceneId, Sets(lacking, On)));
        await gate.ReachedBy(first);
        var second = Task.Run(() => Scenes(secondDb).UpdateSceneAsync(userId, sceneId, Sets(device, Off)));
        await ModelFindingSaveScanTests.WaitingOnAdvisoryLockAsync(database, pid);

        gate.Release.TrySetResult();
        await first;
        await second;

        await using var check = ModelFindingSaveScanTests.GatedContext(database, null);
        (await check.SceneDeviceActions.AsNoTracking().SingleAsync()).LogicalDeviceId.Should().Be(device);
        (await OpenFindings(check)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_scene_save_that_waits_for_a_merge_reads_the_moved_action_and_refuses_the_absorbed_device()
    {
        var (seed, database, userId) = await ArrangeAsync();
        var absorbed = await ModelFindingSaveScanTests.SeedDeviceAsync(seed, "light.isOn");
        var target = await ModelFindingSaveScanTests.SeedDeviceAsync(seed, "light.isOn");
        var sceneId = await SeedSceneAsync(seed, userId, absorbed);
        var gate = new ModelFindingSaveScanTests.CommitGate();
        await using var mergeDb = ModelFindingSaveScanTests.GatedContext(database, gate);
        var merge = Task.Run(async () =>
        {
            await using var transaction = await mergeDb.Database.BeginTransactionAsync();
            await Findings(mergeDb).LockAsync(CancellationToken.None);
            var drafts = Substitute.For<Reeve.Application.Devices.ModelChanges.IWorkflowDraftRewriter>();
            drafts.RewriteAsync(default!, default!, default!, default)
                .ReturnsForAnyArgs(new Reeve.Application.Devices.ModelChanges.WorkflowDraftRewriteResult([], [], []));
            await MergedDeviceReferences.RepointAsync(mergeDb, drafts,
                absorbed, target, [], Now, CancellationToken.None);
            await mergeDb.SaveChangesAsync();
            await mergeDb.LogicalDevices.Where(device => device.Id == absorbed).ExecuteDeleteAsync();
            await transaction.CommitAsync();
        });
        await gate.ReachedBy(merge);
        await using var saveDb = ModelFindingSaveScanTests.GatedContext(database, null);
        var pid = await ModelFindingSaveScanTests.PinnedPidAsync(saveDb);
        var save = Task.Run(() => Scenes(saveDb).UpdateSceneAsync(userId, sceneId, Sets(absorbed, Off)));
        await ModelFindingSaveScanTests.WaitingOnAdvisoryLockAsync(database, pid);

        gate.Release.TrySetResult();
        await merge;

        await save.Invoking(task => task).Should().ThrowAsync<ArgumentException>();
        await using var check = ModelFindingSaveScanTests.GatedContext(database, null);
        (await check.SceneDeviceActions.AsNoTracking().SingleAsync()).LogicalDeviceId.Should().Be(target);
    }

    [Fact]
    public async Task A_meter_whose_findings_cannot_be_settled_is_not_saved()
    {
        var (db, database, _) = await ArrangeAsync();
        var device = await ModelFindingSaveScanTests.SeedDeviceAsync(db, "light.isOn");
        var findings = Substitute.For<IObjectFindings>();
        findings.SettleAsync(default!, default!, default, default)
            .ReturnsForAnyArgs(Task.FromException<IReadOnlyList<FindingObject>>(new InvalidOperationException("no settlement")));
        var meters = new UtilityMeterService(db, Clock(), TestAccessContexts.Create(db), findings,
            new PluginDeletionMeterSourceGuard(db), Substitute.For<IDeviceService>());

        var create = () => meters.CreateMeterAsync(Guid.NewGuid(),
            new CreateUtilityMeterRequest("Mains", "Electricity", device, "sensor.energy", "Wh", "CumulativeCounter", null, null, true, null));

        await create.Should().ThrowAsync<InvalidOperationException>().WithMessage("no settlement");
        await using var check = ModelFindingSaveScanTests.GatedContext(database, null);
        (await check.UtilityMeters.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Moving_a_baby_monitor_profile_off_a_retired_camera_clears_its_finding_and_saving_it_again_changes_nothing()
    {
        var (db, _, userId) = await ArrangeAsync();
        var camera = await ModelFindingSaveScanTests.SeedDeviceAsync(db, "light.isOn");
        var other = await ModelFindingSaveScanTests.SeedDeviceAsync(db, "light.isOn");
        await db.Database.ExecuteSqlAsync($"UPDATE core.logical_devices SET \"DeviceType\" = {DeviceTypes.Camera}");
        db.ChangeTracker.Clear();
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.GetEffectiveDeviceAccessAsync(userId, Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => new EffectiveDeviceAccessResponse((Guid)call[1], true, true, "test", null));
        authorization.GetAccessibleDevicesFilterAsync(userId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Expression<Func<LogicalDevice, bool>>>(device => true));
        var caller = Substitute.For<ICurrentUserAccessor>();
        caller.Principal.Returns((System.Security.Claims.ClaimsPrincipal?)null);
        var profiles = new BabyMonitorProfileService(db, authorization, caller, Clock(), Findings(db),
            Substitute.For<IDeviceModelFindingQuery>(), Options.Create(new BabyMonitorOptions { Enabled = true }),
            Substitute.For<Reeve.Infrastructure.BackendCluster.IBackendCluster>(), NullLogger<BabyMonitorProfileService>.Instance);
        BabyMonitorProfileRequest On(Guid device) => new("Nursery", device, ["crying"], "medium", null, false, 20, 3, null, []);
        var created = await profiles.CreateAsync(userId, On(camera));
        var source = await db.LogicalDevices.Include(item => item.Sources).SingleAsync(item => item.Id == camera);
        db.LogicalDevices.Add(LogicalDevice.RehomeSource(source, source.Sources.Single().Id, "Sensor", null, Guid.NewGuid(), source.UpdatedAtUtc.AddMinutes(1)).Target);
        await db.SaveChangesAsync();
        await new TestRevalidation(db, Substitute.For<IBusinessEvents>(),
                [new BabyMonitorProfileReferenceSource(db)], Clock())
            .RevalidateDeviceAsync(camera, RevalidationMode.Structural, null, null, CancellationToken.None);
        (await OpenFindings(db)).Should().ContainSingle().Which.ObjectId.Should().Be(created.Id);

        await profiles.UpdateAsync(userId, created.Id, On(other));

        (await OpenFindings(db)).Should().BeEmpty();
        var version = (await db.BabyMonitorProfiles.AsNoTracking().SingleAsync()).Version;
        await profiles.UpdateAsync(userId, created.Id, On(other));
        (await db.BabyMonitorProfiles.AsNoTracking().SingleAsync()).Version.Should().Be(version);
    }

    [Fact]
    public async Task An_imported_workflow_that_reads_a_missing_property_gets_its_finding()
    {
        var (db, _, userId) = await ArrangeAsync();
        var device = await ModelFindingSaveScanTests.SeedDeviceAsync(db, "light.isOn");

        var imported = await Workflows(db).ImportWorkflowAsync(userId, new WorkflowImportRequest(
            WorkflowBundleServiceAtomicityTests.Workflow("Reader", ReadsTemperatureOf(device)), null, null, null, null));

        (await OpenFindings(db)).Should().ContainSingle(finding => finding.ObjectType == "workflow"
            && finding.ObjectId == imported.Workflow.Id && finding.DeviceId == device);
    }

    [Fact]
    public async Task An_imported_bundle_gets_the_findings_of_its_workflows_and_scenes()
    {
        var (db, _, userId) = await ArrangeAsync();
        var device = await ModelFindingSaveScanTests.SeedDeviceAsync(db, "light.isOn");
        var workflows = new Dictionary<string, WorkflowExportDto>
        {
            ["reader"] = WorkflowBundleServiceAtomicityTests.Workflow("Reader", ReadsTemperatureOf(device)),
        };
        var scenes = new Dictionary<string, SceneExportDto>
        {
            ["dim"] = new("1.0", Now, "Dim", null, null, null, true, [new SceneExportDeviceActionDto(device, "light.brightness", "40")]),
        };

        var result = await Bundles(db).ImportBundleAsync(userId,
            WorkflowBundleServiceAtomicityTests.BuildBundle(workflows, scenes),
            WorkflowBundleServiceAtomicityTests.BuildImportRequest(workflows, scenes));

        (await OpenFindings(db)).Select(finding => (finding.ObjectType, finding.ObjectId)).Should().BeEquivalentTo(
            [("workflow", result.WorkflowIds.Single()), ("scene", result.SceneIds.Single())]);
    }

    [Fact]
    public async Task Deleting_a_called_workflow_clears_its_finding_and_lifts_the_hold_of_its_callers_automation()
    {
        var (db, _, userId) = await ArrangeAsync();
        var device = await ModelFindingSaveScanTests.SeedDeviceAsync(db, "light.isOn");
        var callee = SeededWorkflow.New(Guid.NewGuid(), "Callee", null, ReadsTemperatureOf(device), null, null, true, userId, Now, null);
        var caller = SeededWorkflow.New(Guid.NewGuid(), "Caller", null, CallerOf(callee.Id), null, null, true, userId, Now, null);
        await db.SeedWorkflowAsync(callee);
        await db.SeedWorkflowAsync(caller);
        var automation = new Automation(Guid.NewGuid(), "Calls", null, caller.Id, null, true, false, userId, Now);
        db.Automations.Add(automation);
        await db.SaveChangesAsync();
        await new TestRevalidation(db, Substitute.For<IBusinessEvents>(),
                [new WorkflowReferenceSource(db, db.WorkflowStore())], Clock())
            .RevalidateDeviceAsync(device, RevalidationMode.Structural, null, null, CancellationToken.None);
        (await db.AutomationHolds.AsNoTracking().Select(hold => hold.Reason).ToListAsync()).Should().Contain(AutomationDisabledReasons.DeviceModel);

        await Workflows(db).DeleteWorkflowAsync(userId, callee.Id);

        (await OpenFindings(db)).Should().BeEmpty();
        (await db.AutomationHolds.AsNoTracking().Select(hold => hold.Reason).ToListAsync()).Should().NotContain(AutomationDisabledReasons.DeviceModel);
    }

    [Fact]
    public async Task A_rollback_to_a_version_that_reads_a_missing_property_places_the_finding()
    {
        var (db, _, userId) = await ArrangeAsync();
        var device = await ModelFindingSaveScanTests.SeedDeviceAsync(db, "light.isOn");
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Back", null, ReadsTemperatureOf(device), null, null, true, userId, Now, null);
        await db.SeedWorkflowAsync(workflow);
        var service = Workflows(db);
        await service.UpdateWorkflowAsync(userId, workflow.Id, new UpdateWorkflowRequest("Back", null, Harmless, null, null, AutoPublish: true));
        (await OpenFindings(db)).Should().BeEmpty();

        await service.RollbackWorkflowAsync(userId, workflow.Id, 1);

        (await OpenFindings(db)).Should().ContainSingle(finding => finding.ObjectId == workflow.Id && finding.DeviceId == device);
    }

    [Fact]
    public async Task Removing_the_label_of_a_channel_the_device_lacks_clears_its_finding()
    {
        var (db, _, userId) = await ArrangeAsync();
        var device = await ModelFindingSaveScanTests.SeedDeviceAsync(db, "light.isOn");
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.GetEffectiveDeviceAccessAsync(userId, device, Arg.Any<CancellationToken>())
            .Returns(new EffectiveDeviceAccessResponse(device, true, true, "test", null));
        var household = new HouseholdService(db, Substitute.For<IBusinessEvents>(), authorization, Clock(),
            Options.Create(new BabyMonitorOptions()), HomeConfigs.Over(db), TestDeviceAccess.SessionCaller(), new RecordingDefinitionAnnouncer(), StoredViews.Devices(db));
        UpdateDeviceMetadataRequest Label(string? name) =>
            new("Test", new Dictionary<string, string?> { ["switch.channels[7].isOn"] = name });

        await household.UpdateDeviceMetadataAsync(userId, device, Label("Lamp"));
        (await OpenFindings(db)).Should().ContainSingle().Which.Code.Should().Be("device.channel.labels-orphaned");

        await household.UpdateDeviceMetadataAsync(userId, device, Label(null));

        (await OpenFindings(db)).Should().BeEmpty();
    }
}
