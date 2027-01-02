using Reeve.Tests.Shared;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.IntegrationTests.Automations.Fires;

[Collection("InfrastructureIntegration")]
public sealed class SavedInputsStartTests
{
    private const string RoomParameter = "[{\"name\":\"Room\",\"displayName\":\"Room\",\"type\":\"String\",\"isRequired\":true}]";

    private const string WithRemovedInput = "{\"Room\":\"hall\",\"Level\":4}";

    [Fact]
    public async Task A_saved_automation_starts_although_the_save_sent_a_value_for_a_removed_input()
    {
        await using var machine = await MachineFireRig.StartAsync();
        var db = machine.Database;
        var workflowId = machine.World.WorkflowId;
        await db.WorkflowStore().WorkflowVersions.Where(version => version.WorkflowId == workflowId)
            .ExecuteUpdateAsync(set => set.SetProperty(version => version.InputParametersJson, RoomParameter));
        var trigger = await machine.TriggerAsync(workflowId, BuiltInTriggerTypes.DeviceEvent, "{}");
        var service = new AutomationService(db, NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.HomeConfig>>(), WorkflowContextForTests.SharingStoreWith(db), new TestClock(DateTimeOffset.UtcNow),
            TestTriggerConfigProtector.Instance, new TriggerStateConditionRegistry([]),
            findings: new Reeve.Infrastructure.Devices.ModelFindings.ObjectFindings(db, Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>()), events: Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(),
            auditWriter: Substitute.For<IAuditWriter>(), machineRuns: Substitute.For<IMachineRunStore>(), held: StoredViews.HeldObjects(db, WorkflowContextForTests.SharingStoreWith(db)));
        await service.UpdateAutomationAsync(WorkflowRunWorld.Owner, trigger.AutomationId,
            new UpdateAutomationRequest("Porch light", null, workflowId, WithRemovedInput));
        await using var replica = await AutomationReplica.StartAsync(machine);

        (await FireAsync()).Should().Be(AutomationFireResult.Started);

        var automation = await db.Automations.SingleAsync(row => row.Id == trigger.AutomationId);
        automation.RewriteInputsForHost(WithRemovedInput, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync();
        await replica.LoadAutomationsAsync();

        (await FireAsync()).Should().Be(AutomationFireResult.NotStarted);
        await replica.StopAsync();

        Task<AutomationFireResult> FireAsync() => replica.Fires.FireAsync(
            new AutomationFire(
                trigger.AutomationId, trigger.Id, trigger.TriggerTypeId, trigger.ConfigurationJson,
                DateTimeOffset.UtcNow, new Dictionary<string, object?>(), null, null),
            CancellationToken.None);
    }
}
