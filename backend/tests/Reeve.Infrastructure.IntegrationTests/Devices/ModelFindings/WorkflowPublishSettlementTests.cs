using System.Data.Common;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Automations;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.Automations;
using Reeve.Infrastructure.Alerts.Following;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.IntegrationTests.Devices.ModelFindings;

file sealed class SetDeviceStateFactory : IWorkflowBlockFactory
{
    public string BlockTypeId => "SetDeviceState";
    public string DisplayName => "Set Device State";
    public string Description => "Test block";
    public string Category => "Test";
    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new BlockPortDefinition("DeviceId", "Device ID", ReevePorts.Device, true),
        new BlockPortDefinition("CanonicalCapabilityKey", "Capability", PortValueType.String, true),
    ];
    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
    public IWorkflowBlockPlugin Create() => throw new NotImplementedException();
}

[Collection("InfrastructureIntegration")]
public sealed class WorkflowPublishSettlementTests
{
    private const string Brightness = "light.brightness";
    private const string On = "light.isOn";
    private const string Room = "[{\"name\":\"Room\",\"displayName\":\"Room\",\"type\":\"String\",\"isRequired\":true}]";
    private const string RoomAndTarget =
        "[{\"name\":\"Room\",\"displayName\":\"Room\",\"type\":\"String\",\"isRequired\":true},"
        + "{\"name\":\"Target\",\"displayName\":\"Target level\",\"type\":\"Number\",\"isRequired\":true}]";
    private const string Hall = "{\"Room\":\"hall\"}";

    private static readonly DateTimeOffset Now = new(2026, 10, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly WorkflowBlockRegistry Blocks = new([new SetDeviceStateFactory()], [], true);

    internal sealed class CommitCounter : DbTransactionInterceptor
    {
        public int Count { get; private set; }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            Count++;
            return Task.CompletedTask;
        }
    }

    private sealed class RefusingEvents : IBusinessEvents
    {
        public void Raise<TEvent>(ReeveDbContext db, TEvent happened)
            where TEvent : class => throw new InvalidOperationException("The event cannot be stored.");
    }

    private sealed record Stage(string DbName, ReeveDbContext Db, Guid UserId, Guid Device, RecordedEvents Events) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private static async Task<Stage> ArrangeAsync(string test)
    {
        var dbName = $"{test}-{Guid.NewGuid():N}";
        var db = await TestDbContextFactory.CreateAsync(dbName);
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        return new Stage(dbName, db, userId, await ModelFindingSaveScanTests.SeedDeviceAsync(db, On), new RecordedEvents());
    }

    private static string Sets(Stage stage, string key) => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "in", blockTypeId = "WorkflowInput", position = new { x = 0, y = 0 }, configuration = new { } },
            new
            {
                id = "set", blockTypeId = "SetDeviceState", position = new { x = 200, y = 0 },
                configuration = new { DeviceId = stage.Device.ToString(), CanonicalCapabilityKey = key },
            },
        },
        edges = new[] { new { id = "e1", sourceNodeId = "in", targetNodeId = "set", mappings = new { } } },
    });

    private static string Calls(Guid callee) => JsonSerializer.Serialize(new
    {
        nodes = new[] { new { id = "call", blockTypeId = "SubWorkflow", configuration = new { WorkflowId = callee.ToString() } } },
        edges = Array.Empty<object>(),
    });

    private static async Task<Guid> WorkflowAsync(Stage stage, string definition, string? inputs = null)
    {
        var id = Guid.NewGuid();
        await stage.Db.SeedWorkflowAsync(SeededWorkflow.New(id, $"WF-{id:N}", null, definition, inputs, null, true, stage.UserId, Now, null));
        return id;
    }

    private static async Task<Guid> AutomationAsync(Stage stage, Guid workflowId, string? inputs = null)
    {
        var automation = new Automation(Guid.NewGuid(), $"Auto-{Guid.NewGuid():N}", null, workflowId, inputs, true, false, stage.UserId, Now);
        stage.Db.Automations.Add(automation);
        stage.Db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), automation.Id, "Webhook", "{}", true, Now));
        await stage.Db.SaveChangesAsync();
        return automation.Id;
    }

    private static WorkflowService Workflows(ReeveDbContext db, IBusinessEvents events)
    {
        var clock = new TestClock(Now);
        return new WorkflowService(db, db.WorkflowStore(), WorkflowContextForTests.EditorFor(db, Blocks, clock),
            WorkflowContextForTests.CatalogOver(db, Blocks), clock, Blocks, Substitute.For<IAuditWriter>(),
            WorkflowContextForTests.SettlementsFor(db, events, clock),
            new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(Blocks, null), DeploymentCapabilities.All,
            WorkflowContextForTests.CompanionsFor(db),
            WorkflowContextForTests.NamesFor(db));
    }

    private static AutomationService Automations(ReeveDbContext db, IBusinessEvents events) =>
        new(db, NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.HomeConfig>>(), WorkflowContextForTests.SharingStoreWith(db), new TestClock(Now), TestTriggerConfigProtector.Instance,
            new TriggerStateConditionRegistry([]), findings: new ObjectFindings(db, events), events: events,
            auditWriter: Substitute.For<IAuditWriter>(), machineRuns: Substitute.For<ReeveWorkflow.Core.Hosting.IMachineRunStore>(), held: StoredViews.HeldObjects(db, WorkflowContextForTests.SharingStoreWith(db)));

    private static Task<UpdateWorkflowResponse> SaveAsync(Stage stage, Guid workflowId, string definition, string? inputs = null,
        bool publish = true, string name = "Lights") =>
        Workflows(stage.Db, stage.Events).UpdateWorkflowAsync(stage.UserId, workflowId,
            new UpdateWorkflowRequest(name, null, definition, inputs, null, AutoPublish: publish));

    private static async Task<List<string>> HoldsAsync(Stage stage, Guid automationId) =>
        await stage.Db.AutomationHolds.AsNoTracking().Where(hold => hold.AutomationId == automationId)
            .Select(hold => hold.Reason).ToListAsync();

    private static Task<int> OpenFindingsAsync(Stage stage, Guid objectId) =>
        stage.Db.DeviceModelFindings.AsNoTracking().CountAsync(finding => finding.ObjectId == objectId && finding.ClearedAtUtc == null);

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task A_publish_with_changed_inputs_holds_its_automations_in_one_commit_with_one_event(int count)
    {
        await using var stage = await ArrangeAsync($"publish_inputs_{count}");
        var workflow = await WorkflowAsync(stage, Sets(stage, On), Room);
        var ids = new List<Guid>();
        for (var index = 0; index < count; index++) ids.Add(await AutomationAsync(stage, workflow, Hall));
        await SaveAsync(stage, workflow, Sets(stage, On), RoomAndTarget, publish: false);
        var counter = new CommitCounter();
        await using var publishDb = ModelFindingSaveScanTests.GatedContext(stage.DbName, counter);

        await Workflows(publishDb, stage.Events).PublishWorkflowAsync(stage.UserId, workflow);

        counter.Count.Should().Be(1);
        stage.Events.Of<AutomationHoldsChanged>().Should().ContainSingle().Which.AutomationIds.Should().BeEquivalentTo(ids);
        foreach (var id in ids)
            (await HoldsAsync(stage, id)).Should().Equal(AutomationDisabledReasons.WorkflowInputsChanged);
    }

    [Fact]
    public async Task A_publish_that_repairs_a_workflow_lifts_the_holds_of_its_automations_and_of_its_callers()
    {
        await using var stage = await ArrangeAsync("publish_repairs");
        var workflow = await WorkflowAsync(stage, Sets(stage, On));
        var caller = await WorkflowAsync(stage, Calls(workflow));
        var own = await AutomationAsync(stage, workflow);
        var through = await AutomationAsync(stage, caller);
        await SaveAsync(stage, workflow, Sets(stage, Brightness));
        (await OpenFindingsAsync(stage, workflow)).Should().Be(1);
        (await HoldsAsync(stage, own)).Should().Equal(AutomationDisabledReasons.DeviceModel);
        (await HoldsAsync(stage, through)).Should().Equal(AutomationDisabledReasons.DeviceModel);
        stage.Events.Clear();

        await SaveAsync(stage, workflow, Sets(stage, On));

        (await OpenFindingsAsync(stage, workflow)).Should().Be(0);
        (await HoldsAsync(stage, own)).Should().BeEmpty();
        (await HoldsAsync(stage, through)).Should().BeEmpty();
        stage.Events.Of<AutomationHoldsChanged>().Should().ContainSingle().Which.Resumed.Should().BeEquivalentTo([own, through]);
        stage.Events.Of<FindingsChanged>().Should().ContainSingle();
    }

    [Fact]
    public async Task A_version_made_current_with_the_same_definition_checks_nothing()
    {
        await using var stage = await ArrangeAsync("same_definition");
        var workflow = await WorkflowAsync(stage, Sets(stage, Brightness));
        var automation = await AutomationAsync(stage, workflow);
        await SaveAsync(stage, workflow, Sets(stage, On));
        await SaveAsync(stage, workflow, Sets(stage, Brightness));
        await stage.Db.DeviceModelFindings.ExecuteDeleteAsync();
        await stage.Db.AutomationHolds.ExecuteDeleteAsync();
        stage.Events.Clear();

        await Workflows(stage.Db, stage.Events).RollbackWorkflowAsync(stage.UserId, workflow, 1);

        stage.Events.All.Should().BeEmpty();
        (await OpenFindingsAsync(stage, workflow)).Should().Be(0);
        (await HoldsAsync(stage, automation)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_new_name_checks_nothing(bool publish)
    {
        await using var stage = await ArrangeAsync($"new_name_{publish}");
        var workflow = await WorkflowAsync(stage, Sets(stage, Brightness));
        var automation = await AutomationAsync(stage, workflow);

        await using var watched = new ReeveDbContext(TestContextOptions.Watched(
            TestDbContextFactory.ConnectionStringForTestDatabase(stage.DbName), Substitute.For<Reeve.Infrastructure.Changes.IChangeChannel>()).Options);

        await SaveAsync(stage with { Db = watched }, workflow, Sets(stage, Brightness), publish: publish, name: "Renamed");

        (await stage.Events.SentAsync<ObjectRenamed>()).Should().Be(new ObjectRenamed(HomeObjectKind.Workflow, workflow));
        stage.Events.All.Should().BeEmpty();
        (await OpenFindingsAsync(stage, workflow)).Should().Be(0);
        (await HoldsAsync(stage, automation)).Should().BeEmpty();
    }

    [Fact]
    public async Task Only_a_policy_or_a_block_the_alerts_count_tells_that_the_workflow_facts_changed()
    {
        await using var stage = await ArrangeAsync("workflow_facts");
        var workflow = await WorkflowAsync(stage, Sets(stage, On));

        await SaveAsync(stage, workflow, Sets(stage, Brightness));

        stage.Events.Of<WorkflowFactsChanged>().Should().BeEmpty();

        await Workflows(stage.Db, stage.Events).UpdateWorkflowAsync(stage.UserId, workflow,
            new UpdateWorkflowRequest("Lights", null, Sets(stage, Brightness), null, null, ExecutionTimeoutSeconds: 30));

        stage.Events.Of<WorkflowFactsChanged>().Should().ContainSingle().Which.WorkflowIds.Should().Equal(workflow);
        stage.Events.Clear();

        await Workflows(stage.Db, stage.Events).DeleteWorkflowAsync(stage.UserId, workflow);

        stage.Events.Of<WorkflowFactsChanged>().Should().ContainSingle();
        stage.Events.Of<ObjectRemoved>().Should().ContainSingle().Which.Kind.Should().Be(HomeObjectKind.Workflow);
    }

    [Fact]
    public async Task A_settlement_that_fails_rolls_the_publish_back()
    {
        await using var stage = await ArrangeAsync("refused_publish");
        var workflow = await WorkflowAsync(stage, Sets(stage, On));
        var automation = await AutomationAsync(stage, workflow);
        await SaveAsync(stage, workflow, Sets(stage, Brightness), publish: false);
        var current = await CurrentVersionAsync(stage, workflow);

        var publish = () => Workflows(stage.Db, new RefusingEvents()).PublishWorkflowAsync(stage.UserId, workflow);

        await publish.Should().ThrowAsync<InvalidOperationException>();
        (await CurrentVersionAsync(stage, workflow)).Should().Be(current);
        (await OpenFindingsAsync(stage, workflow)).Should().Be(0);
        (await HoldsAsync(stage, automation)).Should().BeEmpty();
    }

    private static Task<Guid?> CurrentVersionAsync(Stage stage, Guid workflowId) =>
        stage.Db.WorkflowStore().Workflows.AsNoTracking().Where(workflow => workflow.Id == workflowId)
            .Select(workflow => workflow.CurrentVersionId).SingleAsync();

    [Fact]
    public async Task A_draft_publisher_whose_settlement_fails_defers_the_publish_and_keeps_the_draft()
    {
        await using var stage = await ArrangeAsync("deferred_publish");
        var workflow = await WorkflowAsync(stage, Sets(stage, On));
        var automation = await AutomationAsync(stage, workflow);
        await SaveAsync(stage, workflow, Sets(stage, Brightness), publish: false);
        var current = await CurrentVersionAsync(stage, workflow);
        var clock = new TestClock(Now);
        var publisher = new WorkflowDraftPublisher(stage.Db.WorkflowStore(), WorkflowContextForTests.EditorFor(stage.Db, Blocks, clock),
            WorkflowContextForTests.SettlementsFor(stage.Db, new RefusingEvents(), clock), NullLogger<WorkflowDraftPublisher>.Instance);

        var publication = (await publisher.PublishAsync(stage.UserId, [workflow])).Should().ContainSingle().Subject;

        publication.Outcome.Should().Be(WorkflowSaveOutcome.PublishDeferred);
        (await CurrentVersionAsync(stage, workflow)).Should().Be(current);
        (await stage.Db.WorkflowStore().Workflows.AsNoTracking().Where(item => item.Id == workflow)
            .Select(item => item.DraftVersionId).SingleAsync()).Should().NotBeNull();
        (await OpenFindingsAsync(stage, workflow)).Should().Be(0);
        (await HoldsAsync(stage, automation)).Should().BeEmpty();
    }

    [Fact]
    public async Task Deleting_a_workflow_clears_its_findings()
    {
        await using var stage = await ArrangeAsync("delete_findings");
        var workflow = await WorkflowAsync(stage, Sets(stage, On));
        await SaveAsync(stage, workflow, Sets(stage, Brightness));
        (await OpenFindingsAsync(stage, workflow)).Should().Be(1);
        stage.Events.Clear();

        await Workflows(stage.Db, stage.Events).DeleteWorkflowAsync(stage.UserId, workflow);

        (await OpenFindingsAsync(stage, workflow)).Should().Be(0);
        stage.Events.Of<FindingsChanged>().Should().ContainSingle().Which.DeviceIds.Should().Equal(stage.Device);
    }

    [Fact]
    public async Task An_automation_saved_while_a_publish_is_in_flight_is_held_when_the_publish_commits_first()
    {
        await using var stage = await ArrangeAsync("publish_first");
        var workflow = await WorkflowAsync(stage, Sets(stage, On));
        await SaveAsync(stage, workflow, Sets(stage, Brightness), publish: false);
        var gate = new ModelFindingSaveScanTests.CommitGate();
        await using var publishDb = ModelFindingSaveScanTests.GatedContext(stage.DbName, gate);
        var publish = Task.Run(() => Workflows(publishDb, stage.Events).PublishWorkflowAsync(stage.UserId, workflow));
        await gate.ReachedBy(publish);
        await using var createDb = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        var pid = await ModelFindingSaveScanTests.PinnedPidAsync(createDb);

        var create = Task.Run(() => Automations(createDb, stage.Events).CreateAutomationAsync(stage.UserId,
            new CreateAutomationRequest("While publishing", null, workflow, null, null)));
        await ModelFindingSaveScanTests.WaitingOnAdvisoryLockAsync(stage.DbName, pid);
        gate.Release.TrySetResult();
        await publish;
        var created = await create;

        (await HoldsAsync(stage, created.Id)).Should().Equal(AutomationDisabledReasons.DeviceModel);
    }

    [Theory]
    [InlineData(Brightness, null, AutomationDisabledReasons.DeviceModel)]
    [InlineData(On, RoomAndTarget, AutomationDisabledReasons.WorkflowInputsChanged)]
    public async Task A_publish_waits_for_an_automation_in_flight_and_holds_it(string key, string? inputs, string reason)
    {
        await using var stage = await ArrangeAsync($"automation_first_{reason}");
        var workflow = await WorkflowAsync(stage, Sets(stage, On), Room);
        await SaveAsync(stage, workflow, Sets(stage, key), inputs ?? Room, publish: false);
        var gate = new ModelFindingSaveScanTests.CommitGate();
        await using var createDb = ModelFindingSaveScanTests.GatedContext(stage.DbName, gate);
        var create = Task.Run(() => Automations(createDb, stage.Events).CreateAutomationAsync(stage.UserId,
            new CreateAutomationRequest("Before publishing", null, workflow, Hall, null)));
        await gate.ReachedBy(create);
        await using var publishDb = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        var pid = await ModelFindingSaveScanTests.PinnedPidAsync(publishDb);

        var publish = Task.Run(() => Workflows(publishDb, stage.Events).PublishWorkflowAsync(stage.UserId, workflow));
        await ModelFindingSaveScanTests.WaitingOnAdvisoryLockAsync(stage.DbName, pid);
        gate.Release.TrySetResult();
        var created = await create;
        await publish;

        (await HoldsAsync(stage, created.Id)).Should().Equal(reason);
    }
}
