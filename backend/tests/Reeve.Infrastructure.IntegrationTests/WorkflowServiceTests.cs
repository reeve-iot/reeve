using Reeve.Infrastructure.IntegrationTests.Devices.ModelFindings;
using AwesomeAssertions;
using Reeve.Infrastructure.Configuration.Managed;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Application.Generations;
using Reeve.Application.Authorization;
using Reeve.Application.Automations;
using Reeve.Application.Workflows;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Automations.Triggers;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Blocks;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.EntityFrameworkCore;
using Reeve.Tests.Shared;
using System.Text.Json;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.IntegrationTests.Workflows;

namespace Reeve.Infrastructure.IntegrationTests;

file sealed class DeviceBlockFactory : IWorkflowBlockFactory
{
    public string BlockTypeId => "TestDeviceBlock";
    public string DisplayName => "Test Device Block";
    public string Description => "Test block";
    public string Category => "Test";
    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new BlockPortDefinition("DeviceId", "Device ID", ReevePorts.Device, true)
    ];
    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
    public IWorkflowBlockPlugin Create() => throw new NotImplementedException();
}

file sealed class NotifyBlockFactory : IWorkflowBlockFactory
{
    public string BlockTypeId => "SendNotification";
    public string DisplayName => "Send Notification";
    public string Description => "Test block";
    public string Category => "Test";
    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new BlockPortDefinition("Message", "Message", PortValueType.String, true)
    ];
    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
    public IWorkflowBlockPlugin Create() => throw new NotImplementedException();
}

file sealed class RoomBlockFactory : IWorkflowBlockFactory
{
    public string BlockTypeId => "GetDevices";
    public string DisplayName => "Get Devices";
    public string Description => "Test block";
    public string Category => "Test";
    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new BlockPortDefinition("Room", "Room", ReevePorts.Room, false)
    ];
    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
    public IWorkflowBlockPlugin Create() => throw new NotImplementedException();
}

[Collection("InfrastructureIntegration")]
public sealed class WorkflowServiceTests
{
    private readonly ISystemClock _clock = Substitute.For<ISystemClock>();
    private readonly WorkflowBlockRegistry _blockRegistry = new([], [], true);
    private readonly WorkflowBlockRegistry _notifyBlockRegistry = new([new NotifyBlockFactory()], [], true);
    private readonly WorkflowBlockRegistry _deviceBlockRegistry = new([new DeviceBlockFactory(), new RoomBlockFactory()], [], true);
    private readonly WorkflowBlockRegistry _builtInBlockRegistry = new(
        [
            new Reeve.Infrastructure.Automations.Blocks.SsrfGuardedHttpRequestBlockFactory(),
            new ParseJsonBlockFactory(),
            new MathBlockFactory()
        ], [], true);
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;

    public WorkflowServiceTests()
    {
        _clock.UtcNow.Returns(_now);
    }

    private WorkflowService CreateService(Reeve.Infrastructure.Persistence.ReeveDbContext db, WorkflowExpressionNames? names = null)
    {
        var auditWriter = Substitute.For<IAuditWriter>();
        return new(db, db.WorkflowStore(), WorkflowContextForTests.EditorFor(db, _blockRegistry, _clock),
            WorkflowContextForTests.CatalogOver(db, _blockRegistry), _clock, _blockRegistry, auditWriter, WorkflowContextForTests.SettlementsFor(db), new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(_blockRegistry, null), DeploymentCapabilities.All, WorkflowContextForTests.CompanionsFor(db), names ?? WorkflowContextForTests.NamesFor(db));
    }

    private WorkflowService CreateServiceWithNotifyBlock(Reeve.Infrastructure.Persistence.ReeveDbContext db,
        RecordedEvents? events = null)
    {
        var auditWriter = Substitute.For<IAuditWriter>();
        return new(db, db.WorkflowStore(), WorkflowContextForTests.EditorFor(db, _notifyBlockRegistry, _clock),
            WorkflowContextForTests.CatalogOver(db, _notifyBlockRegistry), _clock, _notifyBlockRegistry, auditWriter, WorkflowContextForTests.SettlementsFor(db, events ?? new RecordedEvents(), _clock), new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(_notifyBlockRegistry, null), DeploymentCapabilities.All, WorkflowContextForTests.CompanionsFor(db), WorkflowContextForTests.NamesFor(db));
    }

    private WorkflowService CreateServiceWithDeviceBlocks(Reeve.Infrastructure.Persistence.ReeveDbContext db)
    {
        var auditWriter = Substitute.For<IAuditWriter>();
        return new(db, db.WorkflowStore(), WorkflowContextForTests.EditorFor(db, _deviceBlockRegistry, _clock),
            WorkflowContextForTests.CatalogOver(db, _deviceBlockRegistry), _clock, _deviceBlockRegistry, auditWriter, WorkflowContextForTests.SettlementsFor(db), new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(_deviceBlockRegistry, null), DeploymentCapabilities.All, WorkflowContextForTests.CompanionsFor(db), WorkflowContextForTests.NamesFor(db));
    }

    private WorkflowService CreateServiceWithBuiltInBlocks(Reeve.Infrastructure.Persistence.ReeveDbContext db)
    {
        var auditWriter = Substitute.For<IAuditWriter>();
        return new(db, db.WorkflowStore(), WorkflowContextForTests.EditorFor(db, _builtInBlockRegistry, _clock),
            WorkflowContextForTests.CatalogOver(db, _builtInBlockRegistry), _clock, _builtInBlockRegistry, auditWriter, WorkflowContextForTests.SettlementsFor(db), new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(_builtInBlockRegistry, null), DeploymentCapabilities.All, WorkflowContextForTests.CompanionsFor(db), WorkflowContextForTests.NamesFor(db));
    }

    private async Task AdmitRunAsync(Reeve.Infrastructure.Persistence.ReeveDbContext db, Guid workflowId, Guid owner)
    {
        var services = new ServiceCollection();
        services.AddWorkflowContextOver(db.Database.GetConnectionString()!);
        await using var provider = services.BuildServiceProvider();
        var version = await db.WorkflowStore().WorkflowVersions
            .Where(row => row.WorkflowId == workflowId).Select(row => row.Id).SingleAsync();
        await provider.QueueAsync(new MachineRunAdmission(
            Guid.NewGuid(), workflowId, "{}"u8.ToArray(), "{}", owner, null, WorkflowStartKind.Manual,
            WorkflowTraceMode.Full, true, _now, [new MachineRunPin(workflowId, version)]));
    }

    [Fact]
    public async Task GetWorkflowsAsync_returns_empty_when_no_workflows()
    {
        var db = TestDbContextFactory.Create(nameof(GetWorkflowsAsync_returns_empty_when_no_workflows));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var service = CreateService(db);

        var result = await service.GetWorkflowsAsync(userId);

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task GetWorkflowsAsync_returns_all_workflows_ordered_by_name()
    {
        var db = TestDbContextFactory.Create(nameof(GetWorkflowsAsync_returns_all_workflows_ordered_by_name));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        await db.SeedWorkflowAsync(SeededWorkflow.New(Guid.NewGuid(), "Zeta", null, "{}", null, null, true, userId, _now, null));
        await db.SeedWorkflowAsync(SeededWorkflow.New(Guid.NewGuid(), "Alpha", null, "{}", null, null, true, userId, _now, null));
        await db.SeedWorkflowAsync(SeededWorkflow.New(Guid.NewGuid(), "Gamma", null, "{}", null, null, true, userId, _now, null));
        var service = CreateService(db);

        var result = await service.GetWorkflowsAsync(userId);

        result.Should().HaveCount(3);
        result.Select(w => w.Name).Should().BeInAscendingOrder();
        result.First().Name.Should().Be("Alpha");
        result.Last().Name.Should().Be("Zeta");
    }

    [Fact]
    public async Task GetWorkflowsAsync_maps_has_input_output_flags_correctly()
    {
        var db = TestDbContextFactory.Create(nameof(GetWorkflowsAsync_maps_has_input_output_flags_correctly));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        await db.SeedWorkflowAsync(SeededWorkflow.New(Guid.NewGuid(), "WithParams", null, "{}", "[{\"name\":\"in\",\"type\":\"String\"}]", "[{\"name\":\"out\",\"type\":\"String\"}]", true, userId, _now, null));
        await db.SeedWorkflowAsync(SeededWorkflow.New(Guid.NewGuid(), "NoParams", null, "{}", null, null, true, userId, _now, null));
        var service = CreateService(db);

        var result = await service.GetWorkflowsAsync(userId);

        var withParams = result.Single(w => w.Name == "WithParams");
        withParams.HasInputParameters.Should().BeTrue();
        withParams.HasOutputParameters.Should().BeTrue();

        var noParams = result.Single(w => w.Name == "NoParams");
        noParams.HasInputParameters.Should().BeFalse();
        noParams.HasOutputParameters.Should().BeFalse();
    }

    [Fact]
    public async Task GetWorkflowsAsync_returns_only_callers_own_workflows()
    {
        var db = TestDbContextFactory.Create(nameof(GetWorkflowsAsync_returns_only_callers_own_workflows));
        var callerId = Guid.NewGuid();
        var peerId = Guid.NewGuid();
        db.SeedUser(callerId);
        db.SeedUser(peerId);
        await db.SeedWorkflowAsync(SeededWorkflow.New(Guid.NewGuid(), "Mine A", null, "{}", null, null, true, callerId, _now, null));
        await db.SeedWorkflowAsync(SeededWorkflow.New(Guid.NewGuid(), "Mine B", null, "{}", null, null, true, callerId, _now, null));
        await db.SeedWorkflowAsync(SeededWorkflow.New(Guid.NewGuid(), "Theirs", null, "{}", null, null, true, peerId, _now, null));
        var service = CreateService(db);

        var result = await service.GetWorkflowsAsync(callerId);

        result.Should().HaveCount(2);
        result.Select(w => w.Name).Should().BeEquivalentTo(["Mine A", "Mine B"]);
    }

    [Fact]
    public async Task GetWorkflowAsync_returns_workflow_by_id()
    {
        var db = TestDbContextFactory.Create(nameof(GetWorkflowAsync_returns_workflow_by_id));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "My Workflow", "Description", "{}", null, null, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var service = CreateService(db);

        var result = await service.GetWorkflowAsync(userId, workflow.Id);

        result.Id.Should().Be(workflow.Id);
        result.Name.Should().Be("My Workflow");
        result.Description.Should().Be("Description");
    }

    [Fact]
    public async Task GetWorkflowAsync_throws_WorkflowNotFoundException_for_unknown_id()
    {
        var db = TestDbContextFactory.Create(nameof(GetWorkflowAsync_throws_WorkflowNotFoundException_for_unknown_id));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var service = CreateService(db);
        var unknownId = Guid.NewGuid();

        Func<Task> act = () => service.GetWorkflowAsync(userId, unknownId);

        await act.Should().ThrowAsync<WorkflowNotFoundException>()
            .Where(e => e.WorkflowId == unknownId);
    }

    [Fact]
    public async Task GetWorkflowAsync_throws_WorkflowNotFoundException_when_not_owned_by_user()
    {
        var db = TestDbContextFactory.Create(nameof(GetWorkflowAsync_throws_WorkflowNotFoundException_when_not_owned_by_user));
        var ownerId = Guid.NewGuid();
        var peerId = Guid.NewGuid();
        db.SeedUser(ownerId);
        db.SeedUser(peerId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Private", null, "{}", null, null, true, ownerId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var service = CreateService(db);

        Func<Task> act = () => service.GetWorkflowAsync(peerId, workflow.Id);

        await act.Should().ThrowAsync<WorkflowNotFoundException>()
            .Where(e => e.WorkflowId == workflow.Id);
    }

    [Fact]
    public async Task SetEnabledAsync_stores_the_value_in_Reeves_state_and_the_caller_reads_it_back()
    {
        var db = TestDbContextFactory.Create(nameof(SetEnabledAsync_stores_the_value_in_Reeves_state_and_the_caller_reads_it_back));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var service = CreateService(db);
        var created = (await service.CreateWorkflowAsync(userId, new CreateWorkflowRequest("Flow", null, SeededWorkflow.StartOnly, null, null))).Workflow;
        (await service.GetEnabledStatesAsync(userId)).DisabledWorkflowIds.Should().BeEmpty("a new workflow may start");

        await service.SetEnabledAsync(userId, created.Id, false);

        (await service.GetEnabledStatesAsync(userId)).DisabledWorkflowIds.Should().Equal(created.Id);
        (await db.WorkflowEnabledStates.AsNoTracking().SingleAsync(row => row.WorkflowId == created.Id)).IsEnabled.Should().BeFalse();

        await service.SetEnabledAsync(userId, created.Id, true);
        (await service.GetEnabledStatesAsync(userId)).DisabledWorkflowIds.Should().BeEmpty();
    }

    [Fact]
    public async Task GetEnabledStatesAsync_names_only_workflows_of_the_caller()
    {
        var db = TestDbContextFactory.Create(nameof(GetEnabledStatesAsync_names_only_workflows_of_the_caller));
        var ownerId = Guid.NewGuid();
        var peerId = Guid.NewGuid();
        db.SeedUser(ownerId);
        db.SeedUser(peerId);
        var service = CreateService(db);
        var created = (await service.CreateWorkflowAsync(ownerId, new CreateWorkflowRequest("Private", null, SeededWorkflow.StartOnly, null, null))).Workflow;
        await service.SetEnabledAsync(ownerId, created.Id, false);

        (await service.GetEnabledStatesAsync(peerId)).DisabledWorkflowIds.Should().BeEmpty();
        (await service.GetEnabledStatesAsync(ownerId)).DisabledWorkflowIds.Should().Equal(created.Id);
    }

    [Fact]
    public async Task SetEnabledAsync_refuses_a_workflow_the_caller_does_not_own()
    {
        var db = TestDbContextFactory.Create(nameof(SetEnabledAsync_refuses_a_workflow_the_caller_does_not_own));
        var ownerId = Guid.NewGuid();
        var peerId = Guid.NewGuid();
        db.SeedUser(ownerId);
        db.SeedUser(peerId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Private", null, "{}", null, null, true, ownerId, _now, null);
        await db.SeedWorkflowAsync(workflow);

        Func<Task> act = () => CreateService(db).SetEnabledAsync(peerId, workflow.Id, false);

        await act.Should().ThrowAsync<WorkflowNotFoundException>();
        (await db.WorkflowEnabledStates.AsNoTracking().AnyAsync(row => row.WorkflowId == workflow.Id)).Should().BeFalse();
    }

    private const string InputParam = "[{\"name\":\"inputParam\",\"type\":\"String\"}]";
    private const string OutputParam = "[{\"name\":\"outputParam\",\"type\":\"String\"}]";

    [Fact]
    public async Task CreateWorkflowAsync_persists_workflow_with_all_fields()
    {
        var db = TestDbContextFactory.Create(nameof(CreateWorkflowAsync_persists_workflow_with_all_fields));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var service = CreateService(db);
        var request = new CreateWorkflowRequest("Flow Name", "Flow Desc", SeededWorkflow.StartOnly, InputParam, OutputParam);

        var response = (await service.CreateWorkflowAsync(userId, request)).Workflow;

        response.Name.Should().Be("Flow Name");
        response.Description.Should().Be("Flow Desc");
        SameJson(response.DefinitionJson, SeededWorkflow.StartOnly).Should().BeTrue();
        SameJson(response.InputParametersJson!, InputParam).Should().BeTrue();
        SameJson(response.OutputParametersJson!, OutputParam).Should().BeTrue();
        (await db.WorkflowEnabledStates.AsNoTracking().SingleAsync(row => row.WorkflowId == response.Id)).IsEnabled.Should().BeTrue();
        response.CreatedByUserId.Should().Be(userId);

        db.WorkflowStore().Workflows.Should().ContainSingle(w => w.Id == response.Id);
    }

    [Theory]
    [InlineData("[1,2,3]")]
    [InlineData("42")]
    [InlineData("\"just a string\"")]
    [InlineData("true")]
    public async Task CreateWorkflowAsync_rejects_non_object_definition(string definitionJson)
    {
        var db = TestDbContextFactory.Create("WfCreateNonObject" + System.Math.Abs(definitionJson.GetHashCode()));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var service = CreateService(db);
        var request = new CreateWorkflowRequest("Bad Def", null, SeededWorkflow.WellFormed(definitionJson), null, null);

        var act = async () => await service.CreateWorkflowAsync(userId, request);

        await act.Should().ThrowAsync<InvalidWorkflowDefinitionException>();
        db.WorkflowStore().Workflows.Should().BeEmpty(because: "a workflow with a non-object definition must not be persisted");
    }

    [Fact]
    public async Task UpdateWorkflowAsync_rejects_non_object_definition_and_keeps_existing()
    {
        var db = TestDbContextFactory.Create(nameof(UpdateWorkflowAsync_rejects_non_object_definition_and_keeps_existing));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var service = CreateService(db);
        var created = (await service.CreateWorkflowAsync(userId, new CreateWorkflowRequest("Good", null, SeededWorkflow.StartOnly, null, null))).Workflow;

        var act = async () => await service.UpdateWorkflowAsync(userId, created.Id,
            new UpdateWorkflowRequest("Good", null, "[1,2,3]", null, null));

        await act.Should().ThrowAsync<InvalidWorkflowDefinitionException>();
    }

    [Fact]
    public async Task CreateWorkflowAsync_sets_creation_timestamp_from_clock()
    {
        var db = TestDbContextFactory.Create(nameof(CreateWorkflowAsync_sets_creation_timestamp_from_clock));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var service = CreateService(db);
        var request = new CreateWorkflowRequest("Test", null, SeededWorkflow.StartOnly, null, null);

        var response = (await service.CreateWorkflowAsync(userId, request)).Workflow;

        response.CreatedAtUtc.Should().BeCloseTo(_now, TimeSpan.FromMicroseconds(1));
        response.UpdatedAtUtc.Should().BeCloseTo(_now, TimeSpan.FromMicroseconds(1));
    }

    [Fact]
    public async Task UpdateWorkflowAsync_updates_workflow_fields()
    {
        var db = TestDbContextFactory.Create(nameof(UpdateWorkflowAsync_updates_workflow_fields));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Old Name", "Old Desc", SeededWorkflow.StartOnly, null, null, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var service = CreateService(db);

        var request = new UpdateWorkflowRequest("New Name", "New Desc", StartAndEnd, null, null);
        var (response, cascade, _, _, _, _) = await service.UpdateWorkflowAsync(userId, workflow.Id, request);

        response.Name.Should().Be("New Name");
        response.Description.Should().Be("New Desc");
        SameJson(response.DefinitionJson, StartAndEnd).Should().BeTrue();
        cascade.Should().BeNull();
    }

    [Fact]
    public async Task UpdateWorkflowAsync_over_a_stale_expected_revision_throws_and_writes_nothing()
    {
        var db = TestDbContextFactory.Create(nameof(UpdateWorkflowAsync_over_a_stale_expected_revision_throws_and_writes_nothing));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Old Name", null, SeededWorkflow.StartOnly, null, null, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var service = CreateService(db);
        var stored = await db.WorkflowStore().Workflows.AsNoTracking().SingleAsync(w => w.Id == workflow.Id);

        var act = () => service.UpdateWorkflowAsync(userId, workflow.Id,
            new UpdateWorkflowRequest("New Name", null, StartAndEnd, null, null) { ExpectedRevision = stored.Revision - 1 });

        await act.Should().ThrowAsync<ReeveWorkflow.Editor.WorkflowRevisionMismatchException>();
        var after = await db.WorkflowStore().Workflows.AsNoTracking().SingleAsync(w => w.Id == workflow.Id);
        after.Name.Should().Be("Old Name");
        after.Revision.Should().Be(stored.Revision);
    }

    [Fact]
    public async Task UpdateWorkflowAsync_throws_WorkflowNotFoundException_for_unknown_id()
    {
        var db = TestDbContextFactory.Create(nameof(UpdateWorkflowAsync_throws_WorkflowNotFoundException_for_unknown_id));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var service = CreateService(db);
        var unknownId = Guid.NewGuid();
        var request = new UpdateWorkflowRequest("Name", null, "{}", null, null);

        Func<Task> act = () => service.UpdateWorkflowAsync(userId, unknownId, request);

        await act.Should().ThrowAsync<WorkflowNotFoundException>()
            .Where(e => e.WorkflowId == unknownId);
    }

    [Fact]
    public async Task UpdateWorkflowAsync_throws_WorkflowNotFoundException_when_not_owned_by_user()
    {
        var db = TestDbContextFactory.Create(nameof(UpdateWorkflowAsync_throws_WorkflowNotFoundException_when_not_owned_by_user));
        var ownerId = Guid.NewGuid();
        var peerId = Guid.NewGuid();
        db.SeedUser(ownerId);
        db.SeedUser(peerId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Owner Name", "Owner Desc", "{}", null, null, true, ownerId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var service = CreateService(db);
        var request = new UpdateWorkflowRequest("Hijacked", "Tampered", "{\"evil\":true}", null, null);

        Func<Task> act = () => service.UpdateWorkflowAsync(peerId, workflow.Id, request);

        await act.Should().ThrowAsync<WorkflowNotFoundException>()
            .Where(e => e.WorkflowId == workflow.Id);
        var persisted = await db.WorkflowStore().Workflows.AsNoTracking().SingleAsync(w => w.Id == workflow.Id);
        persisted.Name.Should().Be("Owner Name");
    }

    [Fact]
    public async Task UpdateWorkflowAsync_returns_null_cascade_when_no_dependent_automations()
    {
        var db = TestDbContextFactory.Create(nameof(UpdateWorkflowAsync_returns_null_cascade_when_no_dependent_automations));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, "{}", null, null, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var service = CreateService(db);

        var request = new UpdateWorkflowRequest("WF Updated", null, "{}", null, null);
        var (_, cascade, _, _, _, _) = await service.UpdateWorkflowAsync(userId, workflow.Id, request);

        cascade.Should().BeNull();
    }

    private const string StartAndEnd =
        "{\"nodes\":[{\"id\":\"in\",\"blockTypeId\":\"WorkflowInput\",\"position\":{\"x\":0,\"y\":0},\"configuration\":{}},"
        + "{\"id\":\"out\",\"blockTypeId\":\"WorkflowOutput\",\"position\":{\"x\":200,\"y\":0},\"configuration\":{}}],"
        + "\"edges\":[{\"id\":\"e1\",\"sourceNodeId\":\"in\",\"targetNodeId\":\"out\",\"mappings\":{}}]}";

    private const string NotifyDefinitionV1 =
        "{\"nodes\":[{\"id\":\"in\",\"blockTypeId\":\"WorkflowInput\",\"position\":{\"x\":0,\"y\":0},\"configuration\":{}},"
        + "{\"id\":\"n1\",\"blockTypeId\":\"SendNotification\",\"position\":{\"x\":200,\"y\":0},\"configuration\":{\"Message\":\"Door opened\"}}],"
        + "\"edges\":[{\"id\":\"e1\",\"sourceNodeId\":\"in\",\"targetNodeId\":\"n1\",\"mappings\":{}}]}";

    private const string NotifyDefinitionV2 =
        "{\"nodes\":[{\"id\":\"in\",\"blockTypeId\":\"WorkflowInput\",\"position\":{\"x\":0,\"y\":0},\"configuration\":{}},"
        + "{\"id\":\"n1\",\"blockTypeId\":\"SendNotification\",\"position\":{\"x\":200,\"y\":0},\"configuration\":{\"Message\":\"${trigger.id} opened\"}}],"
        + "\"edges\":[{\"id\":\"e1\",\"sourceNodeId\":\"in\",\"targetNodeId\":\"n1\",\"mappings\":{}}]}";

    private static bool SameJson(string actual, string expected) =>
        JsonNode.DeepEquals(JsonNode.Parse(actual), JsonNode.Parse(expected));

    private const string RoomParameter = "[{\"name\":\"Room\",\"displayName\":\"Room\",\"type\":\"String\",\"isRequired\":true}]";

    private const string RoomAndTargetParameters =
        "[{\"name\":\"Room\",\"displayName\":\"Room\",\"type\":\"String\",\"isRequired\":true},"
        + "{\"name\":\"Target\",\"displayName\":\"Target level\",\"type\":\"Number\",\"isRequired\":true}]";

    private async Task<(Guid AutomationId, Guid TriggerId)> SeedBoundAutomationAsync(
        Reeve.Infrastructure.Persistence.ReeveDbContext db, Guid userId, Guid workflowId, string name, string? inputsJson)
    {
        var automation = new Automation(Guid.NewGuid(), name, null, workflowId, inputsJson, true, false, userId, _now);
        var trigger = new AutomationTrigger(Guid.NewGuid(), automation.Id, "Webhook", "{}", true, _now);
        db.Automations.Add(automation);
        db.AutomationTriggers.Add(trigger);
        await db.SaveChangesAsync();
        return (automation.Id, trigger.Id);
    }

    private static AutomationTriggerMatchGate GateOver(Reeve.Infrastructure.Persistence.ReeveDbContext db)
    {
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(Reeve.Infrastructure.Persistence.ReeveDbContext)).Returns(db);
        provider.GetService(typeof(IAuditWriter)).Returns(Substitute.For<IAuditWriter>());
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);
        return new AutomationTriggerMatchGate(scopeFactory, Reeve.Tests.Shared.TestMatchGate.NothingProjected, new TriggerStateConditionRegistry([]), Reeve.Tests.Shared.TestMatchGate.EveryDeviceVisible, NullLogger<AutomationTriggerMatchGate>.Instance);
    }

    private static async Task<AutomationRunParameters?> AdmittedAsync(Reeve.Infrastructure.Persistence.ReeveDbContext db, Guid automationId, Guid triggerId)
    {
        var gate = GateOver(db);
        var trigger = await db.AutomationTriggers.AsNoTracking().SingleAsync(t => t.Id == triggerId);
        var fire = new AutomationFire(
            automationId, triggerId, trigger.TriggerTypeId, trigger.ConfigurationJson, DateTimeOffset.UtcNow, null, null, null);
        return await gate.AdmitRunAsync(fire, await gate.LoadAsync(automationId, CancellationToken.None), CancellationToken.None);
    }

    private static Task<bool> RunsAsync(Reeve.Infrastructure.Persistence.ReeveDbContext db, Guid automationId) =>
        db.Automations.AsNoTracking().Where(AutomationRun.Rule).AnyAsync(a => a.Id == automationId);

    private static async Task HoldForDeviceModelAsync(Reeve.Infrastructure.Persistence.ReeveDbContext db, Guid automationId)
    {
        db.AutomationHolds.Add(new AutomationHold(automationId, AutomationDisabledReasons.DeviceModel, null, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Publishing_an_edit_inside_a_node_leaves_the_bound_automation_enabled_and_firing()
    {
        var db = TestDbContextFactory.Create(nameof(Publishing_an_edit_inside_a_node_leaves_the_bound_automation_enabled_and_firing));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Door", null, NotifyDefinitionV1, RoomParameter, null, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var (automationId, triggerId) = await SeedBoundAutomationAsync(db, userId, workflow.Id, "Door alert", "{\"Room\":\"hall\"}");
        var service = CreateServiceWithNotifyBlock(db);

        var (published, cascade, _, _, _, _) = await service.UpdateWorkflowAsync(userId, workflow.Id,
            new UpdateWorkflowRequest("Door", null, NotifyDefinitionV2, RoomParameter, null, AutoPublish: true));

        SameJson(published.DefinitionJson, NotifyDefinitionV2).Should().BeTrue();
        cascade.Should().BeNull();
        (await RunsAsync(db, automationId)).Should().BeTrue();
        (await AdmittedAsync(db, automationId, triggerId)).Should().NotBeNull();
    }

    [Fact]
    public async Task Publishing_a_new_required_parameter_disables_only_the_automations_that_do_not_set_it()
    {
        var db = TestDbContextFactory.Create(nameof(Publishing_a_new_required_parameter_disables_only_the_automations_that_do_not_set_it));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Heat", null, NotifyDefinitionV1, RoomParameter, null, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var (brokenId, brokenTriggerId) = await SeedBoundAutomationAsync(db, userId, workflow.Id, "Hall heat", "{\"Room\":\"hall\"}");
        var (fineId, fineTriggerId) = await SeedBoundAutomationAsync(db, userId, workflow.Id, "Attic heat", "{\"Room\":\"attic\",\"Target\":21}");
        var service = CreateServiceWithNotifyBlock(db);

        var (_, cascade, _, _, _, _) = await service.UpdateWorkflowAsync(userId, workflow.Id,
            new UpdateWorkflowRequest("Heat", null, NotifyDefinitionV1, RoomAndTargetParameters, null, AutoPublish: true));

        cascade.Should().NotBeNull();
        cascade!.DisabledAutomations.Should().ContainSingle()
            .Which.Should().Match<DisabledAutomationInfo>(info => info.AutomationId == brokenId && info.Reason.Contains("'Target level' is now required"));
        (await RunsAsync(db, brokenId)).Should().BeFalse();
        (await AdmittedAsync(db, brokenId, brokenTriggerId)).Should().BeNull();
        (await RunsAsync(db, fineId)).Should().BeTrue();
        (await AdmittedAsync(db, fineId, fineTriggerId)).Should().NotBeNull();
    }

    [Fact]
    public async Task A_publish_that_breaks_the_inputs_of_a_held_automation_adds_a_hold_and_leaves_the_switch_alone()
    {
        var db = TestDbContextFactory.Create(nameof(A_publish_that_breaks_the_inputs_of_a_held_automation_adds_a_hold_and_leaves_the_switch_alone));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Heat", null, NotifyDefinitionV1, RoomParameter, null, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var (heldId, _) = await SeedBoundAutomationAsync(db, userId, workflow.Id, "Hall heat", "{\"Room\":\"hall\"}");
        var deviceId = await ModelFindingSaveScanTests.SeedDeviceAsync(db, "light.isOn");
        db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), heldId, "StateChange",
            JsonSerializer.Serialize(new { deviceId, canonicalCapabilityKey = "light.brightness" }), true, _now));
        await db.SaveChangesAsync();
        await HoldForDeviceModelAsync(db, heldId);
        var service = CreateServiceWithNotifyBlock(db);

        var (_, cascade, _, _, _, _) = await service.UpdateWorkflowAsync(userId, workflow.Id,
            new UpdateWorkflowRequest("Heat", null, NotifyDefinitionV1, RoomAndTargetParameters, null, AutoPublish: true));

        cascade!.DisabledAutomations.Should().ContainSingle().Which.AutomationId.Should().Be(heldId);
        var stored = await db.Automations.AsNoTracking().Include(a => a.Holds).SingleAsync(a => a.Id == heldId);
        stored.IsEnabled.Should().BeTrue("only a person turns the switch");
        stored.Holds.Select(hold => hold.Reason).Should()
            .BeEquivalentTo(AutomationDisabledReasons.DeviceModel, AutomationDisabledReasons.WorkflowInputsChanged);
    }

    [Fact]
    public async Task A_switch_off_that_commits_while_the_cascade_waits_stays_off_and_the_hold_is_placed()
    {
        var name = nameof(A_switch_off_that_commits_while_the_cascade_waits_stays_off_and_the_hold_is_placed);
        var db = TestDbContextFactory.Create(name);
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Heat", null, NotifyDefinitionV1, RoomParameter, null, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var (brokenId, _) = await SeedBoundAutomationAsync(db, userId, workflow.Id, "Hall heat", "{\"Room\":\"hall\"}");
        var service = CreateServiceWithNotifyBlock(db);
        await using var operatorWrite = await Automations.AutomationLockProbe.HoldAsync(name, brokenId);

        var publish = service.UpdateWorkflowAsync(userId, workflow.Id,
            new UpdateWorkflowRequest("Heat", null, NotifyDefinitionV1, RoomAndTargetParameters, null, AutoPublish: true));
        await Automations.AutomationLockProbe.WaitUntilWaitingOnALockAsync(name, publish);
        publish.IsCompleted.Should().BeFalse("the cascade waits for the automation row");
        await operatorWrite.Context.Database.ExecuteSqlRawAsync("UPDATE automation.automations SET \"IsEnabled\" = false WHERE \"Id\" = {0}", brokenId);
        await operatorWrite.ReleaseAsync();
        var (_, cascade, _, _, _, _) = await publish;

        cascade.Should().BeNull("the automation was off, so the publish stopped nothing");
        var stored = await db.Automations.AsNoTracking().Include(a => a.Holds).SingleAsync(a => a.Id == brokenId);
        stored.IsEnabled.Should().BeFalse();
        stored.Holds.Should().ContainSingle().Which.Reason.Should().Be(AutomationDisabledReasons.WorkflowInputsChanged);
    }

    [Fact]
    public async Task A_switch_on_that_commits_while_the_cascade_waits_stays_on_and_the_automation_is_held()
    {
        var name = nameof(A_switch_on_that_commits_while_the_cascade_waits_stays_on_and_the_automation_is_held);
        var db = TestDbContextFactory.Create(name);
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Heat", null, NotifyDefinitionV1, RoomParameter, null, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var (brokenId, _) = await SeedBoundAutomationAsync(db, userId, workflow.Id, "Hall heat", "{\"Room\":\"hall\"}");
        (await db.Automations.SingleAsync(a => a.Id == brokenId)).SetEnabled(false, _now);
        await db.SaveChangesAsync();
        var service = CreateServiceWithNotifyBlock(db);
        await using var operatorWrite = await Automations.AutomationLockProbe.HoldAsync(name, brokenId);

        var publish = service.UpdateWorkflowAsync(userId, workflow.Id,
            new UpdateWorkflowRequest("Heat", null, NotifyDefinitionV1, RoomAndTargetParameters, null, AutoPublish: true));
        await Automations.AutomationLockProbe.WaitUntilWaitingOnALockAsync(name, publish);
        publish.IsCompleted.Should().BeFalse("the cascade waits for the automation row");
        await operatorWrite.Context.Database.ExecuteSqlRawAsync("UPDATE automation.automations SET \"IsEnabled\" = true WHERE \"Id\" = {0}", brokenId);
        await operatorWrite.ReleaseAsync();
        var (_, cascade, _, _, _, _) = await publish;

        cascade.Should().NotBeNull();
        cascade!.DisabledAutomations.Should().ContainSingle().Which.AutomationId.Should().Be(brokenId);
        var stored = await db.Automations.AsNoTracking().Include(a => a.Holds).SingleAsync(a => a.Id == brokenId);
        stored.IsEnabled.Should().BeTrue();
        stored.Holds.Should().ContainSingle().Which.Reason.Should().Be(AutomationDisabledReasons.WorkflowInputsChanged);
    }

    [Fact]
    public async Task An_automation_rebound_while_the_cascade_waits_is_left_alone()
    {
        var name = nameof(An_automation_rebound_while_the_cascade_waits_is_left_alone);
        var db = TestDbContextFactory.Create(name);
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Heat", null, NotifyDefinitionV1, RoomParameter, null, true, userId, _now, null);
        var other = SeededWorkflow.New(Guid.NewGuid(), "Other", null, NotifyDefinitionV1, RoomParameter, null, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        await db.SeedWorkflowAsync(other);
        var (reboundId, _) = await SeedBoundAutomationAsync(db, userId, workflow.Id, "Hall heat", "{\"Room\":\"hall\"}");
        var service = CreateServiceWithNotifyBlock(db);
        await using var operatorWrite = await Automations.AutomationLockProbe.HoldAsync(name, reboundId);

        var publish = service.UpdateWorkflowAsync(userId, workflow.Id,
            new UpdateWorkflowRequest("Heat", null, NotifyDefinitionV1, RoomAndTargetParameters, null, AutoPublish: true));
        await Automations.AutomationLockProbe.WaitUntilWaitingOnALockAsync(name, publish);
        publish.IsCompleted.Should().BeFalse("the cascade waits for the automation row");
        await operatorWrite.Context.Database.ExecuteSqlRawAsync("UPDATE automation.automations SET \"WorkflowId\" = {0} WHERE \"Id\" = {1}", other.Id, reboundId);
        await operatorWrite.ReleaseAsync();
        var (_, cascade, _, _, _, _) = await publish;

        cascade.Should().BeNull("the automation no longer runs the published workflow");
        var stored = await db.Automations.AsNoTracking().SingleAsync(a => a.Id == reboundId);
        stored.IsEnabled.Should().BeTrue();
        stored.WorkflowId.Should().Be(other.Id);
    }

    [Fact]
    public async Task The_cascade_waits_for_the_first_automation_row_before_writing_any_other()
    {
        var name = nameof(The_cascade_waits_for_the_first_automation_row_before_writing_any_other);
        var db = TestDbContextFactory.Create(name);
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Heat", null, NotifyDefinitionV1, RoomParameter, null, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var (first, _) = await SeedBoundAutomationAsync(db, userId, workflow.Id, "Hall heat", "{\"Room\":\"hall\"}");
        var (second, _) = await SeedBoundAutomationAsync(db, userId, workflow.Id, "Attic heat", "{\"Room\":\"attic\"}");
        var ordered = new[] { first, second }.Order().ToArray();
        var service = CreateServiceWithNotifyBlock(db);
        await using var held = await Automations.AutomationLockProbe.HoldAsync(name, ordered[0]);

        var publish = service.UpdateWorkflowAsync(userId, workflow.Id,
            new UpdateWorkflowRequest("Heat", null, NotifyDefinitionV1, RoomAndTargetParameters, null, AutoPublish: true));
        await Automations.AutomationLockProbe.WaitUntilWaitingOnALockAsync(name, publish);

        publish.IsCompleted.Should().BeFalse();
        (await Automations.AutomationLockProbe.RowIsFreeAsync(name, "automation.automations", ordered[1]))
            .Should().BeTrue("locks are taken in ascending id order, so a waiting cascade holds no later row");
        await held.ReleaseAsync();
        var (_, cascade, _, _, _, _) = await publish;
        cascade!.DisabledAutomations.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Publishing_the_repair_of_a_workflow_starts_a_switched_on_automation_that_lost_a_function(bool switchedOn)
    {
        var db = TestDbContextFactory.Create($"publishing_the_repair_{switchedOn}");
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var device = await Devices.ModelFindings.ModelFindingSaveScanTests.SeedDeviceAsync(db, "light.isOn");
        var broken = JsonSerializer.Serialize(new
        {
            nodes = new[]
            {
                new { id = "read", blockTypeId = "GetDeviceNumberProperty", configuration = new { Device = device.ToString(), CanonicalCapabilityKey = "sensor.temperature" } },
            },
            edges = Array.Empty<object>(),
        });
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Door", null, broken, null, null, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var (automationId, _) = await SeedBoundAutomationAsync(db, userId, workflow.Id, "Door alert", null);
        (await db.Automations.SingleAsync(row => row.Id == automationId)).SetEnabled(switchedOn, _now);
        await db.SaveChangesAsync();
        var events = new RecordedEvents();
        await using var delivery = TestDbContextFactory.Create($"publishing_the_repair_{switchedOn}", ensureFresh: false);
        var revalidator = new TestRevalidation(db, events, [new WorkflowReferenceSource(db, db.WorkflowStore())], _clock);
        await revalidator.RevalidateDeviceAsync(device, Reeve.Application.Devices.ModelFindings.RevalidationMode.Structural, null, null, CancellationToken.None);
        (await RunsAsync(db, automationId)).Should().BeFalse();
        await events.DeliverAsync(delivery, _clock.UtcNow);
        events.Clear();
        (await db.AlertRows.AsNoTracking().CountAsync(row => row.Kind == "automation.disabled" && row.Active))
            .Should().Be(switchedOn ? 1 : 0);
        var service = new WorkflowService(db, db.WorkflowStore(), WorkflowContextForTests.EditorFor(db, _notifyBlockRegistry, _clock),
            WorkflowContextForTests.CatalogOver(db, _notifyBlockRegistry), _clock, _notifyBlockRegistry, Substitute.For<IAuditWriter>(), WorkflowContextForTests.SettlementsFor(db, events),
            new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(_notifyBlockRegistry, null), DeploymentCapabilities.All, WorkflowContextForTests.CompanionsFor(db),
            WorkflowContextForTests.NamesFor(db));

        await service.UpdateWorkflowAsync(userId, workflow.Id, new UpdateWorkflowRequest("Door", null, NotifyDefinitionV1, null, null, AutoPublish: true));

        (await RunsAsync(db, automationId)).Should().Be(switchedOn);
        (await db.AutomationHolds.AnyAsync(hold => hold.AutomationId == automationId)).Should().BeFalse();
        (await db.AuditEntries.CountAsync(entry => entry.EventType == "automation.resumed")).Should().Be(switchedOn ? 1 : 0);
        await events.DeliverAsync(delivery, _clock.UtcNow);
        (await db.AlertRows.AsNoTracking().AnyAsync(row => row.Kind == "automation.disabled" && row.Active)).Should().BeFalse();
    }

    [Fact]
    public async Task Publishing_a_version_without_the_removed_device_lifts_the_hold_the_removal_placed()
    {
        var db = TestDbContextFactory.Create(nameof(Publishing_a_version_without_the_removed_device_lifts_the_hold_the_removal_placed));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var device = await Devices.ModelFindings.ModelFindingSaveScanTests.SeedDeviceAsync(db, "light.isOn");
        var needsDevice = JsonSerializer.Serialize(new
        {
            nodes = new[]
            {
                new { id = "read", blockTypeId = "GetDeviceNumberProperty", configuration = new { Device = device.ToString(), CanonicalCapabilityKey = "sensor.temperature" } },
            },
            edges = Array.Empty<object>(),
        });
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Door", null, needsDevice, null, null, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var (automationId, _) = await SeedBoundAutomationAsync(db, userId, workflow.Id, "Door alert", null);
        var events = new RecordedEvents();
        await db.LogicalDevices.Where(row => row.Id == device).ExecuteDeleteAsync();
        db.ChangeTracker.Clear();
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await Reeve.Infrastructure.Devices.ModelFindings.AutomationHoldSettlement.SettleAsync(db, events, [automationId],
                HoldSettling.PlaceAndLift, _clock.UtcNow, CancellationToken.None);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        (await db.AutomationHolds.AsNoTracking().SingleAsync(hold => hold.AutomationId == automationId)).Reason
            .Should().Be(AutomationDisabledReasons.DeviceRemoved);
        var service = new WorkflowService(db, db.WorkflowStore(), WorkflowContextForTests.EditorFor(db, _notifyBlockRegistry, _clock),
            WorkflowContextForTests.CatalogOver(db, _notifyBlockRegistry), _clock, _notifyBlockRegistry, Substitute.For<IAuditWriter>(), WorkflowContextForTests.SettlementsFor(db, events),
            new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(_notifyBlockRegistry, null), DeploymentCapabilities.All, WorkflowContextForTests.CompanionsFor(db),
            WorkflowContextForTests.NamesFor(db));

        await service.UpdateWorkflowAsync(userId, workflow.Id, new UpdateWorkflowRequest("Door", null, NotifyDefinitionV1, null, null, AutoPublish: true));

        (await db.AutomationHolds.AsNoTracking().AnyAsync(hold => hold.AutomationId == automationId)).Should().BeFalse();
    }

    [Fact]
    public async Task A_publish_whose_inputs_break_an_automation_holds_it_and_records_why()
    {
        var db = TestDbContextFactory.Create(nameof(A_publish_whose_inputs_break_an_automation_holds_it_and_records_why));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Heat", null, NotifyDefinitionV1, RoomParameter, null, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var (brokenId, _) = await SeedBoundAutomationAsync(db, userId, workflow.Id, "Hall heat", "{\"Room\":\"hall\"}");
        var events = new RecordedEvents();
        var service = CreateServiceWithNotifyBlock(db, events);

        await service.UpdateWorkflowAsync(userId, workflow.Id,
            new UpdateWorkflowRequest("Heat", null, NotifyDefinitionV1, RoomAndTargetParameters, null, AutoPublish: true));

        events.Of<AutomationHoldsChanged>().Should().ContainSingle().Which.AutomationIds.Should().Equal(brokenId);
        var audit = await db.AuditEntries.AsNoTracking().SingleAsync(entry => entry.EventType == "automation.disabled");
        audit.Description.Should().Contain(brokenId.ToString());
        audit.MetadataJson.Should().Contain(AutomationDisabledReasons.WorkflowInputsChanged).And.Contain(workflow.Id.ToString())
            .And.Contain("Target level");
        (await db.AutomationHolds.AsNoTracking().SingleAsync(hold => hold.AutomationId == brokenId)).Detail.Should().Contain("Target level");
    }

    private sealed record InputsStage(Reeve.Infrastructure.Persistence.ReeveDbContext Db, Guid UserId, Guid WorkflowId, Guid AutomationId,
        WorkflowService Workflows, AutomationService Automations, RecordedEvents Events);

    private const string Hall = "{\"Room\":\"hall\"}";

    private const string RoomTargetAndNoteParameters =
        "[{\"name\":\"Room\",\"displayName\":\"Room\",\"type\":\"String\",\"isRequired\":true},"
        + "{\"name\":\"Target\",\"displayName\":\"Target level\",\"type\":\"Number\",\"isRequired\":true},"
        + "{\"name\":\"Note\",\"displayName\":\"Note\",\"type\":\"String\",\"isRequired\":false}]";

    private async Task<InputsStage> HeldForInputsAsync(string name, string declared = RoomParameter, string inputs = Hall,
        string published = RoomAndTargetParameters, bool switchedOff = false)
    {
        var db = TestDbContextFactory.Create(name);
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Heat", null, NotifyDefinitionV1, declared, null, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var (automationId, _) = await SeedBoundAutomationAsync(db, userId, workflow.Id, "Hall heat", inputs);
        var events = new RecordedEvents();
        var workflows = new WorkflowService(db, db.WorkflowStore(), WorkflowContextForTests.EditorFor(db, _notifyBlockRegistry, _clock),
            WorkflowContextForTests.CatalogOver(db, _notifyBlockRegistry), _clock, _notifyBlockRegistry, Substitute.For<IAuditWriter>(), WorkflowContextForTests.SettlementsFor(db, events),
            new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(_notifyBlockRegistry, null), DeploymentCapabilities.All, WorkflowContextForTests.CompanionsFor(db),
            WorkflowContextForTests.NamesFor(db));
        var automations = new AutomationService(db, NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.HomeConfig>>(), WorkflowContextForTests.SharingStoreWith(db), _clock, TestTriggerConfigProtector.Instance,
            new TriggerStateConditionRegistry([]), findings: new ObjectFindings(db, events), events: events,
            auditWriter: Substitute.For<IAuditWriter>(), machineRuns: Substitute.For<IMachineRunStore>(), held: StoredViews.HeldObjects(db, WorkflowContextForTests.SharingStoreWith(db)));
        if (switchedOff)
            await automations.SetEnabledAsync(userId, automationId, false);
        await workflows.UpdateWorkflowAsync(userId, workflow.Id,
            new UpdateWorkflowRequest("Heat", null, NotifyDefinitionV1, published, null, AutoPublish: true));
        (await RunsAsync(db, automationId)).Should().BeFalse();
        return new InputsStage(db, userId, workflow.Id, automationId, workflows, automations, events);
    }

    private static Task<AutomationHold> InputsHoldAsync(InputsStage stage) =>
        stage.Db.AutomationHolds.AsNoTracking().SingleAsync(hold => hold.AutomationId == stage.AutomationId
            && hold.Reason == AutomationDisabledReasons.WorkflowInputsChanged);

    private static Task<int> ResumedAsync(InputsStage stage) =>
        stage.Db.AuditEntries.CountAsync(entry => entry.EventType == "automation.resumed");

    [Fact]
    public async Task A_host_rewrite_and_a_later_publish_keep_what_the_inputs_hold_compares_with_and_a_rename_drops_it()
    {
        var stage = await HeldForInputsAsync(nameof(A_host_rewrite_and_a_later_publish_keep_what_the_inputs_hold_compares_with_and_a_rename_drops_it));
        var baseline = (await InputsHoldAsync(stage)).InputsBaselineJson;
        baseline.Should().Contain("Room").And.NotContain("Target");

        var tracked = await stage.Db.Automations.SingleAsync(a => a.Id == stage.AutomationId);
        tracked.RewriteInputsForHost(Hall, _now);
        await stage.Db.SaveChangesAsync();
        await stage.Workflows.UpdateWorkflowAsync(stage.UserId, stage.WorkflowId,
            new UpdateWorkflowRequest("Heat", null, NotifyDefinitionV2, RoomTargetAndNoteParameters, null, AutoPublish: true));

        (await InputsHoldAsync(stage)).InputsBaselineJson.Should().Be(baseline);

        await stage.Automations.UpdateAutomationAsync(stage.UserId, stage.AutomationId,
            new UpdateAutomationRequest("Renamed", null, stage.WorkflowId, Hall));

        (await InputsHoldAsync(stage)).InputsBaselineJson.Should().BeNull();
        (await RunsAsync(stage.Db, stage.AutomationId)).Should().BeFalse();
        (await ResumedAsync(stage)).Should().Be(0);
    }

    [Fact]
    public async Task Editing_the_inputs_drops_what_the_hold_compares_with_and_keeps_it_while_a_value_is_missing()
    {
        var stage = await HeldForInputsAsync(nameof(Editing_the_inputs_drops_what_the_hold_compares_with_and_keeps_it_while_a_value_is_missing));

        await stage.Automations.UpdateAutomationAsync(stage.UserId, stage.AutomationId,
            new UpdateAutomationRequest("Hall heat", null, stage.WorkflowId, "{\"Room\":\"attic\"}"));
        await stage.Workflows.UpdateWorkflowAsync(stage.UserId, stage.WorkflowId,
            new UpdateWorkflowRequest("Heat", null, NotifyDefinitionV1, RoomTargetAndNoteParameters, null, AutoPublish: true));

        (await InputsHoldAsync(stage)).InputsBaselineJson.Should().BeNull();
        (await RunsAsync(stage.Db, stage.AutomationId)).Should().BeFalse();
    }

    private const string NumberRoomParameter = "[{\"name\":\"Room\",\"displayName\":\"Room\",\"type\":\"Number\",\"isRequired\":true}]";

    private const string NumberRoomAndNoteParameters =
        "[{\"name\":\"Room\",\"displayName\":\"Room\",\"type\":\"Number\",\"isRequired\":true},"
        + "{\"name\":\"Note\",\"displayName\":\"Note\",\"type\":\"String\",\"isRequired\":false}]";

    [Fact]
    public async Task A_publish_that_retypes_a_value_edited_during_the_hold_keeps_the_hold_until_it_fits()
    {
        var stage = await HeldForInputsAsync(nameof(A_publish_that_retypes_a_value_edited_during_the_hold_keeps_the_hold_until_it_fits));
        await stage.Automations.UpdateAutomationAsync(stage.UserId, stage.AutomationId,
            new UpdateAutomationRequest("Hall heat", null, stage.WorkflowId, "{\"Room\":\"attic\"}"));

        await stage.Workflows.UpdateWorkflowAsync(stage.UserId, stage.WorkflowId,
            new UpdateWorkflowRequest("Heat", null, NotifyDefinitionV1, NumberRoomParameter, null, AutoPublish: true));
        await stage.Workflows.UpdateWorkflowAsync(stage.UserId, stage.WorkflowId,
            new UpdateWorkflowRequest("Heat", null, NotifyDefinitionV2, NumberRoomAndNoteParameters, null, AutoPublish: true));

        (await RunsAsync(stage.Db, stage.AutomationId)).Should().BeFalse();
        (await InputsHoldAsync(stage)).Detail.Should().Contain("changed type");
        (await ResumedAsync(stage)).Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_publisher_that_gives_up_after_the_commit_still_places_the_inputs_hold(bool publishesADraft)
    {
        var db = TestDbContextFactory.Create(nameof(A_publisher_that_gives_up_after_the_commit_still_places_the_inputs_hold) + publishesADraft);
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Heat", null, NotifyDefinitionV1, RoomParameter, null, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var (automationId, _) = await SeedBoundAutomationAsync(db, userId, workflow.Id, "Hall heat", Hall);
        using var caller = new CancellationTokenSource();
        var real = WorkflowContextForTests.EditorFor(db, _notifyBlockRegistry, _clock);
        var editor = Substitute.For<ReeveWorkflow.Editor.IWorkflowEditor>();
        editor.UpdateAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<ReeveWorkflow.Editor.UpdateWorkflowRequest>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var saved = await real.UpdateAsync(userId, workflow.Id, call.Arg<ReeveWorkflow.Editor.UpdateWorkflowRequest>(), call.Arg<CancellationToken>());
                if (!publishesADraft) await caller.CancelAsync();
                return saved;
            });
        editor.PublishAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var published = await real.PublishAsync(userId, workflow.Id, call.Arg<CancellationToken>());
                await caller.CancelAsync();
                return published;
            });
        var service = new WorkflowService(db, db.WorkflowStore(), editor,
            WorkflowContextForTests.CatalogOver(db, _notifyBlockRegistry), _clock, _notifyBlockRegistry, Substitute.For<IAuditWriter>(), WorkflowContextForTests.SettlementsFor(db), new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(_notifyBlockRegistry, null),
            DeploymentCapabilities.All, WorkflowContextForTests.CompanionsFor(db),
            WorkflowContextForTests.NamesFor(db));
        var request = new UpdateWorkflowRequest("Heat", null, NotifyDefinitionV1, RoomAndTargetParameters, null, AutoPublish: !publishesADraft);

        if (publishesADraft)
        {
            await service.UpdateWorkflowAsync(userId, workflow.Id, request);
            await service.PublishWorkflowAsync(userId, workflow.Id, caller.Token);
        }
        else
        {
            var thrown = await Record.ExceptionAsync(() => service.UpdateWorkflowAsync(userId, workflow.Id, request, caller.Token));
            (thrown is null or OperationCanceledException).Should().BeTrue();
        }

        caller.IsCancellationRequested.Should().BeTrue();
        (await RunsAsync(db, automationId)).Should().BeFalse();
    }

    [Fact]
    public async Task Publishing_the_old_inputs_back_starts_the_held_automation()
    {
        var stage = await HeldForInputsAsync(nameof(Publishing_the_old_inputs_back_starts_the_held_automation));

        await stage.Workflows.UpdateWorkflowAsync(stage.UserId, stage.WorkflowId,
            new UpdateWorkflowRequest("Heat", null, NotifyDefinitionV1, RoomParameter, null, AutoPublish: true));

        (await RunsAsync(stage.Db, stage.AutomationId)).Should().BeTrue();
        (await ResumedAsync(stage)).Should().Be(1);
    }

    [Fact]
    public async Task Saving_inputs_that_fit_starts_the_held_automation()
    {
        var stage = await HeldForInputsAsync(nameof(Saving_inputs_that_fit_starts_the_held_automation));

        var saved = await stage.Automations.UpdateAutomationAsync(stage.UserId, stage.AutomationId,
            new UpdateAutomationRequest("Hall heat", null, stage.WorkflowId, "{\"Room\":\"hall\",\"Target\":21}"));

        saved.Holds.Should().BeEmpty();
        saved.IsEnabled.Should().BeTrue();
        (await ResumedAsync(stage)).Should().Be(1);
        stage.Events.Of<AutomationHoldsChanged>().SelectMany(happened => happened.Resumed).Should().Equal(stage.AutomationId);
        (await OpenDisabledAlertsAsync(stage)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_save_a_rename_and_the_switch_keep_an_inputs_hold_they_do_not_fix()
    {
        var stage = await HeldForInputsAsync(nameof(A_save_a_rename_and_the_switch_keep_an_inputs_hold_they_do_not_fix));

        foreach (var change in new Func<Task>[]
                 {
                     () => stage.Automations.AddTriggerAsync(stage.UserId, stage.AutomationId,
                         new CreateAutomationTriggerRequest("Cron", """{"cronExpression":"0 12 * * *"}""")),
                     () => stage.Automations.UpdateAutomationAsync(stage.UserId, stage.AutomationId,
                         new UpdateAutomationRequest("Renamed", null, stage.WorkflowId, Hall)),
                     () => stage.Automations.UpdateAutomationAsync(stage.UserId, stage.AutomationId,
                         new UpdateAutomationRequest("Renamed", null, stage.WorkflowId, "{\"Room\":\"attic\"}")),
                     () => stage.Automations.SetEnabledAsync(stage.UserId, stage.AutomationId, false),
                     () => stage.Automations.SetEnabledAsync(stage.UserId, stage.AutomationId, true),
                 })
        {
            stage.Db.ChangeTracker.Clear();
            await change();

            (await HeldForAsync(stage)).Should().Equal(AutomationDisabledReasons.WorkflowInputsChanged);
        }

        (await ResumedAsync(stage)).Should().Be(0);
        stage.Events.Of<AutomationHoldsChanged>().SelectMany(happened => happened.Resumed).Should().BeEmpty();
        (await OpenDisabledAlertsAsync(stage)).Should().ContainSingle().Which.Should().Contain("Target level");
    }

    [Fact]
    public async Task A_switched_off_automation_gets_and_loses_an_inputs_hold_without_an_alert()
    {
        var stage = await HeldForInputsAsync(
            nameof(A_switched_off_automation_gets_and_loses_an_inputs_hold_without_an_alert), switchedOff: true);
        (await HeldForAsync(stage)).Should().Equal(AutomationDisabledReasons.WorkflowInputsChanged);
        (await OpenDisabledAlertsAsync(stage)).Should().BeEmpty();

        await stage.Automations.UpdateAutomationAsync(stage.UserId, stage.AutomationId,
            new UpdateAutomationRequest("Hall heat", null, stage.WorkflowId, "{\"Room\":\"hall\",\"Target\":21}"));

        (await HeldForAsync(stage)).Should().BeEmpty();
        (await RunsAsync(stage.Db, stage.AutomationId)).Should().BeFalse();
        (await OpenDisabledAlertsAsync(stage)).Should().BeEmpty();
        (await stage.Db.AlertRows.AsNoTracking().CountAsync(row => row.Kind.StartsWith("automation."))).Should().Be(0);
        (await stage.Db.AuditEntries.CountAsync(entry => entry.EventType == "automation.disabled"
            || entry.EventType == "automation.resumed")).Should().Be(0);
    }

    [Theory]
    [InlineData(AutomationDisabledReasons.DeviceModel, true)]
    [InlineData(AutomationDisabledReasons.DeviceModel, false)]
    [InlineData(AutomationDisabledReasons.DeviceRemoved, true)]
    [InlineData(AutomationDisabledReasons.DeviceRemoved, false)]
    public async Task Of_an_inputs_hold_and_a_device_hold_a_save_fixes_one_and_the_alert_names_the_other(string device, bool fixesInputs)
    {
        var stage = await HeldForInputsAsync(
            nameof(Of_an_inputs_hold_and_a_device_hold_a_save_fixes_one_and_the_alert_names_the_other) + device + fixesInputs);
        var (lamp, other, triggerId) = await HoldForDeviceAsync(stage, device);
        (await HeldForAsync(stage)).Should().BeEquivalentTo(device, AutomationDisabledReasons.WorkflowInputsChanged);
        stage.Db.ChangeTracker.Clear();

        if (fixesInputs)
            await stage.Automations.UpdateAutomationAsync(stage.UserId, stage.AutomationId,
                new UpdateAutomationRequest("Hall heat", null, stage.WorkflowId, "{\"Room\":\"hall\",\"Target\":21}"));
        else
            await stage.Automations.UpdateTriggerAsync(stage.UserId, stage.AutomationId, triggerId,
                new UpdateAutomationTriggerRequest("StateChange",
                    $$"""{"deviceId":"{{other}}","canonicalCapabilityKey":"light.isOn","toValue":"true"}"""));

        var remaining = fixesInputs ? device : AutomationDisabledReasons.WorkflowInputsChanged;
        (await HeldForAsync(stage)).Should().Equal(remaining);
        (await ResumedAsync(stage)).Should().Be(0);
        var detail = (await stage.Db.AutomationHolds.AsNoTracking().SingleAsync(hold => hold.AutomationId == stage.AutomationId)).Detail;
        (await OpenDisabledAlertsAsync(stage)).Should().ContainSingle()
            .Which.Should().EndWith($": {AutomationDisabledReasons.Explain(remaining, detail)}.");
        lamp.Should().NotBe(other);
    }

    private async Task<(Guid Lamp, Guid Other, Guid TriggerId)> HoldForDeviceAsync(InputsStage stage, string reason)
    {
        var lamp = await ModelFindingSaveScanTests.SeedDeviceAsync(stage.Db, "light.isOn");
        var other = await ModelFindingSaveScanTests.SeedDeviceAsync(stage.Db, "light.isOn");
        var key = reason == AutomationDisabledReasons.DeviceModel ? "light.brightness" : "light.isOn";
        var trigger = new AutomationTrigger(Guid.NewGuid(), stage.AutomationId, "StateChange",
            $$"""{"deviceId":"{{lamp}}","canonicalCapabilityKey":"{{key}}","toValue":"true"}""", true, _now);
        await stage.Db.AutomationTriggers.Where(row => row.AutomationId == stage.AutomationId).ExecuteDeleteAsync();
        stage.Db.ChangeTracker.Clear();
        stage.Db.AutomationTriggers.Add(trigger);
        await stage.Db.SaveChangesAsync();
        if (reason == AutomationDisabledReasons.DeviceModel)
        {
            await new TestRevalidation(stage.Db, stage.Events,
                    [new AutomationTriggerReferenceSource(stage.Db)], _clock)
                .RevalidateDeviceAsync(lamp, RevalidationMode.Structural, null, null, CancellationToken.None);
        }
        else
        {
            await using (var transaction = await stage.Db.Database.BeginTransactionAsync())
            {
                var removed = await stage.Db.LogicalDevices.Include(row => row.Sources).SingleAsync(row => row.Id == lamp);
                await LogicalDeviceRemoval.RemoveRowsAsync(stage.Db, stage.Events, removed, CancellationToken.None);
                await transaction.CommitAsync();
            }

            stage.Db.ChangeTracker.Clear();
            await AutomationHoldSettlement.SettleAsync(stage.Db, stage.Events, [stage.AutomationId], HoldSettling.PlaceAndLift,
                _clock.UtcNow, CancellationToken.None, nameOf: _ => "Hall lamp");
        }

        return (lamp, other, trigger.Id);
    }

    private static async Task<IReadOnlyList<string>> HeldForAsync(InputsStage stage) =>
        await stage.Db.AutomationHolds.AsNoTracking().Where(hold => hold.AutomationId == stage.AutomationId)
            .Select(hold => hold.Reason).ToListAsync();

    private async Task<List<string>> OpenDisabledAlertsAsync(InputsStage stage)
    {
        stage.Db.ChangeTracker.Clear();
        await stage.Events.DeliverAsync(stage.Db, _now);
        return await stage.Db.AlertRows.AsNoTracking()
            .Where(row => row.Kind == "automation.disabled" && row.State == Reeve.Domain.Alerts.AlertState.Open)
            .Select(row => row.Message).ToListAsync();
    }

    private const string RoomAndOptionalNoteParameters =
        "[{\"name\":\"Room\",\"displayName\":\"Room\",\"type\":\"String\",\"isRequired\":true},"
        + "{\"name\":\"Note\",\"displayName\":\"Note\",\"type\":\"String\",\"isRequired\":false}]";

    private const string IntRoomParameter = "[{\"name\":\"Room\",\"displayName\":\"Room\",\"type\":\"Int\",\"isRequired\":true}]";

    private const string PlaceParameter = "[{\"name\":\"Place\",\"displayName\":\"Place\",\"type\":\"String\",\"isRequired\":true}]";

    [Theory]
    [InlineData("removed", RoomAndOptionalNoteParameters, "{\"Room\":\"hall\",\"Note\":\"warm\"}", RoomParameter,
        "{\"Room\":\"hall\",\"Note\":\"warm\"}", "{\"Room\":\"hall\"}")]
    [InlineData("only-removed", RoomParameter, Hall, "[]", Hall, "{}")]
    [InlineData("renamed", RoomParameter, Hall, PlaceParameter, "{\"Room\":\"hall\",\"Place\":\"attic\"}", "{\"Place\":\"attic\"}")]
    [InlineData("retyped-that-fits", NumberRoomParameter, "{\"Room\": 21}", IntRoomParameter, "{\"Room\": 21}", "{\"Room\": 21}")]
    public async Task A_save_lifts_the_inputs_hold_and_stores_only_the_inputs_the_workflow_declares(string change, string declared,
        string inputs, string published, string sent, string stored)
    {
        var stage = await HeldForInputsAsync(
            nameof(A_save_lifts_the_inputs_hold_and_stores_only_the_inputs_the_workflow_declares) + change, declared, inputs, published);

        var saved = await stage.Automations.UpdateAutomationAsync(stage.UserId, stage.AutomationId,
            new UpdateAutomationRequest("Hall heat", null, stage.WorkflowId, sent));

        saved.InputParametersJson.Should().Be(stored);
        saved.Holds.Should().BeEmpty();
        (await RunsAsync(stage.Db, stage.AutomationId)).Should().BeTrue();
        (await ResumedAsync(stage)).Should().Be(1);
    }

    [Fact]
    public async Task An_unchanged_save_keeps_the_hold_while_a_new_required_input_has_no_value()
    {
        var stage = await HeldForInputsAsync(nameof(An_unchanged_save_keeps_the_hold_while_a_new_required_input_has_no_value));

        await stage.Automations.UpdateAutomationAsync(stage.UserId, stage.AutomationId,
            new UpdateAutomationRequest("Hall heat", null, stage.WorkflowId, Hall));

        (await InputsHoldAsync(stage)).Detail.Should().Contain("Target level");
        (await RunsAsync(stage.Db, stage.AutomationId)).Should().BeFalse();
        (await ResumedAsync(stage)).Should().Be(0);
    }

    [Fact]
    public async Task A_held_automation_is_reported_as_not_running_with_its_switch_and_its_holds()
    {
        var stage = await HeldForInputsAsync(nameof(A_held_automation_is_reported_as_not_running_with_its_switch_and_its_holds));
        await HoldForDeviceModelAsync(stage.Db, stage.AutomationId);

        var single = await stage.Automations.GetAutomationAsync(stage.UserId, stage.AutomationId);
        var listed = (await stage.Automations.GetAutomationsAsync(stage.UserId)).Single();

        foreach (var (isEnabled, isSwitchedOn, holds, modelDisabled, reason) in new[]
                 {
                     (single.IsEnabled, single.IsSwitchedOn, single.Holds, single.ModelDisabled, single.DisabledReason),
                     (listed.IsEnabled, listed.IsSwitchedOn, listed.Holds, listed.ModelDisabled, listed.DisabledReason),
                 })
        {
            isEnabled.Should().BeFalse();
            isSwitchedOn.Should().BeTrue();
            holds.Select(hold => hold.Reason).Should()
                .Equal(AutomationDisabledReasons.DeviceModel, AutomationDisabledReasons.WorkflowInputsChanged);
            modelDisabled.Should().BeTrue();
            reason.Should().Be(AutomationDisabledReasons.DeviceModel);
        }

        single.Repairable.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_switch_is_accepted_during_a_hold_and_reported_only_when_it_changes(bool isEnabled)
    {
        var stage = await HeldForInputsAsync(nameof(The_switch_is_accepted_during_a_hold_and_reported_only_when_it_changes) + isEnabled);
        stage.Events.Clear();

        var response = await stage.Automations.SetEnabledAsync(stage.UserId, stage.AutomationId, isEnabled);

        response.IsSwitchedOn.Should().Be(isEnabled);
        response.IsEnabled.Should().BeFalse();
        response.Holds.Should().ContainSingle();
        stage.Events.Of<AutomationHoldsChanged>().Should().HaveCount(isEnabled ? 0 : 1);
        (await InputsHoldAsync(stage)).Should().NotBeNull();
    }

    [Fact]
    public async Task Saving_a_breaking_change_as_a_draft_disables_nothing_until_it_is_published()
    {
        var db = TestDbContextFactory.Create(nameof(Saving_a_breaking_change_as_a_draft_disables_nothing_until_it_is_published));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Heat", null, NotifyDefinitionV1, RoomParameter, null, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var (automationId, _) = await SeedBoundAutomationAsync(db, userId, workflow.Id, "Hall heat", "{\"Room\":\"hall\"}");
        var service = CreateServiceWithNotifyBlock(db);

        var (_, cascade, _, _, _, _) = await service.UpdateWorkflowAsync(userId, workflow.Id,
            new UpdateWorkflowRequest("Heat", null, NotifyDefinitionV1, RoomAndTargetParameters, null, AutoPublish: false));

        cascade.Should().BeNull();
        (await RunsAsync(db, automationId)).Should().BeTrue();

        await service.PublishWorkflowAsync(userId, workflow.Id);

        (await RunsAsync(db, automationId)).Should().BeFalse();
    }

    [Fact]
    public async Task A_version_without_inputs_is_compared_as_the_workflow_reads_it_so_a_graph_edit_after_it_disables_nothing()
    {
        var db = TestDbContextFactory.Create(nameof(A_version_without_inputs_is_compared_as_the_workflow_reads_it_so_a_graph_edit_after_it_disables_nothing));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Door", null, NotifyDefinitionV1, RoomParameter, null, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var (automationId, _) = await SeedBoundAutomationAsync(db, userId, workflow.Id, "Door alert", null);
        var service = CreateServiceWithNotifyBlock(db);
        await service.UpdateWorkflowAsync(userId, workflow.Id,
            new UpdateWorkflowRequest("Door", null, NotifyDefinitionV2, null, null, AutoPublish: true));

        var (_, cascade, _, _, _, _) = await service.UpdateWorkflowAsync(userId, workflow.Id,
            new UpdateWorkflowRequest("Door", null, NotifyDefinitionV1, null, null, AutoPublish: true));

        cascade.Should().BeNull();
        (await RunsAsync(db, automationId)).Should().BeTrue();
    }

    [Fact]
    public async Task Publishing_a_draft_that_only_edits_nodes_leaves_the_bound_automation_enabled()
    {
        var db = TestDbContextFactory.Create(nameof(Publishing_a_draft_that_only_edits_nodes_leaves_the_bound_automation_enabled));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Door", null, NotifyDefinitionV1, RoomParameter, null, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var (automationId, _) = await SeedBoundAutomationAsync(db, userId, workflow.Id, "Door alert", "{\"Room\":\"hall\"}");
        var service = CreateServiceWithNotifyBlock(db);
        await service.UpdateWorkflowAsync(userId, workflow.Id,
            new UpdateWorkflowRequest("Door", null, NotifyDefinitionV2, RoomParameter, null, AutoPublish: false));

        var published = await service.PublishWorkflowAsync(userId, workflow.Id);

        SameJson(published.DefinitionJson, NotifyDefinitionV2).Should().BeTrue();
        (await RunsAsync(db, automationId)).Should().BeTrue();
    }

    [Fact]
    public async Task DeleteWorkflowAsync_removes_workflow()
    {
        var db = TestDbContextFactory.Create(nameof(DeleteWorkflowAsync_removes_workflow));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "To Delete", null, "{}", null, null, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var service = CreateService(db);

        await service.DeleteWorkflowAsync(userId, workflow.Id);

        db.WorkflowStore().Workflows.Should().BeEmpty();
    }

    [Fact]
    public async Task Deleting_a_workflow_removes_its_switch_and_keeps_the_switch_of_another()
    {
        var db = TestDbContextFactory.Create(nameof(Deleting_a_workflow_removes_its_switch_and_keeps_the_switch_of_another));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        await db.SaveChangesAsync();
        var service = CreateServiceWithNotifyBlock(db);
        var deleted = (await service.CreateWorkflowAsync(userId, new CreateWorkflowRequest("Deleted", null, NotifyDefinitionV1, null, null))).Workflow.Id;
        var kept = (await service.CreateWorkflowAsync(userId, new CreateWorkflowRequest("Kept", null, NotifyDefinitionV1, null, null))).Workflow.Id;
        await service.SetEnabledAsync(userId, deleted, false);
        await service.SetEnabledAsync(userId, kept, false);

        await service.DeleteWorkflowAsync(userId, deleted);

        var left = await db.WorkflowEnabledStates.AsNoTracking().SingleAsync();
        left.WorkflowId.Should().Be(kept);
        left.IsEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task DeleteWorkflowAsync_refuses_a_workflow_with_an_unfinished_machine_run_and_deletes_it_once_the_run_ended()
    {
        var db = TestDbContextFactory.Create(nameof(DeleteWorkflowAsync_refuses_a_workflow_with_an_unfinished_machine_run_and_deletes_it_once_the_run_ended));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Busy", null, "{}", null, null, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var versionId = await db.WorkflowStore().WorkflowVersions
            .Where(version => version.WorkflowId == workflow.Id).Select(version => version.Id).SingleAsync();
        var scopes = new ServiceCollection().AddScoped(_ => WorkflowContextForTests.SharingStoreWith(db))
            .BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var runs = new EfMachineRunStore(scopes);
        var executionId = Guid.NewGuid();
        await WorkflowContextForTests.SharingStoreWith(db).QueueAsync(new MachineRunAdmission(
            executionId, workflow.Id, "{}"u8.ToArray(), "{}", userId, null, WorkflowStartKind.Manual,
            WorkflowTraceMode.Full, true, _now, [new MachineRunPin(workflow.Id, versionId)]));
        var service = CreateService(db);

        Func<Task> refused = () => service.DeleteWorkflowAsync(userId, workflow.Id);

        await refused.Should().ThrowAsync<WorkflowHasActiveExecutionsException>();
        db.WorkflowStore().Workflows.AsNoTracking().Should().ContainSingle(w => w.Id == workflow.Id);

        await runs.CancelPendingAsync(executionId, _now);
        db.ChangeTracker.Clear();
        await service.DeleteWorkflowAsync(userId, workflow.Id);

        db.WorkflowStore().Workflows.AsNoTracking().Should().BeEmpty();
    }

    [Fact]
    public async Task DeleteWorkflowAsync_throws_WorkflowNotFoundException_for_unknown_id()
    {
        var db = TestDbContextFactory.Create(nameof(DeleteWorkflowAsync_throws_WorkflowNotFoundException_for_unknown_id));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var service = CreateService(db);
        var unknownId = Guid.NewGuid();

        Func<Task> act = () => service.DeleteWorkflowAsync(userId, unknownId);

        await act.Should().ThrowAsync<WorkflowNotFoundException>()
            .Where(e => e.WorkflowId == unknownId);
    }

    [Fact]
    public async Task DeleteWorkflowAsync_throws_WorkflowNotFoundException_when_not_owned_by_user()
    {
        var db = TestDbContextFactory.Create(nameof(DeleteWorkflowAsync_throws_WorkflowNotFoundException_when_not_owned_by_user));
        var ownerId = Guid.NewGuid();
        var peerId = Guid.NewGuid();
        db.SeedUser(ownerId);
        db.SeedUser(peerId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Keep Me", null, "{}", null, null, true, ownerId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var service = CreateService(db);

        Func<Task> act = () => service.DeleteWorkflowAsync(peerId, workflow.Id);

        await act.Should().ThrowAsync<WorkflowNotFoundException>()
            .Where(e => e.WorkflowId == workflow.Id);
        db.WorkflowStore().Workflows.AsNoTracking().Should().ContainSingle(w => w.Id == workflow.Id);
    }

    [Fact]
    public async Task DeleteWorkflowAsync_throws_WorkflowInUseException_when_automations_exist()
    {
        var db = TestDbContextFactory.Create(nameof(DeleteWorkflowAsync_throws_WorkflowInUseException_when_automations_exist));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Used WF", null, "{}", null, null, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var automation = new Automation(Guid.NewGuid(), "Auto", null, workflow.Id, null, true, false, userId, _now, null);
        db.Automations.Add(automation);
        await db.SaveChangesAsync();
        var service = CreateService(db);

        Func<Task> act = () => service.DeleteWorkflowAsync(userId, workflow.Id);

        await act.Should().ThrowAsync<WorkflowInUseException>()
            .Where(e => e.WorkflowId == workflow.Id);
    }

    [Fact]
    public async Task DeleteWorkflowAsync_throws_WorkflowHasActiveExecutionsException_when_active_execution_exists()
    {
        var db = TestDbContextFactory.Create(nameof(DeleteWorkflowAsync_throws_WorkflowHasActiveExecutionsException_when_active_execution_exists));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Running WF", null, "{}", null, null, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        await db.SaveBothAsync();
        await AdmitRunAsync(db, workflow.Id, userId);

        var service = CreateService(db);

        Func<Task> act = () => service.DeleteWorkflowAsync(userId, workflow.Id);

        await act.Should().ThrowAsync<WorkflowHasActiveExecutionsException>()
            .Where(e => e.WorkflowId == workflow.Id);

        (await db.WorkflowStore().Workflows.AnyAsync(w => w.Id == workflow.Id)).Should().BeTrue();
    }

    [Fact]
    public async Task GetBlockTypesAsync_returns_empty_when_no_blocks_registered()
    {
        var db = TestDbContextFactory.Create(nameof(GetBlockTypesAsync_returns_empty_when_no_blocks_registered));
        var service = CreateService(db);

        var result = await service.GetBlockTypesAsync();

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task GetBlockTypesAsync_marks_IfElse_as_supporting_declared_outputs()
    {
        var db = TestDbContextFactory.Create(nameof(GetBlockTypesAsync_marks_IfElse_as_supporting_declared_outputs));
        var registry = new WorkflowBlockRegistry(
            [new IfElseBlockFactory(), new RoomBlockFactory()],
            [], true);
        var auditWriter = Substitute.For<IAuditWriter>();
        var service = new WorkflowService(db, db.WorkflowStore(), WorkflowContextForTests.EditorFor(db, registry), WorkflowContextForTests.CatalogOver(db, registry), _clock, registry, auditWriter, WorkflowContextForTests.SettlementsFor(db), new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(registry, null), DeploymentCapabilities.All, WorkflowContextForTests.CompanionsFor(db), WorkflowContextForTests.NamesFor(db));

        var blockTypes = await service.GetBlockTypesAsync(CancellationToken.None);

        var ifElse = blockTypes.Single(b => b.BlockTypeId == "IfElse");
        ifElse.SupportsDeclaredOutputs.Should().BeTrue();

        var getDevices = blockTypes.Single(b => b.BlockTypeId == "GetDevices");
        getDevices.SupportsDeclaredOutputs.Should().BeFalse();
    }

    [Fact]
    public async Task GetTriggerTypesAsync_answers_every_built_in_trigger_type()
    {
        var db = TestDbContextFactory.Create(nameof(GetTriggerTypesAsync_answers_every_built_in_trigger_type));
        var service = CreateService(db);

        var result = await service.GetTriggerTypesAsync();

        result.Select(type => type.TriggerTypeId).Should().Equal(BuiltInTriggerTypeCatalogue.All.Select(type => type.Id));
    }

    private const string InParameter = "[{\"name\":\"in\",\"type\":\"String\"}]";
    private const string OutParameter = "[{\"name\":\"out\",\"type\":\"String\"}]";

    [Fact]
    public async Task ExportWorkflowAsync_returns_dto_with_correct_fields()
    {
        var db = TestDbContextFactory.Create(nameof(ExportWorkflowAsync_returns_dto_with_correct_fields));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var definition = SeededWorkflow.StartOnly;
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Export Me", "Desc", definition, InParameter, OutParameter, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var service = CreateService(db);

        var result = await service.ExportWorkflowAsync(userId, workflow.Id);

        result.Name.Should().Be("Export Me");
        result.Description.Should().Be("Desc");
        JsonNode.DeepEquals(JsonNode.Parse(result.DefinitionJson!), JsonNode.Parse(definition)).Should().BeTrue();
        JsonNode.DeepEquals(JsonNode.Parse(result.InputParametersJson!), JsonNode.Parse(InParameter)).Should().BeTrue();
        JsonNode.DeepEquals(JsonNode.Parse(result.OutputParametersJson!), JsonNode.Parse(OutParameter)).Should().BeTrue();
        result.SchemaVersion.Should().Be("1.0");
        result.ExportedAtUtc.Should().Be(_now);
    }

    [Fact]
    public async Task ExportWorkflowAsync_throws_WorkflowNotFoundException_when_not_owned_by_user()
    {
        var db = TestDbContextFactory.Create(nameof(ExportWorkflowAsync_throws_WorkflowNotFoundException_when_not_owned_by_user));
        var ownerId = Guid.NewGuid();
        var otherUserId = Guid.NewGuid();
        db.SeedUser(ownerId);
        db.SeedUser(otherUserId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Private", null, "{}", null, null, true, ownerId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var service = CreateService(db);

        Func<Task> act = () => service.ExportWorkflowAsync(otherUserId, workflow.Id);

        await act.Should().ThrowAsync<WorkflowNotFoundException>();
    }

    public enum PublishingOperation
    {
        UpdateWithAutoPublish,
        Publish,
        Rollback,
    }

    [Theory]
    [InlineData(PublishingOperation.UpdateWithAutoPublish)]
    [InlineData(PublishingOperation.Publish)]
    [InlineData(PublishingOperation.Rollback)]
    public async Task A_publish_whose_inputs_hold_cannot_be_stored_publishes_nothing_and_holds_when_asked_again(
        PublishingOperation operation)
    {
        var db = TestDbContextFactory.Create(
            nameof(A_publish_whose_inputs_hold_cannot_be_stored_publishes_nothing_and_holds_when_asked_again) + operation);
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var seededInputs = operation == PublishingOperation.Rollback ? RoomAndTargetParameters : RoomParameter;
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Heat", null, NotifyDefinitionV1, seededInputs, null, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var (automationId, _) = await SeedBoundAutomationAsync(db, userId, workflow.Id, "Hall heat", "{\"Room\":\"hall\"}");
        var events = new RecordedEvents();
        var service = CreateServiceWithNotifyBlock(db, events);
        var update = new UpdateWorkflowRequest("Heat", null, NotifyDefinitionV2, RoomAndTargetParameters, null,
            AutoPublish: operation == PublishingOperation.UpdateWithAutoPublish);
        if (operation == PublishingOperation.Publish)
            await service.UpdateWorkflowAsync(userId, workflow.Id, update);
        if (operation == PublishingOperation.Rollback)
            await service.UpdateWorkflowAsync(userId, workflow.Id,
                new UpdateWorkflowRequest("Heat", null, NotifyDefinitionV2, RoomParameter, null, AutoPublish: true));
        var currentBefore = await CurrentVersionAsync(db, workflow.Id);
        await RefusingTrigger.RefuseAsync(db, "INSERT", "automation.automation_holds");
        Func<Task> publish = operation switch
        {
            PublishingOperation.UpdateWithAutoPublish => () => service.UpdateWorkflowAsync(userId, workflow.Id, update),
            PublishingOperation.Publish => () => service.PublishWorkflowAsync(userId, workflow.Id),
            _ => () => service.RollbackWorkflowAsync(userId, workflow.Id, 1),
        };

        await RefusingTrigger.ShouldBeRefusedAsync(publish);

        (await CurrentVersionAsync(db, workflow.Id)).Should().Be(currentBefore);
        (await db.WorkflowStore().Workflows.AsNoTracking().SingleAsync(row => row.Id == workflow.Id)).DraftVersionId
            .Should().NotBeNull();
        (await db.AutomationHolds.AsNoTracking().AnyAsync(hold => hold.AutomationId == automationId)).Should().BeFalse();
        events.Of<AutomationHoldsChanged>().Should().BeEmpty();

        await RefusingTrigger.AllowAsync(db, "automation.automation_holds");
        if (operation == PublishingOperation.Rollback)
            await service.RollbackWorkflowAsync(userId, workflow.Id, 1);
        else
            await service.PublishWorkflowAsync(userId, workflow.Id);

        (await CurrentVersionAsync(db, workflow.Id)).Should().NotBe(currentBefore!.Value);
        (await db.AutomationHolds.AsNoTracking().SingleAsync(hold => hold.AutomationId == automationId)).Reason
            .Should().Be(AutomationDisabledReasons.WorkflowInputsChanged);
        events.Of<AutomationHoldsChanged>().Should().ContainSingle();
    }

    [Fact]
    public async Task A_publish_that_changes_no_inputs_places_nothing()
    {
        var db = TestDbContextFactory.Create(nameof(A_publish_that_changes_no_inputs_places_nothing));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Heat", null, NotifyDefinitionV1, RoomParameter, null, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        await SeedBoundAutomationAsync(db, userId, workflow.Id, "Hall heat", "{\"Room\":\"hall\"}");
        var events = new RecordedEvents();
        var service = CreateServiceWithNotifyBlock(db, events);
        await RefusingTrigger.RefuseAsync(db, "INSERT", "automation.automation_holds");

        var updated = await service.UpdateWorkflowAsync(userId, workflow.Id,
            new UpdateWorkflowRequest("Heat", null, NotifyDefinitionV2, RoomParameter, null, AutoPublish: true));

        updated.VersionPublished.Should().BeTrue();
        updated.Cascade.Should().BeNull();
        events.Of<AutomationHoldsChanged>().Should().BeEmpty();
    }

    private static Task<Guid?> CurrentVersionAsync(Reeve.Infrastructure.Persistence.ReeveDbContext db, Guid workflowId) =>
        db.WorkflowStore().Workflows.AsNoTracking().Where(row => row.Id == workflowId).Select(row => row.CurrentVersionId)
            .SingleAsync();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_workflow_whose_switch_row_cannot_be_stored_does_not_exist(bool imports)
    {
        var db = TestDbContextFactory.Create(nameof(A_workflow_whose_switch_row_cannot_be_stored_does_not_exist) + imports);
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        await db.SaveChangesAsync();
        var service = CreateServiceWithNotifyBlock(db);
        Func<Task<CreateWorkflowResponse>> add = imports
            ? () => service.ImportWorkflowAsync(userId, ImportOf(NotifyDefinitionV1, "New one"))
            : () => service.CreateWorkflowAsync(userId, new CreateWorkflowRequest("New one", null, NotifyDefinitionV1, null, null));
        await RefusingTrigger.RefuseAsync(db, "INSERT", "automation.workflow_enabled_states");

        await RefusingTrigger.ShouldBeRefusedAsync(add);

        (await db.WorkflowStore().Workflows.AsNoTracking().AnyAsync(row => row.Name == "New one")).Should().BeFalse();

        await RefusingTrigger.AllowAsync(db, "automation.workflow_enabled_states");
        var added = await add();

        (await db.WorkflowEnabledStates.AsNoTracking().SingleAsync(state => state.WorkflowId == added.Workflow.Id)).IsEnabled
            .Should().BeTrue();
    }

    [Fact]
    public async Task An_import_with_an_unmapped_device_arrives_switched_off()
    {
        var db = TestDbContextFactory.Create(nameof(An_import_with_an_unmapped_device_arrives_switched_off));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        await db.SaveChangesAsync();
        var service = CreateServiceWithDeviceBlocks(db);

        var imported = await service.ImportWorkflowAsync(userId, ImportOf(DefinitionNamingDevice(Guid.NewGuid()), "Unmapped"));

        (await db.WorkflowEnabledStates.AsNoTracking().SingleAsync(state => state.WorkflowId == imported.Workflow.Id)).IsEnabled
            .Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_import_in_a_host_transaction_stores_the_switch_row_with_it(bool commits)
    {
        var db = TestDbContextFactory.Create(nameof(An_import_in_a_host_transaction_stores_the_switch_row_with_it) + commits);
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        await db.SaveChangesAsync();
        var service = CreateServiceWithNotifyBlock(db);
        Guid workflowId;

        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            workflowId = (await service.ImportWorkflowAsync(userId, ImportOf(NotifyDefinitionV1, "Bundled"))).Workflow.Id;
            if (commits)
                await transaction.CommitAsync();
        }

        db.ClearBoth();
        (await db.WorkflowStore().Workflows.AsNoTracking().AnyAsync(row => row.Id == workflowId)).Should().Be(commits);
        (await db.WorkflowEnabledStates.AsNoTracking().AnyAsync(state => state.WorkflowId == workflowId)).Should().Be(commits);
    }

    private static string DefinitionNamingDevice(Guid deviceId) =>
        $$$"""{"nodes":[{"id":"start","blockTypeId":"WorkflowInput","position":{"x":-100,"y":0},"configuration":{}},{"id":"n1","blockTypeId":"TestDeviceBlock","position":{"x":0,"y":0},"configuration":{"DeviceId":"{{{deviceId}}}"}}],"edges":[{"id":"e_start","sourceNodeId":"start","targetNodeId":"n1","mappings":{}}]}""";

    private WorkflowImportRequest ImportOf(string definitionJson, string name) =>
        new(new WorkflowExportDto("1.0", _now, name, null, definitionJson, null, null, null, null), null, null, null, null);

    [Fact]
    public async Task ValidateWorkflowImportAsync_returns_empty_results_for_empty_definition()
    {
        var db = TestDbContextFactory.Create(nameof(ValidateWorkflowImportAsync_returns_empty_results_for_empty_definition));
        var service = CreateService(db);

        var result = await service.ValidateWorkflowImportAsync(SeededWorkflow.StartOnly, null, null);

        result.MissingBlockTypeIds.Should().BeEmpty();
        result.DeviceReferenceIds.Should().BeEmpty();
        result.RoomReferenceIds.Should().BeEmpty();
    }

    [Fact]
    public async Task ValidateWorkflowImportAsync_reports_missing_block_type()
    {
        var db = TestDbContextFactory.Create(nameof(ValidateWorkflowImportAsync_reports_missing_block_type));
        var service = CreateService(db);
        var definition = """{"nodes":[{"id":"start","blockTypeId":"WorkflowInput","position":{"x":-100,"y":0},"configuration":{}},{"id":"n1","blockTypeId":"UnknownBlock","position":{"x":0,"y":0},"configuration":{}}],"edges":[{"id":"e_start","sourceNodeId":"start","targetNodeId":"n1","mappings":{}}]}""";

        var result = await service.ValidateWorkflowImportAsync(definition, null, null);

        result.MissingBlockTypeIds.Should().ContainSingle().Which.Should().Be("UnknownBlock");
    }

    [Fact]
    public async Task ValidateWorkflowImportAsync_does_not_report_missing_for_WorkflowInput_Output()
    {
        var db = TestDbContextFactory.Create(nameof(ValidateWorkflowImportAsync_does_not_report_missing_for_WorkflowInput_Output));
        var service = CreateService(db);
        var definition = """{"nodes":[{"id":"n1","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}},{"id":"n2","blockTypeId":"WorkflowOutput","position":{"x":100,"y":0},"configuration":{}}],"edges":[{"id":"e1","sourceNodeId":"n1","targetNodeId":"n2","mappings":{}}]}""";

        var result = await service.ValidateWorkflowImportAsync(definition, null, null);

        result.MissingBlockTypeIds.Should().BeEmpty();
    }

    [Fact]
    public async Task ValidateWorkflowImportAsync_extracts_device_reference_from_configuration()
    {
        var db = TestDbContextFactory.Create(nameof(ValidateWorkflowImportAsync_extracts_device_reference_from_configuration));
        var service = CreateServiceWithDeviceBlocks(db);
        var deviceId = Guid.NewGuid().ToString();
        var definition = $$$"""{"nodes":[{"id":"start","blockTypeId":"WorkflowInput","position":{"x":-100,"y":0},"configuration":{}},{"id":"n1","blockTypeId":"TestDeviceBlock","position":{"x":0,"y":0},"configuration":{"DeviceId":"{{{deviceId}}}"}}],"edges":[{"id":"e_start","sourceNodeId":"start","targetNodeId":"n1","mappings":{}}]}""";

        var result = await service.ValidateWorkflowImportAsync(definition, null, null);

        result.MissingBlockTypeIds.Should().BeEmpty();
        result.DeviceReferenceIds.Should().ContainSingle().Which.Should().Be(deviceId);
        result.RoomReferenceIds.Should().BeEmpty();
    }

    [Fact]
    public async Task ValidateWorkflowImportAsync_extracts_room_reference_from_literal_edge_mapping()
    {
        var db = TestDbContextFactory.Create(nameof(ValidateWorkflowImportAsync_extracts_room_reference_from_literal_edge_mapping));
        var service = CreateServiceWithDeviceBlocks(db);
        var roomId = Guid.NewGuid().ToString();
        var definition = $$$$"""
        {
          "nodes":[
            {"id":"n1","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}},
            {"id":"n2","blockTypeId":"GetDevices","position":{"x":100,"y":0},"configuration":{}}
          ],
          "edges":[
            {"id":"e1","sourceNodeId":"n1","targetNodeId":"n2","mappings":{"Room":{"type":"literal","literalValue":"{{{{roomId}}}}"}}}
          ]
        }
        """;

        var result = await service.ValidateWorkflowImportAsync(definition, null, null);

        result.MissingBlockTypeIds.Should().BeEmpty();
        result.RoomReferenceIds.Should().ContainSingle().Which.Should().Be(roomId);
        result.DeviceReferenceIds.Should().BeEmpty();
    }

    [Fact]
    public async Task ValidateWorkflowImportAsync_throws_for_invalid_json()
    {
        var db = TestDbContextFactory.Create(nameof(ValidateWorkflowImportAsync_throws_for_invalid_json));
        var service = CreateService(db);

        Func<Task> act = () => service.ValidateWorkflowImportAsync("not-valid-json{{{", null, null);

        await act.Should().ThrowAsync<InvalidWorkflowDefinitionException>();
    }

    [Fact]
    public async Task ImportWorkflowAsync_creates_workflow_with_overridden_name()
    {
        var db = TestDbContextFactory.Create(nameof(ImportWorkflowAsync_creates_workflow_with_overridden_name));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var service = CreateService(db);

        var dto = new WorkflowExportDto("1.0", _now, "Original Name", "Desc", SeededWorkflow.StartOnly, null, null);
        var request = new WorkflowImportRequest(dto, "Imported Name", null, null, null);

        var result = (await service.ImportWorkflowAsync(userId, request)).Workflow;

        result.Name.Should().Be("Imported Name");
        result.Description.Should().Be("Desc");
        db.WorkflowStore().Workflows.Should().ContainSingle(w => w.Name == "Imported Name");
    }

    [Fact]
    public async Task ImportWorkflowAsync_uses_dto_name_when_override_not_provided()
    {
        var db = TestDbContextFactory.Create(nameof(ImportWorkflowAsync_uses_dto_name_when_override_not_provided));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var service = CreateService(db);

        var dto = new WorkflowExportDto("1.0", _now, "Original Name", null, SeededWorkflow.StartOnly, null, null);
        var request = new WorkflowImportRequest(dto, null, null, null, null);

        var result = (await service.ImportWorkflowAsync(userId, request)).Workflow;

        result.Name.Should().Be("Original Name");
    }

    [Fact]
    public async Task ImportWorkflowAsync_applies_device_id_mapping()
    {
        var db = TestDbContextFactory.Create(nameof(ImportWorkflowAsync_applies_device_id_mapping));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var service = CreateServiceWithDeviceBlocks(db);

        var oldDeviceId = Guid.NewGuid().ToString();
        var newDeviceId = Guid.NewGuid().ToString();
        var definition = $$$"""{"nodes":[{"id":"start","blockTypeId":"WorkflowInput","position":{"x":-100,"y":0},"configuration":{}},{"id":"n1","blockTypeId":"TestDeviceBlock","position":{"x":0,"y":0},"configuration":{"DeviceId":"{{{oldDeviceId}}}"}}],"edges":[{"id":"e_start","sourceNodeId":"start","targetNodeId":"n1","mappings":{}}]}""";
        var dto = new WorkflowExportDto("1.0", _now, "Mapped", null, definition, null, null);
        var request = new WorkflowImportRequest(
            dto, null, null,
            new Dictionary<string, string> { [oldDeviceId] = newDeviceId },
            null);

        var result = (await service.ImportWorkflowAsync(userId, request)).Workflow;

        result.DefinitionJson.Should().Contain(newDeviceId);
        result.DefinitionJson.Should().NotContain(oldDeviceId);
        result.CurrentVersionId.Should().NotBeNull();
        db.WorkflowStore().WorkflowVersions.Should().ContainSingle(v =>
            v.WorkflowId == result.Id &&
            v.DefinitionJson.Contains(newDeviceId) &&
            !v.DefinitionJson.Contains(oldDeviceId));
    }

    [Fact]
    public async Task GetExecutionAsync_serializes_successful_step_status_as_succeeded()
    {
        var db = TestDbContextFactory.Create(nameof(GetExecutionAsync_serializes_successful_step_status_as_succeeded));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Observable Workflow", null, SeededWorkflow.StartOnly, null, null, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var service = CreateService(db);

        var log = new WorkflowExecutionLog(Guid.NewGuid(), null, workflow.Id, workflow.CurrentVersionId!.Value,
            null, WorkflowExecutionStatus.Succeeded, _now);
        log.Complete(WorkflowExecutionStatus.Succeeded, _now.AddMilliseconds(10));
        var step = new WorkflowExecutionStep(Guid.NewGuid(), log.Id, "node-1", "Noop",
            _now, _now.AddMilliseconds(5), 5, WorkflowExecutionStepStatus.Succeeded, 0,
            null, null, null, null);
        db.WorkflowStore().WorkflowExecutionLogs.Add(log);
        db.WorkflowStore().WorkflowExecutionSteps.Add(step);
        await db.SaveBothAsync();

        var result = await service.GetExecutionAsync(userId, workflow.Id, log.Id);

        result.Status.Should().Be("Succeeded");
        result.Steps.Should().ContainSingle().Which.Status.Should().Be("Succeeded");
    }

    [Fact]
    public async Task ImportWorkflowAsync_throws_when_missing_block_types()
    {
        var db = TestDbContextFactory.Create(nameof(ImportWorkflowAsync_throws_when_missing_block_types));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var service = CreateService(db);

        var definition = """{"nodes":[{"id":"start","blockTypeId":"WorkflowInput","position":{"x":-100,"y":0},"configuration":{}},{"id":"n1","blockTypeId":"MissingBlock","position":{"x":0,"y":0},"configuration":{}}],"edges":[{"id":"e_start","sourceNodeId":"start","targetNodeId":"n1","mappings":{}}]}""";
        var dto = new WorkflowExportDto("1.0", _now, "Bad Import", null, definition, null, null);
        var request = new WorkflowImportRequest(dto, null, null, null, null);

        Func<Task> act = () => service.ImportWorkflowAsync(userId, request);

        await act.Should().ThrowAsync<WorkflowImportMissingBlockTypesException>();
    }

    [Fact]
    public async Task ValidateWorkflowImportAsync_recognizes_HttpRequest_block()
    {
        var db = TestDbContextFactory.Create(nameof(ValidateWorkflowImportAsync_recognizes_HttpRequest_block));
        var service = CreateServiceWithBuiltInBlocks(db);
        var definition = """{"nodes":[{"id":"start","blockTypeId":"WorkflowInput","position":{"x":-100,"y":0},"configuration":{}},{"id":"n1","blockTypeId":"HttpRequest","position":{"x":0,"y":0},"configuration":{"Url":"https://example.com"}}],"edges":[{"id":"e_start","sourceNodeId":"start","targetNodeId":"n1","mappings":{}}]}""";

        var result = await service.ValidateWorkflowImportAsync(definition, null, null);

        result.MissingBlockTypeIds.Should().BeEmpty();
    }

    [Fact]
    public async Task ValidateWorkflowImportAsync_recognizes_ParseJson_block()
    {
        var db = TestDbContextFactory.Create(nameof(ValidateWorkflowImportAsync_recognizes_ParseJson_block));
        var service = CreateServiceWithBuiltInBlocks(db);
        var definition = """{"nodes":[{"id":"start","blockTypeId":"WorkflowInput","position":{"x":-100,"y":0},"configuration":{}},{"id":"n1","blockTypeId":"ParseJson","position":{"x":0,"y":0},"configuration":{"Json":"{}"}}],"edges":[{"id":"e_start","sourceNodeId":"start","targetNodeId":"n1","mappings":{}}]}""";

        var result = await service.ValidateWorkflowImportAsync(definition, null, null);

        result.MissingBlockTypeIds.Should().BeEmpty();
    }

    [Fact]
    public async Task ValidateWorkflowImportAsync_recognizes_Math_block()
    {
        var db = TestDbContextFactory.Create(nameof(ValidateWorkflowImportAsync_recognizes_Math_block));
        var service = CreateServiceWithBuiltInBlocks(db);
        var definition = """{"nodes":[{"id":"start","blockTypeId":"WorkflowInput","position":{"x":-100,"y":0},"configuration":{}},{"id":"n1","blockTypeId":"Math","position":{"x":0,"y":0},"configuration":{"Op":"Add","A":1,"B":2}}],"edges":[{"id":"e_start","sourceNodeId":"start","targetNodeId":"n1","mappings":{}}]}""";

        var result = await service.ValidateWorkflowImportAsync(definition, null, null);

        result.MissingBlockTypeIds.Should().BeEmpty();
    }

    [Fact]
    public async Task ImportWorkflowAsync_succeeds_with_new_blocks_roundtrip()
    {
        var db = TestDbContextFactory.Create(nameof(ImportWorkflowAsync_succeeds_with_new_blocks_roundtrip));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var service = CreateServiceWithBuiltInBlocks(db);

        var definition = """{"nodes":[{"id":"start","blockTypeId":"WorkflowInput","position":{"x":-100,"y":0},"configuration":{}},{"id":"n1","blockTypeId":"HttpRequest","position":{"x":0,"y":0},"configuration":{"Url":"https://api.example.com/data"}},{"id":"n2","blockTypeId":"ParseJson","position":{"x":100,"y":0},"configuration":{"Json":"{}"}},{"id":"n3","blockTypeId":"Math","position":{"x":200,"y":0},"configuration":{"Op":"Add","A":1,"B":2}}],"edges":[{"id":"e_start","sourceNodeId":"start","targetNodeId":"n1","mappings":{}},{"id":"e12","sourceNodeId":"n1","targetNodeId":"n2","mappings":{}},{"id":"e23","sourceNodeId":"n2","targetNodeId":"n3","mappings":{}}]}""";
        var dto = new WorkflowExportDto("1.0", _now, "New Blocks Workflow", "Tests new blocks", definition, null, null);
        var request = new WorkflowImportRequest(dto, null, null, null, null);

        var result = (await service.ImportWorkflowAsync(userId, request)).Workflow;

        result.Name.Should().Be("New Blocks Workflow");
        result.Description.Should().Be("Tests new blocks");
        result.DefinitionJson.Should().Contain("HttpRequest");
        result.DefinitionJson.Should().Contain("ParseJson");
        result.DefinitionJson.Should().Contain("Math");
    }

    [Fact]
    public async Task GetWorkflowVersionsAsync_throws_WorkflowNotFound_when_workflow_not_owned_by_user()
    {
        var db = TestDbContextFactory.Create(nameof(GetWorkflowVersionsAsync_throws_WorkflowNotFound_when_workflow_not_owned_by_user));
        var ownerId = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        db.SeedUser(ownerId);
        db.SeedUser(otherId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Private WF", null, "{}", null, null, true, ownerId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var service = CreateService(db);

        Func<Task> act = () => service.GetWorkflowVersionsAsync(otherId, workflow.Id);

        await act.Should().ThrowAsync<WorkflowNotFoundException>()
            .Where(e => e.WorkflowId == workflow.Id);
    }

    [Fact]
    public async Task GetWorkflowVersionAsync_throws_WorkflowNotFound_when_workflow_not_owned_by_user()
    {
        var db = TestDbContextFactory.Create(nameof(GetWorkflowVersionAsync_throws_WorkflowNotFound_when_workflow_not_owned_by_user));
        var ownerId = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        db.SeedUser(ownerId);
        db.SeedUser(otherId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Private WF", null, "{}", null, null, true, ownerId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var service = CreateService(db);

        Func<Task> act = () => service.GetWorkflowVersionAsync(otherId, workflow.Id, 1);

        await act.Should().ThrowAsync<WorkflowNotFoundException>()
            .Where(e => e.WorkflowId == workflow.Id);
    }

    [Fact]
    public async Task DiffVersionsAsync_throws_WorkflowNotFound_when_workflow_not_owned_by_user()
    {
        var db = TestDbContextFactory.Create(nameof(DiffVersionsAsync_throws_WorkflowNotFound_when_workflow_not_owned_by_user));
        var ownerId = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        db.SeedUser(ownerId);
        db.SeedUser(otherId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Private WF", null, "{}", null, null, true, ownerId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var service = CreateService(db);

        Func<Task> act = () => service.DiffVersionsAsync(otherId, workflow.Id, 1, 1);

        await act.Should().ThrowAsync<WorkflowNotFoundException>()
            .Where(e => e.WorkflowId == workflow.Id);
    }

    [Fact]
    public async Task PublishWorkflowAsync_publishes_draft_and_creates_published_version()
    {
        var db = TestDbContextFactory.Create(nameof(PublishWorkflowAsync_publishes_draft_and_creates_published_version));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, SeededWorkflow.StartOnly, null, null, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var service = CreateService(db);

        var updateRequest = new UpdateWorkflowRequest("WF", null, StartAndEnd, null, null, AutoPublish: false);
        await service.UpdateWorkflowAsync(userId, workflow.Id, updateRequest);

        var result = await service.PublishWorkflowAsync(userId, workflow.Id);

        result.DraftVersionId.Should().BeNull();
        result.CurrentVersionId.Should().NotBeNull();

        var versions = await service.GetWorkflowVersionsAsync(userId, workflow.Id);
        versions.Should().Contain(v => v.IsPublished && v.VersionNumber == 2);
    }

    [Fact]
    public async Task PublishWorkflowAsync_throws_NoDraftVersionToPublishException_when_no_draft()
    {
        var db = TestDbContextFactory.Create(nameof(PublishWorkflowAsync_throws_NoDraftVersionToPublishException_when_no_draft));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, "{}", null, null, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var service = CreateService(db);

        Func<Task> act = () => service.PublishWorkflowAsync(userId, workflow.Id);

        await act.Should().ThrowAsync<NoDraftVersionToPublishException>()
            .Where(e => e.WorkflowId == workflow.Id);
    }

    [Fact]
    public async Task PublishWorkflowAsync_over_a_save_made_while_the_names_were_read_throws_and_keeps_the_draft()
    {
        var db = TestDbContextFactory.Create(nameof(PublishWorkflowAsync_over_a_save_made_while_the_names_were_read_throws_and_keeps_the_draft));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, SeededWorkflow.StartOnly, null, null, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        await CreateService(db).UpdateWorkflowAsync(userId, workflow.Id, new UpdateWorkflowRequest("WF", null,
            SeededWorkflow.WellFormed(SeededWorkflow.OneBlock.Replace("1 + 1", "${helper.vacation}", StringComparison.Ordinal)),
            null, null));
        var drafted = await db.WorkflowStore().Workflows.AsNoTracking().SingleAsync(w => w.Id == workflow.Id);
        var devices = Substitute.For<IConfigView<DeviceState>>();
        devices.Current.Returns(DeviceState.Load([]));
        var helpers = Substitute.For<IConfigView<HelperState>>();
        helpers.Current.Returns(_ =>
        {
            db.WorkflowStore().Workflows.Where(w => w.Id == workflow.Id)
                .ExecuteUpdate(set => set.SetProperty(w => w.Revision, w => w.Revision + 1));
            return HelperState.Load([new HelperRow(Guid.NewGuid(), "vacation", null)], []);
        });
        var names = new WorkflowExpressionNames(db, Substitute.For<IAuthorizationService>(),
            Substitute.For<ICurrentUserAccessor>(), devices, helpers);

        var act = () => CreateService(db, names).PublishWorkflowAsync(userId, workflow.Id);

        await act.Should().ThrowAsync<ReeveWorkflow.Editor.WorkflowRevisionMismatchException>();
        var after = await db.WorkflowStore().Workflows.AsNoTracking().SingleAsync(w => w.Id == workflow.Id);
        after.DraftVersionId.Should().Be(drafted.DraftVersionId);
        after.CurrentVersionId.Should().Be(drafted.CurrentVersionId);
    }

    [Fact]
    public async Task RollbackWorkflowAsync_creates_new_published_version_with_target_content()
    {
        var db = TestDbContextFactory.Create(nameof(RollbackWorkflowAsync_creates_new_published_version_with_target_content));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, SeededWorkflow.StartOnly, null, null, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var service = CreateService(db);

        var updateRequest = new UpdateWorkflowRequest("WF", null, StartAndEnd, null, null, AutoPublish: true);
        await service.UpdateWorkflowAsync(userId, workflow.Id, updateRequest);

        var result = await service.RollbackWorkflowAsync(userId, workflow.Id, 1);

        result.DraftVersionId.Should().BeNull();

        var versions = await service.GetWorkflowVersionsAsync(userId, workflow.Id);
        versions.Should().HaveCount(3);

        var rollbackVersion = versions.First();
        rollbackVersion.IsPublished.Should().BeTrue();
        rollbackVersion.ChangeMessage.Should().Contain("Rollback to version 1");

        var originalV1 = await service.GetWorkflowVersionAsync(userId, workflow.Id, 1);
        var rollbackV3 = await service.GetWorkflowVersionAsync(userId, workflow.Id, rollbackVersion.VersionNumber);
        rollbackV3.DefinitionJson.Should().Be(originalV1.DefinitionJson);
    }

    [Fact]
    public async Task RollbackWorkflowAsync_disables_an_automation_that_sets_a_parameter_the_rollback_removes()
    {
        var db = TestDbContextFactory.Create(nameof(RollbackWorkflowAsync_disables_an_automation_that_sets_a_parameter_the_rollback_removes));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, SeededWorkflow.StartOnly, null, null, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var service = CreateService(db);
        await service.UpdateWorkflowAsync(userId, workflow.Id, new UpdateWorkflowRequest("WF", null, SeededWorkflow.StartOnly, RoomParameter, null, AutoPublish: true));
        var (automationId, _) = await SeedBoundAutomationAsync(db, userId, workflow.Id, "Dependent Auto", "{\"Room\":\"hall\"}");

        await service.RollbackWorkflowAsync(userId, workflow.Id, 1);

        (await RunsAsync(db, automationId)).Should().BeFalse();
    }

    [Fact]
    public async Task RollbackWorkflowAsync_to_a_version_with_the_same_inputs_leaves_automations_enabled()
    {
        var db = TestDbContextFactory.Create(nameof(RollbackWorkflowAsync_to_a_version_with_the_same_inputs_leaves_automations_enabled));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, NotifyDefinitionV1, RoomParameter, null, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var (automationId, _) = await SeedBoundAutomationAsync(db, userId, workflow.Id, "Dependent Auto", "{\"Room\":\"hall\"}");
        var service = CreateServiceWithNotifyBlock(db);
        await service.UpdateWorkflowAsync(userId, workflow.Id,
            new UpdateWorkflowRequest("WF", null, NotifyDefinitionV2, RoomParameter, null, AutoPublish: true));

        await service.RollbackWorkflowAsync(userId, workflow.Id, 1);

        (await RunsAsync(db, automationId)).Should().BeTrue();
    }

    [Fact]
    public async Task GetWorkflowVersionsAsync_lists_only_versions_of_owned_workflow()
    {
        var db = TestDbContextFactory.Create(nameof(GetWorkflowVersionsAsync_lists_only_versions_of_owned_workflow));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "My WF", null, "{}", null, null, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var service = CreateService(db);

        var versions = await service.GetWorkflowVersionsAsync(userId, workflow.Id);

        versions.Should().ContainSingle(v => v.VersionNumber == 1 && v.IsPublished);
    }

    [Fact]
    public async Task GetExecutionAsync_returns_persisted_OutputsJson()
    {
        var db = TestDbContextFactory.Create(nameof(GetExecutionAsync_returns_persisted_OutputsJson));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Output Workflow", null, SeededWorkflow.StartOnly, null, null, true, userId, _now, null);
        await db.SeedWorkflowAsync(workflow);
        var service = CreateService(db);

        const string expectedOutputsJson = """{"result":"hello"}""";
        var log = new WorkflowExecutionLog(Guid.NewGuid(), null, workflow.Id, workflow.CurrentVersionId!.Value,
            null, WorkflowExecutionStatus.Succeeded, _now);
        log.Complete(WorkflowExecutionStatus.Succeeded, _now.AddMilliseconds(10), outputsJson: expectedOutputsJson);
        db.WorkflowStore().WorkflowExecutionLogs.Add(log);
        await db.SaveBothAsync();

        var detail = await service.GetExecutionAsync(userId, workflow.Id, log.Id);

        detail.Should().NotBeNull();
        detail.OutputsJson.Should().NotBeNull();
        JsonNode.Parse(detail.OutputsJson!)!["result"]!.GetValue<string>().Should().Be("hello");
    }

    [Fact]
    public async Task The_sdk_facade_creates_a_workflow_with_every_setting_the_plugin_supplied()
    {
        var db = TestDbContextFactory.Create(nameof(The_sdk_facade_creates_a_workflow_with_every_setting_the_plugin_supplied));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        Reeve.PluginAbstractions.Automations.IWorkflowService sdk = CreateService(db);

        var created = await sdk.CreateWorkflowAsync(userId, new Reeve.Contracts.Automations.NewWorkflow
        {
            Name = "Sdk Flow",
            Description = "Sdk Desc",
            DefinitionJson = SeededWorkflow.StartOnly,
            InputParametersJson = InputParam,
            OutputParametersJson = OutputParam,
            ExecutionTimeoutSeconds = 45,
            Mode = nameof(WorkflowMode.Restart),
            MaxConcurrentRuns = 3,
            MaxQueuedRuns = 25,
            OverflowBehavior = nameof(WorkflowOverflowBehavior.Error),
        });

        created.Outcome.Should().Be(Reeve.Contracts.Automations.WorkflowSaveStatus.Published);
        created.VersionNumber.Should().NotBeNull();
        created.Workflow.Name.Should().Be("Sdk Flow");
        created.Workflow.Description.Should().Be("Sdk Desc");
        created.Workflow.ExecutionTimeoutSeconds.Should().Be(45);
        created.Workflow.Mode.Should().Be(nameof(WorkflowMode.Restart));
        created.Workflow.MaxConcurrentRuns.Should().Be(3);
        created.Workflow.MaxQueuedRuns.Should().Be(25);
        created.Workflow.OverflowBehavior.Should().Be(nameof(WorkflowOverflowBehavior.Error));
        created.Workflow.CreatedByUserId.Should().Be(userId);
    }

    [Fact]
    public async Task The_sdk_facade_updates_a_workflow_for_its_owner_and_refuses_another_user()
    {
        var db = TestDbContextFactory.Create(nameof(The_sdk_facade_updates_a_workflow_for_its_owner_and_refuses_another_user));
        var owner = Guid.NewGuid();
        var stranger = Guid.NewGuid();
        db.SeedUser(owner);
        db.SeedUser(stranger);
        Reeve.PluginAbstractions.Automations.IWorkflowService sdk = CreateService(db);
        var created = await sdk.CreateWorkflowAsync(owner, new Reeve.Contracts.Automations.NewWorkflow
        {
            Name = "Before", Description = null, DefinitionJson = SeededWorkflow.StartOnly, InputParametersJson = null, OutputParametersJson = null,
        });
        var update = new Reeve.Contracts.Automations.WorkflowUpdate
        {
            Name = "After", Description = "Changed", DefinitionJson = SeededWorkflow.StartOnly.Replace("\"x\":0", "\"x\":40"),
            InputParametersJson = null, OutputParametersJson = null, ChangeMessage = "from a plugin", AutoPublish = true,
        };

        var refused = () => sdk.UpdateWorkflowAsync(stranger, created.Workflow.Id, update);
        await refused.Should().ThrowAsync<WorkflowNotFoundException>();
        (await sdk.GetWorkflowAsync(owner, created.Workflow.Id)).Name.Should().Be("Before");

        var updated = await sdk.UpdateWorkflowAsync(owner, created.Workflow.Id, update);

        updated.Workflow.Name.Should().Be("After");
        updated.Workflow.Description.Should().Be("Changed");
        updated.Outcome.Should().Be(Reeve.Contracts.Automations.WorkflowSaveStatus.Published);
    }

    [Fact]
    public async Task The_sdk_facade_imports_an_export_with_its_concurrency_settings_and_reports_missing_block_types()
    {
        var db = TestDbContextFactory.Create(nameof(The_sdk_facade_imports_an_export_with_its_concurrency_settings_and_reports_missing_block_types));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        Reeve.PluginAbstractions.Automations.IWorkflowService sdk = CreateService(db);
        var export = new WorkflowExportDto(
            SchemaVersion: "1.0", ExportedAtUtc: _now, Name: "Exported", Description: null, DefinitionJson: SeededWorkflow.StartOnly,
            InputParametersJson: null, OutputParametersJson: null, ExecutionTimeoutSeconds: null, RetryPolicyJson: null,
            Mode: nameof(WorkflowMode.Restart), MaxConcurrentRuns: 3, MaxQueuedRuns: 25, OverflowBehavior: nameof(WorkflowOverflowBehavior.Error));

        var imported = await sdk.ImportWorkflowAsync(userId, new Reeve.Contracts.Automations.WorkflowImport { Definition = export, OverrideName = "Renamed" });
        var missing = await sdk.ValidateWorkflowImportAsync(
            """{"nodes":[{"id":"start","blockTypeId":"WorkflowInput","position":{"x":-100,"y":0},"configuration":{}},{"id":"n1","blockTypeId":"UnknownBlock","position":{"x":0,"y":0},"configuration":{}}],"edges":[{"id":"e_start","sourceNodeId":"start","targetNodeId":"n1","mappings":{}}]}""",
            null, null);
        var none = await sdk.ValidateWorkflowImportAsync(SeededWorkflow.StartOnly, null, null);

        imported.Workflow.Name.Should().Be("Renamed");
        imported.Workflow.Mode.Should().Be(nameof(WorkflowMode.Restart));
        imported.Workflow.MaxConcurrentRuns.Should().Be(3);
        imported.Workflow.MaxQueuedRuns.Should().Be(25);
        imported.Workflow.OverflowBehavior.Should().Be(nameof(WorkflowOverflowBehavior.Error));
        missing.MissingBlockTypeIds.Should().ContainSingle().Which.Should().Be("UnknownBlock");
        none.MissingBlockTypeIds.Should().BeEmpty();
    }
}
