#pragma warning disable RWMACHINE001
using System.Text.Json;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class AutomationAuditTests
{
    private const string Secret = "s3cr3t-value-that-must-not-be-audited";
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
    private readonly List<AuditEntry> _entries = [];

    private AutomationService CreateService(ReeveDbContext db, IDeviceModelRevalidator? revalidator = null)
    {
        var factory = Substitute.For<ITriggerPluginFactory>();
        factory.TriggerTypeId.Returns("Webhook");
        factory.ConfigurationSchema.Returns(new[]
        {
            new PluginConfigField("webhookId", "Webhook ID", PluginConfigFieldType.Text, true, false, null, null),
            new PluginConfigField("secret", "Secret", PluginConfigFieldType.Password, false, true, null, null),
        });
        var registry = new TriggerPluginRegistry([factory], []);
        var auditWriter = Substitute.For<IAuditWriter>();
        auditWriter.WriteAsync(Arg.Do<AuditEntry>(_entries.Add), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        return new AutomationService(
            db, WorkflowContextForTests.SharingStoreWith(db), _clock, registry, TestTriggerConfigProtector.For(registry),
            new TriggerStateConditionRegistry([]), revalidator ?? Substitute.For<IDeviceModelRevalidator>(), Substitute.For<IDeviceModelAlerts>(),
            auditWriter, NSubstitute.Substitute.For<ReeveWorkflow.Core.Hosting.IMachineRunStore>());
    }

    private async Task<(Guid UserId, Guid WorkflowId)> SeedOwnerAsync(ReeveDbContext db)
    {
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, "{}", null, null, true, userId, _clock.UtcNow, null);
        await db.SeedWorkflowAsync(workflow);
        return (userId, workflow.Id);
    }

    private static string WebhookConfig(string webhookId) => $$"""{"webhookId":"{{webhookId}}","secret":"{{Secret}}"}""";

    private void AssertNoSecretAudited() =>
        JsonSerializer.Serialize(_entries.Select(e => e.Metadata)).Should().NotContain(Secret);

    [Fact]
    public async Task Creating_an_automation_with_a_webhook_trigger_audits_both_and_never_the_secret()
    {
        var db = TestDbContextFactory.Create(nameof(Creating_an_automation_with_a_webhook_trigger_audits_both_and_never_the_secret));
        var (userId, workflowId) = await SeedOwnerAsync(db);

        var created = await CreateService(db).CreateAutomationAsync(userId, new CreateAutomationRequest(
            "Auto", null, workflowId, null, [new CreateAutomationTriggerRequest("Webhook", WebhookConfig("wh-create"))]));

        _entries.Should().Contain(e => e.Action == "automation.created" && e.EntityType == "Automation"
                                       && e.EntityId == created.Id && e.ActorUserId == userId);
        _entries.Should().ContainSingle(e => e.Action == "automation.trigger.added" && e.EntityType == "AutomationTrigger");
        AssertNoSecretAudited();
    }

    [Fact]
    public async Task Updating_enabling_and_deleting_an_automation_are_audited()
    {
        var db = TestDbContextFactory.Create(nameof(Updating_enabling_and_deleting_an_automation_are_audited));
        var (userId, workflowId) = await SeedOwnerAsync(db);
        var service = CreateService(db);
        var automation = await service.CreateAutomationAsync(userId, new CreateAutomationRequest("Auto", null, workflowId, null, null));
        _entries.Clear();

        await service.UpdateAutomationAsync(userId, automation.Id, new UpdateAutomationRequest("Renamed", null, workflowId, null));
        await service.SetEnabledAsync(userId, automation.Id, false);
        await service.SetEnabledAsync(userId, automation.Id, true);
        await service.DeleteAutomationAsync(userId, automation.Id);

        _entries.Select(e => e.Action).Should().Equal(
            "automation.updated", "automation.enabled_changed", "automation.enabled_changed", "automation.deleted");
        _entries.Should().OnlyContain(e => e.EntityId == automation.Id && e.ActorUserId == userId);
        JsonSerializer.Serialize(_entries[1].Metadata).Should().Contain("false");
    }

    [Fact]
    public async Task Adding_changing_and_removing_a_webhook_trigger_is_audited_without_the_secret()
    {
        var db = TestDbContextFactory.Create(nameof(Adding_changing_and_removing_a_webhook_trigger_is_audited_without_the_secret));
        var (userId, workflowId) = await SeedOwnerAsync(db);
        var service = CreateService(db);
        var automation = await service.CreateAutomationAsync(userId, new CreateAutomationRequest("Auto", null, workflowId, null, null));
        _entries.Clear();

        var trigger = await service.AddTriggerAsync(userId, automation.Id, new CreateAutomationTriggerRequest("Webhook", WebhookConfig("wh-trigger")));
        await service.UpdateTriggerAsync(userId, automation.Id, trigger.Id, new UpdateAutomationTriggerRequest("Webhook", WebhookConfig("wh-trigger-2")));
        await service.DeleteTriggerAsync(userId, automation.Id, trigger.Id);

        _entries.Select(e => e.Action).Should().Equal("automation.trigger.added", "automation.trigger.updated", "automation.trigger.removed");
        _entries.Should().OnlyContain(e => e.EntityType == "AutomationTrigger" && e.EntityId == trigger.Id && e.ActorUserId == userId);
        AssertNoSecretAudited();
    }

    [Fact]
    public async Task Replacing_the_trigger_list_of_an_automation_audits_each_trigger_that_changed()
    {
        var db = TestDbContextFactory.Create(nameof(Replacing_the_trigger_list_of_an_automation_audits_each_trigger_that_changed));
        var (userId, workflowId) = await SeedOwnerAsync(db);
        var service = CreateService(db);
        var automation = await service.CreateAutomationAsync(userId, new CreateAutomationRequest(
            "Auto", null, workflowId, null, [new CreateAutomationTriggerRequest("Webhook", WebhookConfig("wh-keep"))]));
        var kept = automation.Triggers.Single();
        _entries.Clear();

        await service.UpdateAutomationAsync(userId, automation.Id, new UpdateAutomationRequest(
            "Auto", null, workflowId, null,
            Triggers: [new UpdateAutomationTriggerItem(kept.Id, "Webhook", """{"webhookId":"wh-keep","secret":"***"}"""),
                       new UpdateAutomationTriggerItem(null, "Webhook", WebhookConfig("wh-new"))]));
        _entries.Select(e => e.Action).Should().BeEquivalentTo("automation.updated", "automation.trigger.added");

        _entries.Clear();
        await service.UpdateAutomationAsync(userId, automation.Id, new UpdateAutomationRequest(
            "Auto", null, workflowId, null, Triggers: []));
        _entries.Select(e => e.Action).Should().BeEquivalentTo(
            "automation.updated", "automation.trigger.removed", "automation.trigger.removed");
        AssertNoSecretAudited();
    }

    [Fact]
    public async Task A_change_that_fails_after_its_commit_is_still_audited()
    {
        var db = TestDbContextFactory.Create(nameof(A_change_that_fails_after_its_commit_is_still_audited));
        var (userId, workflowId) = await SeedOwnerAsync(db);
        var revalidator = Substitute.For<IDeviceModelRevalidator>();
        var service = CreateService(db, revalidator);
        var automation = await service.CreateAutomationAsync(userId, new CreateAutomationRequest("Auto", null, workflowId, null, null));
        _entries.Clear();
        revalidator.RevalidateObjectAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("revalidation failed")));

        var update = () => service.UpdateAutomationAsync(userId, automation.Id, new UpdateAutomationRequest("Renamed", null, workflowId, null));
        await update.Should().ThrowAsync<InvalidOperationException>();
        var delete = () => service.DeleteAutomationAsync(userId, automation.Id);
        await delete.Should().ThrowAsync<InvalidOperationException>();

        _entries.Select(e => e.Action).Should().Equal("automation.updated", "automation.deleted");
    }
}
