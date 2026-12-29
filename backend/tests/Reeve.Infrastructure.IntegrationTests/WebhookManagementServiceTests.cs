using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class WebhookManagementServiceTests
{
    private const string WebhookId = "shared-webhook";

    private static WebhookManagementService CreateService(ReeveDbContext db, IAutomationFires? fires = null)
    {
        var triggers = new WebhookTriggerService(
            NullLogger<WebhookTriggerService>.Instance,
            ScopeFactoryForTests.Handing(db),
            WebhookForTests.NothingProjected(),
            WebhookForTests.Protector(),
            fires ?? Substitute.For<IAutomationFires>());
        return new WebhookManagementService(
            db, triggers, Substitute.For<IHttpContextAccessor>(),
            Options.Create(new ApplicationOptions()), NullLogger<WebhookManagementService>.Instance);
    }

    private static async Task SeedWebhookAsync(ReeveDbContext db, Guid userId, string webhookId)
    {
        db.SeedUser(userId);
        var now = DateTimeOffset.UtcNow;
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "wf", null, "{}", null, null, true, userId, now, null);
        await db.SeedWorkflowAsync(workflow);
        var automation = new Automation(Guid.NewGuid(), "auto", null, workflow.Id, null, true, false, userId, now, null);
        db.Automations.Add(automation);
        db.AutomationTriggers.Add(new AutomationTrigger(
            Guid.NewGuid(), automation.Id, "Webhook", $$"""{"webhookId":"{{webhookId}}"}""", true, now));
        await db.SaveChangesAsync();
    }

    private static WebhookInvocation Invocation(Guid owner, string webhookId, string body) =>
        new(Guid.NewGuid(), owner, webhookId, DateTimeOffset.UtcNow, null, body, null, 202, null);

    [Fact]
    public async Task History_and_counters_belong_to_the_owner_that_was_stamped_on_each_call()
    {
        var db = TestDbContextFactory.Create(nameof(History_and_counters_belong_to_the_owner_that_was_stamped_on_each_call));
        var current = Guid.NewGuid();
        var former = Guid.NewGuid();
        await SeedWebhookAsync(db, current, WebhookId);
        var own = Invocation(current, WebhookId, "own body");
        var formerOwners = Invocation(former, WebhookId, "former owner's body");
        var ownerless = Invocation(current, WebhookId, "ownerless body");
        db.WebhookInvocations.AddRange(own, formerOwners, ownerless);
        db.Entry(ownerless).Property(x => x.OwnerUserId).CurrentValue = null;
        await db.SaveChangesAsync();
        var service = CreateService(db);

        var history = await service.GetInvocationsAsync(current, WebhookId);
        var webhooks = await service.GetWebhooksAsync(current);

        history.Should().ContainSingle().Which.BodyJson.Should().Be("own body");
        webhooks.Should().ContainSingle().Which.TotalInvocations.Should().Be(1);
    }

    [Fact]
    public async Task Replay_refuses_a_call_stamped_with_another_owner_or_none_and_accepts_the_owners_own()
    {
        var db = TestDbContextFactory.Create(nameof(Replay_refuses_a_call_stamped_with_another_owner_or_none_and_accepts_the_owners_own));
        var current = Guid.NewGuid();
        await SeedWebhookAsync(db, current, WebhookId);
        var formerOwners = Invocation(Guid.NewGuid(), WebhookId, "former owner's body");
        var ownerless = Invocation(current, WebhookId, "ownerless body");
        var own = Invocation(current, WebhookId, "own body");
        db.WebhookInvocations.AddRange(formerOwners, ownerless, own);
        db.Entry(ownerless).Property(x => x.OwnerUserId).CurrentValue = null;
        await db.SaveChangesAsync();
        var fires = Substitute.For<IAutomationFires>();
        var service = CreateService(db, fires);

        (await service.ReplayInvocationAsync(current, WebhookId, formerOwners.Id)).Should().BeFalse();
        (await service.ReplayInvocationAsync(current, WebhookId, ownerless.Id)).Should().BeFalse();
        (await service.ReplayInvocationAsync(current, WebhookId, own.Id)).Should().BeTrue();
        await fires.Received(1).FireAsync(Arg.Any<AutomationFire>(), Arg.Any<CancellationToken>());
    }
}
