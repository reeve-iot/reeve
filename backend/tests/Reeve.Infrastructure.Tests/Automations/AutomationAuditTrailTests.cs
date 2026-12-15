using System.Text.Json;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Xunit;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class AutomationAuditTrailTests
{
    private const string Secret = "s3cr3t-value-that-must-not-be-audited";
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    private readonly List<AuditEntry> entries = [];
    private readonly AutomationAuditTrail trail;
    private readonly Guid userId = Guid.NewGuid();
    private readonly Automation automation;

    public AutomationAuditTrailTests()
    {
        var writer = Substitute.For<IAuditWriter>();
        writer.WriteAsync(Arg.Do<AuditEntry>(entries.Add), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        trail = new AutomationAuditTrail(writer);
        automation = new Automation(Guid.NewGuid(), "Porch light", null, Guid.NewGuid(), null, true, false, userId, Now);
    }

    private AutomationTrigger TriggerWithSecret() =>
        new(Guid.NewGuid(), automation.Id, "Webhook", $$"""{"webhookId":"wh","secret":"{{Secret}}"}""", true, Now);

    private string MetadataJson(int index) => JsonSerializer.Serialize(entries[index].Metadata);

    [Fact]
    public async Task A_created_automation_is_audited_with_its_name_and_each_trigger_by_type()
    {
        var trigger = TriggerWithSecret();

        await trail.CreatedAsync(userId, automation, [trigger], CancellationToken.None);

        entries.Select(e => e.Action).Should().Equal("automation.created", "automation.trigger.added");
        entries[0].Should().Match<AuditEntry>(e => e.EntityType == "Automation" && e.EntityId == automation.Id && e.ActorUserId == userId);
        MetadataJson(0).Should().Contain("Porch light");
        entries[1].Should().Match<AuditEntry>(e => e.EntityType == "AutomationTrigger" && e.EntityId == trigger.Id && e.ActorUserId == userId);
        MetadataJson(1).Should().Contain("Webhook").And.Contain(automation.Id.ToString()).And.NotContain(Secret);
    }

    [Fact]
    public async Task An_updated_automation_is_audited_followed_by_each_changed_trigger()
    {
        var added = Guid.NewGuid();
        var removed = Guid.NewGuid();

        await trail.UpdatedAsync(userId, automation,
            [new TriggerChange(AutomationAuditTrail.TriggerAdded, added, "Cron"), new TriggerChange(AutomationAuditTrail.TriggerRemoved, removed, "Webhook")],
            CancellationToken.None);

        entries.Select(e => e.Action).Should().Equal("automation.updated", "automation.trigger.added", "automation.trigger.removed");
        entries.Select(e => e.EntityId).Should().Equal(automation.Id, added, removed);
        MetadataJson(2).Should().Contain("Webhook");
    }

    [Fact]
    public async Task A_deleted_automation_is_audited_with_its_name()
    {
        await trail.DeletedAsync(userId, automation, CancellationToken.None);

        entries.Should().ContainSingle().Which.Should().Match<AuditEntry>(e =>
            e.Action == "automation.deleted" && e.EntityType == "Automation" && e.EntityId == automation.Id);
        MetadataJson(0).Should().Contain("Porch light");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_change_of_the_enabled_state_is_audited_with_the_new_state(bool isEnabled)
    {
        await trail.EnabledChangedAsync(userId, automation.Id, isEnabled, CancellationToken.None);

        entries.Should().ContainSingle().Which.Action.Should().Be("automation.enabled_changed");
        JsonSerializer.Deserialize<JsonElement>(MetadataJson(0)).GetProperty("IsEnabled").GetBoolean().Should().Be(isEnabled);
    }

    [Theory]
    [InlineData(AutomationAuditTrail.TriggerAdded)]
    [InlineData(AutomationAuditTrail.TriggerUpdated)]
    [InlineData(AutomationAuditTrail.TriggerRemoved)]
    public async Task A_single_trigger_change_is_audited_under_its_action_without_the_configuration(string action)
    {
        var trigger = TriggerWithSecret();

        await trail.TriggerAsync(userId, action, automation.Id, trigger.Id, trigger.TriggerTypeId, CancellationToken.None);

        entries.Should().ContainSingle().Which.Should().Match<AuditEntry>(e => e.Action == action && e.EntityId == trigger.Id);
        MetadataJson(0).Should().NotContain(Secret);
    }
}
